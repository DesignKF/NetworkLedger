using System.Globalization;

namespace NetworkLedger;

readonly record struct ScheduleWindow(int StartMinute,int EndMinute)
{
    public bool AllDay=>StartMinute==EndMinute;
    public bool Valid=>StartMinute is >=0 and <1440 && EndMinute is >=0 and <1440;

    public bool Matches(DateTime when,int daysMask)
    {
        int minute=when.Hour*60+when.Minute;
        if(AllDay) return (daysMask & RuleSchedule.DayBit(when.DayOfWeek))!=0;
        if(StartMinute<EndMinute)
            return (daysMask & RuleSchedule.DayBit(when.DayOfWeek))!=0 && minute>=StartMinute && minute<EndMinute;
        if(minute>=StartMinute) return (daysMask & RuleSchedule.DayBit(when.DayOfWeek))!=0;
        if(minute<EndMinute) return (daysMask & RuleSchedule.DayBit(when.AddDays(-1).DayOfWeek))!=0;
        return false;
    }

    public string Text=>AllDay?"All day":RuleSchedule.Clock(StartMinute)+"–"+RuleSchedule.Clock(EndMinute);
}

sealed record RuleSchedule(
    ScheduleWindow[] Windows,
    int DaysMask=127,
    bool OutsideHours=false,
    DateTimeOffset? ValidFrom=null,
    DateTimeOffset? ValidUntil=null)
{
    static readonly string[] DayLabels=["Mon","Tue","Wed","Thu","Fri","Sat","Sun"];

    public static int DayBit(DayOfWeek day)=>1<<(((int)day+6)%7);
    public static string Clock(int minute)=>TimeOnly.MinValue.AddMinutes(Math.Clamp(minute,0,1439)).ToString("HH:mm",CultureInfo.InvariantCulture);

    public static RuleSchedule Always=>new([],127,false,null,null);
    public static RuleSchedule WorkHours=>new([new(9*60,17*60)],0b0011111,false,null,null);
    public static RuleSchedule OutsideWorkHours=>new([new(9*60,17*60)],0b0011111,true,null,null);
    public static RuleSchedule Night=>new([new(22*60,6*60)],127,false,null,null);
    public static RuleSchedule Weekends=>new([],0b1100000,false,null,null);
    public static RuleSchedule ForDuration(DateTimeOffset now,TimeSpan duration)=>new([],127,false,now,now+duration);

    public bool HasWindowRestriction=>Windows is {Length:>0} && Windows.Any(w=>!w.AllDay);
    public bool IsAlways=>!HasWindowRestriction && DaysMask==127 && !OutsideHours && !ValidFrom.HasValue && !ValidUntil.HasValue;

    public bool Valid=>Windows!=null && Windows.Length<=16 && Windows.All(w=>w.Valid) &&
        DaysMask is >=1 and <=127 &&
        (!ValidFrom.HasValue || !ValidUntil.HasValue || ValidFrom.Value<=ValidUntil.Value);

    public bool IsActiveAt(DateTime localWhen)
    {
        var dto=new DateTimeOffset(localWhen,TimeZoneInfo.Local.GetUtcOffset(localWhen));
        return IsActiveAt(dto,localWhen);
    }

    public bool IsActiveAt(DateTimeOffset when)=>IsActiveAt(when,when.ToLocalTime().DateTime);

    bool IsActiveAt(DateTimeOffset whenOffset,DateTime localWhen)
    {
        if(ValidFrom.HasValue && whenOffset<ValidFrom.Value) return false;
        if(ValidUntil.HasValue && whenOffset>=ValidUntil.Value) return false;
        bool inWindow=Windows is not {Length:>0}
            ? (DaysMask & DayBit(localWhen.DayOfWeek))!=0
            : Windows.Any(w=>w.Matches(localWhen,DaysMask));
        return OutsideHours?!inWindow:inWindow;
    }

    public string DaysText=>DaysMask switch
    {
        127=>"",
        0b0011111=>"Mon–Fri",
        0b1100000=>"Sat–Sun",
        _=>string.Join(",",Enumerable.Range(0,7).Where(i=>(DaysMask&(1<<i))!=0).Select(i=>DayLabels[i]))
    };

    public string Describe()
    {
        if(IsAlways) return "Always";
        var parts=new List<string>();
        if(OutsideHours) parts.Add("Outside");
        if(DaysText!="") parts.Add(DaysText);
        if(HasWindowRestriction)
            parts.Add(string.Join(", ",Windows.Where(w=>!w.AllDay).Select(w=>w.Text)));
        else if(OutsideHours && DaysText=="")
            parts.Add("All day");
        if(ValidFrom.HasValue && ValidUntil.HasValue)
            parts.Add($"{ValidFrom.Value.ToLocalTime():MMM d HH:mm}→{ValidUntil.Value.ToLocalTime():MMM d HH:mm}");
        else if(ValidFrom.HasValue)
            parts.Add($"From {ValidFrom.Value.ToLocalTime():MMM d HH:mm}");
        else if(ValidUntil.HasValue)
            parts.Add($"Until {ValidUntil.Value.ToLocalTime():MMM d HH:mm}");
        return string.Join(" · ",parts);
    }

    public bool Equals(RuleSchedule? other)=>other is not null &&
        DaysMask==other.DaysMask &&
        OutsideHours==other.OutsideHours &&
        ValidFrom==other.ValidFrom &&
        ValidUntil==other.ValidUntil &&
        (Windows??[]).SequenceEqual(other.Windows??[]);

    public override int GetHashCode()
    {
        var hc=new HashCode();
        hc.Add(DaysMask);
        hc.Add(OutsideHours);
        hc.Add(ValidFrom);
        hc.Add(ValidUntil);
        if(Windows!=null) foreach(var w in Windows) hc.Add(w);
        return hc.ToHashCode();
    }
}
