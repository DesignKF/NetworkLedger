using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;

// Per-filter usage is independent of opt-in endpoint history. Keep only hashes
// and current period byte counts. Capture updates on the UI tick; rules read on a worker.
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
    static string PeriodPrefix(string period,DateTime date)=>period switch
    {
        "Day"=>$"{date:yyyyMMdd}-",
        "Week"=>$"{ISOWeek.GetYear(date):D4}W{ISOWeek.GetWeekOfYear(date):D2}-",
        _=>$"{date.Year:D4}{date.Month:D2}-"
    };
    static string Key(Cap c,DateTime date)
    {
        string id=c.Id=="" && c.QuotaPeriod=="Month"
            ?$"{c.Path.ToUpperInvariant()}|{c.Address.ToUpperInvariant()}|{c.RemotePort}|{c.LocalPort}|{c.Protocol}"
            :$"{c.RuleKey.ToUpperInvariant()}|{c.Address.ToUpperInvariant()}|{c.RemotePort}|{c.LocalPort}|{c.Protocol}|{c.QuotaPeriod}";
        return PeriodPrefix(c.QuotaPeriod,date)+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
    }
    public long Used(Cap cap,DateTime now)
    {
        lock(totals) return totals.GetValueOrDefault(Key(cap,now));
    }
    public void Reset(Cap cap,DateTime now)
    {
        lock(totals)
        {
            if(totals.Remove(Key(cap,now))) dirty=true;
        }
    }
    public Action<SocketKey,long>? Counter(IReadOnlyList<Cap> rules,Dictionary<string,List<string>> dns,DateTime now)
    {
        var metered=rules.Where(c=>c.Enabled && c.MeterFilter).ToArray();
        if(metered.Length==0) return null;
        var keys=metered.Select(c=>(Rule:c,Id:Key(c,now))).ToArray();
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
            var today=DateTime.Today;
            string month=PeriodPrefix("Month",today),week=PeriodPrefix("Week",today),day=PeriodPrefix("Day",today);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            lock(totals)
            {
                foreach(var old in totals.Keys.Where(k=>!k.StartsWith(month,StringComparison.Ordinal) &&
                    !k.StartsWith(week,StringComparison.Ordinal) && !k.StartsWith(day,StringComparison.Ordinal)).ToArray())
                    totals.Remove(old);
                File.WriteAllText(file+".tmp",JsonSerializer.Serialize(totals));
            }
            File.Move(file+".tmp",file,true);dirty=false;Error=null;
        }
        catch(Exception ex){Error=ex.Message;}
    }
}
