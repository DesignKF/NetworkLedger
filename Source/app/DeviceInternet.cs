using System.Globalization;
#if WINDOWS
using System.Windows;
using System.Windows.Controls;
#endif

namespace NetworkLedger;

enum InternetRule { Pause, Quota, Download, Upload, Schedule }
sealed record RuleReport(string Value,bool? Enforced,bool Writable,DateTimeOffset? Next=null,string NextAction="")
{
    public string Status=>Enforced switch {true=>"Enforced",false=>"Not enforced",_=>"Enforcement unknown"};
}
sealed record InternetChange(InternetRule Rule,string? Value);
sealed record InternetMonth(DateOnly Month,IReadOnlyDictionary<string,long> BytesByMac,bool CompleteInternetCounters)
{
    public string? Summary(string mac)
    {
        if(!CompleteInternetCounters || Month.Day!=1 || Month>=new DateOnly(DateTime.Today.Year,DateTime.Today.Month,1) ||
            !BytesByMac.TryGetValue(mac,out long bytes) || BytesByMac.Any(p=>p.Value<0 || p.Key=="" || LocalNetwork.Mac(p.Key)!=p.Key))
            return null;
        int rank=1+BytesByMac.Values.Count(total=>total>bytes);
        return $"{Month:MMM yyyy}   {bytes/1_000_000_000m:N3} GB   ·   #{rank} of {BytesByMac.Count}";
    }
}

// A provider must return authoritative readback for the exact network and client.
// Missing entries mean unsupported. Never derive these figures from this PC's ledger.
interface IDeviceInternet
{
    string NetworkKey {get;}
    string Mac {get;}
    bool Authorized {get;}
    IReadOnlyList<InternetMonth> History {get;}
    IReadOnlyDictionary<InternetRule,RuleReport> Rules {get;}
    Task<RuleReport> Apply(InternetChange change,Func<bool> networkMatches);
}

#if WINDOWS
partial class DevicesPane
{
    internal Func<Client,IDeviceInternet?> InternetFor {get;set;}=_=>null;
    static readonly Dictionary<InternetRule,string> titles=new()
    {
        [InternetRule.Quota]="Monthly quota (GB)",[InternetRule.Download]="Download cap (Mbps)",
        [InternetRule.Upload]="Upload cap (Mbps)",[InternetRule.Schedule]="Recurring pause"
    };

    bool Active(Client client)=>client.Owner==book && network is {Key.Length:>0} && !network.Protect(client.Mac,client.Ip);
    IDeviceInternet? Verified(Client client)
    {
        if(!Active(client)) return null;
        var p=InternetFor(client) ?? routerClient?.ForClient(network!.Key,client.Mac);
        return p is {Authorized:true} && p.NetworkKey==network!.Key && p.Mac==client.Mac ? p : null;
    }

    AccessSwitch? SwitchFor(Client client)=>Active(client) && link!=null && mappings.TryGetValue(client.Mac,out var binding)?
        snapshot?.Switches.FirstOrDefault(s=>s.Id==binding.Id && s.Available):null;

    bool CanManage()=>selected is { } client && (Verified(client) is { } provider?
        provider.Rules.GetValueOrDefault(InternetRule.Pause) is {Writable:true,Value:"allowed" or "paused"}:
        SwitchFor(client)!=null);

    bool scheduleControlsReady;
    CheckBox[] routerSchedDayBoxes=[];
    CheckBox[] localSchedDayBoxes=[];
    static readonly string[] deviceSchedulePresets=[
        "Custom…",
        "Work hours (09:00–17:00 Mon–Fri)",
        "Outside work hours",
        "Night (22:00–06:00)",
        "Weekends",
        "For 1 hour",
        "For 4 hours",
        "For 24 hours"
    ];

    void EnsureDeviceScheduleControls()
    {
        if(scheduleControlsReady) return;
        scheduleControlsReady=true;
        string[] days=["M","T","W","T","F","S","S"];
        routerSchedDayBoxes=days.Select(d=>
        {
            var b=new CheckBox{Content=d,IsChecked=true,FontSize=11,Margin=new Thickness(0,0,5,0)};
            b.Checked+=(_,_)=>SyncRouterScheduleToText();
            b.Unchecked+=(_,_)=>SyncRouterScheduleToText();
            RouterScheduleDays.Children.Add(b);
            return b;
        }).ToArray();
        localSchedDayBoxes=days.Select(d=>
        {
            var b=new CheckBox{Content=d,IsChecked=true,FontSize=11,Margin=new Thickness(0,0,5,0)};
            LocalScheduleDays.Children.Add(b);
            return b;
        }).ToArray();
        LocalScheduleMode.ItemsSource=new[]{"Pause internet during schedule","Allow internet only during schedule"};
        LocalScheduleMode.SelectedIndex=0;
        LocalSchedulePreset.ItemsSource=deviceSchedulePresets;
        LocalSchedulePreset.SelectedIndex=0;
    }

    void SyncRouterScheduleToText()
    {
        if(!scheduleControlsReady || RuleKind.SelectedItem==null || ChosenRule!=InternetRule.Schedule) return;
        string days=string.Concat(Enumerable.Range(0,7).Where(i=>routerSchedDayBoxes[i].IsChecked==true).Select(i=>(i+1).ToString()));
        if(days=="") return;
        RuleValue.Text=$"{days} {RouterSchedStart.Text.Trim()} {RouterSchedEnd.Text.Trim()}";
    }

    void RouterScheduleInputsChanged(object sender,TextChangedEventArgs e)=>SyncRouterScheduleToText();

    void ShowAccess(Client client)
    {
        EnsureDeviceScheduleControls();
        var provider=Verified(client);
        var history=provider?.History.OrderByDescending(m=>m.Month).Select(m=>m.Summary(client.Mac)).Where(s=>s!=null).ToList();
        UsageText.Text="Monthly internet usage & rank\n"+(history is {Count:>0}?string.Join("\n",history):
            "Unavailable · Requires complete per-device internet counters from an authorized provider.");
        Bind.Visibility=VisibleIf(provider==null && Active(client) && link!=null);
        Bind.Content=mappings.ContainsKey(client.Mac)?"Change access switch":"Link access switch";
        bool canManage=CanManage();
        Manage.IsEnabled=!busy && canManage;
        Manage.Content="Pause / resume unavailable";
        AccessText.Text="Unavailable · No verified device access control on this network. ISP-managed gateways may restrict access.";
        if(provider?.Rules.GetValueOrDefault(InternetRule.Pause) is {Value:"allowed" or "paused"} pause)
        {
            AccessText.Text=$"Internet {pause.Value} · {pause.Status}"+(pause.Writable?"":" · Read only");
            if(pause.Writable) Manage.Content=pause.Value=="allowed"?"Pause internet":"Resume internet";
        }
        else if(provider==null && SwitchFor(client) is {} current)
        {
            bool allowed=mappings[client.Mac].IsAllowed(current);
            AccessText.Text=$"{current.Name} reports {(allowed?"allowed":"paused")}. Internet enforcement unknown.";
            Manage.Content=allowed?"Pause internet":"Resume internet";
        }
        var writable=new List<string>();
        var lines=new List<string>();
        foreach(var (rule,title) in titles)
        {
            var report=provider?.Rules.GetValueOrDefault(rule);
            lines.Add(title+" · "+(report==null?"Unavailable":$"{report.Value} · {report.Status}"+(report.Writable?"":" · Read only")));
            if(report?.Writable==true) writable.Add(title);
            if(rule==InternetRule.Schedule)
                lines.Add("Next change · "+(report?.Next is {} next?$"{next.ToLocalTime():g} {report.NextAction}":"Unavailable"));
        }
        if(titles.Keys.Any(k=>provider?.Rules.ContainsKey(k)!=true))
            lines.Add("Unavailable rules require provider support for this device.");
        RuleStatus.Text=string.Join("\n",lines);
        RuleEditor.Visibility=VisibleIf(writable.Count>0);
        if(RuleEditor.Tag!=client || RuleKind.ItemsSource is not List<string> prior || !prior.SequenceEqual(writable))
        {
            RuleEditor.Tag=client;
            RuleKind.ItemsSource=writable;
            RuleKind.SelectedIndex=writable.Count==0?-1:0;
            RuleValue.Clear();
        }

        LocalSchedulePanel.Visibility=VisibleIf(canManage || client.Schedule!=null);
        if(client.Schedule is { } sched && !sched.IsAlways)
        {
            string mode=client.ScheduleBlock?"Pause":"Allow only";
            string state=sched.IsActiveAt(DateTime.Now)?"Active now":"Inactive now";
            LocalScheduleStatus.Text=$"{mode} · {sched.Describe()} ({state})";
            LocalScheduleMode.SelectedIndex=client.ScheduleBlock?0:1;
            var primary=sched.Windows.Length>0?sched.Windows[0]:new ScheduleWindow(22*60,6*60);
            LocalSchedStart.Text=RuleSchedule.Clock(primary.StartMinute);
            LocalSchedEnd.Text=RuleSchedule.Clock(primary.EndMinute);
            LocalSchedOutside.IsChecked=sched.OutsideHours;
            for(int i=0;i<7 && i<localSchedDayBoxes.Length;i++) localSchedDayBoxes[i].IsChecked=(sched.DaysMask&(1<<i))!=0;
        }
        else
        {
            LocalScheduleStatus.Text="No automatic schedule set.";
        }
        LocalScheduleCustom.Visibility=VisibleIf(LocalSchedulePreset.SelectedIndex==0);
    }

    InternetRule ChosenRule=>titles.Single(p=>p.Value==(string)RuleKind.SelectedItem).Key;
    void SelectRule(object sender,SelectionChangedEventArgs e)
    {
        if(RuleKind.SelectedItem==null) return;
        EnsureDeviceScheduleControls();
        RuleValue.Clear();
        bool isSched=ChosenRule==InternetRule.Schedule;
        RouterSchedulePicker.Visibility=VisibleIf(isSched);
        RuleHint.Text=isSched?
            "Weekly in gateway time. Pick days and times above, or edit the rule string directly (e.g. 12345 21:00 06:00).":
            "Enter a positive number.";
        if(isSched) SyncRouterScheduleToText();
    }

    void LocalSchedulePresetChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!scheduleControlsReady) return;
        LocalScheduleCustom.Visibility=VisibleIf(LocalSchedulePreset.SelectedIndex==0);
        if(LocalSchedulePreset.SelectedIndex<=0) return;
        var now=DateTimeOffset.Now;
        RuleSchedule? s=LocalSchedulePreset.SelectedIndex switch
        {
            1=>RuleSchedule.WorkHours,
            2=>RuleSchedule.OutsideWorkHours,
            3=>RuleSchedule.Night,
            4=>RuleSchedule.Weekends,
            5=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(1)),
            6=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(4)),
            7=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(24)),
            _=>null
        };
        if(s==null) return;
        var primary=s.Windows.Length>0?s.Windows[0]:new ScheduleWindow(0,0);
        LocalSchedStart.Text=RuleSchedule.Clock(primary.StartMinute);
        LocalSchedEnd.Text=RuleSchedule.Clock(primary.EndMinute);
        LocalSchedOutside.IsChecked=s.OutsideHours;
        for(int i=0;i<7 && i<localSchedDayBoxes.Length;i++) localSchedDayBoxes[i].IsChecked=(s.DaysMask&(1<<i))!=0;
    }

    void SaveLocalScheduleClick(object sender,RoutedEventArgs e)
    {
        if(busy || selected is not {} client || network is null || network.Protect(client.Mac,client.Ip)) return;
        EnsureDeviceScheduleControls();
        RuleSchedule? sched;
        int idx=LocalSchedulePreset.SelectedIndex;
        if(idx is >=5 and <=7)
        {
            var now=DateTimeOffset.Now;
            sched=idx switch
            {
                5=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(1)),
                6=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(4)),
                _=>RuleSchedule.ForDuration(now,TimeSpan.FromHours(24))
            };
        }
        else
        {
            if(!TimeOnly.TryParseExact(LocalSchedStart.Text,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var start) ||
                !TimeOnly.TryParseExact(LocalSchedEnd.Text,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out var end))
            {Notice("Use 24-hour times (HH:mm) for the device schedule.");return;}
            int mask=0;
            for(int i=0;i<localSchedDayBoxes.Length && i<7;i++) if(localSchedDayBoxes[i].IsChecked==true) mask|=1<<i;
            if(mask==0){Notice("Select at least one day of the week.");return;}
            int sm=start.Hour*60+start.Minute,em=end.Hour*60+end.Minute;
            sched=new RuleSchedule(sm==em?[]:[new(sm,em)],mask,LocalSchedOutside.IsChecked==true);
        }
        client.Schedule=sched;
        client.ScheduleBlock=LocalScheduleMode.SelectedIndex!=1;
        client.Log(DateTimeOffset.Now,$"Access schedule saved · {(client.ScheduleBlock?"Pause":"Allow only")} · {sched.Describe()}");
        Persist(client.Owner);
        ShowDetail(selected);
        _=RefreshNetwork();
    }

    void ClearLocalScheduleClick(object sender,RoutedEventArgs e)
    {
        if(busy || selected is not {} client || client.Schedule==null) return;
        client.Schedule=null;
        client.Log(DateTimeOffset.Now,"Access schedule cleared");
        Persist(client.Owner);
        ShowDetail(selected);
    }

    internal async Task EnforceLocalSchedules(NetworkView original)
    {
        if(stopped || suspended || !Matches(original)) return;
        var now=DateTime.Now;
        foreach(var client in book.Clients.ToArray())
        {
            if(stopped || suspended || !Matches(original)) return;
            if(client.Schedule is not { } sched || sched.IsAlways || original.Protect(client.Mac,client.Ip)) continue;
            bool shouldPause=sched.IsActiveAt(now)?client.ScheduleBlock:!client.ScheduleBlock;
            try
            {
                if(Verified(client) is { } provider &&
                    provider.Rules.GetValueOrDefault(InternetRule.Pause) is {Writable:true,Value:"allowed" or "paused"} pause)
                {
                    bool currentlyPaused=pause.Value=="paused";
                    if(currentlyPaused!=shouldPause)
                    {
                        await ApplyVerified(provider,client,new(InternetRule.Pause,shouldPause?"paused":"allowed"));
                        client.Log(DateTimeOffset.Now,shouldPause?"Scheduled pause applied":"Scheduled resume applied");
                        Persist(client.Owner);
                    }
                }
                else if(SwitchFor(client) is { } sw && mappings.TryGetValue(client.Mac,out var binding) && link!=null)
                {
                    bool currentlyAllowed=binding.IsAllowed(sw);
                    bool shouldAllow=!shouldPause;
                    if(currentlyAllowed!=shouldAllow)
                    {
                        await link.Set(binding,shouldAllow,()=>!stopped && Matches(original));
                        client.Log(DateTimeOffset.Now,shouldAllow?"Scheduled resume applied":"Scheduled pause applied");
                        Persist(client.Owner);
                    }
                }
            }
            catch(Exception) { }
        }
    }

    internal static bool ValidValue(InternetRule rule,string value)
    {
        if(rule!=InternetRule.Schedule) return decimal.TryParse(value,NumberStyles.AllowDecimalPoint,
            CultureInfo.CurrentCulture,out var amount) && amount>0;
        var fields=value.Split(' ');
        return fields.Length==3 && fields[0].Length is >0 and <=7 && fields[0].All(d=>d is >='1' and <='7') &&
            fields[0].Distinct().Count()==fields[0].Length && fields[1]!=fields[2] &&
            fields.Skip(1).All(t=>TimeOnly.TryParseExact(t,"HH:mm",CultureInfo.InvariantCulture,DateTimeStyles.None,out _));
    }
    async void ApplyRule(object sender,RoutedEventArgs e)
    {
        if(busy || selected is not {} client || Verified(client) is not {} provider || RuleKind.SelectedItem==null) return;
        string? value=sender==RemoveRule?null:RuleValue.Text.Trim();
        if(value!=null && !ValidValue(ChosenRule,value)){Notice("Invalid rule. "+RuleHint.Text);return;}
        await SendRule(provider,client,new(ChosenRule,value));
    }
    internal async Task<RuleReport> ApplyVerified(IDeviceInternet provider,Client client,InternetChange change)
    {
        if(network is not {} original || !Active(client) ||
            provider.Rules.GetValueOrDefault(change.Rule)?.Writable!=true)
            throw new InvalidOperationException("Rule unavailable for this device.");
        bool MatchesDevice()=>!stopped && !suspended && provider.Authorized && provider.NetworkKey==original.Key &&
            provider.Mac==client.Mac && Matches(original);
        if(!MatchesDevice()) throw new InvalidOperationException("Network or authorization changed.");
        return await provider.Apply(change,MatchesDevice);
    }

    async Task SendRule(IDeviceInternet provider,Client client,InternetChange change)
    {
        if(provider.Rules.GetValueOrDefault(change.Rule)?.Writable!=true) return;
        SetBusy(true);
        try
        {
            string title=titles.GetValueOrDefault(change.Rule,"Internet access");
            if(!Confirm($"{client.Display} · {client.Mac}\n{title} · {change.Value??"Remove"}\nApply on {client.Network}?")) return;
            var report=await ApplyVerified(provider,client,change);
            if(stopped) return;
            client.Log(DateTimeOffset.Now,$"{title} · {report.Value} · {report.Status}");
            Persist(client.Owner);
            ShowDetail(selected);
        }
        catch(Exception ex){Notice("Rule change unconfirmed. "+ex.Message);}
        finally{SetBusy(false);}
    }
}
#endif
