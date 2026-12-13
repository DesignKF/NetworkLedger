using System.Globalization;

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
    readonly Queue<Sample> minuteSamples = new();
    readonly Queue<Sample> overlaySamples = new();
    string? overlayApp;
    DateTime currentMinute;
    Counters minuteCount;
    double minuteSeconds;
    Dictionary<string,Counters> apps = new(StringComparer.OrdinalIgnoreCase);
    double elapsed = 1;
    public IEnumerable<Sample> Samples => samples;
    public string? OverlayApp => overlayApp;
    public IEnumerable<Sample> OverlaySamples => overlaySamples;
    public IEnumerable<string> ActivePaths => apps.Keys;
    public Sample? Latest { get; private set; }
    public Traffic Rate(string path,Scope scope) => Traffic.From(apps.GetValueOrDefault(path),scope,elapsed);

    public void SetOverlayApp(string? path)
    {
        var next = string.IsNullOrWhiteSpace(path) ? null : path;
        if (string.Equals(overlayApp, next, StringComparison.OrdinalIgnoreCase)) return;
        overlayApp = next;
        overlaySamples.Clear();
    }

    public IEnumerable<Sample> SamplesFor(int spanSeconds)
    {
        if (spanSeconds <= 900) return samples;
        if (minuteSeconds <= 0) return minuteSamples;
        return minuteSamples.Append(new Sample(Latest?.Time ?? currentMinute.AddMinutes(1), minuteCount, minuteSeconds));
    }

    public void Record(DateTime time,Dictionary<string,Counters> interval,double seconds)
    {
        apps = interval;
        elapsed = Math.Max(0.001,seconds);
        var total = interval.Values.Aggregate(default(Counters),(sum,c)=>sum.Add(c));
        if (Latest?.Time > time)
        {
            samples.Clear();
            minuteSamples.Clear();
            overlaySamples.Clear();
            minuteCount = default;
            minuteSeconds = 0;
        }
        Latest = new(time,total,elapsed);
        samples.Enqueue(Latest);
        while (samples.Count > 901 || samples.Peek().Time < time.AddMinutes(-15)) samples.Dequeue();

        var minuteBucket = new DateTime(time.Year,time.Month,time.Day,time.Hour,time.Minute,0,time.Kind);
        if (minuteSeconds > 0 && minuteBucket != currentMinute)
        {
            minuteSamples.Enqueue(new Sample(currentMinute.AddMinutes(1), minuteCount, minuteSeconds));
            while (minuteSamples.Count > 1440 || minuteSamples.Peek().Time < time.AddHours(-24)) minuteSamples.Dequeue();
            minuteCount = default;
            minuteSeconds = 0;
        }
        currentMinute = minuteBucket;
        minuteCount = minuteCount.Add(total);
        minuteSeconds += elapsed;

        if (overlayApp != null)
        {
            overlaySamples.Enqueue(new Sample(time, interval.GetValueOrDefault(overlayApp), elapsed));
            while (overlaySamples.Count > 901 || overlaySamples.Peek().Time < time.AddMinutes(-15)) overlaySamples.Dequeue();
        }
    }
}

enum Period { Today, Week, Month, PreviousMonth, Thirty, Ninety, HalfYear, Year, All, Custom }
enum Ranking { App, Down, Up, Total, Speed, Rules }
sealed record Entry(string Key,Traffic Bytes,Traffic Rate,int Rules)
{
    public string Name => Usage.LooksLikeExe(Key) ? Usage.FileName(Key) : Key;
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

sealed record Budget(decimal LimitGiB=0, string? LastAlert=null,
    int ResetDay=1, bool Warn75=true, bool Warn90=true,
    decimal DailyLimitGiB=0, decimal WeeklyLimitGiB=0,
    Dictionary<string,decimal>? NetworkLimitsGiB=null,
    Dictionary<string,string>? Fired=null)
{
    public decimal Bytes => LimitGiB*1073741824m;
    public int ClampedResetDay => Math.Clamp(ResetDay,1,28);
    public bool Due(long bytes,DateOnly today) => LimitGiB>0 && bytes>=Bytes && LastAlert!=Month(today);
    public static string Month(DateOnly day) => day.ToString("yyyy-MM",CultureInfo.InvariantCulture);

    public static (DateOnly From,DateOnly CycleEnd) BillingCycle(DateOnly today,int resetDay)
    {
        int day = Math.Clamp(resetDay,1,28);
        var anchor = new DateOnly(today.Year,today.Month,day);
        var start = today.Day >= day ? anchor : anchor.AddMonths(-1);
        return (start, start.AddMonths(1).AddDays(-1));
    }

    public (List<(string Title,string Detail)> Alerts,Budget Updated) EvaluateAlerts(
        DateOnly today,long cycleBytes,long todayBytes,long weekBytes,string? networkName=null,long networkCycleBytes=0)
    {
        var alerts = new List<(string Title,string Detail)>();
        var fired = Fired != null ? new Dictionary<string,string>(Fired,StringComparer.Ordinal) : new Dictionary<string,string>(StringComparer.Ordinal);
        bool changed = false;
        string? nextLastAlert = LastAlert;

        var cycle = BillingCycle(today,ClampedResetDay);
        string cycleKey = cycle.From.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        string todayKey = today.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
        var cal = CultureInfo.InvariantCulture.Calendar;
        int isoWeek = ISOWeek.GetWeekOfYear(today.ToDateTime(TimeOnly.MinValue));
        int isoYear = ISOWeek.GetYear(today.ToDateTime(TimeOnly.MinValue));
        string weekKey = $"{isoYear:D4}-W{isoWeek:D2}";

        bool Trigger(string marker,string scopeToken)
        {
            if (fired.GetValueOrDefault(marker) == scopeToken) return false;
            fired[marker] = scopeToken;
            changed = true;
            return true;
        }

        if (LimitGiB > 0)
        {
            if (cycleBytes >= Bytes)
            {
                if (Trigger("cycle:100",cycleKey) || (ClampedResetDay == 1 && LastAlert != Month(today)))
                {
                    nextLastAlert = Month(today);
                    changed = true;
                    alerts.Add(("Monthly usage alert",$"External traffic reached {Usage.Size(cycleBytes)} of your {LimitGiB} GiB cycle limit."));
                }
            }
            else if (Warn90 && cycleBytes >= Bytes * 0.90m && Trigger("cycle:90",cycleKey))
                alerts.Add(("90% of data budget reached",$"External traffic reached {Usage.Size(cycleBytes)} of your {LimitGiB} GiB limit."));
            else if (Warn75 && cycleBytes >= Bytes * 0.75m && Trigger("cycle:75",cycleKey))
                alerts.Add(("75% of data budget reached",$"External traffic reached {Usage.Size(cycleBytes)} of your {LimitGiB} GiB limit."));
        }

        if (DailyLimitGiB > 0 && todayBytes >= DailyLimitGiB * 1073741824m && Trigger("day:100",todayKey))
            alerts.Add(("Daily usage alert",$"Today's external traffic reached {Usage.Size(todayBytes)} (limit {DailyLimitGiB} GiB)."));

        if (WeeklyLimitGiB > 0 && weekBytes >= WeeklyLimitGiB * 1073741824m && Trigger("week:100",weekKey))
            alerts.Add(("Weekly usage alert",$"This week's external traffic reached {Usage.Size(weekBytes)} (limit {WeeklyLimitGiB} GiB)."));

        if (!string.IsNullOrWhiteSpace(networkName) && NetworkLimitsGiB != null &&
            NetworkLimitsGiB.TryGetValue(networkName,out var netLimit) && netLimit > 0 &&
            networkCycleBytes >= netLimit * 1073741824m && Trigger("net:"+networkName,cycleKey))
            alerts.Add(($"Network usage alert · {networkName}",$"Traffic on {networkName} reached {Usage.Size(networkCycleBytes)} (limit {netLimit} GiB)."));

        if (!changed) return (alerts,this);
        return (alerts, this with { LastAlert = nextLastAlert, Fired = fired });
    }
}
