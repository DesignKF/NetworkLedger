using System.Buffers.Binary;
using System.ComponentModel;
using Microsoft.Win32.SafeHandles;
using System.Diagnostics.Eventing.Reader;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Xml.Linq;

namespace NetworkLedger;

sealed class Countries
{
    readonly List<(UInt128 End,string Code)> v4=new(),v6=new();
    static UInt128 Number(IPAddress ip)
    {
        var bytes=ip.GetAddressBytes();
        return bytes.Length==4?BinaryPrimitives.ReadUInt32BigEndian(bytes):BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }
    public string Lookup(string value)
    {
        var ip=IPAddress.Parse(value);
        if(Usage.IsLocal(ip)) return "Local";
        var list=ip.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork?v4:v6;
        var number=Number(ip);
        int lo=0,hi=list.Count;
        while(lo<hi)
        {
            int n=(lo+hi)/2;
            if(list[n].End<number) lo=n+1; else hi=n;
        }
        return lo==list.Count?"Unknown":list[lo].Code;
    }
    public static Countries Load(string path)
    {
        var data=new Countries();
        using var stream=new GZipStream(File.OpenRead(path),CompressionMode.Decompress);
        using var reader=new StreamReader(stream);
        while(reader.ReadLine() is string line)
        {
            var parts=line.Split(',');
            if(parts.Length!=3 || parts[2].Length!=2 || !parts[2].All(char.IsAsciiLetter) ||
                data.v4.Count+data.v6.Count>2500000) throw new InvalidDataException("Invalid country data.");
            var address=IPAddress.Parse(parts[0]);
            var ranges=address.AddressFamily==System.Net.Sockets.AddressFamily.InterNetwork?data.v4:data.v6;
            var first=Number(address);var last=Number(IPAddress.Parse(parts[1]));
            if(last<first || ranges.Count>0 && first<=ranges[^1].End) throw new InvalidDataException("Unexpected country range.");
            if(first>0 && (ranges.Count==0 || ranges[^1].End<first-1)) ranges.Add((first-1,"Unknown"));
            ranges.Add((last,parts[2]));
        }
        if(data.v4.Count<1000 || data.v6.Count<1000) throw new InvalidDataException("Country data is incomplete.");
        return data;
    }
    public static async Task<Countries> Download(string path,CancellationToken token)
    {
        using var http=new HttpClient{Timeout=TimeSpan.FromSeconds(90),MaxResponseContentBufferSize=32*1024*1024};
        string date=DateTime.UtcNow.ToString("yyyy-MM",System.Globalization.CultureInfo.InvariantCulture);
        var content=await http.GetByteArrayAsync($"https://download.db-ip.com/free/dbip-country-lite-{date}.csv.gz",token);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path+".tmp",content,token);
        var data=Load(path+".tmp");
        File.Move(path+".tmp",path,true);
        return data;
    }
}

static class Inspection
{
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    static extern int GetPackageFullName(SafeProcessHandle process,ref int length,StringBuilder fullName);
    public const string Ended="This process has ended. You can still view its recorded activity.";
    public const string Unverified="The original process cannot be verified. You can still view its recorded activity.";
    public static string Describe(Flow f,Func<Flow,ProcessInstance,string>? read=null)
    {
        if(f.Key.Pid<=0) return Unverified;
        ProcessInstance process;
        try{process=new ProcessInstance(f.Key.Pid);}
        catch(Win32Exception ex) when(ex.NativeErrorCode is 87 or 1168){return Ended;}
        using(process)
        {
            try
            {
                if(process.Ended) return Ended;
                var created=process.Created;
                if(f.Key.ProcessCreated==0)
                    return created>f.Start.UtcDateTime.ToFileTimeUtc()?Ended:Unverified;
                if(created!=f.Key.ProcessCreated) return Ended;
                if(!string.Equals(process.Image,f.Key.App,StringComparison.OrdinalIgnoreCase)) return Unverified;
                if(process.Ended) return Ended;
                var result=(read??ReadDetails)(f,process);
                // WMI exposes service associations by PID only. Discard everything if
                // the pinned process stopped while that snapshot was being collected.
                return process.Ended?Ended:result;
            }
            catch(Exception) when(process.Ended){return Ended;}
        }
    }
    static string ReadDetails(Flow f,ProcessInstance process)
    {
        int size=512;
        var buffer=new StringBuilder(size);
        string package=GetPackageFullName(process.Handle,ref size,buffer)==0?buffer.ToString():"No package reported";
        string user=ProcessUsers.Sid(process.Handle) is string sid?ProcessUsers.Account(sid):"Unavailable";
        if(process.Ended) return Ended;
        dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!;
        dynamic service=locator.ConnectServer(".",@"root\cimv2");
        var list=new List<string>();
        if(process.Ended) return Ended;
        foreach(dynamic item in service.ExecQuery("SELECT DisplayName FROM Win32_Service WHERE ProcessId="+f.Key.Pid))
            list.Add((string)item.DisplayName);
        return $"Account · {user}\nPackage · {package}\nWindows services · {(list.Count==0?"None reported":string.Join(", ",list))}\nFirst seen · {f.Start:g}\nLast seen · {f.Last:g}";
    }
    public sealed record Decision(DateTime? Time,string Action,string App,string Source,string Destination,string Protocol);
    public static List<Decision> FirewallEvents()
    {
        var items=new List<Decision>();
        using var log=new EventLogReader(new EventLogQuery("Security",PathType.LogName,
            "*[System[Provider[@Name='Microsoft-Windows-Security-Auditing'] and (EventID=5156 or EventID=5157)]]"){ReverseDirection=true});
        while(items.Count<500)
        {
            using var item=log.ReadEvent();
            if(item==null) break;
            var fields=XElement.Parse(item.ToXml()).Descendants().Where(n=>n.Name.LocalName=="Data")
                .ToDictionary(n=>(string)n.Attribute("Name")!,n=>n.Value);
            string Get(string field)=>fields.GetValueOrDefault(field)??"";
            items.Add(new(item.TimeCreated,item.Id==5156?"Allowed":"Blocked",Get("Application"),
                Get("SourceAddress")+":"+Get("SourcePort"),Get("DestAddress")+":"+Get("DestPort"),
                Get("Protocol") switch{"6"=>"TCP","17"=>"UDP",var n=>n}));
        }
        return items;
    }
}
