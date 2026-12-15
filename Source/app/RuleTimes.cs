using System.Globalization;
using System.Text.Json.Serialization;

namespace NetworkLedger;

readonly record struct RuleTimes(DateTimeOffset? Created,DateTimeOffset? Modified)
{
    public static RuleTimes New(DateTimeOffset now)=>new(now,now);
    public RuleTimes Edited(DateTimeOffset now)=>this with {Modified=now};
    static string Format(DateTimeOffset? value)=>value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz",CultureInfo.InvariantCulture)??"Not recorded";
    [JsonIgnore] public string Display=>$"Created   {Format(Created)}\nModified   {Format(Modified)}";

    // Keep metadata with the managed Windows rule, including across restarts and direction changes.
    const string Marker=" [NetworkLedger UTC ";
    public string Attach(string note)=>$"{note}{Marker}{Created?.UtcTicks??0}/{Modified?.UtcTicks??0}]";
    public static RuleTimes Parse(string? description,out string note)
    {
        note=description??"";
        int index=note.LastIndexOf(Marker,StringComparison.Ordinal);
        if(index<0 || !note.EndsWith(']')) return default;
        var parts=note[(index+Marker.Length)..^1].Split('/');
        if(parts.Length!=2 || !long.TryParse(parts[0],out long c) || !long.TryParse(parts[1],out long m) ||
            c<0 || c>DateTime.MaxValue.Ticks || m<=0 || m>DateTime.MaxValue.Ticks) return default;
        note=note[..index];
        return new(c==0?null:new DateTimeOffset(c,TimeSpan.Zero),new DateTimeOffset(m,TimeSpan.Zero));
    }
}
