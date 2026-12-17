using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NetworkLedger;

readonly record struct SocketKey(string App,int Pid,IPAddress Address,int Port,int LocalPort,bool Tcp,long ProcessCreated=0);
readonly record struct FlowKey(string App,int Pid,string Ip,int Port,int LocalPort,bool Tcp,long ProcessCreated=0);
sealed record Flow(FlowKey Key,DateTimeOffset Start,DateTimeOffset Last,bool Outgoing,long Sent,long Received,bool Local)
{
    [JsonIgnore] public bool Individual=>true;
    [JsonIgnore] public string Name=>Usage.LooksLikeExe(Key.App)?Usage.FileName(Key.App):Key.App;
    [JsonIgnore] public string Protocol=>(Key.Tcp?"TCP":"UDP")+(Outgoing?" ↑":" ↓");
    [JsonIgnore] public string When=>Last.ToLocalTime().ToString("MMM d HH:mm:ss");
    [JsonIgnore] public string Total=>Usage.Size(Sent+Received);
    [JsonIgnore] public string Down=>Usage.Size(Received);
    [JsonIgnore] public string Up=>Usage.Size(Sent);
    [JsonIgnore] public long TotalBytes=>Sent+Received;
    [JsonIgnore] public int Pid=>Key.Pid;
    [JsonIgnore] public string Network=>Local?"Local":"Internet";
    [JsonIgnore] public string Endpoint=>Key.Ip.Contains(':')?$"[{Key.Ip}]:{Key.Port}":$"{Key.Ip}:{Key.Port}";
    [JsonIgnore] public string Host {get;set;}="";
    [JsonIgnore] public string Country {get;set;}="";
    [JsonIgnore] public long RateBytes {get;set;}
    [JsonIgnore] public long DownRateBytes {get;set;}
    [JsonIgnore] public long UpRateBytes {get;set;}
    [JsonIgnore] public string Rate=>Usage.Rate(RateBytes);
    [JsonIgnore] public string DownRate=>Usage.Rate(DownRateBytes);
    [JsonIgnore] public string UpRate=>Usage.Rate(UpRateBytes);
    [JsonIgnore] public uint AddressOrder=>IPAddress.TryParse(Key.Ip,out var ip) && ip.GetAddressBytes() is {Length:4} bytes?
        System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes):0;

    public bool Equals(Flow? other) => other is not null && Key==other.Key && Start==other.Start &&
        Last==other.Last && Outgoing==other.Outgoing && Sent==other.Sent && Received==other.Received && Local==other.Local;
    public override int GetHashCode() => HashCode.Combine(Key,Start,Last,Outgoing,Sent,Received,Local);
}
sealed class FlowFeed
{
    readonly object gate=new();
    Dictionary<SocketKey,(bool Outgoing,long Up,long Down,bool Start)> interval=new();
    public void Add(SocketKey key,bool outbound,int bytes)
    {
        if(IPAddress.IsLoopback(key.Address)) return;
        lock(gate)
        {
            if(!interval.TryGetValue(key,out var item))
            {
                if(interval.Count>=10000) return;
                item.Outgoing=outbound;
            }
            if(bytes==0){item.Outgoing=outbound;item.Start=true;}
            else if(outbound) item.Up+=bytes;
            else item.Down+=bytes;
            interval[key]=item;
        }
    }
    public Dictionary<SocketKey,(bool Outgoing,long Up,long Down,bool Start)> Drain()
    {
        lock(gate){var data=interval;interval=new();return data;}
    }
}
sealed class FlowBook
{
    const int Max=10000;
    readonly Dictionary<FlowKey,Flow> records=new();
    readonly string file;
    public IEnumerable<Flow> Records=>records.Values;
    public bool SaveEnabled {get;private set;}
    public string? Error {get;private set;}
    bool dirty;
    public FlowBook(string history)
    {
        file=Path.GetFullPath(Path.Combine(history,"..","connections.json"));
        if(!File.Exists(file)) return;
        try
        {
            var saved=JsonSerializer.Deserialize<Flow[]>(File.ReadAllText(file))??throw new InvalidDataException();
            if(saved.Length>Max || saved.Any(f=>f==null || string.IsNullOrWhiteSpace(f.Key.App) ||
                !IPAddress.TryParse(f.Key.Ip,out _) || f.Sent<0 || f.Received<0)) throw new InvalidDataException("Invalid connection log.");
            foreach(var f in saved) records[f.Key]=f;
            SaveEnabled=true;
        }
        catch(Exception ex){Error=ex.Message;}
    }
    public List<Flow> Record(FlowFeed feed,DateTimeOffset now,Action<SocketKey,long>? count=null,double elapsed=1)
    {
        var updated=new List<Flow>();
        double seconds=Math.Max(0.25,elapsed);
        var activeKeys=new HashSet<FlowKey>();
        foreach(var (socket,counter) in feed.Drain())
        {
            count?.Invoke(socket,counter.Up+counter.Down);
            var ip=socket.Address.IsIPv4MappedToIPv6?socket.Address.MapToIPv4():socket.Address;
            var key=new FlowKey(socket.App,socket.Pid,ip.ToString(),socket.Port,socket.LocalPort,socket.Tcp,socket.ProcessCreated);
            activeKeys.Add(key);
            if(!records.TryGetValue(key,out var old) || counter.Start || now-old.Last>TimeSpan.FromMinutes(5))
                old=new(key,now,now,counter.Outgoing,0,0,Usage.IsLocal(ip));
            long delta=counter.Up+counter.Down;
            var flow=old with{Last=now,Sent=old.Sent+counter.Up,Received=old.Received+counter.Down,
                RateBytes=(long)Math.Round(delta/seconds),
                DownRateBytes=(long)Math.Round(counter.Down/seconds),
                UpRateBytes=(long)Math.Round(counter.Up/seconds)};
            records[key]=flow;
            updated.Add(flow);
        }
        foreach(var (k,f) in records)
            if(!activeKeys.Contains(k) && (f.RateBytes!=0 || f.DownRateBytes!=0 || f.UpRateBytes!=0))
                f.RateBytes=f.DownRateBytes=f.UpRateBytes=0;
        dirty|=updated.Count>0;
        if(records.Count>Max)
            foreach(var item in records.Values.OrderBy(f=>f.Last).Take(records.Count-Max+500).ToList()) records.Remove(item.Key);
        return updated;
    }
    public void Toggle(bool enabled)
    {
        if(Error!=null && !SaveEnabled) throw new IOException("Check connections.json before changing log storage.");
        if(!enabled) File.Delete(file);
        SaveEnabled=enabled;dirty=true;Save();
    }
    public void Clear(){records.Clear();dirty=true;Save();}
    public void Save()
    {
        if(!SaveEnabled || !dirty) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file+".tmp",JsonSerializer.Serialize(records.Values));
            File.Move(file+".tmp",file,true);
            dirty=false;Error=null;
        }
        catch(Exception e){Error=e.Message;}
    }
}
