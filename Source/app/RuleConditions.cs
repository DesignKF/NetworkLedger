using System.Net;
using System.Globalization;
#if WINDOWS
using System.Security.Principal;
#endif
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics;

namespace NetworkLedger;

sealed partial record Cap
{
    public const string Computer="@Computer",UserPrefix="@User:",MeteredNetwork="@Metered";
    static readonly string[] DayLabels=["Mon","Tue","Wed","Thu","Fri","Sat","Sun"];
    public bool Machine=>Path==Computer;
    public bool User=>Path.StartsWith(UserPrefix,StringComparison.Ordinal);
    public bool Group=>Machine || User;
    public string RuleKey=>string.IsNullOrEmpty(Id)?Path:Path+"#"+Id;
    public short Layer=>(short)(Machine?-20:User?-10:0);
    public bool Scheduled=>StartMinute!=EndMinute;

    public static int DayBit(DayOfWeek day)=>1<<(((int)day+6)%7);

    public bool InSchedule(DateTime when)
    {
        int minute=when.Hour*60+when.Minute;
        if(!Scheduled) return (DaysMask & DayBit(when.DayOfWeek))!=0;
        if(StartMinute<EndMinute)
            return (DaysMask & DayBit(when.DayOfWeek))!=0 && minute>=StartMinute && minute<EndMinute;
        if(minute>=StartMinute) return (DaysMask & DayBit(when.DayOfWeek))!=0;
        if(minute<EndMinute) return (DaysMask & DayBit(when.AddDays(-1).DayOfWeek))!=0;
        return false;
    }

    public static string Clock(int minute)=>TimeOnly.MinValue.AddMinutes(minute).ToString("HH:mm",CultureInfo.InvariantCulture);

    public string DaysText=>DaysMask==127?"":string.Join(",",Enumerable.Range(0,7).Where(i=>(DaysMask&(1<<i))!=0).Select(i=>DayLabels[i]));

    public string Conditions=>string.Join(" · ",new[]{
        !Enabled?"Paused":"",
        DaysText,
        Scheduled?Clock(StartMinute)+"–"+Clock(EndMinute):"",
        QuotaMiB>0?$"After {QuotaMiB:N0} MiB ({(QuotaPeriod??"Month").ToLowerInvariant()})":"",
        string.IsNullOrEmpty(NetworkId)?"":NetworkId==MeteredNetwork?"Metered networks":"Selected network",
        Address??"",RemotePort==0?"":"Remote port "+RemotePort,LocalPort==0?"":"Local port "+LocalPort,
        (Protocol??"Any")=="Any"?"":Protocol,Weight==0?"":$"Share weight {Weight}"}.Where(x=>!string.IsNullOrEmpty(x)));

    public bool Host=>Address!="" && !IPAddress.TryParse(Address.Split('/')[0],out _) && Uri.CheckHostName(Address)==UriHostNameType.Dns;
    static (IPAddress First,IPAddress Last)? Range(string value)
    {
        var parts=value.Split('/');
        if(parts.Length>2 || value.Contains('%') || !IPAddress.TryParse(parts[0],out var ip)) return null;
        var lo=ip.GetAddressBytes();var hi=ip.GetAddressBytes();
        int bits=lo.Length*8;
        if(parts.Length==2 && (!int.TryParse(parts[1],out bits) || bits<0 || bits>lo.Length*8)) return null;
        for(int i=bits;i<lo.Length*8;i++){int mask=128>>(i%8);lo[i/8]&=(byte)~mask;hi[i/8]|=(byte)mask;}
        return (new IPAddress(lo),new IPAddress(hi));
    }
    public bool ConditionsValid=>StartMinute is >=0 and <1440 && EndMinute is >=0 and <1440 &&
        QuotaMiB is >=0 and <=1000000000 &&
        DaysMask is >=1 and <=127 &&
        QuotaPeriod is "Month" or "Week" or "Day" &&
        Id!=null && !Id.Contains('#') && Id.Length<=32 &&
        NetworkId!=null && NetworkId.Length<=64 &&
        Weight is 0 or 1 or 2 or 4 && (!Group || Weight==0) &&
        Protocol is "Any" or "TCP" or "UDP" && RemotePort is >=0 and <=65535 && LocalPort is >=0 and <=65535 &&
        Address!=null && (Address=="" || Range(Address)!=null || Host && Address.Contains('.'));
    public string? Filter(string basis,Dictionary<string,List<string>> dns)
    {
        if(Protocol!="Any") basis+=" and "+Protocol.ToLowerInvariant();
        if(RemotePort>0) basis+=" and remotePort == "+RemotePort;
        if(LocalPort>0) basis+=" and localPort == "+LocalPort;
        if(Address=="") return basis;
        if(Range(Address) is { } range)
        {
            string family=range.First.GetAddressBytes().Length==4?"ip":"ipv6";
            return basis+$" and {family} and remoteAddr >= {range.First} and remoteAddr <= {range.Last}";
        }
        var addresses=dns.Where(x=>x.Value.Any(host=>host.Equals(Address,StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("."+Address,StringComparison.OrdinalIgnoreCase))).Select(x=>IPAddress.Parse(x.Key)).Take(64).ToArray();
        return addresses.Length==0?null:basis+" and ("+string.Join(" or ",addresses.Select(ip=>"remoteAddr == "+ip))+")";
    }
    public bool MeterFilter=>QuotaMiB>0 && (User || Address!="" || Protocol!="Any" || RemotePort!=0 || LocalPort!=0);
    public bool Matches(SocketKey key,Dictionary<string,List<string>> dns)
    {
        if(!Group && !key.App.Equals(Path,StringComparison.OrdinalIgnoreCase) || Protocol!="Any" && key.Tcp!=(Protocol=="TCP") ||
            RemotePort>0 && key.Port!=RemotePort || LocalPort>0 && key.LocalPort!=LocalPort) return false;
        if(Address=="") return true;
        var ip=key.Address.IsIPv4MappedToIPv6?key.Address.MapToIPv4():key.Address;
        if(Range(Address) is { } range)
        {
            var bytes=ip.GetAddressBytes().AsSpan();
            return range.First.AddressFamily==ip.AddressFamily && bytes.SequenceCompareTo(range.First.GetAddressBytes())>=0 &&
                bytes.SequenceCompareTo(range.Last.GetAddressBytes())<=0;
        }
        return dns.TryGetValue(ip.ToString(),out var names) && names.Any(host=>host.Equals(Address,StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("."+Address,StringComparison.OrdinalIgnoreCase));
    }
    public static int Weighted(int requested,int total,int weight,int sum)
    {
        if(total==0 || weight==0 || sum==0) return requested;
        int share=Math.Max(1,total*weight/sum);
        return requested==0?share:Math.Min(share,requested);
    }
}

static class ProcessUsers
{
#if WINDOWS
    [DllImport("advapi32.dll",SetLastError=true)]
    static extern bool OpenProcessToken(SafeProcessHandle process,uint access,out SafeAccessTokenHandle token);
    public static string? Sid(int pid)
    {
        try
        {
            using var process=Process.GetProcessById(pid);
            return Sid(process.SafeHandle);
        }
        catch(Exception){return null;}
    }
    internal static string? Sid(SafeProcessHandle process)
    {
        if(!OpenProcessToken(process,8,out var token)) return null;
        using(token)
        using(var identity=new WindowsIdentity(token.DangerousGetHandle())) return identity.User?.Value;
    }
    public static string Account(string sid)
    {
        try{return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value;}
        catch(Exception){return sid;}
    }
#else
    public static string? Sid(int pid)=>null;
    internal static string? Sid(SafeProcessHandle process)=>null;
    public static string Account(string sid)=>sid;
#endif
}
