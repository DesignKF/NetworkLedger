using System.Collections.ObjectModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

namespace NetworkLedger;

partial class Dashboard
{
    static readonly int[] threatIntervals=[0,1,7,30];
    readonly NetworkAlerts alerts;
    readonly ToastNotifier notifier=new();
    readonly WifiSwitchTracker wifiTracker=new();
    readonly List<Alert> recent=new();
    readonly ObservableCollection<Alert> visibleAlerts=new();
    Alert? pendingAlert;
    int pendingCount,unread;
    long nextPush;
    volatile bool wifiCheckPending;
    bool promptingConnection,loadingAlerts,alertLogDirty,alertFilterDirty,checkingWifi;

    void InitializeNotifications()
    {
        AlertList.ItemsSource=visibleAlerts;
        AlertFilter.ItemsSource=new[]{"All alerts","Security & Review","Devices","Connections","Usage","Updates","Wi-Fi"};
        AlertFilter.SelectedIndex=0;
        ThreatFrequency.ItemsSource=new[]{"Disabled","Daily","Weekly","Every 30 days"};
        ThreatFrequency.SelectedIndex=Math.Max(0,Array.IndexOf(threatIntervals,view.ThreatUpdateDays));
        profiles.NetworkChanged+=()=>wifiCheckPending=true;
        Devices.Initialize(ledger.DirectoryPath,body=>
        {
            if(!closed && alerts.Options.Devices)
                AddAlert(new(DateTimeOffset.Now,AlertKind.Device,"Device activity",body));
        });
        BackdropChoice.ItemsSource=new[]{"Mica","Mica Alt","Solid"};
        if(alerts.Options.PersistAlerts)
        {
            loadingAlerts=true;
            foreach(var item in alerts.Log.Load()) recent.Add(item);
            loadingAlerts=false;
        }
        ApplyAlertFilter();
        ShowPreferences();
        UpdateAllowlistUi();
        UpdateSnoozeStatus();
        Activated+=(_,_)=>{if(NoticeFeed.IsVisible) ReadAlerts();};
    }
    void ShowPreferences()
    {
        var saved=alerts.Options;
        NotifyDevices.IsChecked=Devices.AlertsEnabled=saved.Devices;
        NotifyWifiSwitch.IsChecked=saved.WifiSwitch;
        NotifyFirst.IsChecked=saved.First;
        NotifyConnections.IsChecked=saved.Connections;
        NotifyReview.IsChecked=saved.Review;
        PersistAlertsCheck.IsChecked=saved.PersistAlerts;
        AskBlock.IsChecked=saved.Ask;
        LockdownPublicCheck.IsChecked=saved.LockdownPublic;
        QuietHoursCheck.IsChecked=saved.QuietEnabled;
        QuietStartBox.Text=ToastNotifier.FormatMinute(saved.QuietStartMinute);
        QuietEndBox.Text=ToastNotifier.FormatMinute(saved.QuietEndMinute);
        ReviewUpload.Text=saved.UploadMiB.ToString();
        ReviewPeers.Text=saved.Destinations.ToString();
        BackdropChoice.SelectedIndex=saved.Material;
        WatchPort3389.IsChecked=alerts.Allowlist.WatchPorts.Contains(3389);
        WatchPort22.IsChecked=alerts.Allowlist.WatchPorts.Contains(22);
        WatchPort445.IsChecked=alerts.Allowlist.WatchPorts.Contains(445);
        WatchPort5900.IsChecked=alerts.Allowlist.WatchPorts.Contains(5900);
        WatchPort5985.IsChecked=alerts.Allowlist.WatchPorts.Contains(5985);
        WatchPort23.IsChecked=alerts.Allowlist.WatchPorts.Contains(23);
    }
    void ChangeOptions(AlertOptions next)
    {
        try
        {
            var previous=alerts.Options;
            alerts.SaveOptions(next);
            Devices.AlertsEnabled=next.Devices;
            if(previous.Devices!=next.Devices || previous.First!=next.First ||
                previous.Connections!=next.Connections || previous.Review!=next.Review)
            { pendingAlert=null;pendingCount=0; }
            if(!previous.PersistAlerts && next.PersistAlerts) { alerts.Log.Save(recent); alertLogDirty=false; }
            else if(previous.PersistAlerts && !next.PersistAlerts) { alerts.Log.Clear(); alertLogDirty=false; }
            if(!previous.Devices && next.Devices) Devices.Pulse();
            UpdateSnoozeStatus();
        }
        catch(Exception ex){ShowPreferences();ShowError(ex.Message);}
    }
    void CategoriesChanged(object sender,RoutedEventArgs e)
    {
        ChangeOptions(alerts.Options with {Devices=NotifyDevices.IsChecked==true,WifiSwitch=NotifyWifiSwitch.IsChecked==true,
            First=NotifyFirst.IsChecked==true,Connections=NotifyConnections.IsChecked==true,Review=NotifyReview.IsChecked==true,
            Ask=AskBlock.IsChecked==true,PersistAlerts=PersistAlertsCheck.IsChecked==true,QuietEnabled=QuietHoursCheck.IsChecked==true,
            LockdownPublic=LockdownPublicCheck.IsChecked==true});
    }
    void SaveQuietHours(object sender,RoutedEventArgs e)
    {
        if(!ToastNotifier.TryParseTime(QuietStartBox.Text,out int start) || !ToastNotifier.TryParseTime(QuietEndBox.Text,out int end))
        {
            ShowError("Enter 24-hour times such as 23:00 and 07:00.");
            return;
        }
        ChangeOptions(alerts.Options with {QuietEnabled=QuietHoursCheck.IsChecked==true,QuietStartMinute=start,QuietEndMinute=end});
        ShowPreferences();
    }
    void SaveThresholds(object sender,RoutedEventArgs e)
    {
        if(!int.TryParse(ReviewUpload.Text,out int upload) || upload is <1 or >1000000 ||
            !int.TryParse(ReviewPeers.Text,out int peers) || peers is <2 or >1000)
        {
            ShowError("Enter an upload threshold of 1–1,000,000 MiB and 2–1,000 external addresses.");
            return;
        }
        ChangeOptions(alerts.Options with {UploadMiB=upload,Destinations=peers});
    }
    void WatchPortsChanged(object sender,RoutedEventArgs e)
    {
        var ports=new List<int>();
        if(WatchPort3389.IsChecked==true) ports.Add(3389);
        if(WatchPort22.IsChecked==true) ports.Add(22);
        if(WatchPort445.IsChecked==true) ports.Add(445);
        if(WatchPort5900.IsChecked==true) ports.Add(5900);
        if(WatchPort5985.IsChecked==true) ports.Add(5985);
        if(WatchPort23.IsChecked==true) ports.Add(23);
        alerts.Allowlist.SetWatchPorts(ports);
    }
    void ThreatFrequencyChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || ThreatFrequency.SelectedIndex<0) return;
        view.ThreatUpdateDays=threatIntervals[ThreatFrequency.SelectedIndex];
        SaveView();
        ShowListStatus();
    }
    void UpdateAllowlistUi()
    {
        var list=alerts.Allowlist;
        var muted=list.MutedApps.OrderBy(x=>x,StringComparer.OrdinalIgnoreCase).ToList();
        MutedAppsCombo.ItemsSource=muted;
        if(muted.Count>0 && MutedAppsCombo.SelectedIndex<0) MutedAppsCombo.SelectedIndex=0;
        MutedAppsRow.Visibility=ShowIf(muted.Count>0);
        var parts=new List<string>
        {
            $"{muted.Count} muted apps",
            $"{list.AllowedIps.Count} allowed IPs",
            $"{list.AllowedDomains.Count} allowed domains",
            $"{list.CustomIndicators.Count} custom IOCs",
            $"{list.CustomFeedUrls.Count} custom HTTPS feeds"
        };
        if(list.AllowedIps.Count>0) parts.Add("IPs: "+string.Join(", ",list.AllowedIps.Take(5)));
        if(list.AllowedDomains.Count>0) parts.Add("Domains: "+string.Join(", ",list.AllowedDomains.Take(5)));
        if(list.Error!=null) parts.Add("Storage error: "+list.Error);
        AllowlistSummary.Text=string.Join(" · ",parts);
    }
    void AllowIpClick(object sender,RoutedEventArgs e)
    {
        if(!alerts.Allowlist.AllowIp(AllowlistInput.Text)){ShowError("Enter a valid IPv4 or IPv6 address.");return;}
        AllowlistInput.Clear();UpdateAllowlistUi();
    }
    void AllowDomainClick(object sender,RoutedEventArgs e)
    {
        if(!alerts.Allowlist.AllowDomain(AllowlistInput.Text)){ShowError("Enter a domain name such as example.com.");return;}
        AllowlistInput.Clear();UpdateAllowlistUi();
    }
    void AddCustomIocClick(object sender,RoutedEventArgs e)
    {
        if(!alerts.Allowlist.AddCustomIndicator(AllowlistInput.Text)){ShowError("Enter a valid IP or domain indicator.");return;}
        AllowlistInput.Clear();UpdateAllowlistUi();
    }
    void AddCustomFeedClick(object sender,RoutedEventArgs e)
    {
        if(!alerts.Allowlist.AddCustomFeedUrl(AllowlistInput.Text)){ShowError("Enter a valid HTTPS feed URL.");return;}
        AllowlistInput.Clear();UpdateAllowlistUi();
    }
    void ClearAllowlistClick(object sender,RoutedEventArgs e)
    {
        alerts.Allowlist.ClearAllowlist();UpdateAllowlistUi();
    }
    void ClearCustomClick(object sender,RoutedEventArgs e)
    {
        alerts.Allowlist.ClearCustom();UpdateAllowlistUi();
    }
    void UnmuteAppClick(object sender,RoutedEventArgs e)
    {
        if(MutedAppsCombo.SelectedItem is string path && alerts.Allowlist.UnmuteApp(path)) UpdateAllowlistUi();
    }

    void BackdropChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || BackdropChoice.SelectedIndex<0 || alerts.Options.Material==BackdropChoice.SelectedIndex) return;
        ChangeOptions(alerts.Options with {Material=BackdropChoice.SelectedIndex});
        UpdateBackdrop();
    }
    void UpdateBackdrop()
    {
        bool enabled=Appearance.Backdrop(this,alerts.Options.Material);
        BackdropState.Text=enabled?"Using the Windows desktop backdrop and system theme.":
            alerts.Options.Material==2?"Solid background with the system theme.":"Using solid color. Check Windows transparency effects and accessibility settings.";
    }

    void OpenNotifications(object sender,RoutedEventArgs e)
    {
        AlertNav.IsChecked=true;
        ShowNoticeOptions(false);
        if(VisualTreeHelper.GetChildrenCount(AlertList)>0 && VisualTreeHelper.GetChild(AlertList,0) is ScrollViewer scroll)
            scroll.ScrollToTop();
    }
    void ToggleNoticeOptions(object sender,RoutedEventArgs e)=>ShowNoticeOptions(NoticeSettings.Visibility!=Visibility.Visible);
    void ShowNoticeOptions(bool settings)
    {
        NoticeSettings.Visibility=ShowIf(settings);
        NoticeFeed.Visibility=ClearNotices.Visibility=ExportAlertsButton.Visibility=SnoozeButton.Visibility=ShowIf(!settings);
        NoticeHeading.Text=settings?"Notification settings":alerts.Options.PersistAlerts?"Alert inbox":"This session";
        NoticeOptions.Content=settings?"Back to notifications":"Notification settings";
        if(!settings)
        {
            ReadAlerts();
            UpdateSnoozeStatus();
            if(alertFilterDirty) ApplyAlertFilter();
        }
    }
    void UpdateSnoozeStatus()=>SnoozeStatusText.Text=notifier.StatusText(alerts.Options,DateTimeOffset.Now);
    void SnoozeClick(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=SnoozeButton,Placement=PlacementMode.Bottom};
        void Option(string label,Action act)
        {
            var item=new MenuItem{Header=label};
            item.Click+=(_,_)=>{act();UpdateSnoozeStatus();};
            menu.Items.Add(item);
        }
        Option("Snooze popups 1 hour",()=>notifier.Snooze(TimeSpan.FromHours(1)));
        Option("Snooze popups 4 hours",()=>notifier.Snooze(TimeSpan.FromHours(4)));
        Option("Snooze until quit",()=>notifier.SnoozeUntilQuit());
        Option("Resume popups",()=>notifier.Resume());
        menu.IsOpen=true;
    }
    void ExportAlertsClick(object sender,RoutedEventArgs e)
    {
        var dialog=new SaveFileDialog{FileName=$"NetworkLedger-Alerts-{DateTime.Today:yyyy-MM-dd}.csv",Filter="CSV (*.csv)|*.csv"};
        if(dialog.ShowDialog(this)!=true) return;
        Try(()=>
        {
            using var writer=new StreamWriter(dialog.FileName,false,new UTF8Encoding(true));
            writer.WriteLine("Time,Kind,Title,Detail,Application,IP,Host");
            foreach(var a in visibleAlerts)
                writer.WriteLine(string.Join(",",a.Time.ToString("O"),a.Kind,Usage.Csv(a.Title),Usage.Csv(a.Detail),Usage.Csv(a.Path),Usage.Csv(a.Ip),Usage.Csv(a.Host)));
        });
    }
    void InspectAlertClick(object sender,RoutedEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not Alert alert) return;
        if(alert.Kind is AlertKind.Device or AlertKind.Network)
        {
            DevicesNav.IsChecked=true;
            if(!string.IsNullOrWhiteSpace(alert.Ip)) Devices.Query.Text=alert.Ip;
        }
        else if(!string.IsNullOrWhiteSpace(alert.Ip) || !string.IsNullOrWhiteSpace(alert.Host))
        {
            FlowNav.IsChecked=true;
            FlowQuery.Text=!string.IsNullOrWhiteSpace(alert.Ip)?alert.Ip:alert.Host;
        }
        else if(!string.IsNullOrWhiteSpace(alert.Path))
        {
            AppsNav.IsChecked=true;
            Search.Text=Usage.FileName(alert.Path);
        }
        else SettingsNav.IsChecked=true;
    }
    void MuteAlertClick(object sender,RoutedEventArgs e)
    {
        if((sender as FrameworkElement)?.DataContext is not Alert alert) return;
        bool added=false;
        if(!string.IsNullOrWhiteSpace(alert.Ip)) added=alerts.Allowlist.AllowIp(alert.Ip);
        else if(!string.IsNullOrWhiteSpace(alert.Path)) added=alerts.Allowlist.MuteApp(alert.Path);
        else if(!string.IsNullOrWhiteSpace(alert.Host)) added=alerts.Allowlist.AllowDomain(alert.Host);
        if(added) UpdateAllowlistUi();
    }
    void AlertFilterChanged(object sender,SelectionChangedEventArgs e)=>ApplyAlertFilter();
    void AlertSearchChanged(object sender,TextChangedEventArgs e)=>ApplyAlertFilter();
    void ApplyAlertFilter()
    {
        if(AlertList==null) return;
        alertFilterDirty=false;
        int mode=AlertFilter.SelectedIndex;
        string q=AlertSearch?.Text.Trim()??"";
        visibleAlerts.Clear();
        foreach(var a in recent)
        {
            bool kindOk=mode switch
            {
                1=>a.Kind==AlertKind.Review,
                2=>a.Kind==AlertKind.Device,
                3=>a.Kind is AlertKind.Connection or AlertKind.First,
                4=>a.Kind==AlertKind.Usage,
                5=>a.Kind==AlertKind.Update,
                6=>a.Kind==AlertKind.Network,
                _=>true
            };
            if(!kindOk) continue;
            if(q!="" && !$"{a.Title} {a.Detail} {a.Path} {a.Ip} {a.Host}".Contains(q,StringComparison.OrdinalIgnoreCase)) continue;
            visibleAlerts.Add(a);
        }
        NoAlerts.Visibility=ShowIf(visibleAlerts.Count==0);
        ClearNotices.IsEnabled=ExportAlertsButton.IsEnabled=recent.Count>0;
        AlertSummary.Text=recent.Count==0?"":$"{visibleAlerts.Count:N0} of {recent.Count:N0} alerts";
    }
    void RecordNotice(Alert notice)
    {
        recent.Insert(0,notice);
        if(recent.Count>AlertLog.MaxEntries) recent.RemoveAt(recent.Count-1);
        if(alerts.Options.PersistAlerts && !loadingAlerts) alertLogDirty=true;
        if(NoticeFeed.IsVisible) ApplyAlertFilter();
        else alertFilterDirty=true;
        if(!NoticeFeed.IsVisible || !IsActive || WindowState==WindowState.Minimized)
        {
            unread=Math.Min(unread+1,recent.Count);
            BellCount.Text=unread>99?"99+":unread.ToString();
            BellBadge.Visibility=Visibility.Visible;
            System.Windows.Automation.AutomationProperties.SetName(Bell,$"Notifications, {unread} unread");
        }
    }
    internal void FlushAlertLog()
    {
        if(!alertLogDirty || !alerts.Options.PersistAlerts) return;
        alerts.Log.Save(recent);
        alertLogDirty=false;
    }
    void AddAlert(Alert notice)
    {
        if(alerts.Allowlist.IsAppMuted(notice.Path)) return;
        if(!string.IsNullOrWhiteSpace(notice.Ip) && alerts.Allowlist.IsEndpointAllowed(notice.Ip,string.IsNullOrWhiteSpace(notice.Host)?null:[notice.Host])) return;
        RecordNotice(notice);
        pendingCount++;
        if(pendingAlert==null || Priority(notice.Kind)>Priority(pendingAlert.Kind)) pendingAlert=notice;
    }
    static int Priority(AlertKind kind)=>kind switch
    {
        AlertKind.Review=>4,AlertKind.Device or AlertKind.Network=>3,AlertKind.First=>2,_=>1
    };
    void ReadAlerts()
    {
        unread=0;BellBadge.Visibility=Visibility.Collapsed;
        System.Windows.Automation.AutomationProperties.SetName(Bell,"Notifications");
    }
    void ClearAlerts(object sender,RoutedEventArgs e)
    {
        recent.Clear();visibleAlerts.Clear();ClearNotices.IsEnabled=ExportAlertsButton.IsEnabled=false;
        NoAlerts.Visibility=Visibility.Visible;AlertSummary.Text="";ReadAlerts();pendingAlert=null;pendingCount=0;
        alertFilterDirty=false;alertLogDirty=false;
        if(alerts.Options.PersistAlerts) alerts.Log.Clear();
    }
    void PushAlerts()
    {
        if(AlertPage.IsVisible) UpdateSnoozeStatus();
        if(pendingAlert==null || tray==null || Environment.TickCount64<nextPush) return;
        var notice=pendingAlert;
        var extra=pendingCount>1 && notice.Kind is not (AlertKind.First or AlertKind.Connection)?$"\n+ {pendingCount-1} more in Notifications":"";
        nextPush=Environment.TickCount64+12000;
        pendingCount=0;pendingAlert=null;
        bool shouldPrompt=(alerts.Options.Ask || (alerts.Options.LockdownPublic && profiles.AnyPublic())) &&
            notice.Kind is AlertKind.Connection or AlertKind.First && Available &&
            !Firewall.IsProtected(notice.Path) && !blocked.ContainsKey(notice.Path) && File.Exists(notice.Path);
        if(shouldPrompt)
        {
            _=PromptConnectionAsync(notice);
            return;
        }
        if(!notifier.IsSuppressed(alerts.Options,DateTimeOffset.Now)) Notify(notice,extra);
    }
    async void CheckWifiSwitchAsync()
    {
        if(closed || checkingWifi) return;
        checkingWifi=true;
        wifiCheckPending=false;
        try
        {
            var conns=await Task.Run(NetworkProfiles.ReadWifiConnections);
            if(closed) return;
            var switched=wifiTracker.Update(conns,DateTimeOffset.Now);
            if(switched.Count==0) return;
            if(alerts.Options.WifiSwitch)
            {
                foreach(var notice in switched)
                {
                    RecordNotice(notice);
                    if(!notifier.IsSuppressed(alerts.Options,DateTimeOffset.Now)) Notify(notice,"");
                }
            }
            Devices.Pulse();
        }
        catch { }
        finally { checkingWifi=false; }
    }
    async Task PromptConnectionAsync(Alert notice)
    {
        if(promptingConnection || closed) return;
        promptingConnection=true;
        try
        {
            var sig=await Task.Run(()=>Inspection.VerifySignature(notice.Path));
            if(closed) return;
            var recentFlows=flowBook.Records.Where(f=>string.Equals(f.Key.App,notice.Path,StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f=>f.Last).Take(3).ToArray();
            string endpointSummary=string.Join("\n",recentFlows.Select(f=>
            {
                var host=Hosts(f).FirstOrDefault();
                var hostPart=string.IsNullOrEmpty(host)?"":$" ({host})";
                return $"{(f.Outgoing?"Outbound":"Inbound")} {f.Protocol[..Math.Min(3,f.Protocol.Length)]} → {f.Endpoint}{hostPart}";
            }));
            var dialog=new ConnectionPromptDialog(notice.Path,sig.Summary,endpointSummary){Owner=IsVisible?this:null};
            if(dialog.ShowDialog()!=true) return;
            switch(dialog.Decision)
            {
                case ConnectionDecision.BlockAll:
                    Try(()=>firewall!.Block(notice.Path,3,7));
                    ReadFirewall();Refresh();
                    break;
                case ConnectionDecision.BlockPublic:
                    Try(()=>firewall!.Block(notice.Path,3,4));
                    ReadFirewall();Refresh();
                    break;
                case ConnectionDecision.MuteApp:
                    if(alerts.Allowlist.MuteApp(notice.Path)) UpdateAllowlistUi();
                    break;
            }
        }
        catch(Exception ex){if(!closed) ShowError(ex.Message);}
        finally{promptingConnection=false;}
    }
    void Notify(Alert notice,string extra)
    {
        bool canBlock=Available && !string.IsNullOrWhiteSpace(notice.Path) &&
            !Firewall.IsProtected(notice.Path) && !blocked.ContainsKey(notice.Path) && File.Exists(notice.Path);
        if(WindowsToasts.TryShow(notice,extra,canBlock,action=>Dispatcher.BeginInvoke(()=>HandleToastAction(action))))
            return;
        string title=notice.Title.Length<=60?notice.Title:notice.Title[..59]+"…";
        string detail=notice.Detail.Length<=215?notice.Detail:notice.Detail[..214]+"…";
        tray?.ShowBalloonTip(7000,title,detail+extra,notice.Kind==AlertKind.Review?Forms.ToolTipIcon.Warning:Forms.ToolTipIcon.Info);
    }
    void HandleToastAction(ToastAction act)
    {
        if(closed) return;
        switch(act.Action)
        {
            case "dismiss":
                return;
            case "mute":
                bool muted=false;
                if(!string.IsNullOrWhiteSpace(act.Ip)) muted=alerts.Allowlist.AllowIp(act.Ip);
                else if(!string.IsNullOrWhiteSpace(act.Path)) muted=alerts.Allowlist.MuteApp(act.Path);
                else if(!string.IsNullOrWhiteSpace(act.Host)) muted=alerts.Allowlist.AllowDomain(act.Host);
                if(muted) UpdateAllowlistUi();
                return;
            case "block":
                Reveal();
                if(Available && !string.IsNullOrWhiteSpace(act.Path) && !Firewall.IsProtected(act.Path) && File.Exists(act.Path))
                    ApplyBlock(act.Path,true);
                return;
            case "devices":
                Reveal();
                DevicesNav.IsChecked=true;
                if(!string.IsNullOrWhiteSpace(act.Ip)) Devices.Query.Text=act.Ip;
                return;
            case "history":
                Reveal();
                HistoryNav.IsChecked=true;
                return;
            case "updates":
                Reveal();
                SettingsNav.IsChecked=true;
                return;
            case "alerts":
                Reveal();
                OpenNotifications(this,new RoutedEventArgs());
                return;
            default:
                Reveal();
                if(act.Kind is AlertKind.Device or AlertKind.Network)
                {
                    DevicesNav.IsChecked=true;
                    if(!string.IsNullOrWhiteSpace(act.Ip)) Devices.Query.Text=act.Ip;
                }
                else if(!string.IsNullOrWhiteSpace(act.Ip) || !string.IsNullOrWhiteSpace(act.Host))
                {
                    FlowNav.IsChecked=true;
                    FlowQuery.Text=!string.IsNullOrWhiteSpace(act.Ip)?act.Ip:act.Host;
                }
                else if(!string.IsNullOrWhiteSpace(act.Path))
                {
                    AppsNav.IsChecked=true;
                    Search.Text=Usage.FileName(act.Path);
                }
                else OpenNotifications(this,new RoutedEventArgs());
                return;
        }
    }
    void TestAlert(object sender,RoutedEventArgs e)
    {
        var notice=new Alert(DateTimeOffset.Now,AlertKind.Test,"Network Ledger","Test notification. Open Notifications to review recent activity.");
        RecordNotice(notice);Notify(notice,"");
    }
}
