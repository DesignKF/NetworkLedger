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

    void ShowAccess(Client client)
    {
        var provider=Verified(client);
        var history=provider?.History.OrderByDescending(m=>m.Month).Select(m=>m.Summary(client.Mac)).Where(s=>s!=null).ToList();
        UsageText.Text="Monthly internet usage & rank\n"+(history is {Count:>0}?string.Join("\n",history):
            "Unavailable · Requires complete per-device internet counters from an authorized provider.");
        Bind.Visibility=VisibleIf(provider==null && Active(client) && link!=null);
        Bind.Content=mappings.ContainsKey(client.Mac)?"Change access switch":"Link access switch";
        Manage.IsEnabled=!busy && CanManage();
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
    }

    InternetRule ChosenRule=>titles.Single(p=>p.Value==(string)RuleKind.SelectedItem).Key;
    void SelectRule(object sender,SelectionChangedEventArgs e)
    {
        if(RuleKind.SelectedItem==null) return;
        RuleValue.Clear();
        RuleHint.Text=ChosenRule==InternetRule.Schedule?
            "Weekly in gateway time. Days 1–7 (Mon–Sun), then pause and resume times. Example 12345 21:00 06:00":
            "Enter a positive number.";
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
