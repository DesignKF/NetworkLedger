using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace NetworkLedger;
enum Scope { All, External, Local }
enum UnitMode { BinaryBytes = 0, DecimalBytes = 1, Bits = 2 }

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
    readonly Dictionary<DateOnly,Dictionary<int,Dictionary<string,Counters>>> pendingHours = new();
    readonly Dictionary<DateOnly,Dictionary<int,Dictionary<string,Counters>>> committedHours = new();
    readonly HashSet<DateOnly> loadedHourDays = new();
    readonly Dictionary<DateOnly,Dictionary<string,Dictionary<string,Counters>>> pendingAdapters = new();
    readonly Dictionary<DateOnly,Dictionary<string,Dictionary<string,Counters>>> committedAdapters = new();
    readonly HashSet<DateOnly> loadedAdapterDays = new();
    readonly Dictionary<DateOnly,Dictionary<string,Dictionary<int,Dictionary<string,Counters>>>> pendingAdapterHours = new();
    readonly Dictionary<DateOnly,Dictionary<string,Dictionary<int,Dictionary<string,Counters>>>> committedAdapterHours = new();
    readonly HashSet<DateOnly> loadedAdapterHourDays = new();
    Dictionary<string,Counters> interval = NewBucket();
    Dictionary<string,Counters>? rangeTotals,adapterTotals;
    (DateOnly From,DateOnly To) adapterRange;
    (DateOnly From,DateOnly To) range;
    readonly SortedDictionary<DateOnly,Counters> daily = new();
    bool loaded;
    public string DirectoryPath { get; } = directory;
    public int UnreadableFiles { get; private set; }

    public void Add(DateOnly day, string app, int size, bool outbound, bool local, int hour = -1, string? adapter = null)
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
            bool hasHour = hour is >= 0 and <= 23;
            bool hasAdapter = !string.IsNullOrWhiteSpace(adapter);
            if (hasHour)
            {
                if (!pendingHours.TryGetValue(day,out var hours)) pendingHours[day] = hours = new();
                if (!hours.TryGetValue(hour,out var hBucket)) hours[hour] = hBucket = NewBucket();
                hBucket[app] = hBucket.GetValueOrDefault(app).Add(sample);
            }
            if (hasAdapter)
            {
                if (adapterTotals!=null && day>=adapterRange.From && day<=adapterRange.To)
                    adapterTotals[adapter!]=adapterTotals.GetValueOrDefault(adapter!).Add(sample);
                if (!pendingAdapters.TryGetValue(day,out var adapters)) pendingAdapters[day] = adapters = new(StringComparer.OrdinalIgnoreCase);
                if (!adapters.TryGetValue(adapter!,out var aBucket)) adapters[adapter!] = aBucket = NewBucket();
                aBucket[app] = aBucket.GetValueOrDefault(app).Add(sample);
                if (hasHour)
                {
                    if (!pendingAdapterHours.TryGetValue(day,out var ahAdapters)) pendingAdapterHours[day] = ahAdapters = new(StringComparer.OrdinalIgnoreCase);
                    if (!ahAdapters.TryGetValue(adapter!,out var ahHours)) ahAdapters[adapter!] = ahHours = new();
                    if (!ahHours.TryGetValue(hour,out var ahBucket)) ahHours[hour] = ahBucket = NewBucket();
                    ahBucket[app] = ahBucket.GetValueOrDefault(app).Add(sample);
                }
            }
        }
    }

    public void Save()
    {
        lock (gate)
        {
            if (pending.Count == 0 && pendingHours.Count == 0 && pendingAdapters.Count == 0 && pendingAdapterHours.Count == 0) return;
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
                WriteAtomic(file,merged);
                committed[day] = merged;
                pending.Remove(day);
            }
            SaveHours();
            SaveAdapters();
            SaveAdapterHours();
            if (damaged!=null) throw new IOException($"Cannot update {damaged}. Back it up and move it out of the history folder.");
        }
    }

    static void WriteAtomic<T>(string file,T data)
    {
        var temp = file+".tmp";
        using (var stream = new FileStream(temp,FileMode.Create,FileAccess.Write,FileShare.None))
        {
            JsonSerializer.Serialize(stream,data);
            stream.Flush(true);
        }
        File.Move(temp,file,true);
    }

    void SaveHours()
    {
        foreach (var day in pendingHours.Keys.ToArray())
        {
            var file = DaySidecar(day,".hours.json");
            if (!EnsureHourDayLoaded(day,file)) continue;
            var merged = new Dictionary<int,Dictionary<string,Counters>>();
            if (committedHours.TryGetValue(day,out var existing))
                foreach (var (h,apps) in existing) merged[h] = new(apps,StringComparer.OrdinalIgnoreCase);
            foreach (var (h,apps) in pendingHours[day])
            {
                if (!merged.TryGetValue(h,out var dest)) merged[h] = dest = NewBucket();
                foreach (var (app,count) in apps) dest[app] = dest.GetValueOrDefault(app).Add(count);
            }
            WriteAtomic(file,merged);
            committedHours[day] = merged;
            pendingHours.Remove(day);
        }
    }

    void SaveAdapters()
    {
        foreach (var day in pendingAdapters.Keys.ToArray())
        {
            var file = DaySidecar(day,".adapters.json");
            if (!EnsureAdapterDayLoaded(day,file)) continue;
            var merged = new Dictionary<string,Dictionary<string,Counters>>(StringComparer.OrdinalIgnoreCase);
            if (committedAdapters.TryGetValue(day,out var existing))
                foreach (var (adp,apps) in existing) merged[adp] = new(apps,StringComparer.OrdinalIgnoreCase);
            foreach (var (adp,apps) in pendingAdapters[day])
            {
                if (!merged.TryGetValue(adp,out var dest)) merged[adp] = dest = NewBucket();
                foreach (var (app,count) in apps) dest[app] = dest.GetValueOrDefault(app).Add(count);
            }
            WriteAtomic(file,merged);
            committedAdapters[day] = merged;
            pendingAdapters.Remove(day);
        }
    }

    void SaveAdapterHours()
    {
        foreach (var day in pendingAdapterHours.Keys.ToArray())
        {
            var file = DaySidecar(day,".adapter-hours.json");
            if (!EnsureAdapterHourDayLoaded(day,file)) continue;
            var merged = new Dictionary<string,Dictionary<int,Dictionary<string,Counters>>>(StringComparer.OrdinalIgnoreCase);
            if (committedAdapterHours.TryGetValue(day,out var existing))
            {
                foreach (var (adp,hours) in existing)
                {
                    var destHours = new Dictionary<int,Dictionary<string,Counters>>();
                    foreach (var (h,apps) in hours) destHours[h] = new(apps,StringComparer.OrdinalIgnoreCase);
                    merged[adp] = destHours;
                }
            }
            foreach (var (adp,hours) in pendingAdapterHours[day])
            {
                if (!merged.TryGetValue(adp,out var destHours)) merged[adp] = destHours = new();
                foreach (var (h,apps) in hours)
                {
                    if (!destHours.TryGetValue(h,out var dest)) destHours[h] = dest = NewBucket();
                    foreach (var (app,count) in apps) dest[app] = dest.GetValueOrDefault(app).Add(count);
                }
            }
            WriteAtomic(file,merged);
            committedAdapterHours[day] = merged;
            pendingAdapterHours.Remove(day);
        }
    }

    string DaySidecar(DateOnly day,string suffix) =>
        Path.Combine(DirectoryPath,day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+suffix);

    bool EnsureHourDayLoaded(DateOnly day,string file)
    {
        if (loadedHourDays.Contains(day)) return true;
        if (!File.Exists(file)) { loadedHourDays.Add(day); return true; }
        try
        {
            using var stream = File.OpenRead(file);
            var raw = JsonSerializer.Deserialize<Dictionary<int,Dictionary<string,Counters>>>(stream) ?? throw new JsonException();
            var clean = new Dictionary<int,Dictionary<string,Counters>>();
            foreach (var (h,apps) in raw)
            {
                if (h is < 0 or > 23 || apps == null) continue;
                var b = NewBucket();
                foreach (var (app,count) in apps) b[app] = b.GetValueOrDefault(app).Add(count);
                clean[h] = b;
            }
            committedHours[day] = clean;
            loadedHourDays.Add(day);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    bool EnsureAdapterDayLoaded(DateOnly day,string file)
    {
        if (loadedAdapterDays.Contains(day)) return true;
        if (!File.Exists(file)) { loadedAdapterDays.Add(day); return true; }
        try
        {
            using var stream = File.OpenRead(file);
            var raw = JsonSerializer.Deserialize<Dictionary<string,Dictionary<string,Counters>>>(stream) ?? throw new JsonException();
            var clean = new Dictionary<string,Dictionary<string,Counters>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (adp,apps) in raw)
            {
                if (string.IsNullOrWhiteSpace(adp) || apps == null) continue;
                var b = NewBucket();
                foreach (var (app,count) in apps) b[app] = b.GetValueOrDefault(app).Add(count);
                clean[adp] = b;
            }
            committedAdapters[day] = clean;
            loadedAdapterDays.Add(day);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    bool EnsureAdapterHourDayLoaded(DateOnly day,string file)
    {
        if (loadedAdapterHourDays.Contains(day)) return true;
        if (!File.Exists(file)) { loadedAdapterHourDays.Add(day); return true; }
        try
        {
            using var stream = File.OpenRead(file);
            var raw = JsonSerializer.Deserialize<Dictionary<string,Dictionary<int,Dictionary<string,Counters>>>>(stream) ?? throw new JsonException();
            var clean = new Dictionary<string,Dictionary<int,Dictionary<string,Counters>>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (adp,hours) in raw)
            {
                if (string.IsNullOrWhiteSpace(adp) || hours == null) continue;
                var cleanHours = new Dictionary<int,Dictionary<string,Counters>>();
                foreach (var (h,apps) in hours)
                {
                    if (h is < 0 or > 23 || apps == null) continue;
                    var b = NewBucket();
                    foreach (var (app,count) in apps) b[app] = b.GetValueOrDefault(app).Add(count);
                    cleanHours[h] = b;
                }
                clean[adp] = cleanHours;
            }
            committedAdapterHours[day] = clean;
            loadedAdapterHourDays.Add(day);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    void LoadSidecars(DateOnly from,DateOnly to,string suffix,Func<DateOnly,string,bool> loadDay)
    {
        if (!Directory.Exists(DirectoryPath)) return;
        foreach (var file in Directory.EnumerateFiles(DirectoryPath,"*"+suffix))
        {
            var stem = Path.GetFileName(file);
            if (!stem.EndsWith(suffix,StringComparison.OrdinalIgnoreCase)) continue;
            if (!DateOnly.TryParseExact(stem[..^suffix.Length],"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)) continue;
            if (day < from || day > to) continue;
            loadDay(day,file);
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

    public SortedDictionary<DateOnly,Counters> Days(DateOnly from, DateOnly to, string? app, string? adapter)
    {
        if (string.IsNullOrWhiteSpace(adapter)) return Days(from,to,app);
        lock (gate)
        {
            LoadSidecars(from,to,".adapters.json",EnsureAdapterDayLoaded);
            var result = new SortedDictionary<DateOnly,Counters>();
            foreach (var source in new[] { committedAdapters, pendingAdapters })
            foreach (var (day,adapters) in source)
            {
                if (day < from || day > to || !adapters.TryGetValue(adapter,out var apps)) continue;
                Counters sum = default;
                if (app == null)
                    foreach (var count in apps.Values) sum = sum.Add(count);
                else
                    sum = apps.GetValueOrDefault(app);
                if (sum != default) result[day] = result.GetValueOrDefault(day).Add(sum);
            }
            return result;
        }
    }

    public SortedDictionary<DateTime,Counters> Hours(DateOnly from, DateOnly to, string? app = null, string? adapter = null)
    {
        lock (gate)
        {
            var result = new SortedDictionary<DateTime,Counters>();
            if (!string.IsNullOrWhiteSpace(adapter))
            {
                LoadSidecars(from,to,".adapter-hours.json",EnsureAdapterHourDayLoaded);
                foreach (var source in new[] { committedAdapterHours, pendingAdapterHours })
                foreach (var (day,adapters) in source)
                {
                    if (day < from || day > to || !adapters.TryGetValue(adapter,out var hours)) continue;
                    foreach (var (hour,apps) in hours)
                    {
                        Counters sum = default;
                        if (app == null)
                            foreach (var count in apps.Values) sum = sum.Add(count);
                        else
                            sum = apps.GetValueOrDefault(app);
                        if (sum == default) continue;
                        var stamp = day.ToDateTime(new TimeOnly(hour,0));
                        result[stamp] = result.GetValueOrDefault(stamp).Add(sum);
                    }
                }
                return result;
            }
            LoadSidecars(from,to,".hours.json",EnsureHourDayLoaded);
            foreach (var source in new[] { committedHours, pendingHours })
            foreach (var (day,hours) in source)
            {
                if (day < from || day > to) continue;
                foreach (var (hour,apps) in hours)
                {
                    Counters sum = default;
                    if (app == null)
                        foreach (var count in apps.Values) sum = sum.Add(count);
                    else
                        sum = apps.GetValueOrDefault(app);
                    if (sum == default) continue;
                    var stamp = day.ToDateTime(new TimeOnly(hour,0));
                    result[stamp] = result.GetValueOrDefault(stamp).Add(sum);
                }
            }
            return result;
        }
    }

    // Take both views under one lock so new packets cannot skew the unassigned balance.
    public (DateOnly Start,Dictionary<string,Counters> Apps,Dictionary<string,Counters> Adapters)
        WidgetUsage(DateOnly from,DateOnly to,bool includeAdapters)
    {
        lock(gate)
        {
            var apps=Read(from,to);
            var start=from==DateOnly.MinValue?daily.Keys.FirstOrDefault(d=>d<=to):from;
            if(!includeAdapters) return (start,apps,NewBucket());
            if(adapterTotals==null || adapterRange!=(from,to))
            {
                LoadSidecars(from,to,".adapters.json",EnsureAdapterDayLoaded);
                var totals=NewBucket();
                foreach(var source in new[]{committedAdapters,pendingAdapters})
                foreach(var (day,adapters) in source)
                {
                    if(day<from || day>to) continue;
                    foreach(var (adapter,bucket) in adapters)
                        totals[adapter]=bucket.Values.Aggregate(totals.GetValueOrDefault(adapter),(sum,c)=>sum.Add(c));
                }
                adapterRange=(from,to);
                adapterTotals=totals;
            }
            return (start,apps,new(adapterTotals,StringComparer.OrdinalIgnoreCase));
        }
    }

    public string[] Adapters(DateOnly from, DateOnly to)
    {
        lock (gate)
        {
            LoadSidecars(from,to,".adapters.json",EnsureAdapterDayLoaded);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in new[] { committedAdapters, pendingAdapters })
            foreach (var (day,adapters) in source)
            {
                if (day < from || day > to) continue;
                foreach (var name in adapters.Keys) names.Add(name);
            }
            return names.OrderBy(n=>n,StringComparer.CurrentCultureIgnoreCase).ToArray();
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

    public Dictionary<string,Counters> Read(DateOnly from, DateOnly to, string? adapter)
    {
        if (string.IsNullOrWhiteSpace(adapter)) return Read(from,to);
        lock (gate)
        {
            LoadSidecars(from,to,".adapters.json",EnsureAdapterDayLoaded);
            var list = NewBucket();
            foreach (var source in new[] { committedAdapters, pendingAdapters })
            foreach (var (day,adapters) in source)
            {
                if (day < from || day > to || !adapters.TryGetValue(adapter,out var apps)) continue;
                foreach (var (app,count) in apps) list[app] = list.GetValueOrDefault(app).Add(count);
            }
            return list;
        }
    }

    public int Prune(int retentionDays, DateOnly today)
    {
        if (retentionDays <= 0) return 0;
        var cutoff = today.AddDays(-retentionDays);
        int removed = 0;
        lock (gate)
        {
            Load();
            foreach (var day in pending.Keys.Where(d=>d<cutoff).ToArray()) { pending.Remove(day); removed++; }
            foreach (var day in committed.Keys.Where(d=>d<cutoff).ToArray()) { committed.Remove(day); removed++; }
            foreach (var day in daily.Keys.Where(d=>d<cutoff).ToArray()) daily.Remove(day);
            foreach (var day in pendingHours.Keys.Where(d=>d<cutoff).ToArray()) pendingHours.Remove(day);
            foreach (var day in committedHours.Keys.Where(d=>d<cutoff).ToArray()) committedHours.Remove(day);
            foreach (var day in loadedHourDays.Where(d=>d<cutoff).ToArray()) loadedHourDays.Remove(day);
            foreach (var day in pendingAdapters.Keys.Where(d=>d<cutoff).ToArray()) pendingAdapters.Remove(day);
            foreach (var day in committedAdapters.Keys.Where(d=>d<cutoff).ToArray()) committedAdapters.Remove(day);
            foreach (var day in loadedAdapterDays.Where(d=>d<cutoff).ToArray()) loadedAdapterDays.Remove(day);
            foreach (var day in pendingAdapterHours.Keys.Where(d=>d<cutoff).ToArray()) pendingAdapterHours.Remove(day);
            foreach (var day in committedAdapterHours.Keys.Where(d=>d<cutoff).ToArray()) committedAdapterHours.Remove(day);
            foreach (var day in loadedAdapterHourDays.Where(d=>d<cutoff).ToArray()) loadedAdapterHourDays.Remove(day);
            rangeTotals = adapterTotals = null;
            if (Directory.Exists(DirectoryPath))
            {
                foreach (var file in Directory.EnumerateFiles(DirectoryPath,"*.json"))
                {
                    var name = Path.GetFileName(file);
                    string datePart = name.EndsWith(".adapter-hours.json",StringComparison.OrdinalIgnoreCase) ? name[..^19] :
                        name.EndsWith(".hours.json",StringComparison.OrdinalIgnoreCase) ? name[..^11] :
                        name.EndsWith(".adapters.json",StringComparison.OrdinalIgnoreCase) ? name[..^14] :
                        name.EndsWith(".json",StringComparison.OrdinalIgnoreCase) ? name[..^5] : "";
                    if (!DateOnly.TryParseExact(datePart,"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var day)) continue;
                    if (day >= cutoff) continue;
                    try { File.Delete(file); removed++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        return removed;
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
    static int unitMode;
    public static UnitMode Units
    {
        get => (UnitMode)Volatile.Read(ref unitMode);
        set => Volatile.Write(ref unitMode, (int)value);
    }
    public static string FileName(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        int i = path.LastIndexOfAny(['\\', '/']);
        return i >= 0 ? path[(i+1)..] : path;
    }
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
    public static string Size(long bytes, UnitMode? mode = null)
    {
        var effective = mode ?? Units;
        double n=bytes;
        bool decimalUnits = effective != UnitMode.BinaryBytes;
        double step = decimalUnits ? 1000d : 1024d;
        string[] units = decimalUnits ? ["B","KB","MB","GB","TB","PB"] : ["B","KiB","MiB","GiB","TiB","PiB"];
        int i=0;
        while(n>=step && i<units.Length-1) { i++; n/=step; }
        return i==0 ? $"{n:0} B" : $"{n:0.##} {units[i]}";
    }
    public static string Rate(long bytesPerSecond, UnitMode? mode = null)
    {
        var effective = mode ?? Units;
        if (effective != UnitMode.Bits) return Size(bytesPerSecond, effective)+"/s";
        double bits = bytesPerSecond * 8d;
        string[] units = ["bps","Kbps","Mbps","Gbps","Tbps","Pbps"];
        int i = 0;
        while (bits >= 1000d && i < units.Length-1) { i++; bits /= 1000d; }
        return i==0 ? $"{bits:0} bps" : $"{bits:0.##} {units[i]}";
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
