using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using Forms=System.Windows.Forms;

namespace NetworkLedger;

partial class Dashboard
{
    Capture? capture;
    readonly NetworkProfiles profiles=new();
    readonly HealthRunner healthRunner=new();
    Firewall? firewall;
    Forms.NotifyIcon? tray;
    EventWaitHandle? show,exitSignal,desktopActive;
    string? captureError,saveError,firewallError,profileWarning,budgetError;
    bool Available=>firewall!=null && firewallError==null;
    bool Recording=>capture is {Error:null};
    bool startingCapture,limitedMode;
    Budget budget=new();
    string BudgetFile=>Path.Combine(ledger.DirectoryPath,"..","budget.json");
    string lastTrayText="";
    bool budgetDirty=true;
    DateOnly lastBudgetDay;

    public void Start(EventWaitHandle show,EventWaitHandle? exitSignal=null,bool limitedMode=false,bool asyncStartup=false)
    {
        this.show=show;
        this.exitSignal=exitSignal;
        this.limitedMode=limitedMode;
        var menu=new Forms.ContextMenuStrip();
        var openItem=menu.Items.Add("Open Network Ledger",null,(_,_)=>Reveal());
        openItem.Font=new System.Drawing.Font(openItem.Font,System.Drawing.FontStyle.Bold);
        menu.Items.Add("Network tools",null,(_,_)=>{Reveal();ToolsNav.IsChecked=true;});
        menu.Items.Add("Mini speed bar",null,(_,_)=>ToggleMiniSpeedBar());
        menu.Items.Add(new Forms.ToolStripSeparator());
        var pauseItem=menu.Items.Add("Pause monitoring",null,(_,_)=>ToggleCapture());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Network Ledger",null,(_,_)=>Quit());
        menu.Opening+=(_,_)=>pauseItem.Text=Recording?"Pause monitoring":"Resume monitoring";
        using var resource=Application.GetResourceStream(new Uri("/NetworkLedger;component/Ledger.ico",UriKind.Relative)).Stream;
        using var icon=new System.Drawing.Icon(resource,32,32);
        tray=new Forms.NotifyIcon{Icon=(System.Drawing.Icon)icon.Clone(),Text="Network Ledger",ContextMenuStrip=menu,Visible=true};
        tray.MouseClick+=(_,e)=>{if(e.Button==Forms.MouseButtons.Left) Reveal();};
        tray.DoubleClick+=(_,_)=>Reveal();
        tray.BalloonTipClicked+=(_,_)=>{Reveal();OpenNotifications(Bell,new RoutedEventArgs());};
        try
        {
            if(File.Exists(BudgetFile)) budget=JsonSerializer.Deserialize<Budget>(File.ReadAllText(BudgetFile))??new();
            if(budget.LimitGiB is <0 or >1000000 || budget.DailyLimitGiB is <0 or >1000000 || budget.WeeklyLimitGiB is <0 or >1000000)
            {budget=new();throw new InvalidDataException("Invalid alert amount.");}
        }
        catch(Exception ex){budgetError=ex.Message;}
        ApplyBudgetInputs();
        UpdateBudget();
        Refresh();
        healthRunner.Updated+=()=>{if(!closed) Dispatcher.BeginInvoke(UpdateHealthStrip);};
        SyncLatencyMonitor();
        UpdateHealthStrip();
        RestoreFloatingTools();
        timer.Tick+=(_,_)=>Tick();
        timer.Start();
        StartAccess();
        CheckWifiSwitchAsync();
        if(limitedMode)
        {
            captureError="Running in standard user mode — restart as Administrator to record live traffic. Network Tools remain available.";
            UpdateStatus();
            _=SeedKnownHistoryAsync();
            return;
        }
        if(asyncStartup)
        {
            startingCapture=true;
            UpdateStatus();
            _=StartBackgroundInitAsync();
        }
        else
        {
            StartCapture();
            ReadFirewall();
            Refresh();
            Devices.Pulse();
            _=SeedKnownHistoryAsync();
        }
    }

    async Task SeedKnownHistoryAsync()
    {
        try
        {
            var keys=await Task.Run(()=>ledger.Read(DateOnly.MinValue,DateOnly.MaxValue).Keys.ToArray());
            if(!closed) alerts.SeedKnown(keys);
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {
            if(!closed) { historyError=ex.Message; UpdateStatus(); }
        }
    }

    async Task StartBackgroundInitAsync()
    {
        var seedTask=SeedKnownHistoryAsync();
        var captureTask=Task.Run(()=>
        {
            Capture? cap=null;
            DnsMonitor? mon=null;
            string? err=null;
            try
            {
                cap=new Capture(ledger);
                mon=new DnsMonitor();
            }
            catch(Exception ex)
            {
                try{mon?.Dispose();}catch{}
                try{cap?.Dispose();}catch{}
                cap=null;mon=null;err=ex.Message;
            }
            return (Capture:cap,Dns:mon,Error:err);
        });
        var firewallTask=Task.Run(()=>
        {
            try
            {
                var fw=new Firewall();
                return (Fw:(Firewall?)fw,Rules:fw.Read(),Disabled:fw.SomeActiveProfileDisabled(),Error:(string?)null);
            }
            catch(Exception ex)
            {
                return (Fw:(Firewall?)null,Rules:new FirewallBlocks(),Disabled:false,Error:(string?)ex.Message);
            }
        });

        var capResult=await captureTask;
        if(closed)
        {
            capResult.Dns?.Dispose();
            capResult.Capture?.Dispose();
            return;
        }
        clock.Restart();
        capture=capResult.Capture;
        dnsMonitor=capResult.Dns;
        captureError=capResult.Error;
        startingCapture=false;
        SetDesktopActive(Recording);
        if(dnsMonitor!=null) ReadDns();
        UpdateStatus();

        var fwResult=await firewallTask;
        if(!closed)
        {
            firewall=fwResult.Fw;
            blocked=fwResult.Rules;
            firewallError=fwResult.Error;
            profileWarning=fwResult.Error==null && fwResult.Disabled?"A firewall profile is off. Block rules may not apply.":null;
            Refresh();
            Devices.Pulse();
            EnsureAutoStartIfInstalled();
        }
        await seedTask;
    }

    void EnsureAutoStartIfInstalled()
    {
        if(!installed || limitedMode || !Program.IsAdministrator() || view.AutoStartProvisioned || invalidView) return;
        view.AutoStartProvisioned=true;
        SaveView();
        var historyDir=ledger.DirectoryPath;
        _=Task.Run(()=>
        {
            try
            {
                if(Startup.IsTrustedLocation() && !Startup.Present()) Startup.Change(true);
            }
            catch { }
            try
            {
                if(ServiceManager.IsTrustedLocation() && !ServiceManager.GetState().Installed)
                {
                    ServiceManager.Install(historyDir);
                    ServiceManager.Start();
                }
            }
            catch { }
        });
    }

    void SetDesktopActive(bool active)
    {
        if(!active)
        {
            try{desktopActive?.Reset();desktopActive?.Dispose();}catch{}
            desktopActive=null;
            return;
        }
        if(desktopActive!=null) { try{desktopActive.Set();}catch{} return; }
        try
        {
            var sec=new System.Security.AccessControl.EventWaitHandleSecurity();
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid,null),
                System.Security.AccessControl.EventWaitHandleRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            sec.AddAccessRule(new System.Security.AccessControl.EventWaitHandleAccessRule(
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.BuiltinAdministratorsSid,null),
                System.Security.AccessControl.EventWaitHandleRights.FullControl,
                System.Security.AccessControl.AccessControlType.Allow));
            desktopActive=EventWaitHandleAcl.Create(true,EventResetMode.ManualReset,CollectorService.DesktopActiveEventName,out _,sec);
            desktopActive.Set();
        }
        catch
        {
            try{desktopActive=new EventWaitHandle(true,EventResetMode.ManualReset,CollectorService.DesktopActiveEventName);}
            catch{desktopActive=null;}
        }
    }

    void ApplyBudgetInputs()
    {
        Limit.Text=budget.LimitGiB.ToString(CultureInfo.CurrentCulture);
        CycleDayBox.Text=budget.ClampedResetDay.ToString(CultureInfo.CurrentCulture);
        Warn75Check.IsChecked=budget.Warn75;
        Warn90Check.IsChecked=budget.Warn90;
        DailyLimitBox.Text=budget.DailyLimitGiB.ToString(CultureInfo.CurrentCulture);
        WeeklyLimitBox.Text=budget.WeeklyLimitGiB.ToString(CultureInfo.CurrentCulture);
        decimal metered=budget.NetworkLimitsGiB?.GetValueOrDefault(Cap.MeteredNetwork)??0;
        MeteredLimitBox.Text=metered.ToString(CultureInfo.CurrentCulture);
    }

    void SyncLatencyMonitor()
    {
        bool active=!closed && (view.HealthEnabled || (IsVisible && WindowState!=WindowState.Minimized));
        healthRunner.SetEnabled(active,view.HealthTarget);
    }

    void OpenLatencyToolClick(object sender,RoutedEventArgs e)
    {
        ToolsNav.IsChecked=true;
        ToolsPaneView.OpenPingTab(view.HealthTarget);
    }

    void UpdateHealthStrip()
    {
        bool on=view.HealthEnabled;
        HealthStrip.Visibility=ShowIf(on);
        string text=on?healthRunner.Stats.Summary(view.HealthTarget):"Health monitor is off.";
        HealthStripText.Text=text;
        HealthSummaryText.Text=text;
        if(TopLatencyText==null || TopLatencyDot==null) return;
        if(healthRunner.Stats.Samples.Count==0)
        {
            TopLatencyText.Text="… ms";
            TopLatencyDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"Muted");
            TopTelemetryButton.ToolTip=$"Live speed & latency to {view.HealthTarget} (waiting for first sample)\nClick to open Ping & Latency tool";
            return;
        }
        if(healthRunner.Stats.LatestInternetMs is { } ms)
        {
            TopLatencyText.Text=$"{ms} ms";
            if(ms<60) TopLatencyDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"Green");
            else if(ms<150) TopLatencyDot.Fill=Brushes.DarkOrange;
            else TopLatencyDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"BadInk");
        }
        else
        {
            TopLatencyText.Text="Offline";
            TopLatencyDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,"BadInk");
        }
        TopTelemetryButton.ToolTip=healthRunner.Stats.Summary(view.HealthTarget)+"\nClick to open Ping & Latency tool";
    }

    void ScheduledMaintenance()
    {
        ScheduledCheck();
        var now=DateTimeOffset.UtcNow;
        if(!invalidView)
        {
            if(view.ThreatUpdateDays>0 && Releases.Due(now,view.LastThreatUpdate,view.ThreatUpdateDays))
                _=RefreshThreatListAsync(true);
            if(view.CountryUpdateDays>0 && Releases.Due(now,view.LastCountryUpdate,view.CountryUpdateDays))
                LoadCountry(true,true);
            if(view.HistoryRetentionDays>0)
                Try(()=>ledger.Prune(view.HistoryRetentionDays,DateOnly.FromDateTime(DateTime.Today)));
        }
    }

    void Tick()
    {
        if(exitSignal?.WaitOne(0)==true)
        {
            exiting=true;
            Shutdown();
            Application.Current.Shutdown();
            return;
        }
        if(show?.WaitOne(0)==true) Reveal();
        if(closed) return;
        ticks++;
        if(ticks%3600==1) ScheduledMaintenance();
        lastTick=DateTime.UtcNow;
        var elapsed=clock.Elapsed.TotalSeconds;
        clock.Restart();
        var interval=ledger.TakeInterval();
        meter.Record(lastTick,interval,elapsed);
        ProcessFlows(interval,elapsed);
        foreach(var item in alerts.Evaluate(DateTimeOffset.Now,interval,capture?.Connections.Drain()??new(StringComparer.OrdinalIgnoreCase),profiles.Resolve)) AddAlert(item);
        alerts.Flush();
        PushAlerts();
        if(interval.Count>0) budgetDirty=true;
        if(ticks%30==0) Save();
        if(ticks%5==0 && (budgetDirty || DateOnly.FromDateTime(DateTime.Today)!=lastBudgetDay)) UpdateBudget();
        SyncAccess();
        if(wifiCheckPending || ticks%5==0) CheckWifiSwitchAsync();
        if(ticks%10==0) Devices.Pulse();
        var allRate=meter.Latest?.Rate(Scope.All)??default;
        var scopeRate=meter.Latest?.Rate(Scope)??default;
        miniBar?.Update(scopeRate.Down,scopeRate.Up);
        if(IsVisible && WindowState!=WindowState.Minimized)
        {
            TopDownSpeed.Text=Usage.Rate(allRate.Down);
            TopUpSpeed.Text=Usage.Rate(allRate.Up);
        }
        if(tray!=null)
        {
            string nextTray=Recording?$"Network Ledger\n↓ {Usage.Rate(allRate.Down)}   ↑ {Usage.Rate(allRate.Up)}":"Network Ledger · Not recording";
            if(nextTray!=lastTrayText) { tray.Text=nextTray; lastTrayText=nextTray; }
        }
        if(IsVisible && WindowState!=WindowState.Minimized)
        {
            if((Home || Apps || SpeedPageOpen || FlowNav.IsChecked==true || ActivityNav.IsChecked==true) || ticks%5==0) Refresh();
            else {UpdateStatus();UpdateWidgets();}
        }
        else UpdateWidgets();
    }

    readonly HashSet<string> dismissedWarnings=new();
    void DismissWarnings(object sender,RoutedEventArgs e)
    {
        if(Warning.Tag is string[] current) dismissedWarnings.UnionWith(current);
        UpdateStatus();
    }
    void UpdateStatus()
    {
        var error=captureError??capture?.Error;
        var parts=new List<string>();
        if(error!=null) parts.Add("Monitoring error: "+error);
        if(capture?.Lost>0) parts.Add($"{capture.Lost:N0} dropped events");
        if(saveError!=null || historyError!=null) parts.Add("History error: "+(saveError??historyError));
        if(ledger.UnreadableFiles>0) parts.Add($"{ledger.UnreadableFiles} history files could not be read");
        if(firewallError!=null) parts.Add("Firewall: "+firewallError);
        if(profileWarning!=null) parts.Add(profileWarning);
        if(budgetError!=null) parts.Add("Data alert: "+budgetError);
        if(alerts.Error!=null) parts.Add("Alerts: "+alerts.Error);
        if(profiles.Error!=null) parts.Add(profiles.Error);
        if(accessError!=null) parts.Add("Access rules: "+accessError);
        if(viewError!=null) parts.Add(viewError);
        if(flowBook.Error!=null) parts.Add("Connections: "+flowBook.Error);
        if(bandwidth.LoadError!=null) parts.Add("Traffic rules: "+bandwidth.LoadError);
        if(bandwidth.Quotas.Error!=null) parts.Add("Quota storage: "+bandwidth.Quotas.Error);
        if(!SpeedPageOpen && bandwidth.Limits.Any(c=>bandwidth.State(c.RuleKey).StartsWith("Unavailable")))
            parts.Add("A traffic rule is unavailable. Check Traffic rules.");
        if(dateError!=null) parts.Add(dateError);
        // A cleared issue can surface again. Count changes alone are the same incident.
        string WarningKey(string text)=>text.EndsWith(" dropped events")?"dropped events":text;
        dismissedWarnings.IntersectWith(parts.Select(WarningKey));
        parts.RemoveAll(text=>dismissedWarnings.Contains(WarningKey(text)));
        Warning.Tag=parts.Select(WarningKey).ToArray();
        Warning.Visibility=ShowIf(parts.Count!=0);
        WarningText.Text=string.Join("   •   ",parts);
        Status.Text=startingCapture?"Starting…":Recording?"Recording":error!=null?"Stopped":"Paused";
        Dot.Fill=startingCapture?Brushes.SteelBlue:Recording?Brushes.SeaGreen:Brushes.DarkOrange;
        EventCount.Text=startingCapture?"Initializing engine…":Recording?$"{capture!.Events:N0} events":"Not recording";
        PauseGlyph.Text=Recording?"\uE769":"\uE768";
        PauseButton.ToolTip=ToggleButton.Content=Recording?"Pause monitoring":"Resume monitoring";
        StatusFooter.ToolTip=view.SidebarCollapsed?$"{Status.Text} · {EventCount.Text}":null;
        ChooseButton.IsEnabled=Available;
    }

    void StartCapture()
    {
        try
        {
            clock.Restart();
            capture=new Capture(ledger);
            captureError=null;
            StartDnsMonitor();
            SetDesktopActive(Recording);
        }
        catch(Exception ex){capture=null;captureError=ex.Message;SetDesktopActive(false);}
    }
    void Toggle(object sender,RoutedEventArgs e)=>ToggleCapture();
    void ToggleCapture()
    {
        if(startingCapture) return;
        var wasRecording=Recording;
        StopCapture();
        ledger.TakeInterval();
        lastTick=DateTime.UtcNow;
        meter.Record(lastTick,new(StringComparer.OrdinalIgnoreCase),1);
        if(!wasRecording) StartCapture();
        Refresh();
    }
    void StopCapture()
    {
        SetDesktopActive(false);
        StopDnsMonitor();
        if(capture==null) return;
        try{capture.Dispose();} catch(Exception ex){captureError=ex.Message;}
        capture=null;
        Save();
    }

    int firewallRevision;
    bool readingRules;
    async void RefreshFirewallAsync()
    {
        if(show==null || readingRules || firewall==null) return;
        readingRules=true;
        int revision=firewallRevision;
        try
        {
            var snapshot=await Task.Run(()=>
            {
                var reader=new Firewall();
                return (Rules:reader.Read(),Disabled:reader.SomeActiveProfileDisabled());
            });
            if(closed || revision!=firewallRevision) return;
            blocked=snapshot.Rules;
            firewallError=null;
            profileWarning=snapshot.Disabled?"A firewall profile is off. Block rules may not apply.":null;
        }
        catch(Exception ex)
        {
            if(closed || revision!=firewallRevision) return;
            firewallError=ex.Message;
        }
        finally{readingRules=false;}
        if(Rules || Apps || Home || SpeedPageOpen){Refresh();RefreshInspector();}
    }
    void ReadFirewall()
    {
        firewallRevision++;
        try
        {
            firewall??=new Firewall();
            blocked=firewall.Read();
            RefreshInspector();
            firewallError=null;
            profileWarning=firewall.SomeActiveProfileDisabled()?"A firewall profile is off. Block rules may not apply.":null;
        }
        catch(Exception ex){firewallError=ex.Message;}
    }
    void RefreshRules(object sender,RoutedEventArgs e)
    {
        if(Rules && firewallTab==1){RefreshEndpointRules();Refresh();return;}
        if(Rules && firewallTab==2){RefreshSystemRulesAsync();return;}
        if(firewall!=null) RefreshFirewallAsync();
        else {ReadFirewall();Refresh();}
    }
    void Choose(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="Windows programs (*.exe)|*.exe",CheckFileExists=true,DereferenceLinks=true};
        if(dialog.ShowDialog(this)!=true) return;
        if(Rules) BlockProgramWithOptions(dialog.FileName);
        else ApplyBlock(dialog.FileName,true);
    }
    void ChangeRule(object sender,RoutedEventArgs e)
    {
        var item=((AppRow)((Button)sender).DataContext).Item;
        ApplyBlock(item.Key,item.Rules==0);
    }
    void ApplyBlock(string path,bool block,int directionMask=3,int profileMask=7)
    {
        if(!Available) return;
        string prompt=block?"Block incoming and outgoing traffic for this program? This affects local and internet connections and stays in effect until you unblock it.":"Remove the Network Ledger block rules for this program?";
        if(!Confirm(prompt+"\n\n"+path,block?"Block program":"Unblock program")) return;
        Try(()=>{if(block) firewall!.Block(path,directionMask,profileMask);else firewall!.Unblock(path);});
        ReadFirewall();
        Refresh();
    }

    void Export(object sender,RoutedEventArgs e)
    {
        var dialog=new SaveFileDialog{FileName=$"NetworkLedger-{PageTitle.Text}-{DateTime.Today:yyyy-MM-dd}.csv",Filter="CSV (*.csv)|*.csv"};
        if(dialog.ShowDialog(this)!=true) return;
        Try(()=>
        {
            using var writer=new StreamWriter(dialog.FileName,false,new UTF8Encoding(true));
            if(FlowNav.IsChecked==true){ExportFlows(writer);return;}
            var (from,to)=Rules?(DateOnly.MinValue,DateOnly.MaxValue):Range();
            string dates=(from==DateOnly.MinValue?"":from.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture))+","+to.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture)+","+Scope;
            if(History)
            {
                writer.WriteLine("Period,Application,Sent bytes,Received bytes,Total bytes,From local date,Through local date,Network scope");
                if(historyIndex==2)
                    foreach(var (stamp,t) in historyHourly.Reverse())
                        writer.WriteLine(string.Join(",",stamp.ToString("yyyy-MM-dd HH:00",CultureInfo.InvariantCulture),Usage.Csv(focusApp??"All apps"),t.Up,t.Down,t.Total,dates));
                else
                    foreach(var (day,t) in history.Reverse())
                        writer.WriteLine(string.Join(",",day.ToString(historyIndex==1?"yyyy-MM":"yyyy-MM-dd",CultureInfo.InvariantCulture),Usage.Csv(focusApp??"All apps"),t.Up,t.Down,t.Total,dates));
            }
            else
            {
                writer.WriteLine(Rules?"Application,Executable,Firewall":"Application,Executable or attribution,Sent bytes,Received bytes,Total bytes,Firewall,From local date,Through local date,Network scope");
                foreach(var r in displayed)
                {
                    var name=Usage.Csv(r.Name)+","+Usage.Csv(r.Key);
                    var state=Usage.Csv(Available?r.State:"Unknown");
                    writer.WriteLine(Rules?name+","+state:string.Join(",",name,r.Bytes.Up,r.Bytes.Down,r.Bytes.Total,state,dates));
                }
            }
        });
    }

    void SaveLimit(object sender,RoutedEventArgs e)
    {
        if(!decimal.TryParse(Limit.Text,NumberStyles.AllowDecimalPoint,CultureInfo.CurrentCulture,out var limit) || limit is <0 or >1000000 ||
            !decimal.TryParse(DailyLimitBox.Text,NumberStyles.AllowDecimalPoint,CultureInfo.CurrentCulture,out var daily) || daily is <0 or >1000000 ||
            !decimal.TryParse(WeeklyLimitBox.Text,NumberStyles.AllowDecimalPoint,CultureInfo.CurrentCulture,out var weekly) || weekly is <0 or >1000000 ||
            !decimal.TryParse(MeteredLimitBox.Text,NumberStyles.AllowDecimalPoint,CultureInfo.CurrentCulture,out var metered) || metered is <0 or >1000000 ||
            !int.TryParse(CycleDayBox.Text,NumberStyles.Integer,CultureInfo.CurrentCulture,out int resetDay) || resetDay is <1 or >28)
        {ShowError("Enter 0–1,000,000 GiB limits and a cycle reset day between 1 and 28.");return;}

        var nets=metered>0?new Dictionary<string,decimal>(StringComparer.OrdinalIgnoreCase){[Cap.MeteredNetwork]=metered}:null;
        bool warn75=Warn75Check.IsChecked==true,warn90=Warn90Check.IsChecked==true;
        var next=new Budget(limit,budget.LastAlert,resetDay,warn75,warn90,daily,weekly,nets,
            limit==budget.LimitGiB && resetDay==budget.ResetDay?budget.Fired:null);
        if(WriteBudget(next))
            LimitStatus.Text=limit==0 && daily==0 && weekly==0 && metered==0?"Alerts off":"Alert saved";
        budgetDirty=true;
        UpdateBudget();
        UpdateStatus();
    }
    bool WriteBudget(Budget next)
    {
        try
        {
            Directory.CreateDirectory(ledger.DirectoryPath);
            File.WriteAllText(BudgetFile+".tmp",JsonSerializer.Serialize(next));
            File.Move(BudgetFile+".tmp",BudgetFile,true);
            budget=next;budgetError=null;
            return true;
        }
        catch(Exception ex){budgetError=ex.Message;return false;}
    }
    void UpdateBudget()
    {
        budgetDirty=false;
        bool anyLimit=budget.LimitGiB>0 || budget.DailyLimitGiB>0 || budget.WeeklyLimitGiB>0 ||
            (budget.NetworkLimitsGiB?.Values.Any(v=>v>0)==true);
        BudgetCard.Visibility=ShowIf(!view.SidebarCollapsed && (budget.LimitGiB>0 || budget.DailyLimitGiB>0 || budget.WeeklyLimitGiB>0));
        if(!anyLimit) return;
        var today=DateOnly.FromDateTime(DateTime.Today);
        lastBudgetDay=today;
        var (from,_)=Budget.BillingCycle(today,budget.ClampedResetDay);
        long cycleBytes,todayBytes=0,weekBytes=0;
        try
        {
            cycleBytes=ledger.Days(from,today).Values.Sum(c=>Traffic.From(c,Scope.External).Total);
            if(budget.DailyLimitGiB>0) todayBytes=ledger.Days(today,today).Values.Sum(c=>Traffic.From(c,Scope.External).Total);
            if(budget.WeeklyLimitGiB>0)
            {
                var weekStart=today.AddDays(-(((int)today.DayOfWeek+6)%7));
                weekBytes=ledger.Days(weekStart,today).Values.Sum(c=>Traffic.From(c,Scope.External).Total);
            }
        }
        catch(Exception ex){historyError=ex.Message;return;}
        if(budget.LimitGiB>0)
        {
            BudgetText.Text=budget.ClampedResetDay==1
                ?$"{Usage.Size(cycleBytes)} of {budget.LimitGiB} GiB"
                :$"{Usage.Size(cycleBytes)} of {budget.LimitGiB} GiB (resets day {budget.ClampedResetDay})";
            BudgetBar.Value=Math.Min(100,100d*cycleBytes/(double)budget.Bytes);
            BudgetBar.Foreground=cycleBytes>=budget.Bytes?Brushes.DarkOrange:Brushes.DodgerBlue;
        }
        else if(budget.DailyLimitGiB>0)
        {
            BudgetText.Text=$"{Usage.Size(todayBytes)} of {budget.DailyLimitGiB} GiB today";
            BudgetBar.Value=Math.Min(100,100d*todayBytes/(double)(budget.DailyLimitGiB*1073741824m));
            BudgetBar.Foreground=todayBytes>=budget.DailyLimitGiB*1073741824m?Brushes.DarkOrange:Brushes.DodgerBlue;
        }
        else
        {
            BudgetText.Text=$"{Usage.Size(weekBytes)} of {budget.WeeklyLimitGiB} GiB this week";
            BudgetBar.Value=Math.Min(100,100d*weekBytes/(double)(budget.WeeklyLimitGiB*1073741824m));
            BudgetBar.Foreground=weekBytes>=budget.WeeklyLimitGiB*1073741824m?Brushes.DarkOrange:Brushes.DodgerBlue;
        }
        string? netKey=profiles.ActiveNetworkState().AnyMetered?Cap.MeteredNetwork:null;
        var (usageAlerts,updated)=budget.EvaluateAlerts(today,cycleBytes,todayBytes,weekBytes,netKey,netKey!=null?cycleBytes:0);
        if(!ReferenceEquals(updated,budget) && WriteBudget(updated))
        {
            foreach(var (title,detail) in usageAlerts)
            {
                var notice=new Alert(DateTimeOffset.Now,AlertKind.Usage,title,detail);
                RecordNotice(notice);
                if(!notifier.IsSuppressed(alerts.Options,DateTimeOffset.Now)) Notify(notice,"");
            }
        }
    }

    void UpdateStartup()
    {
        try
        {
            StartAtLogin.IsChecked=Startup.Present();
            StartAtLogin.IsEnabled=Program.IsAdministrator();
        }
        catch{StartAtLogin.IsEnabled=false;}
        if(StartupNoteText!=null)
            StartupNoteText.Text=Startup.IsTrustedLocation()
                ?$"Installed in {Startup.InstalledDirectory}. Starts elevated into the system tray without UAC prompts."
                :$"Install Network Ledger (or launch from \"{Startup.InstalledDirectory}\") to enable automatic sign-in startup.";
    }
    void ToggleStartup(object sender,RoutedEventArgs e)
    {
        bool enable=StartAtLogin.IsChecked==true;
        try
        {
            if(enable)
            {
                if(!Startup.IsTrustedLocation())
                {ShowError($"Install Network Ledger or launch from \"{Startup.InstalledDirectory}\" to enable sign-in startup.");return;}
                if(!Confirm("Start Network Ledger elevated in the system tray whenever you sign in (no UAC prompt)?","Start at sign-in")) return;
            }
            Try(()=>Startup.Change(enable));
        }
        finally{UpdateStartup();}
    }
    void UpdateServiceStatus()
    {
        var state=ServiceManager.GetState();
        ServiceStatusText.Text=state.Summary;
        ServiceInstallButton.Content=state.Installed?"Uninstall service":"Install service";
        ServiceToggleButton.Content=state.Running?"Stop service":"Start service";
        ServiceToggleButton.IsEnabled=state.Installed;
    }
    void InstallServiceClick(object sender,RoutedEventArgs e)
    {
        var state=ServiceManager.GetState();
        if(!state.Installed && !Confirm("Install the headless Network Ledger Collector Windows service?","Install Windows Service")) return;
        if(state.Installed && !Confirm("Remove the Network Ledger Collector Windows service?","Uninstall Windows Service")) return;
        Try(()=>
        {
            if(state.Installed) ServiceManager.Uninstall();
            else ServiceManager.Install(ledger.DirectoryPath);
        });
        UpdateServiceStatus();
    }
    void ToggleServiceClick(object sender,RoutedEventArgs e)
    {
        var state=ServiceManager.GetState();
        if(!state.Installed) return;
        Try(()=>{if(state.Running) ServiceManager.Stop();else ServiceManager.Start();});
        UpdateServiceStatus();
    }
    void MinimizeToTrayChanged(object sender,RoutedEventArgs e)
    {
        if(!ready) return;
        view.MinimizeToTray=MinimizeToTrayCheck.IsChecked==true;
        SaveView();
    }
    void OpenSetupMaintenanceClick(object sender,RoutedEventArgs e)
    {
        var exe=Environment.ProcessPath;
        if(string.IsNullOrWhiteSpace(exe)) return;
        Try(()=>
        {
            var psi=new ProcessStartInfo(exe,"--setup --modify"){UseShellExecute=true};
            if(!Program.IsAdministrator()) psi.Verb="runas";
            Process.Start(psi);
        });
    }
    void OpenFolder(object sender,RoutedEventArgs e)=>Try(()=>Process.Start(new ProcessStartInfo(ledger.DirectoryPath){UseShellExecute=true}));
    void Save(){flowBook.Save();bandwidth.Quotas.Save();FlushAlertLog();try{ledger.Save();saveError=null;}catch(Exception ex){saveError=ex.Message;}}
    void Try(Action act){try{act();}catch(Exception ex){ShowError(ex.Message);}}
    void ShowError(string text)=>Feedback.Show(text);
    internal void ReportUnexpectedError(Exception ex)
    {
        if(closed) return;
        try { ShowError("Something went wrong: "+ex.Message+" (details saved to crash.log)"); }
        catch { }
    }
    bool Confirm(string text,string title)=>DecisionDialog.Ask(this,title,text);
    void Reveal()
    {
        Show();
        if(WindowState==WindowState.Minimized) WindowState=WindowState.Normal;
        Activate();
        Topmost=true;
        Topmost=false;
        Focus();
        SyncLatencyMonitor();
        Refresh();
    }
    void QuitClick(object sender,RoutedEventArgs e)=>Quit();
    void Quit()
    {
        if(!Confirm("Stop recording and traffic rules until the next launch? Firewall blocks stay in place until you unblock them.","Quit Network Ledger")) return;
        Save();
        if(saveError!=null && !Confirm("Pending activity could not be saved. "+saveError+"\n\nQuit anyway?","Unsaved activity")) return;
        exiting=true;
        Shutdown();
        Application.Current.Shutdown();
    }
    public void Shutdown()
    {
        if(closed) return;
        FlushTint();
        closed=true;timer.Stop();healthRunner.Dispose();Graph.Stop();Devices.Stop();ToolsPaneView.Stop();profiles.Dispose();lock(accessLock) accessFilters.Dispose();bandwidth.Dispose();StopCapture();Save();alerts.Flush();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged-=ThemeChanged;
        ClearScanKey();lifetime.Cancel();FlowGraph.Stop();management?.Close();
        miniBar?.Close();
        foreach(var widget in widgets.Values.ToArray()) widget.Window.Close();
        if(tray!=null){tray.Visible=false;tray.Icon?.Dispose();tray.ContextMenuStrip?.Dispose();tray.Dispose();}
    }
}



