using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;

enum AlertKind { Device, First, Connection, Review, Test, Usage, Update, Network }
sealed record Alert(DateTimeOffset Time,AlertKind Kind,string Title,string Detail,string Path="",string Ip="",string Mac="",string Host="")
{
    public string When=>Time.ToLocalTime().ToString("MMM d, HH:mm:ss");
    public string Icon=>Kind switch { AlertKind.Device=>"\uE701",AlertKind.Network=>"\uE701",AlertKind.First=>"\uE710",
        AlertKind.Usage=>"\uE9D9",AlertKind.Update=>"\uE895",
        AlertKind.Review=>"\uE7BA",AlertKind.Connection=>"\uE774",_=>"\uEA8F" };
}

sealed record AlertOptions(bool Devices=true,bool First=true,bool Connections=true,bool Review=true,
    int UploadMiB=100,int Destinations=60,int Material=0,bool Ask=false,
    bool PersistAlerts=false,bool QuietEnabled=false,int QuietStartMinute=1380,int QuietEndMinute=420,bool LockdownPublic=false,bool WifiSwitch=true)
{
    public bool Valid=>UploadMiB is >=1 and <=1000000 && Destinations is >=2 and <=1000 && Material is >=0 and <=2 &&
        QuietStartMinute is >=0 and <1440 && QuietEndMinute is >=0 and <1440;
}

sealed record WifiConnection(Guid AdapterId,string AdapterName,string Ssid);

sealed class WifiSwitchTracker
{
    readonly Dictionary<Guid,string> lastSsid=new();

    public static bool IsTransientName(string? name)=>
        string.IsNullOrWhiteSpace(name) ||
        name.Trim().Equals("Identifying...",StringComparison.OrdinalIgnoreCase) ||
        name.Trim().Equals("Unidentified network",StringComparison.OrdinalIgnoreCase);

    public List<Alert> Update(IEnumerable<WifiConnection> active,DateTimeOffset now)
    {
        var alerts=new List<Alert>();
        foreach(var conn in active)
        {
            var ssid=(conn.Ssid??"").Trim();
            if(conn.AdapterId==Guid.Empty || IsTransientName(ssid)) continue;
            if(lastSsid.TryGetValue(conn.AdapterId,out var prev))
            {
                if(!string.Equals(prev,ssid,StringComparison.Ordinal))
                {
                    string detail=string.IsNullOrWhiteSpace(conn.AdapterName) ||
                        string.Equals(conn.AdapterName,"Wi-Fi",StringComparison.OrdinalIgnoreCase)
                        ?$"Switched from {prev} to {ssid}."
                        :$"Switched from {prev} to {ssid} ({conn.AdapterName}).";
                    alerts.Add(new(now,AlertKind.Network,"Wi-Fi switched",detail));
                    lastSsid[conn.AdapterId]=ssid;
                }
            }
            else
            {
                lastSsid[conn.AdapterId]=ssid;
            }
        }
        return alerts;
    }
}

sealed class ConnectionBatch
{
    public int Outgoing,Incoming,Udp;
    public int Total=>Outgoing+Incoming+Udp;
    public HashSet<int> Remote {get;}=new();
    public HashSet<IPAddress> Sources {get;}=new();
}

// Source addresses live for one sampling interval. Addresses and ports are never written.
sealed class ConnectionFeed
{
    readonly object gate=new();
    Dictionary<string,ConnectionBatch> pending=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(string App,int Peer),long> udp=new();
    long cleanup;
    ConnectionBatch Batch(string path)
    {
        if(!pending.TryGetValue(path,out var data)) pending[path]=data=new();
        return data;
    }
    public void Sent(string path,IPAddress source)
    {
        lock(gate) Batch(path).Sources.Add(source);
    }
    public void Observe(string path,IPAddress address,bool incoming,int? udpPort=null,IPAddress? source=null)
    {
        if(address.IsIPv4MappedToIPv6) address=address.MapToIPv4();
        if(IPAddress.IsLoopback(address)) return;
        int ip=address.GetHashCode();
        bool external=!Usage.IsLocal(address);
        lock(gate)
        {
            // A change of network can happen inside the UDP peer deduplication window.
            if(!incoming && external && source!=null) Batch(path).Sources.Add(source);
            if(udpPort.HasValue)
            {
                long now=Environment.TickCount64;
                var key=(path,HashCode.Combine(ip,udpPort.Value));
                bool repeat=udp.TryGetValue(key,out long seen) && now-seen<60000;
                if(udp.Count>=32768) udp.Clear();
                udp[key]=now;
                if(repeat) return;
                if(now>=cleanup)
                {
                    foreach(var old in udp.Where(k=>now-k.Value>=60000).Select(k=>k.Key).ToArray()) udp.Remove(old);
                    cleanup=now+60000;
                }
            }
            var data=Batch(path);
            if(udpPort.HasValue) data.Udp++;
            else if(incoming) data.Incoming++;
            else data.Outgoing++;
            if(data.Remote.Count<1000 && external) data.Remote.Add(ip);
        }
    }
    public Dictionary<string,ConnectionBatch> Drain()
    {
        lock(gate)
        {
            var result=pending;
            pending=new(StringComparer.OrdinalIgnoreCase);
            return result;
        }
    }
}

sealed record AlertAllowlistData(List<string>? MutedApps=null,List<string>? AllowedIps=null,List<string>? AllowedDomains=null,
    List<string>? CustomIndicators=null,List<string>? CustomFeedUrls=null,List<int>? WatchPorts=null);

sealed class AlertAllowlist
{
    readonly string file;
    public HashSet<string> MutedApps {get;}=new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AllowedIps {get;}=new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> AllowedDomains {get;}=new(StringComparer.OrdinalIgnoreCase);
    public List<string> CustomIndicators {get;}=new();
    public List<string> CustomFeedUrls {get;}=new();
    public HashSet<int> WatchPorts {get;}=new([3389]);
    public string? Error {get;private set;}

    public AlertAllowlist(string folder)
    {
        file=Path.Combine(folder,"alert-allowlist.json");
        try
        {
            if(!File.Exists(file)) return;
            var saved=JsonSerializer.Deserialize<AlertAllowlistData>(File.ReadAllText(file));
            if(saved==null) return;
            if(saved.MutedApps!=null) foreach(var s in saved.MutedApps) if(!string.IsNullOrWhiteSpace(s)) MutedApps.Add(s.Trim());
            if(saved.AllowedIps!=null) foreach(var s in saved.AllowedIps) if(IPAddress.TryParse(s?.Trim(),out var ip)) AllowedIps.Add(ip.ToString());
            if(saved.AllowedDomains!=null) foreach(var s in saved.AllowedDomains) if(!string.IsNullOrWhiteSpace(s)) AllowedDomains.Add(s.Trim().TrimEnd('.').ToLowerInvariant());
            if(saved.CustomIndicators!=null) foreach(var s in saved.CustomIndicators) if(!string.IsNullOrWhiteSpace(s)) CustomIndicators.Add(s.Trim());
            if(saved.CustomFeedUrls!=null) foreach(var s in saved.CustomFeedUrls) if(ValidFeedUrl(s)) CustomFeedUrls.Add(s.Trim());
            if(saved.WatchPorts!=null)
            {
                WatchPorts.Clear();
                foreach(int p in saved.WatchPorts) if(p is >=1 and <=65535) WatchPorts.Add(p);
            }
        }
        catch(Exception ex){Error=ex.Message;}
    }

    public static bool ValidFeedUrl(string? url)=>
        !string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url.Trim(),UriKind.Absolute,out var uri) && uri.Scheme==Uri.UriSchemeHttps;

    public bool IsAppMuted(string path)=>!string.IsNullOrWhiteSpace(path) && MutedApps.Contains(path.Trim());

    public bool IsEndpointAllowed(string ip,IEnumerable<string>? hosts=null)
    {
        if(!string.IsNullOrWhiteSpace(ip) && AllowedIps.Contains(ip.Trim())) return true;
        if(hosts==null || AllowedDomains.Count==0) return false;
        foreach(var raw in hosts)
        {
            var suffix=raw?.Trim().TrimEnd('.').ToLowerInvariant()??"";
            while(suffix.Contains('.'))
            {
                if(AllowedDomains.Contains(suffix)) return true;
                suffix=suffix[(suffix.IndexOf('.')+1)..];
            }
        }
        return false;
    }

    public bool MuteApp(string path)
    {
        if(string.IsNullOrWhiteSpace(path) || !MutedApps.Add(path.Trim())) return false;
        Save();return true;
    }
    public bool UnmuteApp(string path){bool ok=MutedApps.Remove(path.Trim());if(ok) Save();return ok;}
    public bool AllowIp(string value)
    {
        if(!IPAddress.TryParse(value?.Trim(),out var ip) || !AllowedIps.Add(ip.ToString())) return false;
        Save();return true;
    }
    public bool RemoveAllowedIp(string value){bool ok=AllowedIps.Remove(value.Trim());if(ok) Save();return ok;}
    public bool AllowDomain(string domain)
    {
        var clean=domain?.Trim().TrimEnd('.').ToLowerInvariant()??"";
        if(clean.Length<3 || !clean.Contains('.') || !AllowedDomains.Add(clean)) return false;
        Save();return true;
    }
    public bool RemoveAllowedDomain(string domain){bool ok=AllowedDomains.Remove(domain.Trim().TrimEnd('.').ToLowerInvariant());if(ok) Save();return ok;}
    public bool AddCustomIndicator(string indicator)
    {
        var clean=indicator?.Trim().TrimEnd('.')??"";
        if(clean.Length<3 || CustomIndicators.Contains(clean,StringComparer.OrdinalIgnoreCase)) return false;
        CustomIndicators.Add(clean);
        Save();return true;
    }
    public bool AddCustomFeedUrl(string url)
    {
        if(!ValidFeedUrl(url)) return false;
        var clean=url.Trim();
        if(CustomFeedUrls.Contains(clean,StringComparer.OrdinalIgnoreCase)) return false;
        CustomFeedUrls.Add(clean);
        Save();return true;
    }
    public void SetWatchPorts(IEnumerable<int> ports)
    {
        WatchPorts.Clear();
        foreach(int p in ports) if(p is >=1 and <=65535) WatchPorts.Add(p);
        Save();
    }
    public void ClearAllowlist()
    {
        MutedApps.Clear();AllowedIps.Clear();AllowedDomains.Clear();
        Save();
    }
    public void ClearCustom()
    {
        CustomIndicators.Clear();CustomFeedUrls.Clear();
        Save();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var data=new AlertAllowlistData(
                MutedApps.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToList(),
                AllowedIps.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToList(),
                AllowedDomains.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToList(),
                CustomIndicators.ToList(),
                CustomFeedUrls.ToList(),
                WatchPorts.OrderBy(p=>p).ToList());
            File.WriteAllText(file+".tmp",JsonSerializer.Serialize(data));
            File.Move(file+".tmp",file,true);
            Error=null;
        }
        catch(Exception ex){Error=ex.Message;}
    }
}

sealed class AlertLog
{
    readonly string file;
    public const int MaxEntries=1000;
    public string? Error {get;private set;}
    public AlertLog(string folder)=>file=Path.Combine(folder,"alerts.json");
    public List<Alert> Load()
    {
        try
        {
            if(!File.Exists(file)) return [];
            var list=JsonSerializer.Deserialize<Alert[]>(File.ReadAllText(file));
            Error=null;
            return list?.Where(a=>a!=null).Take(MaxEntries).ToList()??[];
        }
        catch(Exception ex){Error=ex.Message;return [];}
    }
    public void Save(IEnumerable<Alert> alerts)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file+".tmp",JsonSerializer.Serialize(alerts.Take(MaxEntries).ToArray()));
            File.Move(file+".tmp",file,true);
            Error=null;
        }
        catch(Exception ex){Error=ex.Message;}
    }
    public void Clear()
    {
        try{if(File.Exists(file)) File.Delete(file);Error=null;}
        catch(Exception ex){Error=ex.Message;}
    }
}

sealed class NetworkAlerts
{
    readonly HashSet<string> known=new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> fingerprints=new(StringComparer.Ordinal);
    readonly Dictionary<string,HashSet<Guid>> observed=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,DateTimeOffset> lastReview=new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string,WindowStats> windows=new(StringComparer.OrdinalIgnoreCase);
    readonly string folder;
    string SeenFile=>Path.Combine(folder,"known-apps.json");
    string OptionsFile=>Path.Combine(folder,"alert-options.json");
    public AlertOptions Options {get;private set;}=new();
    public AlertAllowlist Allowlist {get;}
    public AlertLog Log {get;}
    public string? Error {get;private set;}
    bool changed,seenInvalid,optionsInvalid;

    public NetworkAlerts(string history,IEnumerable<string> previous)
    {
        folder=Path.GetFullPath(Path.Combine(history,".."));
        Allowlist=new(folder);
        Log=new(folder);
        foreach(var path in previous.Where(Usage.LooksLikeExe)) known.Add(path);
        try
        {
            if(File.Exists(SeenFile))
            {
                var entries=JsonSerializer.Deserialize<string[]>(File.ReadAllText(SeenFile))??throw new InvalidDataException();
                if(entries.Any(s=>s==null || s.Length!=64)) throw new InvalidDataException("Invalid known apps list.");
                fingerprints.UnionWith(entries);
            }
        }
        catch(Exception e){seenInvalid=true;Error=e.Message;}
        try
        {
            if(File.Exists(OptionsFile))
            {
                var saved=JsonSerializer.Deserialize<AlertOptions>(File.ReadAllText(OptionsFile));
                if(saved is not {Valid:true}) throw new InvalidDataException("Invalid notification preferences.");
                Options=saved;
            }
        }
        catch(Exception e){optionsInvalid=true;Error=e.Message;}
    }

    public void SeedKnown(IEnumerable<string> previous)
    {
        foreach(var path in previous.Where(Usage.LooksLikeExe)) known.Add(path);
    }

    static void Write<T>(string path,T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path+".tmp",JsonSerializer.Serialize(data));
        File.Move(path+".tmp",path,true);
    }
    public void SaveOptions(AlertOptions options)
    {
        if(!options.Valid) throw new ArgumentException("Invalid alert thresholds.");
        if(optionsInvalid) throw new IOException("Repair or move alert-options.json before saving.");
        Write(OptionsFile,options);
        Options=options;
        if(!options.Review) windows.Clear();
    }
    public void Flush()
    {
        if(!changed || seenInvalid) return;
        try{Write(SeenFile,fingerprints);changed=false;if(!optionsInvalid) Error=null;}
        catch(Exception e){Error=e.Message;}
    }

    sealed class WindowStats
    {
        readonly Queue<(DateTimeOffset Time,long Bytes,int[] Peers)> intervals=new();
        readonly Dictionary<int,int> frequencies=new();
        public long Bytes {get;private set;}
        public int Peers=>frequencies.Count;
        public bool Empty=>intervals.Count==0;
        public void Add(DateTimeOffset now,long bytes,IEnumerable<int>? peers)
        {
            var ids=peers?.ToArray()??[];
            if(bytes==0 && ids.Length==0) return;
            intervals.Enqueue((now,bytes,ids));
            Bytes+=bytes;
            foreach(int peer in ids) frequencies[peer]=frequencies.GetValueOrDefault(peer)+1;
        }
        public void Trim(DateTimeOffset now)
        {
            while(intervals.TryPeek(out var sample) && (now-sample.Time>=TimeSpan.FromMinutes(1) || sample.Time>now))
            {
                intervals.Dequeue();
                Bytes-=sample.Bytes;
                foreach(int p in sample.Peers) if(--frequencies[p]==0) frequencies.Remove(p);
            }
        }
    }

    // Keep the old path hashes readable. A separate namespace in the same
    // atomic file remembers each path/profile pair without storing either.
    bool Remember(string key)
    {
        if(!fingerprints.Add(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))))) return false;
        changed=true;
        return true;
    }
    bool NewNetwork(string path,ConnectionBatch batch,Func<IPAddress,Guid> resolve)
    {
        if(!observed.TryGetValue(path,out var seen)) observed[path]=seen=new();
        bool added=false;
        foreach(var address in batch.Sources)
        {
            Guid network=resolve(address);
            if(network!=Guid.Empty && seen.Add(network))
                added|=Remember($"network:{network:N}|{path.ToUpperInvariant()}");
        }
        return added;
    }

    public List<Alert> Evaluate(DateTimeOffset now,Dictionary<string,Counters> bytes,Dictionary<string,ConnectionBatch> connections,
        Func<IPAddress,Guid> resolve)
    {
        var alerts=new List<Alert>();
        foreach(var key in windows.Keys.ToArray())
        {
            windows[key].Trim(now);
            if(windows[key].Empty) windows.Remove(key);
        }
        foreach(var path in bytes.Keys.Union(connections.Keys,StringComparer.OrdinalIgnoreCase))
        {
            if(Allowlist.IsAppMuted(path)) continue;
            var batch=connections.GetValueOrDefault(path);
            var count=bytes.GetValueOrDefault(path);
            bool named=Usage.LooksLikeExe(path);
            string name=named?Usage.FileName(path):path;
            // Review alerts must still work for external traffic on an unknown adapter.
            bool external=count.ExternalUp>0 || count.ExternalDown>0 || batch is {Remote.Count:>0} or {Sources.Count:>0};
            bool first=named && external && known.Add(path) && Remember(path.ToUpperInvariant());
            if(named && batch is {Sources.Count:>0} && NewNetwork(path,batch,resolve))
            {
                if(!seenInvalid && (Options.Connections || first && Options.First))
                    alerts.Add(new(now,first && Options.First?AlertKind.First:AlertKind.Connection,"New connection",name,path));
            }
            if(!Options.Review) continue;
            if(!windows.TryGetValue(path,out var stats)) windows[path]=stats=new();
            stats.Add(now,count.ExternalUp,batch?.Remote);
            if(now-lastReview.GetValueOrDefault(path)<TimeSpan.FromMinutes(5)) continue;
            var reasons=new List<string>();
            if(stats.Bytes>=Options.UploadMiB*1048576L) reasons.Add($"{Usage.Size(stats.Bytes)} uploaded externally within a minute");
            if(stats.Peers>=Options.Destinations) reasons.Add($"{stats.Peers} external addresses within a minute");
            if(first && path.Contains(@"\Temp\",StringComparison.OrdinalIgnoreCase))
                reasons.Add("First external activity from a temporary folder");
            if(reasons.Count>0)
            {
                alerts.Add(new(now,AlertKind.Review,"Review activity · "+name,string.Join(". ",reasons)+".",named?path:""));
                lastReview[path]=now;
            }
        }
        if(Options.Review && windows.Count>1)
        {
            long total=windows.Values.Sum(v=>v.Bytes);
            if(total>=Options.UploadMiB*1048576L && windows.Values.All(v=>v.Bytes<Options.UploadMiB*1048576L) &&
                now-lastReview.GetValueOrDefault("")>=TimeSpan.FromMinutes(5))
            {
                alerts.Add(new(now,AlertKind.Review,"Review activity · This PC",$"{Usage.Size(total)} uploaded externally across multiple sources within a minute."));
                lastReview[""]=now;
            }
        }
        return alerts;
    }
}
