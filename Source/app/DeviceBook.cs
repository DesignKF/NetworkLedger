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
    public string When=>Time.ToLocalTime().ToString("MMM d, HH:mm");
}

sealed class Client
{
    public string Mac {get;set;}="";
    public string Ip {get;set;}="";
    public string Label {get;set;}="";
    public string RouterName {get;set;}="";
    public bool Trusted {get;set;}
    public DateTimeOffset First {get;set;}
    public DateTimeOffset? LastConfirmed {get;set;}
    public List<Activity> Events {get;set;}=[];
    [JsonIgnore] public string Evidence {get;set;}="History";
    [JsonIgnore] public bool Recent=>Evidence is "Reachable" or "Router";
    [JsonIgnore] public string Vendor=>Vendors.Lookup(Mac);
    [JsonIgnore] public string Display=>Label!=""?Label:RouterName!=""?RouterName:
        Vendor!=""?Vendor:(Mac.Length>=8?"Device "+Mac[^8..].Replace(":",""):"Device");
    [JsonIgnore] public string Status=>Trusted?"Known":"Review";
    [JsonIgnore] public string Last=>LastConfirmed?.ToLocalTime().ToString("MMM d, HH:mm")??"Unconfirmed";
    public void Log(DateTimeOffset now,string text)
    {
        Events.Insert(0,new(now,text));
        if(Events.Count>80) Events.RemoveRange(80,Events.Count-80);
    }
}

sealed class DeviceBook
{
    public List<Client> Clients {get;set;}=[];
    public bool Notify {get;set;}
    public bool Initialized {get;set;}
    [JsonIgnore] public bool Dirty {get;private set;}
    [JsonIgnore] public List<Client> Returns {get;}=[];
    public int Import(NetworkView view,string text,DateTimeOffset now)
    {
        var known=Clients.Select(c=>c.Mac).ToHashSet();
        int count=0;
        foreach(var line in text.Split('\n'))
        {
            var ip=Regex.Matches(line,@"(?<![\d.])(?:\d{1,3}\.){3}\d{1,3}(?![\d.])");
            var mac=Regex.Matches(line,@"(?i)(?<![a-f0-9:])(?:[a-f0-9]{2}[:-]){5}[a-f0-9]{2}(?![a-f0-9:])");
            if(ip.Count!=1 || mac.Count!=1) continue;
            var address=ip[0].Value;
            string id=LocalNetwork.Mac(mac[0].Value);
            if(id=="" || !view.OnLink(address) || view.Protect(id,address) || !known.Add(id)) continue;
            var client=new Client{Mac=id,Ip=address,First=now};
            client.Log(now,"Imported from router · "+address);
            Clients.Add(client);
            count++;
        }
        if(count>0) Dirty=true;
        return count;
    }
    public List<Client> Update(NetworkView view,IEnumerable<Observation> observations,DateTimeOffset now)
    {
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
                client=new(){Mac=entry.Mac,Ip=entry.Ip,First=now};
                client.Log(now,"First observed · "+entry.Ip);
                Clients.Add(client);
                Dirty=true;
            }
            if(Initialized && entry.Reachable && !client.LastConfirmed.HasValue) added.Add(client);
            if(entry.FromRouter && !string.IsNullOrWhiteSpace(entry.Name) && client.RouterName!=entry.Name)
            {client.RouterName=entry.Name;Dirty=true;}
            if(entry.Reachable && client.Ip!=entry.Ip)
            {
                client.Log(now,$"Address changed · {client.Ip} → {entry.Ip}");
                client.Ip=entry.Ip;
                Dirty=true;
            }
            if(entry.Reachable)
            {
                if(!client.Recent && client.LastConfirmed.HasValue && now-client.LastConfirmed.Value>TimeSpan.FromMinutes(3))
                {
                    client.Log(now,"Observed again");
                    Returns.Add(client);
                }
                if(!client.LastConfirmed.HasValue || now-client.LastConfirmed>=TimeSpan.FromMinutes(1))
                {client.LastConfirmed=now;Dirty=true;}
            }
            client.Evidence=entry.FromRouter?"Router":entry.Reachable?"Reachable":"Cached";
        }
        foreach(var client in Clients.Where(c=>!seen.Contains(c.Mac))) client.Evidence="History";
        if(!Initialized) Dirty=true;
        Initialized=true;
        return added;
    }

    public static DeviceBook Load(string path)
    {
        if(!File.Exists(path)) return new();
        var book=JsonSerializer.Deserialize<DeviceBook>(File.ReadAllText(path))??throw new InvalidDataException();
        if(book.Clients==null || book.Clients.Any(c=>c==null || string.IsNullOrEmpty(c.Mac) || LocalNetwork.Mac(c.Mac)!=c.Mac ||
            c.Ip==null || c.Label==null || c.RouterName==null || c.Events==null || c.Events.Any(e=>e==null)) ||
            book.Clients.Select(c=>c.Mac).Distinct().Count()!=book.Clients.Count)
            throw new InvalidDataException("Invalid network history. The original file has been preserved.");
        return book;
    }
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(this));
        File.Move(path+".tmp",path,true);
        Dirty=false;
    }
}
