using System.Globalization;

namespace NetworkLedger;

sealed class ToastNotifier
{
    public DateTimeOffset? SnoozedUntil {get;private set;}
    public bool SnoozedUntilQuit {get;private set;}

    public void Snooze(TimeSpan duration)
    {
        SnoozedUntilQuit=false;
        SnoozedUntil=DateTimeOffset.UtcNow+duration;
    }

    public void SnoozeUntilQuit()
    {
        SnoozedUntil=null;
        SnoozedUntilQuit=true;
    }

    public void Resume()
    {
        SnoozedUntil=null;
        SnoozedUntilQuit=false;
    }

    public static bool IsQuiet(AlertOptions options,DateTimeOffset now)
    {
        if(!options.QuietEnabled || options.QuietStartMinute==options.QuietEndMinute) return false;
        int minute=now.Hour*60+now.Minute;
        if(options.QuietStartMinute<options.QuietEndMinute)
            return minute>=options.QuietStartMinute && minute<options.QuietEndMinute;
        return minute>=options.QuietStartMinute || minute<options.QuietEndMinute;
    }

    public bool IsSuppressed(AlertOptions options,DateTimeOffset now)
    {
        if(SnoozedUntilQuit) return true;
        if(SnoozedUntil is { } until)
        {
            if(now<until) return true;
            SnoozedUntil=null;
        }
        return IsQuiet(options,now);
    }

    public static string FormatMinute(int minute)=>
        TimeOnly.MinValue.AddMinutes(Math.Clamp(minute,0,1439)).ToString("HH:mm",CultureInfo.InvariantCulture);

    public static bool TryParseTime(string? text,out int minute)
    {
        minute=0;
        if(string.IsNullOrWhiteSpace(text)) return false;
        if(!TimeOnly.TryParseExact(text.Trim(),["H:mm","HH:mm"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed) &&
            !TimeOnly.TryParse(text.Trim(),CultureInfo.CurrentCulture,DateTimeStyles.None,out parsed))
            return false;
        minute=parsed.Hour*60+parsed.Minute;
        return true;
    }

    public string StatusText(AlertOptions options,DateTimeOffset now)
    {
        if(SnoozedUntilQuit) return "Popups snoozed until quit";
        if(SnoozedUntil is { } until && now<until)
            return $"Popups snoozed until {until.ToLocalTime():t}";
        if(IsQuiet(options,now))
            return $"Quiet hours active until {FormatMinute(options.QuietEndMinute)}";
        return "";
    }
}
