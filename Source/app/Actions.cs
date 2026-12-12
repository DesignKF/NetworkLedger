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
    Firewall? firewall;
    Forms.NotifyIcon? tray;
    EventWaitHandle? show;
    string? captureError,saveError,firewallError,profileWarning,budgetError;
    bool Available=>firewall!=null && firewallError==null;
    bool Recording=>capture is {Error:null};
    Budget budget=new();
    string BudgetFile=>Path.Combine(ledger.DirectoryPath,"..","budget.json");

    public void Start(EventWaitHandle show)
    {
        this.show=show;
        var menu=new Forms.ContextMenuStrip();
        menu.Items.Add("Open Network Ledger",null,(_,_)=>Reveal());
        menu.Items.Add("Pause monitoring",null,(_,_)=>ToggleCapture());
        menu.Opening+=(_,_)=>menu.Items[1].Text=Recording?"Pause monitoring":"Resume monitoring";
        menu.Items.Add("Quit",null,(_,_)=>Quit());
        using var resource=Application.GetResourceStream(new Uri("/NetworkLedger;component/Ledger.ico",UriKind.Relative)).Stream;
        using var icon=new System.Drawing.Icon(resource,32,32);
        tray=new Forms.NotifyIcon{Icon=(System.Drawing.Icon)icon.Clone(),Text="Network Ledger",ContextMenuStrip=menu,Visible=true};
        tray.DoubleClick+=(_,_)=>Reveal();
        tray.BalloonTipClicked+=(_,_)=>{Reveal();OpenNotifications(Bell,new RoutedEventArgs());};
        try
        {
            if(File.Exists(BudgetFile)) budget=JsonSerializer.Deserialize<Budget>(File.ReadAllText(BudgetFile))??new();
            if(budget.LimitGiB is <0 or >1000000) {budget=new();throw new InvalidDataException("Invalid alert amount.");}
        }
        catch(Exception ex){budgetError=ex.Message;}
        Limit.Text=budget.LimitGiB.ToString(CultureInfo.CurrentCulture);
        StartCapture();
        ReadFirewall();
        UpdateBudget();
        Refresh();
        timer.Tick+=(_,_)=>Tick();
        timer.Start();
        Devices.Pulse();
    }

    void Tick()
    {
        if(show?.WaitOne(0)==true) Reveal();
        if(closed) return;
        ticks++;
        if(ticks%3600==1) ScheduledCheck();
        lastTick=DateTime.UtcNow;
        var elapsed=clock.Elapsed.TotalSeconds;
        clock.Restart();
        var interval=ledger.TakeInterval();
        meter.Record(lastTick,interval,elapsed);
        ProcessFlows(interval,elapsed);
        foreach(var item in alerts.Evaluate(DateTimeOffset.Now,interval,capture?.Connections.Drain()??new(StringComparer.OrdinalIgnoreCase),profiles.Resolve)) AddAlert(item);
        alerts.Flush();
        PushAlerts();
        if(ticks%30==0) Save();
        if(ticks%5==0) UpdateBudget();
        if(ticks%10==0) Devices.Pulse();
        if(tray!=null)
        {
            var rate=meter.Latest!.Rate(Scope.All);
            tray.Text=Recording?$"Network Ledger\n↓ {Usage.Size(rate.Down)}/s   ↑ {Usage.Size(rate.Up)}/s":"Network Ledger · Not recording";
        }
        if(IsVisible && WindowState!=WindowState.Minimized)
        {
            if((Home || Apps || SpeedPageOpen || FlowNav.IsChecked==true) || ticks%5==0) Refresh();
            else {UpdateStatus();UpdateWidgets();}
        }
        else UpdateWidgets();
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
        if(viewError!=null) parts.Add(viewError);
        if(flowBook.Error!=null) parts.Add("Connections: "+flowBook.Error);
        if(bandwidth.LoadError!=null) parts.Add("Traffic rules: "+bandwidth.LoadError);
        if(bandwidth.Quotas.Error!=null) parts.Add("Quota storage: "+bandwidth.Quotas.Error);
        if(!SpeedPageOpen && bandwidth.Limits.Any(c=>bandwidth.State(c.Path).StartsWith("Unavailable")))
            parts.Add("A traffic rule is unavailable. Check Traffic rules.");
        if(dateError!=null) parts.Add(dateError);
        Warning.Visibility=ShowIf(parts.Count!=0);
        WarningText.Text=string.Join("   •   ",parts);
        Status.Text=Recording?"Recording":error!=null?"Stopped":"Paused";
        Dot.Fill=Recording?Brushes.SeaGreen:Brushes.DarkOrange;
        EventCount.Text=Recording?$"{capture!.Events:N0} events":"Not recording";
        PauseGlyph.Text=Recording?"\uE769":"\uE768";
        PauseButton.ToolTip=ToggleButton.Content=Recording?"Pause monitoring":"Resume monitoring";
        ChooseButton.IsEnabled=Available;
    }

    void StartCapture()
    {
        try { clock.Restart(); capture=new Capture(ledger); captureError=null; }
        catch(Exception ex){capture=null;captureError=ex.Message;}
    }
    void Toggle(object sender,RoutedEventArgs e)=>ToggleCapture();
    void ToggleCapture()
    {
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
        if(capture==null) return;
        try{capture.Dispose();} catch(Exception ex){captureError=ex.Message;}
        capture=null;
        Save();
    }

    int firewallRevision;
    bool readingRules;
    async void RefreshFirewallAsync()
    {
        if(readingRules || firewall==null) return;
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
        if(Rules || Apps || Home) Refresh();
    }
    void ReadFirewall()
    {
        firewallRevision++;
        try
        {
            firewall??=new Firewall();
            blocked=firewall.Read();
            firewallError=null;
            profileWarning=firewall.SomeActiveProfileDisabled()?"A firewall profile is off. Block rules may not apply.":null;
        }
        catch(Exception ex){firewallError=ex.Message;}
    }
    void RefreshRules(object sender,RoutedEventArgs e)
    {
        if(firewall!=null) RefreshFirewallAsync();
        else {ReadFirewall();Refresh();}
    }
    void Choose(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFileDialog{Filter="Windows programs (*.exe)|*.exe",CheckFileExists=true,DereferenceLinks=true};
        if(dialog.ShowDialog(this)==true) ApplyBlock(dialog.FileName,true);
    }
    void ChangeRule(object sender,RoutedEventArgs e)
    {
        var item=((AppRow)((Button)sender).DataContext).Item;
        ApplyBlock(item.Key,item.Rules==0);
    }
    void ApplyBlock(string path,bool block)
    {
        if(!Available) return;
        string prompt=block?"Block incoming and outgoing traffic for this program? This affects local and internet connections and stays in effect until you unblock it.":"Remove the Network Ledger block rules for this program?";
        if(!Confirm(prompt+"\n\n"+path,block?"Block program":"Unblock program")) return;
        Try(()=>{if(block) firewall!.Block(path);else firewall!.Unblock(path);});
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
        if(!decimal.TryParse(Limit.Text,NumberStyles.AllowDecimalPoint,CultureInfo.CurrentCulture,out var limit) || limit is <0 or >1000000)
        {ShowError("Use a number between 0 and 1,000,000 GiB.");return;}
        if(WriteBudget(limit==budget.LimitGiB?budget:new Budget(limit)))
            LimitStatus.Text=limit==0?"Alerts off":"Alert saved";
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
        BudgetCard.Visibility=ShowIf(budget.LimitGiB>0);
        if(budget.LimitGiB<=0) return;
        var today=DateOnly.FromDateTime(DateTime.Today);
        var (from,to)=Statistics.Dates(Period.Month,today);
        long used;
        try{used=ledger.Days(from,to).Values.Sum(c=>Traffic.From(c,Scope.External).Total);}
        catch(Exception ex){historyError=ex.Message;return;}
        BudgetText.Text=$"{Usage.Size(used)} of {budget.LimitGiB} GiB";
        BudgetBar.Value=Math.Min(100,100d*used/(double)budget.Bytes);
        BudgetBar.Foreground=used>=budget.Bytes?Brushes.DarkOrange:Brushes.DodgerBlue;
        if(budget.Due(used,today) && WriteBudget(budget with{LastAlert=Budget.Month(today)}))
        {
            var notice=new Alert(DateTimeOffset.Now,AlertKind.Usage,"Monthly usage alert",$"External traffic has reached {Usage.Size(used)} this month.");
            RecordNotice(notice);Notify(notice,"");
        }
    }

    void UpdateStartup()
    {
        try{StartAtLogin.IsChecked=Startup.Present(); StartAtLogin.IsEnabled=true;}
        catch{StartAtLogin.IsEnabled=false;}
    }
    void ToggleStartup(object sender,RoutedEventArgs e)
    {
        bool enable=StartAtLogin.IsChecked==true;
        try
        {
            if(enable)
            {
                var trusted=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Network Ledger");
                if(!string.Equals(Path.GetFullPath(AppContext.BaseDirectory).TrimEnd('\\'),trusted,StringComparison.OrdinalIgnoreCase))
                {ShowError(@"Place the complete app folder in C:\Program Files\Network Ledger and launch it there to enable startup.");return;}
                if(!Confirm("Start Network Ledger with administrator access whenever you sign in? The tray icon stays visible.","Start at sign-in")) return;
            }
            Try(()=>Startup.Change(enable));
        }
        finally{UpdateStartup();}
    }
    void OpenFolder(object sender,RoutedEventArgs e)=>Try(()=>Process.Start(new ProcessStartInfo(ledger.DirectoryPath){UseShellExecute=true}));
    void Save(){flowBook.Save();bandwidth.Quotas.Save();try{ledger.Save();saveError=null;}catch(Exception ex){saveError=ex.Message;}}
    void Try(Action act){try{act();}catch(Exception ex){ShowError(ex.Message);}}
    void ShowError(string text)=>MessageBox.Show(text,"Network Ledger",MessageBoxButton.OK,MessageBoxImage.Warning);
    bool Confirm(string text,string title)=>MessageBox.Show(text,title,MessageBoxButton.YesNo,MessageBoxImage.Warning,MessageBoxResult.No)==MessageBoxResult.Yes;
    void Reveal(){Show();if(WindowState==WindowState.Minimized) WindowState=WindowState.Normal;Activate();Refresh();}
    void QuitClick(object sender,RoutedEventArgs e)=>Quit();
    void Quit()
    {
        if(!Confirm("Stop recording and traffic rules until the next launch? Firewall blocks stay in place until you unblock them.","Quit Network Ledger")) return;
        exiting=true;
        Shutdown();
        if(saveError!=null) ShowError("Pending activity could not be saved: "+saveError);
        Application.Current.Shutdown();
    }
    public void Shutdown()
    {
        if(closed) return;
        FlushTint();
        closed=true;timer.Stop();Graph.Stop();Devices.Stop();profiles.Dispose();bandwidth.Dispose();StopCapture();Save();alerts.Flush();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged-=ThemeChanged;
        lifetime.Cancel();FlowGraph.Stop();management?.Close();
        foreach(var widget in widgets.Values.ToArray()) widget.Window.Close();
        if(tray!=null){tray.Visible=false;tray.Icon?.Dispose();tray.ContextMenuStrip?.Dispose();tray.Dispose();}
    }
}



