using System.Globalization;
using System.Security;
using System.Text;

namespace NetworkLedger;

sealed record ToastAction(string Action,AlertKind Kind,string Path="",string Ip="",string Host="");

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

    static string Esc(string? value)=>SecurityElement.Escape(value??"")??"";
    static string TrimText(string? value,int max)=>string.IsNullOrEmpty(value)?"":value.Length<=max?value:value[..(max-1)]+"…";

    public static string EncodeArgs(string action,Alert notice)
    {
        var sb=new StringBuilder();
        void Add(string key,string? value)
        {
            if(string.IsNullOrEmpty(value)) return;
            if(sb.Length>0) sb.Append('&');
            sb.Append(key).Append('=').Append(Uri.EscapeDataString(value));
        }
        Add("a",action);
        Add("k",notice.Kind.ToString());
        Add("p",notice.Path.Length<=400?notice.Path:"");
        Add("i",notice.Ip.Length<=64?notice.Ip:"");
        Add("h",notice.Host.Length<=200?notice.Host:"");
        return sb.ToString();
    }

    public static bool TryParseArgs(string? raw,out ToastAction parsed)
    {
        parsed=new("open",AlertKind.Test);
        if(string.IsNullOrWhiteSpace(raw)) return false;
        string action="open",path="",ip="",host="";
        var kind=AlertKind.Test;
        foreach(var part in raw.Split('&',StringSplitOptions.RemoveEmptyEntries))
        {
            int eq=part.IndexOf('=');
            if(eq<=0) continue;
            string key=part[..eq];
            string val=Uri.UnescapeDataString(part[(eq+1)..]);
            switch(key)
            {
                case "a": action=val; break;
                case "k": Enum.TryParse(val,true,out kind); break;
                case "p": path=val; break;
                case "i": ip=val; break;
                case "h": host=val; break;
            }
        }
        parsed=new(action,kind,path,ip,host);
        return true;
    }

    public static string BuildToastXml(Alert notice,string extra="",bool canBlock=false,string? iconUri=null)
    {
        string title=TrimText(notice.Title,80);
        string detail=TrimText(notice.Detail,220);
        string attribution=TrimText(extra.Trim().TrimStart('+').Trim(),80);
        string launchAction=notice.Kind switch
        {
            AlertKind.Device or AlertKind.Network=>"devices",
            AlertKind.Usage=>"history",
            AlertKind.Update=>"updates",
            AlertKind.Test=>"alerts",
            _=>"inspect"
        };
        var sb=new StringBuilder();
        sb.Append("<toast launch=\"").Append(Esc(EncodeArgs(launchAction,notice))).Append("\">");
        sb.Append("<visual><binding template=\"ToastGeneric\">");
        if(!string.IsNullOrWhiteSpace(iconUri))
            sb.Append("<image placement=\"appLogoOverride\" src=\"").Append(Esc(iconUri)).Append("\"/>");
        sb.Append("<text>").Append(Esc(title)).Append("</text>");
        sb.Append("<text>").Append(Esc(detail)).Append("</text>");
        if(attribution!="")
            sb.Append("<text placement=\"attribution\">").Append(Esc("+ "+attribution)).Append("</text>");
        sb.Append("</binding></visual><actions>");

        void Button(string label,string action,bool background=false)
        {
            sb.Append("<action content=\"").Append(Esc(label)).Append("\" arguments=\"")
              .Append(Esc(EncodeArgs(action,notice))).Append("\" activationType=\"foreground\"/>");
            _ = background;
        }

        switch(notice.Kind)
        {
            case AlertKind.First:
            case AlertKind.Connection:
                Button("Inspect","inspect");
                if(!string.IsNullOrWhiteSpace(notice.Path)) Button("Mute app","mute");
                if(canBlock && !string.IsNullOrWhiteSpace(notice.Path)) Button("Block app","block");
                break;
            case AlertKind.Review:
                Button("Inspect","inspect");
                if(!string.IsNullOrWhiteSpace(notice.Ip) || !string.IsNullOrWhiteSpace(notice.Path) || !string.IsNullOrWhiteSpace(notice.Host))
                    Button("Mute","mute");
                break;
            case AlertKind.Device:
            case AlertKind.Network:
                Button("View devices","devices");
                Button("Dismiss","dismiss");
                break;
            case AlertKind.Usage:
                Button("View history","history");
                break;
            case AlertKind.Update:
                Button("Open updates","updates");
                break;
            default:
                Button("Open alerts","alerts");
                break;
        }
        sb.Append("</actions></toast>");
        return sb.ToString();
    }
}
