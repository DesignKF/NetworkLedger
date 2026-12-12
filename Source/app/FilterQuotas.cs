using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;

// Per-filter usage is independent of opt-in endpoint history. Keep only hashes
// and this month's byte counts. Capture updates on the UI tick; rules read on a worker.
sealed class FilterQuotas
{
    readonly string file;
    readonly Dictionary<string,long> totals=new();
    readonly bool invalid;
    bool dirty;
    public string? Error {get;private set;}
    public FilterQuotas(string history)
    {
        file=Path.GetFullPath(Path.Combine(history,"..","quota-counters.json"));
        try
        {
            if(File.Exists(file))
            {
                var loaded=JsonSerializer.Deserialize<Dictionary<string,long>>(File.ReadAllText(file))??throw new InvalidDataException();
                if(loaded.Values.Any(n=>n<0)) throw new InvalidDataException("Invalid quota counters.");
                totals=loaded;
            }
        }
        catch(Exception ex){invalid=true;Error=ex.Message;}
    }
    static string Key(Cap c,DateTime date)
    {
        string id=$"{c.Path.ToUpperInvariant()}|{c.Address.ToUpperInvariant()}|{c.RemotePort}|{c.LocalPort}|{c.Protocol}";
        return $"{date.Year:D4}{date.Month:D2}-"+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }
    public long Used(Cap cap,DateTime now)
    {
        lock(totals) return totals.GetValueOrDefault(Key(cap,now));
    }
    public Action<SocketKey,long>? Counter(IReadOnlyList<Cap> rules,Dictionary<string,List<string>> dns,DateTime now)
    {
        if(!rules.Any(c=>c.MeterFilter)) return null;
        var keys=rules.Where(c=>c.MeterFilter).Select(c=>(Rule:c,Id:Key(c,now))).ToArray();
        var users=new Dictionary<int,string?>();
        return (socket,bytes)=>
        {
            if(bytes<=0) return;
            foreach(var (rule,id) in keys)
            {
                if(!rule.Matches(socket,dns)) continue;
                if(rule.User)
                {
                    if(!users.TryGetValue(socket.Pid,out var sid)) users[socket.Pid]=sid=ProcessUsers.Sid(socket.Pid);
                    if(sid!=rule.Path[Cap.UserPrefix.Length..]) continue;
                }
                lock(totals) totals[id]=totals.GetValueOrDefault(id)+bytes;
                dirty=true;
            }
        };
    }
    public void Save()
    {
        if(!dirty || invalid) return;
        try
        {
            string month=$"{DateTime.Today.Year:D4}{DateTime.Today.Month:D2}-";
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            lock(totals)
            {
                foreach(var old in totals.Keys.Where(k=>!k.StartsWith(month,StringComparison.Ordinal)).ToArray()) totals.Remove(old);
                File.WriteAllText(file+".tmp",JsonSerializer.Serialize(totals));
            }
            File.Move(file+".tmp",file,true);dirty=false;Error=null;
        }
        catch(Exception ex){Error=ex.Message;}
    }
}
