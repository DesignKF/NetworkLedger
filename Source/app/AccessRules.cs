using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetworkLedger;

[JsonConverter(typeof(JsonStringEnumConverter<AccessScope>))]
enum AccessScope { All, Lan, Internet, Local }

sealed record AccessRule(string Path,AccessScope Scope,bool Block,string Network="",string Label="",RuleSchedule? Schedule=null)
{
    public RuleTimes Times {get;init;}
    public AccessRule Change(bool block,AccessRule? previous,DateTimeOffset now)=>
        previous!=null && previous.Block==block && Equals(previous.Schedule,Schedule)?previous:this with {Block=block,Times=previous?.Times.Edited(now)??RuleTimes.New(now)};
    public bool IsActiveAt(DateTime when)=>Schedule==null || Schedule.IsAlways || Schedule.IsActiveAt(when);
    public string ScheduleText=>Schedule==null || Schedule.IsAlways?"":Schedule.Describe();
    public string ScopeName=>Scope==AccessScope.Lan?"LAN":Scope.ToString();
    public string Target=>Network==""?"All networks":Label==""?Network:Label;
    public string Action=>Block?"Block":"Allow";
    // Named connections outrank categories. Within one target, a specific scope overrides All.
    internal bool FromAll {get;init;}
    internal int Priority=>(Network==""?0:Guid.TryParseExact(Network,"N",out _)?4:2)+(Scope==AccessScope.All || FromAll?0:1);
    public bool Matches(Guid id,int category)=>Network switch
    {
        ""=>true,"Public"=>category==0,"Private"=>category==1,"Domain"=>category==2,
        _=>Guid.TryParseExact(Network,"N",out var expected) && expected==id
    };
    public bool SameSlot(AccessRule other)=>Scope==other.Scope && Network==other.Network &&
        StringComparer.OrdinalIgnoreCase.Equals(Path,other.Path);

    public static AccessRule[] Validate(AccessRule[]? rules)
    {
        if(rules==null || rules.Length>1024) throw new InvalidDataException("Invalid access rule list.");
        var slots=new HashSet<(string,AccessScope,string)>();
        foreach(var r in rules)
        {
            if(r==null || r.Path==null || !Usage.LooksLikeExe(r.Path) || r.Path.Contains('\0') ||
                !string.Equals(System.IO.Path.GetFullPath(r.Path),r.Path,StringComparison.OrdinalIgnoreCase) ||
                Firewall.IsProtected(r.Path) || !Enum.IsDefined(r.Scope) || r.Label==null || r.Label.Length>256 ||
                (r.Schedule!=null && !r.Schedule.Valid) ||
                r.Network is not ("" or "Private" or "Public" or "Domain") &&
                  (!Guid.TryParseExact(r.Network,"N",out var id) || id==Guid.Empty || id.ToString("N")!=r.Network) ||
                !slots.Add((r.Path.ToUpperInvariant(),r.Scope,r.Network)))
                throw new InvalidDataException("Invalid or duplicate application access rule.");
        }
        return rules;
    }
}

static class AccessRanges
{
    // Same non-public ranges as Usage.IsLocal. WFP's loopback flag separates this PC from LAN.
    internal sealed record Span(IPAddress First,IPAddress Last);
    static Span Range(string first,string last)=>new(IPAddress.Parse(first),IPAddress.Parse(last));
    static readonly Span[] lan4=[
        Range("0.0.0.0","0.255.255.255"),Range("10.0.0.0","10.255.255.255"),
        Range("100.64.0.0","100.127.255.255"),Range("127.0.0.0","127.255.255.255"),
        Range("169.254.0.0","169.254.255.255"),Range("172.16.0.0","172.31.255.255"),
        Range("192.168.0.0","192.168.255.255"),Range("224.0.0.0","255.255.255.255")];
    static readonly Span[] lan6=[
        Range("::","::1"),Range("fc00::","fdff:ffff:ffff:ffff:ffff:ffff:ffff:ffff"),
        Range("fe80::","ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")];
    static readonly Span[] internet4=Gaps(lan4),internet6=Gaps(lan6);
    static Span[] Gaps(Span[] ranges)
    {
        static IPAddress Step(IPAddress ip,int delta)
        {
            var bytes=ip.GetAddressBytes();
            for(int i=bytes.Length-1;i>=0;i--)
            {
                int next=bytes[i]+delta;
                bytes[i]=unchecked((byte)next);
                if(next is >=0 and <=255) break;
            }
            return new(bytes);
        }
        return ranges.Zip(ranges.Skip(1),(a,b)=>new Span(Step(a.Last,1),Step(b.First,-1))).ToArray();
    }
    internal static Span[] For(AccessScope scope,bool v6)=>scope switch
    {
        AccessScope.Lan=>v6?lan6:lan4,AccessScope.Internet=>v6?internet6:internet4,_=>[]
    };
}
