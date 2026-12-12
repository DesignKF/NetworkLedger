namespace NetworkLedger;

readonly record struct Traffic(long Down,long Up)
{
    public long Total => Down + Up;
    public static Traffic From(Counters count, Scope scope, double seconds=1)
    {
        if (!double.IsFinite(seconds) || seconds<=0) throw new ArgumentOutOfRangeException(nameof(seconds));
        return new((long)Math.Round(count.Received(scope)/seconds),(long)Math.Round(count.Sent(scope)/seconds));
    }
    public static Traffic operator +(Traffic a, Traffic b) => new(a.Down+b.Down,a.Up+b.Up);
}

sealed record Sample(DateTime Time, Counters Count, double Seconds)
{
    public Traffic Rate(Scope scope) => Traffic.From(Count,scope,Seconds);
}

sealed class Meter
{
    readonly Queue<Sample> samples = new();
    Dictionary<string,Counters> apps = new(StringComparer.OrdinalIgnoreCase);
    double elapsed = 1;
    public IEnumerable<Sample> Samples => samples;
    public IEnumerable<string> ActivePaths => apps.Keys;
    public Sample? Latest { get; private set; }
    public Traffic Rate(string path,Scope scope) => Traffic.From(apps.GetValueOrDefault(path),scope,elapsed);
    public void Record(DateTime time,Dictionary<string,Counters> interval,double seconds)
    {
        apps = interval;
        elapsed = Math.Max(0.001,seconds);
        var total = interval.Values.Aggregate(default(Counters),(sum,c)=>sum.Add(c));
        if (Latest?.Time > time) samples.Clear();
        Latest = new(time,total,elapsed);
        samples.Enqueue(Latest);
        while (samples.Count > 901 || samples.Peek().Time < time.AddMinutes(-15)) samples.Dequeue();
    }
}

enum Period { Today, Week, Month, PreviousMonth, Thirty, Ninety, HalfYear, Year, All, Custom }
enum Ranking { App, Down, Up, Total, Speed, Rules }
sealed record Entry(string Key,Traffic Bytes,Traffic Rate,int Rules)
{
    public string Name => Usage.LooksLikeExe(Key) ? Path.GetFileName(Key) : Key;
    public string State => Rules switch { 3=>"Blocked", 1 or 2=>"Partial", _=>"No block" };
}

static class Statistics
{
    public static (DateOnly From,DateOnly To) Dates(Period period, DateOnly today, DateOnly start=default, DateOnly end=default)
    {
        var month = new DateOnly(today.Year,today.Month,1);
        return period switch
        {
            Period.Today => (today,today),
            Period.Week => (today.AddDays(-6),today),
            Period.Month => (month,today),
            Period.PreviousMonth => (month.AddMonths(-1),month.AddDays(-1)),
            Period.Thirty => (today.AddDays(-29),today),
            Period.Ninety => (today.AddDays(-89),today),
            Period.HalfYear => (today.AddDays(-179),today),
            Period.Year => (today.AddDays(-364),today),
            Period.All => (DateOnly.MinValue,today),
            Period.Custom when start<=end && end<=today => (start,end),
            _ => throw new ArgumentException("Select a valid date range ending today or earlier.")
        };
    }

    public static List<Entry> Rank(IEnumerable<Entry> entries, Ranking sort, bool descending, string search="", bool active=false, bool rulesOnly=false)
    {
        var term=search.Trim();
        var rows=entries.Where(e=>(e.Bytes.Total>0 || e.Rules!=0 || (active && e.Rate.Total>0))
            && (!active || e.Rate.Total>0) && (!rulesOnly || e.Rules!=0)
            && e.Key.Contains(term,StringComparison.OrdinalIgnoreCase));
        IOrderedEnumerable<Entry> Order<T>(Func<Entry,T> key,IComparer<T>? comparer=null) =>
            descending ? rows.OrderByDescending(key,comparer) : rows.OrderBy(key,comparer);
        return (sort switch
        {
            Ranking.App=>Order(e=>e.Name,StringComparer.CurrentCultureIgnoreCase),
            Ranking.Down=>Order(e=>e.Bytes.Down),
            Ranking.Up=>Order(e=>e.Bytes.Up),
            Ranking.Speed=>Order(e=>e.Rate.Total),
            Ranking.Rules=>Order(e=>e.Rules),
            _=>Order(e=>e.Bytes.Total)
        }).ThenBy(e=>e.Key,StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static SortedDictionary<DateOnly,Traffic> Trend(SortedDictionary<DateOnly,Counters> days, Scope scope, bool monthly)
    {
        var result = new SortedDictionary<DateOnly,Traffic>();
        foreach (var (day,counts) in days)
        {
            var date = monthly ? new DateOnly(day.Year,day.Month,1) : day;
            result[date] = result.GetValueOrDefault(date)+Traffic.From(counts,scope);
        }
        return result;
    }
}

sealed record Budget(decimal LimitGiB=0, string? LastAlert=null)
{
    public decimal Bytes => LimitGiB*1073741824m;
    public bool Due(long bytes,DateOnly today) => LimitGiB>0 && bytes>=Bytes && LastAlert!=Month(today);
    public static string Month(DateOnly day) => day.ToString("yyyy-MM",System.Globalization.CultureInfo.InvariantCulture);
}
