using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;
enum Scope { All, External, Local }

readonly record struct Counters(long ExternalUp, long ExternalDown, long LocalUp, long LocalDown)
{
    public Counters Add(Counters x) => new(ExternalUp+x.ExternalUp, ExternalDown+x.ExternalDown, LocalUp+x.LocalUp, LocalDown+x.LocalDown);
    public long Sent(Scope scope) => scope switch { Scope.External => ExternalUp, Scope.Local => LocalUp, _ => ExternalUp+LocalUp };
    public long Received(Scope scope) => scope switch { Scope.External => ExternalDown, Scope.Local => LocalDown, _ => ExternalDown+LocalDown };
    public static Counters Sample(int bytes, bool outbound, bool local) => (outbound,local) switch
    { (true,false) => new(bytes,0,0,0), (false,false) => new(0,bytes,0,0), (true,true) => new(0,0,bytes,0), _ => new(0,0,0,bytes) };
}
sealed class Ledger(string directory)
{
    readonly object gate = new();
    readonly Dictionary<DateOnly,Dictionary<string,Counters>> pending = new();
    readonly Dictionary<DateOnly,Dictionary<string,Counters>> committed = new();
    Dictionary<string,Counters> interval = NewBucket();
    Dictionary<string,Counters>? rangeTotals;
    (DateOnly From,DateOnly To) range;
    readonly SortedDictionary<DateOnly,Counters> daily = new();
    bool loaded;
    public string DirectoryPath { get; } = directory;
    public int UnreadableFiles { get; private set; }

    public void Add(DateOnly day, string app, int size, bool outbound, bool local)
    {
        if (size <= 0 || string.IsNullOrWhiteSpace(app)) return;
        lock (gate)
        {
            if (!pending.TryGetValue(day,out var bucket)) pending[day] = bucket = NewBucket();
            var sample = Counters.Sample(size,outbound,local);
            bucket[app] = bucket.GetValueOrDefault(app).Add(sample);
            interval[app] = interval.GetValueOrDefault(app).Add(sample);
            daily[day] = daily.GetValueOrDefault(day).Add(sample);
            if (rangeTotals != null && day >= range.From && day <= range.To)
                rangeTotals[app] = rangeTotals.GetValueOrDefault(app).Add(sample);
        }
    }

    public void Save()
    {
        lock (gate)
        {
            Load();
            Directory.CreateDirectory(DirectoryPath);
            string? damaged=null;
            foreach (var day in pending.Keys.ToArray())
            {
                var merged = new Dictionary<string,Counters>(committed.GetValueOrDefault(day) ?? NewBucket(),StringComparer.OrdinalIgnoreCase);
                foreach (var (app, count) in pending[day]) merged[app] = merged.GetValueOrDefault(app).Add(count);
                var file = Path.Combine(DirectoryPath,day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+".json");
                // Do not silently overwrite a damaged file.
                if (File.Exists(file) && !committed.ContainsKey(day))
                {
                    damaged=Path.GetFileName(file);
                    continue;
                }
                var temp = file+".tmp";
                using (var stream = new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None))
                {
                    JsonSerializer.Serialize(stream,merged);
                    stream.Flush(true);
                }
                File.Move(temp,file,true);
                committed[day] = merged;
                pending.Remove(day);
            }
            if (damaged!=null) throw new IOException($"Cannot update {damaged}. Back it up and move it out of the history folder.");
        }
    }

    // Live readings never include data loaded from disk. Saving or crossing midnight
    // does not reset the interval or duplicate traffic in a later sample.
    public Dictionary<string,Counters> TakeInterval()
    {
        lock (gate)
        {
            var result = interval;
            interval = NewBucket();
            return result;
        }
    }

    public SortedDictionary<DateOnly,Counters> Days(DateOnly from, DateOnly to, string? app = null)
    {
        lock (gate)
        {
            Load();
            var result = new SortedDictionary<DateOnly,Counters>();
            foreach (var (day,total) in daily)
            {
                if (day < from || day > to) continue;
                if (app == null) result[day] = total;
                else
                {
                    var saved = committed.GetValueOrDefault(day)?.GetValueOrDefault(app) ?? default;
                    var unsaved = pending.GetValueOrDefault(day)?.GetValueOrDefault(app) ?? default;
                    result[day] = saved.Add(unsaved);
                }
            }
            return result;
        }
    }

    public Dictionary<string,Counters> Read(DateOnly from, DateOnly to)
    {
        lock (gate)
        {
            Load();
            if (rangeTotals != null && range == (from,to))
                return new(rangeTotals,StringComparer.OrdinalIgnoreCase);
            var list = NewBucket();
            foreach (var source in new[] {committed,pending})
            foreach (var (day,apps) in source)
            {
                if (day < from || day > to) continue;
                foreach (var (app, count) in apps) list[app] = list.GetValueOrDefault(app).Add(count);
            }
            range = (from,to);
            rangeTotals = list;
            return new(list,StringComparer.OrdinalIgnoreCase);
        }
    }

    void Load()
    {
        if (loaded) return;
        Directory.CreateDirectory(DirectoryPath);
        foreach (var file in Directory.EnumerateFiles(DirectoryPath,"*.json"))
        {
            if (!DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(file),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)) continue;
            try
            {
                using var stream = File.OpenRead(file);
                var data = JsonSerializer.Deserialize<Dictionary<string,Counters>>(stream) ?? throw new JsonException();
                var bucket = NewBucket();
                foreach (var (app,count) in data) bucket[app] = bucket.GetValueOrDefault(app).Add(count);
                committed[day] = bucket;
                daily[day] = daily.GetValueOrDefault(day).Add(bucket.Values.Aggregate(default(Counters),(sum,c)=>sum.Add(c)));
            }
            catch (IOException) { UnreadableFiles++; }
            catch (UnauthorizedAccessException) { UnreadableFiles++; }
            catch (JsonException) { UnreadableFiles++; }
        }
        loaded = true;
    }
    static Dictionary<string,Counters> NewBucket() => new(StringComparer.OrdinalIgnoreCase);
}
static class Usage
{
    public static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
            return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast ||
                   address.Equals(IPAddress.IPv6Any) || (address.GetAddressBytes()[0] & 0xfe)==0xfc;
        var b = address.GetAddressBytes();
        return b[0] is 0 or 10 or 127 or >=224
            || (b[0]==169 && b[1]==254)
            || (b[0]==172 && b[1] is >=16 and <=31)
            || (b[0]==192 && b[1]==168)
            || (b[0]==100 && b[1] is >=64 and <=127);
    }
    public static string Size(long bytes)
    {
        double n=bytes;
        string[] units=["B","KiB","MiB","GiB","TiB","PiB"];
        int i=0;
        while(n>=1024 && i<units.Length-1) { i++; n/=1024; }
        return i==0 ? $"{n:0} B" : $"{n:0.##} {units[i]}";
    }
    public static string Csv(string x)
    {
        if (x.Length>0 && (x[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\n' ||
                           x.TrimStart().StartsWith('=') || x.TrimStart().StartsWith('+') || x.TrimStart().StartsWith('-') || x.TrimStart().StartsWith('@'))) x="'"+x;
        return "\""+x.Replace("\"","\"\"")+"\"";
    }
    public static bool LooksLikeExe(string p) => p.Length>=8 && char.IsAsciiLetter(p[0]) && p[1]==':' && p[2]=='\\' && p.EndsWith(".exe",StringComparison.OrdinalIgnoreCase);
    public static string RuleName(string path,bool outbound) => "NetworkLedger."+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))+(outbound?".Out":".In");
}
