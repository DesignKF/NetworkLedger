using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace NetworkLedger;

static class Vendors
{
    static readonly Lazy<Dictionary<string,string>> entries=new(()=>
    {
        var names=new Dictionary<string,string>(StringComparer.Ordinal);
        try
        {
            foreach(var line in File.ReadLines(Path.Combine(AppContext.BaseDirectory,"Vendors.tsv")))
            {
                int i=line.IndexOf('\t');
                if(i is 6 or 7 or 9) names[line[..i]]=line[(i+1)..];
            }
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) {}
        return names;
    });
    public static string Lookup(string mac)
    {
        if(mac.Length!=17) return "";
        var hex=mac.Replace(":","");
        if((Convert.ToByte(hex[..2],16)&2)!=0) return "";
        foreach(int length in new[]{9,7,6})
            if(entries.Value.TryGetValue(hex[..length],out var vendor)) return vendor;
        return "";
    }
}

sealed record Activity(DateTimeOffset Time,string Text)
{
    [JsonIgnore] public string When=>Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    [JsonIgnore] public string Kind=>Text.Split(" · ",2)[0] switch
    {
        "First observed" or "First seen"=>"First seen",
        "Address changed"=>"IP change",
        "Observed again"=>"Seen again",
        "Imported from router"=>"Import",
        "Label saved"=>"Name or trust",
        "Recording gap" or "Recording resumed"=>"Recording gap",
        "Cached entry"=>"Cached entry",
        _=>"Internet access"
    };
}

sealed partial class Client
{
    public string Mac {get;set;}="";
    public string Ip {get;set;}="";
    public string Ipv6 {get;set;}="";
    public string Label {get;set;}="";
    public string RouterName {get;set;}="";
    public string ReportedType {get;set;}="";
    public string Model {get;set;}="";
    public string Manufacturer {get;set;}="";
    [JsonIgnore] public DeviceBook Owner {get;set;}=null!;
    [JsonIgnore] public string Network=>Owner.Title;
    [JsonIgnore] public string Maker=>EffectiveManufacturer!=""?EffectiveManufacturer:Vendor!=""?Vendor:IsPrivateMac?"Private Wi-Fi address":"Unknown";
    [JsonIgnore] public string ModelText=>EffectiveModel==""?"Unknown":EffectiveModel;
    [JsonIgnore] public string HardwareInfo=>ModelDisplay;
    [JsonIgnore] public string NetworkTag=>Owner.Key==""?"Session":Owner.Key[..8];
    [JsonIgnore] public string AccessState {get;set;}="";
    [JsonIgnore] public string Connection=>AccessState!=""?AccessState:Recent?"Online":"Offline";
    [JsonIgnore] public string StatusDetail
    {
        get
        {
            string on=LastSeenNetwork!=""?$" on {LastSeenNetwork}":"";
            return AccessState=="Blocked"?"Blocked by router":
                AccessState=="Limited"?"Speed-limited by router":
                Recent?(Evidence=="Router"?$"Online · confirmed by router{on}":$"Online · reachable on network{on}"):
                LastConfirmed is {} last?$"Offline · last seen {last.ToLocalTime():MMM d, HH:mm}{on}":
                Evidence=="Cached"?"Offline · cached address only":"Offline";
        }
    }
    [JsonIgnore] public uint AddressOrder=>System.Net.IPAddress.TryParse(Ip,out var ip) && ip.GetAddressBytes() is {Length:4} bytes?
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes):0;
    public bool Matches(string query)=>query=="" ||
        $"{Display} {Detected} {ModelDisplay} {Vendor} {Ip} {Ipv6} {Mac} {TypeLabel} {DeviceType} {Connection} {LastSeenNetwork}".Contains(query,StringComparison.OrdinalIgnoreCase) ||
        (query.Any(char.IsAsciiHexDigit) &&
            Mac.Replace(":","").Contains(query.Replace("-","").Replace(":",""),StringComparison.OrdinalIgnoreCase));
    public bool Trusted {get;set;}
    public DateTimeOffset First {get;set;}
    public DateTimeOffset? FirstConfirmed {get;set;}
    public DateTimeOffset? LastConfirmed {get;set;}
    public string LastSeenWifi {get;set;}="";
    public RuleSchedule? Schedule {get;set;}
    public bool ScheduleBlock {get;set;}=true;
    public List<Activity> Events {get;set;}=[];
    [JsonIgnore] public string Evidence {get;set;}="History";
    [JsonIgnore] public bool Recent=>Evidence is "Reachable" or "Router";
    [JsonIgnore] public string Vendor=>Vendors.Lookup(Mac);
    [JsonIgnore] public string Status=>Trusted?"Known":"Review";
    [JsonIgnore] public string Last=>Recent?"Now":LastConfirmed?.ToLocalTime().ToString("MMM d, HH:mm")??"—";
    [JsonIgnore] public string LastSeenNetwork
    {
        get
        {
            if(!Recent && !LastConfirmed.HasValue) return "";
            if(LastSeenWifi!="") return LastSeenWifi;
            if(Owner!=null)
            {
                if(Owner.WifiName!="") return Owner.WifiName;
                if(Owner.NetworkName!="")
                {
                    int sep=Owner.NetworkName.IndexOf("   ·   ",StringComparison.Ordinal);
                    return sep>0?Owner.NetworkName[..sep]:Owner.NetworkName;
                }
            }
            return "";
        }
    }
    [JsonIgnore] public string LastSeenIcon=>LastSeenNetwork.StartsWith("Ethernet",StringComparison.OrdinalIgnoreCase)?"\uE839":"\uE701";
    [JsonIgnore] public string LastSeenTip=>Recent
        ?(LastSeenNetwork!=""?$"Online now on {LastSeenNetwork}":"Online now")
        :LastConfirmed is {} last
            ?(LastSeenNetwork!=""?$"{last.ToLocalTime():MMM d, HH:mm} on {LastSeenNetwork}":last.ToLocalTime().ToString("MMM d, HH:mm"))
            :"Never confirmed";
    public void Log(DateTimeOffset now,string text)
    {
        Events.Insert(0,new(now,text));
        Owner?.Changed();
    }
}

sealed class DeviceBook
{
    public List<Client> Clients {get;set;}=[];
    public string NetworkName {get;set;}="";
    public string WifiName {get;set;}="";
    [JsonIgnore] public string Key {get;private set;}="";
    [JsonIgnore] public string Title=>(NetworkName==""?"Unknown network":NetworkName)+" · "+(Key==""?"Session":Key[..8]);
    public List<Activity> Gaps {get;set;}=[];
    public int RetentionDays {get;set;}
    DateTimeOffset? checkpoint;
    public DateTimeOffset? LastSample {get;set;}
    public bool Interrupted {get;set;}
    public void Attach(string key)
    {
        Key=key;
        foreach(var client in Clients) client.Owner=this;
    }
    public void Changed()=>Dirty=true;
    public bool Forget(string mac)
    {
        int removed=Clients.RemoveAll(c=>string.Equals(c.Mac,mac,StringComparison.OrdinalIgnoreCase));
        if(removed>0) Dirty=true;
        return removed>0;
    }
    public void Gap(DateTimeOffset now,string reason)
    {
        foreach(var c in Clients)
        {
            c.Evidence="History";
            c.WindowsHint=c.HintSource=c.TransientType=c.TransientModel=c.TransientManufacturer=c.AccessState="";
        }
        if(Interrupted || !Initialized) return;
        Gaps.Insert(0,new(now,"Recording gap · "+reason));
        Interrupted=true;
        Dirty=true;
    }
    public IEnumerable<Activity> History(Client client)=>client.Events.Concat(Gaps.Where(g=>g.Time>=client.First))
        .OrderByDescending(e=>e.Time);
    public void Prune(DateTimeOffset now)
    {
        if(RetentionDays<=0) return;
        var cutoff=now.AddDays(-RetentionDays);
        if(Gaps.RemoveAll(e=>e.Time<cutoff)>0) Dirty=true;
        foreach(var c in Clients)
            if(c.Events.RemoveAll(e=>e.Time<cutoff)>0) Dirty=true;
    }
    public bool Notify {get;set;}
    public bool Initialized {get;set;}
    [JsonIgnore] public bool Dirty {get;private set;}
    [JsonIgnore] public List<Client> Returns {get;}=[];
    public int Import(NetworkView view,string text,DateTimeOffset now)
    {
        if(Key!="" && Key!=view.Key) throw new InvalidOperationException("Network identity changed.");
        var known=Clients.ToDictionary(c=>c.Mac);
        var handled=new HashSet<string>();
        var columns=new RouterColumns();
        int count=0;
        foreach(var line in text.Split('\n'))
        {
            var ip=Regex.Matches(line,@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])");
            var mac=Regex.Matches(line,@"(?i)(?<![a-f0-9:])(?:[a-f0-9]{2}[:-]){5}[a-f0-9]{2}(?![a-f0-9:])");
            if(ip.Count!=1 || mac.Count!=1){columns.TryHeader(line);continue;}
            var address=ip[0].Value;
            string id=LocalNetwork.Mac(mac[0].Value);
            if(id=="" || !view.OnLink(address) || view.Protect(id,address) || !handled.Add(id)) continue;
            bool added=!known.TryGetValue(id,out var client);
            client??=new Client{Owner=this,Mac=id,Ip=address,First=now};
            if(!columns.Enrich(client,line,ip[0],mac[0]) && !added) continue;
            client.Log(now,"Imported from router · "+address);
            if(added) Clients.Add(client);
            count++;
        }
        if(count>0) Dirty=true;
        return count;
    }
    public List<Client> Update(NetworkView view,IEnumerable<Observation> observations,DateTimeOffset now)
    {
        if(Key!="" && Key!=view.Key) throw new InvalidOperationException("Network identity changed.");
        Key=view.Key;
        if(NetworkName!=view.Label){NetworkName=view.Label;Dirty=true;}
        if(view.WifiName!="" && WifiName!=view.WifiName){WifiName=view.WifiName;Dirty=true;}
        if(LastSample is {} last && now-last>TimeSpan.FromMinutes(1))
            Gap(last,"Observation interrupted");
        if(Interrupted)
        {
            Gaps.Insert(0,new(now,"Recording resumed"));
            Interrupted=false;
            Dirty=true;
        }
        LastSample=now;
        if(!checkpoint.HasValue || now-checkpoint>=TimeSpan.FromMinutes(1)) Dirty=true;
        Prune(now);
        var added=new List<Client>();
        Returns.Clear();
        var byMac=Clients.ToDictionary(c=>c.Mac);
        var seen=new HashSet<string>();
        foreach(var group in observations.Where(n=>LocalNetwork.Mac(n.Mac)==n.Mac && n.Mac!="" &&
            view.OnLink(n.Ip) && !view.Protect(n.Mac,n.Ip)).GroupBy(n=>n.Mac))
        {
            var entry=group.OrderByDescending(n=>n.FromRouter).ThenByDescending(n=>n.Reachable).First();
            seen.Add(entry.Mac);
            if(!byMac.TryGetValue(entry.Mac,out var client))
            {
                client=new(){Owner=this,Mac=entry.Mac,Ip=entry.Ip,Ipv6=entry.Ipv6,First=now};
                if(!entry.Reachable) client.Log(now,"Cached entry · "+entry.Ip);
                Clients.Add(client);
                Dirty=true;
            }
            if(entry.Ipv6!="" && client.Ipv6!=entry.Ipv6){client.Ipv6=entry.Ipv6;Dirty=true;}
            if(Initialized && entry.Reachable && !client.LastConfirmed.HasValue) added.Add(client);
            if(entry.FromRouter)
            {
                var reported=Client.CleanName(entry.Name);
                if(reported!="" && client.RouterName!=reported){client.RouterName=reported;Dirty=true;}
                if(entry.Type!="" && client.ReportedType!=entry.Type){client.ReportedType=entry.Type;Dirty=true;}
                if(entry.Model!="" && client.Model!=entry.Model){client.Model=entry.Model;Dirty=true;}
                if(entry.Manufacturer!="" && client.Manufacturer!=entry.Manufacturer){client.Manufacturer=entry.Manufacturer;Dirty=true;}
            }
            if(entry.Reachable && client.Ip!=entry.Ip)
            {
                client.Log(now,$"Address changed · {client.Ip} → {entry.Ip}");
                client.WindowsHint=client.HintSource=client.ResolvedName=client.TransientType=client.TransientModel=client.TransientManufacturer="";
                client.Ip=entry.Ip;
                Dirty=true;
            }
            if(entry.Reachable)
            {
                if(!client.LastConfirmed.HasValue)
                {
                    client.FirstConfirmed=now;
                    client.Log(now,"First seen · "+entry.Ip);
                }
                else if(!client.Recent && (now-client.LastConfirmed.Value>TimeSpan.FromMinutes(3) ||
                    Gaps.FirstOrDefault()?.Time>client.LastConfirmed.Value))
                {
                    client.Log(now,"Observed again");
                    Returns.Add(client);
                }
                client.LastConfirmed=now;
                string seenOn=view.DisplayName;
                if(seenOn!="" && client.LastSeenWifi!=seenOn)
                {
                    client.LastSeenWifi=seenOn;
                    Dirty=true;
                }
            }
            client.Evidence=entry.Reachable?(entry.FromRouter?"Router":"Reachable"):"Cached";
        }
        foreach(var client in Clients)
        {
            if(!seen.Contains(client.Mac)) client.Evidence="History";
            if(!client.Recent) client.WindowsHint=client.HintSource=client.TransientType=client.TransientModel=client.TransientManufacturer="";
        }
        if(!Initialized) Dirty=true;
        Initialized=true;
        return added;
    }

    public static DeviceBook Load(string path)
    {
        if(!File.Exists(path)) return new();
        var book=JsonSerializer.Deserialize<DeviceBook>(File.ReadAllText(path))??throw new InvalidDataException();
        if(book.NetworkName==null || book.WifiName==null || book.RetentionDays is <0 or >3650 || book.Gaps==null || book.Gaps.Any(g=>g?.Text==null) ||
            book.Clients==null || book.Clients.Any(c=>c==null || string.IsNullOrEmpty(c.Mac) || LocalNetwork.Mac(c.Mac)!=c.Mac ||
            c.CustomType==null || c.ImportedName==null || c.ResolvedName==null || c.Ipv6==null || c.LastSeenWifi==null ||
            c.Model==null || c.Manufacturer==null || c.ReportedType==null || c.Ip==null || c.Label==null || c.RouterName==null || c.Events==null || c.Events.Any(e=>e?.Text==null)) ||
            book.Clients.Select(c=>c.Mac).Distinct().Count()!=book.Clients.Count)
            throw new InvalidDataException("Invalid network history. The original file has been preserved.");
        book.checkpoint=book.LastSample;
        book.Attach("");
        return book;
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(this));
        File.Move(path+".tmp",path,true);
        checkpoint=LastSample;
        Dirty=false;
    }
}
