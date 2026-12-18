using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Diagnostics;

namespace NetworkLedger;

partial class Dashboard : Window
{
    readonly Ledger ledger;
    readonly Meter meter = new();
    readonly DispatcherTimer timer = new(){Interval=TimeSpan.FromSeconds(1)};
    readonly Stopwatch clock = new();
    readonly ObservableCollection<AppRow> rows = new();
    readonly Dictionary<string,Task<ImageSource?>> icons=new(StringComparer.OrdinalIgnoreCase);
    readonly SemaphoreSlim iconWorkers=new(2);
    (Ranking Sort,bool Descending)? shownSort;
    (bool Narrow,bool Small,bool Compact,bool Rules)? fitted;
    FirewallBlocks blocked = new();
    List<Entry> displayed = new();
    static readonly int[] countryIntervals=[0,7,30],retentionDays=[0,30,90,180,365];
    SortedDictionary<DateOnly,Traffic> history = new();
    SortedDictionary<DateTime,Traffic> historyHourly = new();
    string[] adapterNames = [];
    Ranking sort = Ranking.Total;
    bool descending=true,ready,closed,exiting;
    int liveIndex,historyIndex,ticks;
    string? focusApp;
    string? historyError,dateError;
    DateTime lastTick=DateTime.UtcNow;
    Scope Scope => (Scope)ScopeBox.SelectedIndex;
    string? SelectedAdapter => AdapterFilter.SelectedIndex>0 && AdapterFilter.SelectedIndex<=adapterNames.Length ? adapterNames[AdapterFilter.SelectedIndex-1] : null;
    bool Home => HomeNav.IsChecked==true;
    bool Apps => AppsNav.IsChecked==true;
    bool History => HistoryNav.IsChecked==true;
    bool Rules => RulesNav.IsChecked==true;
    bool Settings => SettingsNav.IsChecked==true;
    bool UsagePage => Home || Apps || Rules || History;
    static Visibility ShowIf(bool value)=>value?Visibility.Visible:Visibility.Collapsed;

    internal Dashboard(Ledger ledger)
    {
        this.ledger=ledger;
        bandwidth=new Bandwidth(ledger.DirectoryPath,ledger);
        bandwidth.NetworkState=()=>profiles.ActiveNetworkState();
        InitializeComponent();
        McpClient.SelectionChanged+=(_,_)=>UpdateMcpConfig();
        InitializeView();
        InitializeCustomization();
        InitializeUpdates();
        InitializeFirewallControls();
        InitializeCapControls();
        AppVersionText.Text="Network Ledger  "+Releases.Current;
        alerts=new NetworkAlerts(ledger.DirectoryPath,[]);
        InitializeNotifications();
        InitializeFlows();
        InitializeActivity();
        PreviewKeyDown+=DashboardKeyDown;
        SourceInitialized+=(_,_)=>UpdateBackdrop();
        Microsoft.Win32.SystemEvents.UserPreferenceChanged+=ThemeChanged;
        Width=Math.Min(Width,SystemParameters.WorkArea.Width-20);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height-20);
        RangeBox.ItemsSource=new[]{"Today","Last 7 days","This month","Last month","Last 30 days","Last 90 days","Last 180 days","Last 365 days","All recorded","Custom dates"};
        ScopeBox.ItemsSource=new[]{"All traffic","External only","Local only"};
        UnitChoice.ItemsSource=new[]{"Binary bytes (KiB, MiB, GiB)","Decimal bytes (KB, MB, GB)","Bit rates (Kbps, Mbps, Gbps)"};
        UnitChoice.SelectedIndex=view.Units;
        CountryFrequency.ItemsSource=new[]{"Disabled","Weekly","Monthly"};
        CountryFrequency.SelectedIndex=Math.Max(0,Array.IndexOf(countryIntervals,view.CountryUpdateDays));
        RetentionChoice.ItemsSource=new[]{"Keep forever","30 days","90 days","180 days","365 days"};
        RetentionChoice.SelectedIndex=Math.Max(0,Array.IndexOf(retentionDays,view.HistoryRetentionDays));
        HealthToggle.IsChecked=view.HealthEnabled;
        HealthTargetBox.Text=view.HealthTarget;
        RangeBox.SelectedIndex=4;
        ScopeBox.SelectedIndex=view.Scope;
        DateEnd.SelectedDate=DateTime.Today;
        DateStart.SelectedDate=DateTime.Today.AddDays(-29);
        Programs.ItemsSource=rows;
        SizeChanged+=(_,_)=>Fit();
        IsVisibleChanged+=(_,_)=>SyncLatencyMonitor();
        StateChanged+=(_,_)=>SyncLatencyMonitor();
        Closing+=(_,e)=>
        {
            if(!exiting && !closed)
            {
                e.Cancel=true;
                if(view.MinimizeToTray) { Hide(); SyncLatencyMonitor(); }
                else Quit();
            }
        };
        Devices.OpenNearbyDiagnostics=(ip,label)=>
        {
            ToolsNav.IsChecked=true;
            ToolsPaneView.OnActivated();
            ToolsPaneView.OpenNearbyForDevice(ip,label);
        };
        ToolsPaneView.KnownDevices=()=>Devices.KnownClientsSnapshot();
        ToolsPaneView.CheckLedgerRules=DescribeLedgerRulesForPeer;
        profiles.NetworkChanged+=()=>Dispatcher.BeginInvoke(()=>ToolsPaneView.StopTransfers());
        ready=true;
        HomeNav.IsChecked=true;
    }

    IReadOnlyList<string> DescribeLedgerRulesForPeer(string ip,int port)
    {
        var hits=new List<string>();
        static bool Matches(string? values,string value)=>string.IsNullOrWhiteSpace(values) ||
            values=="*" || values.Split(',',StringSplitOptions.TrimEntries).Contains(value);
        try
        {
            var eps=firewall!=null?firewall.ReadEndpointRules():endpointRules;
            string portText=port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach(var ep in eps)
            {
                if(Matches(ep.RemoteAddress,ip) && Matches(ep.RemotePort,portText) &&
                   (string.IsNullOrWhiteSpace(ep.RemotePort) || port>0 && ep.Protocol!="UDP")) hits.Add($"Endpoint block: {ep.TargetSummary}");
            }
        }
        catch{}
        foreach(var rule in access)
        {
            if(rule.Block && rule.Scope is AccessScope.Lan or AccessScope.All && rule.IsActiveAt(DateTime.Now))
                hits.Add($"App {rule.ScopeName} block: {Path.GetFileName(rule.Path)} ({rule.Target})");
        }
        foreach(var cap in bandwidth.Limits)
        {
            if(!cap.Enabled) continue;
            if(Matches(cap.Address,ip) && (cap.RemotePort==0 || cap.RemotePort==port)) hits.Add($"Traffic rule on {cap.Name}: Down {cap.Describe(false)}, Up {cap.Describe(true)}");
        }
        return hits.Distinct().Take(8).ToList();
    }

    void ThemeChanged(object sender,Microsoft.Win32.UserPreferenceChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(()=>
        {
            if(!closed && (view.SystemTheme || e.Category==Microsoft.Win32.UserPreferenceCategory.Accessibility)) ApplyTheme();
        });
    }

    void Fit()
    {
        bool narrow=Home && (SideSplit.Visibility==Visibility.Visible || TablePanel.ActualWidth is >0 and <740);
        bool small=ActualWidth<1110 || narrow || TablePanel.ActualWidth<880;
        Graph.Height=Home?double.NaN:Math.Clamp(ActualHeight-700-(CustomDates.IsVisible?48:0)-(Warning.IsVisible?44:0)-(HealthStrip.IsVisible?38:0),80,206);
        bool compact=Home && TablePanel.ActualWidth<465;
        ViewAllLabel.Visibility=ShowIf(!compact);
        TableTitle.FontSize=compact?15:18;
        if(fitted==(narrow,small,compact,Rules)) return;
        fitted=(narrow,small,compact,Rules);
        Programs.Columns[3].Visibility=ShowIf(!Rules);
        Programs.Columns[4].Visibility=ShowIf(!Rules && !compact);
        Programs.Columns[6].Visibility=ShowIf(!narrow);
        Programs.Columns[7].Visibility=ShowIf(Rules);
        Programs.Columns[1].Visibility=Programs.Columns[2].Visibility=ShowIf(!Rules && !narrow);
        ApplyVisibility(Programs);
        Programs.FontSize=small?12:14;
        Programs.Columns[0].MinWidth=small?120:143;
        Programs.Columns[3].Width=small?104:115;
        Programs.Columns[4].Width=small?99:116;
        Programs.Columns[6].Width=110;
        Programs.Columns[1].Width=small?96:116;
        Programs.Columns[2].Width=small?86:108;
        Programs.Columns[5].Width=120;
    }

    void Navigate(object sender,RoutedEventArgs e)
    {
        if(!ready) return;
        ready=false;
        HideInspector();
        Programs.SelectedItem=RuleApps.SelectedItem=null;
        bool toolsOpen=ToolsNav.IsChecked==true;
        PageTitle.Text=(string)((RadioButton)sender).Content;
        AlertPage.Visibility=ShowIf(AlertNav.IsChecked==true);
        FlowPage.Visibility=ShowIf(FlowNav.IsChecked==true);
        ActivityPaneView.Visibility=ShowIf(ActivityNav.IsChecked==true);
        if(!toolsOpen && ToolsPaneView.Visibility==Visibility.Visible) ToolsPaneView.StopTransfers();
        ToolsPaneView.Visibility=ShowIf(toolsOpen);
        if(AlertNav.IsChecked==true) ShowNoticeOptions(false);
        FreezeButton.Visibility=ShowIf(Home);
        OverlayBox.Visibility=ShowIf(Home);
        AdapterFilter.Visibility=ShowIf(History);
        if(!Home) ResumeChart();
        if(!History) focusApp=null;
        if(Home || Rules){sort=Rules?Ranking.App:Ranking.Total;descending=!Rules;}
        Search.Clear();
        ActiveOnly.IsChecked=false;
        Filters.Visibility=ShowIf(UsagePage || FlowNav.IsChecked==true || ActivityNav.IsChecked==true);
        Devices.Visibility=ShowIf(DevicesNav.IsChecked==true);
        RangeBox.Visibility=ShowIf(!Rules && FlowNav.IsChecked!=true && ActivityNav.IsChecked!=true);
        Scopes.Visibility=ShowIf(!Rules);
        Preferences.Visibility=ShowIf(Settings);
        SpeedPage.Visibility=ShowIf(SpeedPageOpen);
        CapEditor.Visibility=Visibility.Collapsed;
        ChartPanel.Visibility=Cards.Visibility=ShowIf(Home || History);
        Tools.Visibility=ShowIf(Apps || Rules);
        ActiveOnly.Visibility=ShowIf(Apps);
        RefreshButton.Visibility=ShowIf(Rules);
        FirewallTabs.Visibility=ShowIf(Rules);
        TablePanel.Visibility=ShowIf(UsagePage);
        Programs.Visibility=ShowIf(!History && (!Rules || firewallTab==0));
        EndpointPanel.Visibility=ShowIf(Rules && firewallTab==1);
        SystemRulesGrid.Visibility=ShowIf(Rules && firewallTab==2);
        DatesGrid.Visibility=ShowIf(History);
        ViewAll.Visibility=ShowIf(Home);
        if(ChartRange.Items.Count!=(History?3:5))
            ChartRange.ItemsSource=History?new[]{"Daily","Monthly","Hourly"}:new[]{"Last minute","Last 5 min","Last 15 min","Last hour","Last 24 hours"};
        ChartRange.SelectedIndex=History?historyIndex:liveIndex;
        ChartTitle.Text=History?"Usage history":"Live traffic";
        DatesGrid.Tag=null;
        if(History) { RefreshAdapters(); UpdateAdapterFilterState(); }
        if(!Rules && systemRules.Count>0) { systemRules=[]; SystemRulesGrid.ItemsSource=null; }
        if(FlowNav.IsChecked!=true && listeningPorts.Count>0) { listeningPorts=[]; ListeningTable.ItemsSource=null; }
        if(SpeedPageOpen) RefreshFirewallAsync();
        if(Rules)
        {
            if(firewallTab==1) RefreshEndpointRules();
            else if(firewallTab==2) RefreshSystemRulesAsync();
            else RefreshFirewallAsync();
        }
        if(FlowNav.IsChecked==true && showingPorts) RefreshListeningPorts();
        if(Settings) { UpdateStartup(); UpdateServiceStatus(); }
        AiPage.Visibility=ShowIf(AiNav.IsChecked==true);
        if(AiPage.Visibility==Visibility.Visible) RefreshMcp();
        if(DevicesNav.IsChecked==true) _=Devices.RefreshNetwork();
        if(toolsOpen) ToolsPaneView.OnActivated();
        ready=true;
        ArrangeBoard();
        Refresh();
    }

    void UpdateAdapterFilterState()
    {
        AdapterFilter.IsEnabled=History;
        AdapterFilter.ToolTip="Filter Daily, Monthly, and Hourly history by network adapter";
    }

    void RefreshAdapters()
    {
        if(AdapterFilter.IsDropDownOpen) return;
        string? current=SelectedAdapter;
        try { adapterNames=ledger.Adapters(DateOnly.MinValue,DateOnly.MaxValue); }
        catch { adapterNames=[]; }
        var items=new List<string>{"All adapters"};
        items.AddRange(adapterNames);
        AdapterFilter.ItemsSource=items;
        int idx=current==null?0:Array.FindIndex(adapterNames,a=>string.Equals(a,current,StringComparison.OrdinalIgnoreCase))+1;
        AdapterFilter.SelectedIndex=idx>=0?idx:0;
    }

    (DateOnly From,DateOnly To) Range()
    {
        var period=(Period)RangeBox.SelectedIndex;
        if(period==Period.Custom && (!DateStart.SelectedDate.HasValue || !DateEnd.SelectedDate.HasValue))
            throw new ArgumentException("Choose both dates.");
        return Statistics.Dates(period,DateOnly.FromDateTime(DateTime.Today),
            DateOnly.FromDateTime(DateStart.SelectedDate??DateTime.Today),DateOnly.FromDateTime(DateEnd.SelectedDate??DateTime.Today));
    }

    void FilterChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready) return;
        if(sender==ScopeBox){view.Scope=ScopeBox.SelectedIndex;UpdateScopeButtons();SaveView();}
        if(historyIndex!=2) historyIndex=RangeBox.SelectedIndex is 5 or 6 or 7 or 8?1:0;
        if(History) { ChartRange.SelectedIndex=historyIndex; UpdateAdapterFilterState(); }
        Refresh();
    }
    void AdapterFilterChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready) return;
        DatesGrid.Tag=null;
        Refresh();
    }
    void CustomChanged(object sender,SelectionChangedEventArgs e)=>Refresh();
    void ChartChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || ChartRange.SelectedIndex<0) return;
        if(History) { historyIndex=ChartRange.SelectedIndex; UpdateAdapterFilterState(); }
        else liveIndex=ChartRange.SelectedIndex;
        Refresh();
    }
    void UnitChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || UnitChoice.SelectedIndex<0) return;
        view.Units=UnitChoice.SelectedIndex;
        Usage.Units=(UnitMode)view.Units;
        SaveView();
        DatesGrid.Tag=null;
        shownChart=null;
        foreach(var r in rows) r.ThemeChanged();
        budgetDirty=true;
        UpdateBudget();
        Refresh();
    }
    void OpenHealthSettings(object sender,RoutedEventArgs e)=>SettingsNav.IsChecked=true;
    void HealthToggleChanged(object sender,RoutedEventArgs e)
    {
        view.HealthEnabled=HealthToggle.IsChecked==true;
        SyncLatencyMonitor();
        SaveView();
        UpdateHealthStrip();
    }
    void HealthTargetApply(object sender,RoutedEventArgs e)
    {
        if(!HealthRunner.ValidTarget(HealthTargetBox.Text))
        {
            ShowError("Enter a valid hostname or IPv4/IPv6 address.");
            return;
        }
        view.HealthTarget=HealthTargetBox.Text.Trim();
        healthRunner.UpdateTarget(view.HealthTarget);
        SaveView();
        UpdateHealthStrip();
    }
    void CountryFrequencyChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || CountryFrequency.SelectedIndex<0) return;
        view.CountryUpdateDays=countryIntervals[CountryFrequency.SelectedIndex];
        SaveView();
    }
    void RetentionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || RetentionChoice.SelectedIndex<0) return;
        int next=retentionDays[RetentionChoice.SelectedIndex];
        if(next>0 && next!=view.HistoryRetentionDays && !Confirm($"Automatically prune daily history files older than {next} days?","History retention"))
        {
            ready=false;
            RetentionChoice.SelectedIndex=Math.Max(0,Array.IndexOf(retentionDays,view.HistoryRetentionDays));
            ready=true;
            return;
        }
        view.HistoryRetentionDays=next;
        SaveView();
        if(next>0)
        {
            Try(()=>ledger.Prune(next,DateOnly.FromDateTime(DateTime.Today)));
            Refresh();
        }
    }
    void ExportBackupClick(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.SaveFileDialog{FileName=$"NetworkLedger-Backup-{DateTime.Today:yyyy-MM-dd}.zip",Filter="ZIP archive (*.zip)|*.zip"};
        if(dialog.ShowDialog(this)!=true) return;
        bool includeHistory=Confirm("Include daily traffic history files in this backup archive? Choosing No backs up settings, rules, and known networks only.","Export backup");
        Try(()=>
        {
            Save();
            BackupArchive.Export(ledger.DirectoryPath,dialog.FileName,includeHistory);
            Feedback.Show($"Backup saved to {Path.GetFileName(dialog.FileName)}.",false);
        });
    }
    void ImportBackupClick(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFileDialog{Filter="ZIP archive (*.zip)|*.zip",CheckFileExists=true};
        if(dialog.ShowDialog(this)!=true) return;
        if(!Confirm("Restore settings and history from this ZIP archive? Existing files with the same name will be overwritten.","Import backup")) return;
        Try(()=>
        {
            int count=BackupArchive.Import(dialog.FileName,ledger.DirectoryPath);
            Feedback.Show($"Imported {count} files from backup. Restart Network Ledger if all settings changed.",false);
        });
    }
    void SearchChanged(object sender,TextChangedEventArgs e)=>Refresh();
    void ResetSearch(object sender,RoutedEventArgs e)=>Search.Clear();
    void RefreshClick(object sender,RoutedEventArgs e)=>Refresh();
    void OpenApps(object sender,RoutedEventArgs e)=>AppsNav.IsChecked=true;
    void AppHistory(object sender,RoutedEventArgs e)
    {
        focusApp=((AppRow)((Button)sender).DataContext).Item.Key;
        HistoryNav.IsChecked=true;
    }
    void AllHistory(object sender,RoutedEventArgs e){focusApp=null; Refresh();}
    void Sort(object sender,DataGridSortingEventArgs e)
    {
        e.Handled=true;
        var key=Enum.Parse<Ranking>(e.Column.SortMemberPath);
        descending=key==sort?!descending:key!=Ranking.App;
        sort=key;
        Refresh();
    }

    void Refresh()
    {
        if(!ready || closed) return;
        CustomDates.Visibility=ShowIf(!Rules && UsagePage && RangeBox.SelectedIndex==(int)Period.Custom);
        Placeholder.Visibility=ShowIf(Search.Text.Length==0);
        ClearSearch.Visibility=ShowIf(Search.Text.Length!=0);
        ResetHistory.Visibility=ShowIf(History && focusApp!=null);
        Programs.Visibility=ShowIf(!History && (!Rules || firewallTab==0));
        EndpointPanel.Visibility=ShowIf(Rules && firewallTab==1);
        SystemRulesGrid.Visibility=ShowIf(Rules && firewallTab==2);
        dateError=null;
        if(SpeedPageOpen){UpdateCaps();UpdateRuleApps();}
        if(FlowNav.IsChecked==true) ShowFlows();
        if(ActivityNav.IsChecked==true) ShowActivity();
        (DateOnly From,DateOnly To) range=default;
        if(!Rules && UsagePage)
        {
            try { range=Range(); }
            catch(ArgumentException ex){ dateError=ex.Message; }
        }
        ExportButton.IsEnabled=dateError==null;
        Board.Visibility=ShowIf(UsagePage && dateError==null);
        ShowPanels();
        if(UsagePage && dateError==null)
        {
            try
            {
                if(Rules && firewallTab==1) ShowEndpointRules();
                else if(Rules && firewallTab==2) ShowSystemRules();
                else
                {
                    string? adapter=History?SelectedAdapter:null;
                    var data=Rules?new Dictionary<string,Counters>(StringComparer.OrdinalIgnoreCase):ledger.Read(range.From,range.To,adapter);
                    if(Apps && ActiveOnly.IsChecked==true)
                        foreach(var key in meter.ActivePaths) data.TryAdd(key,default);
                    foreach(var key in blocked.Keys) data.TryAdd(key,default);
                    var entries=data.Select(pair=>new Entry(pair.Key,Traffic.From(pair.Value,Scope),meter.Rate(pair.Key,Scope),blocked.GetValueOrDefault(pair.Key))).ToList();
                    var totals=entries.Where(r=>r.Bytes.Total>0 && (focusApp==null || string.Equals(r.Key,focusApp,StringComparison.OrdinalIgnoreCase))).ToList();
                    var sum=totals.Aggregate(default(Traffic),(total,r)=>total+r.Bytes);
                    TotalValue.Text=Usage.Size(sum.Total);
                    DownValue.Text=Usage.Size(sum.Down);
                    UpValue.Text=Usage.Size(sum.Up);
                    AppCountValue.Text=totals.Count.ToString("N0");
                    if(History) ShowHistory(range.From,range.To,sum,adapter);
                    else ShowPrograms(entries);
                    if(Home)
                    {
                        ShowLive();
                        ShowCardDetails(totals,sum);
                    }
                    if(!Rules) historyError=null;
                }
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {
                historyError=ex.Message;
                ExportButton.IsEnabled=false;
                ChartPanel.Visibility=Cards.Visibility=TablePanel.Visibility=Visibility.Collapsed;
            }
        }
        UpdateStatus();
        Fit();
        UpdateWidgets();
    }

    void ShowHistory(DateOnly from,DateOnly to,Traffic sum,string? adapter)
    {
        Graph.LogScale=view.LogScale;
        string name=focusApp==null?"All apps":Usage.FileName(focusApp);
        TableTitle.ToolTip=focusApp;
        CurrentDown.Text=Usage.Size(sum.Down);
        CurrentUp.Text=Usage.Size(sum.Up);
        if(historyIndex==2)
        {
            var raw=ledger.Hours(from,to,focusApp,adapter);
            var values=new SortedDictionary<DateTime,Traffic>();
            foreach(var (stamp,cnt) in raw)
            {
                var t=Traffic.From(cnt,Scope);
                if(t.Total>0) values[stamp]=t;
            }
            TableTitle.Text=$"{name}   ·   {values.Count:N0} recorded hour"+(values.Count==1?"":"s");
            Empty.Text=values.Count==0?"No hourly history recorded for this period.":"";
            var cacheKey=(2,adapter??"",Scope,view.Units,focusApp??"");
            if(values.SequenceEqual(historyHourly) && Equals(DatesGrid.Tag,cacheKey)) return;
            historyHourly=values;
            DatesGrid.Tag=cacheKey;
            DatesGrid.ItemsSource=values.Reverse().Select(pair=>new {
                Label=pair.Key.ToString("ddd, dd MMM HH:00"),
                Down=Usage.Size(pair.Value.Down),Up=Usage.Size(pair.Value.Up),Total=Usage.Size(pair.Value.Total),
                Share=sum.Total>0?((double)pair.Value.Total/sum.Total).ToString("P1"):"—"
            }).ToArray();
            Graph.HourlyHistory(historyHourly);
            return;
        }
        var monthly=historyIndex==1;
        var daysValues=Statistics.Trend(ledger.Days(from,to,focusApp,adapter),Scope,monthly);
        TableTitle.Text=$"{name}   ·   {daysValues.Count:N0} recorded "+(monthly?"month":"day")+(daysValues.Count==1?"":"s");
        Empty.Text=daysValues.Count==0?"No history recorded for this period.":"";
        var key=(historyIndex,adapter??"",Scope,view.Units,focusApp??"");
        if(daysValues.SequenceEqual(history) && Equals(DatesGrid.Tag,key)) return;
        history=daysValues;
        DatesGrid.Tag=key;
        DatesGrid.ItemsSource=daysValues.Reverse().Select(pair=>new {
            Label=pair.Key.ToString(monthly?"MMMM yyyy":"ddd, dd MMM yyyy"),
            Down=Usage.Size(pair.Value.Down),Up=Usage.Size(pair.Value.Up),Total=Usage.Size(pair.Value.Total),
            Share=sum.Total>0?((double)pair.Value.Total/sum.Total).ToString("P1"):"—"
        }).ToArray();
        Graph.History(history,monthly);
    }

    void ShowPrograms(List<Entry> entries)
    {
        var active=Apps && ActiveOnly.IsChecked==true;
        displayed=Statistics.Rank(entries,sort,descending,Search.Text,active,Rules);
        var total=displayed.Sum(r=>r.Bytes.Total);
        TableTitle.ToolTip=null;
        TableTitle.Text=Rules?$"Managed blocks  ·  {displayed.Count:N0}":Home?"Top applications":$"{displayed.Count:N0} applications   ·   {Usage.Size(total)} shown";
        Empty.Text=displayed.Count!=0?"":Rules && Search.Text.Length==0?"No programs blocked by Network Ledger.":
            active || Search.Text.Length>0?"No matches. Clear the search or turn off Active only.":"No usage yet. Try a longer period or open a website while monitoring runs.";
        if(shownSort!=(sort,descending))
        {
            shownSort=(sort,descending);
            foreach(var col in Programs.Columns)
            {
                col.SortDirection=null;
                if(col.Header is string text && text.Length>0)
                    col.Header=text.TrimEnd(' ','↓','↑')+(col.SortMemberPath==sort.ToString()?(descending?" ↓":" ↑"):"");
            }
        }
        updatingRows=true;
        try
        {
            var selected=(Programs.SelectedItem as AppRow)?.Key;
            Dictionary<string,AppRow>? prior=null;
            if(rows.Count>displayed.Count) prior=rows.ToDictionary(r=>r.Key,StringComparer.OrdinalIgnoreCase);
            while(rows.Count>displayed.Count) rows.RemoveAt(rows.Count-1);
            var limits=bandwidth.Limits;
            var byPath=limits.Count==0?null:limits.DistinctBy(c=>c.Path,StringComparer.OrdinalIgnoreCase).ToDictionary(c=>c.Path,StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<displayed.Count;i++)
            {
                var item=displayed[i];
                var cap=byPath?.GetValueOrDefault(item.Key);
                double fraction=total>0?Math.Round((double)item.Bytes.Total/total,3):0;
                var row=i<rows.Count?rows[i]:null;
                if(row==null || !string.Equals(row.Key,item.Key,StringComparison.OrdinalIgnoreCase))
                {
                    if(row!=null) prior??=rows.ToDictionary(r=>r.Key,StringComparer.OrdinalIgnoreCase);
                    row=prior?.GetValueOrDefault(item.Key)??new AppRow(this,item);
                    if(i==rows.Count) rows.Add(row); else rows[i]=row;
                }
                row.Update(item,fraction,Available,Rules,cap);
            }
            if(selected!=null && (Programs.SelectedItem as AppRow)?.Key!=selected)
                Programs.SelectedItem=rows.FirstOrDefault(row=>string.Equals(row.Key,selected,StringComparison.OrdinalIgnoreCase));
        }
        finally { updatingRows=false; }
    }

    Task<ImageSource?> AppIcon(string path)
    {
        if(icons.TryGetValue(path,out var cached)) return cached;
        if(icons.Count>=512) icons.Remove(icons.Keys.First());
        return icons[path]=LoadIcon(path);
    }
    async Task<ImageSource?> LoadIcon(string path)
    {
        await iconWorkers.WaitAsync(lifetime.Token).ConfigureAwait(false);
        try{return await Task.Run(()=>ExtractIcon(path),lifetime.Token).ConfigureAwait(false);}
        finally{iconWorkers.Release();}
    }
    static ImageSource? ExtractIcon(string path)
    {
        if(!Usage.LooksLikeExe(path)) return null;
        ImageSource? icon=null;
        try
        {
            if(new DriveInfo(path[..1]).DriveType==DriveType.Fixed && File.Exists(path))
            {
                using var fileIcon=System.Drawing.Icon.ExtractAssociatedIcon(path);
                if(fileIcon!=null)
                {
                    icon=Imaging.CreateBitmapSourceFromHIcon(fileIcon.Handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
                    icon.Freeze();
                }
            }
        }
        catch(Exception ex) when(ex is ArgumentException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException) {}
        return icon;
    }

    sealed partial class AppRow(Dashboard owner,Entry initial):INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;
        public Entry Item {get;private set;}=initial;
        double Fraction;
        bool Available,ShowPath,requested;
        Cap? Limit;
        ImageSource? icon;
        public ImageSource? Icon
        {
            get
            {
                if(!requested){requested=true;RequestIcon();}
                return icon;
            }
        }
        async void RequestIcon()
        {
            try
            {
                icon=await owner.AppIcon(Key);
                if(icon!=null && !owner.closed){Changed(nameof(Icon));Changed(nameof(Fallback));}
            }
            catch(OperationCanceledException){}
            catch(Exception ex){Debug.WriteLine(ex.Message);}
        }
        void Changed(string property)=>PropertyChanged?.Invoke(this,new(property));
        public void ThemeChanged()
        {
            Changed(nameof(QuickInk));Changed(nameof(StateInk));Changed(nameof(StateBrush));Changed(nameof(ActionInk));Changed(nameof(CapInk));
            Changed(nameof(Down));Changed(nameof(Up));Changed(nameof(Total));Changed(nameof(Speed));
        }
        public void Update(Entry item,double fraction,bool available,bool showPath,Cap? limit)
        {
            var old=Item;
            var saved=owner.accessIndex.GetValueOrDefault(item.Key);
            var dates=owner.blocked.Times.GetValueOrDefault(item.Key);
            bool state=dates!=firewallTimes || Saved!=saved || old.Rules!=item.Rules || Available!=available || ShowPath!=showPath || Limit!=limit;
            bool share=Fraction!=fraction;
            firewallTimes=dates;
            Saved=saved;Item=item;Fraction=fraction;Available=available;ShowPath=showPath;Limit=limit;
            if(state){Changed("");return;}
            if(old.Bytes.Down!=item.Bytes.Down) Changed(nameof(Down));
            if(old.Bytes.Up!=item.Bytes.Up) Changed(nameof(Up));
            if(old.Bytes.Total!=item.Bytes.Total) Changed(nameof(Total));
            if(old.Rate.Total!=item.Rate.Total) Changed(nameof(Speed));
            if(share){Changed(nameof(Bar));Changed(nameof(Share));}
        }
        public Visibility PathVisible=>ShowIf(ShowPath);
        public Visibility Fallback=>ShowIf(Icon==null);
        public string Name=>Item.Name;
        public string Key=>Item.Key;
        public string Down=>Usage.Size(Item.Bytes.Down);
        public string Up=>Usage.Size(Item.Bytes.Up);
        public string Total=>Usage.Size(Item.Bytes.Total);
        public string Speed=>Usage.Rate(Item.Rate.Total);
        public double Bar=>86d*Fraction;
        public string Share=>Fraction.ToString("P1")+" of displayed usage";
        bool Blocked=>Item.Rules!=0;
        RuleTimes firewallTimes;
        public string FirewallDates=>Blocked?firewallTimes.Display:"";
        string BlockDates=>Blocked?"\n"+FirewallDates:"";
        bool Directional=>Limit is {BlockDownload:true} or {BlockUpload:true};
        public string State=>!Available?"Unknown":Blocked || !Directional?Item.State:
            Limit!.BlockDownload && Limit.BlockUpload?"↓ ↑ rule":Limit.BlockDownload?"↓ rule":"↑ rule";
        public string StateTip=>!Available?"Firewall status unavailable":!Blocked && Directional?CapTip+" · See Traffic rules for current status":Item.Rules switch {
            3=>"Network Ledger inbound and outbound rules are set"+BlockDates,1=>"Inbound rule only"+BlockDates,2=>"Outbound rule only"+BlockDates,_=>"No Network Ledger block rules"};
        public Brush StateInk=>Appearance.Brush(Blocked || Directional?"BadInk":"Muted");
        public Brush StateBrush=>Appearance.Brush(Blocked || Directional?"BadFill":"TableHead");
        public Brush ActionInk=>Appearance.Brush(Blocked?"Green":"BadInk");
        public string ActionIcon=>Blocked?"\uE785":"\uE72E";
        public bool CanLimit=>Usage.LooksLikeExe(Key) && !Firewall.IsProtected(Key);
        public Brush CapInk=>Appearance.Brush(Limit==null?"Muted":Limit.BlockDownload || Limit.BlockUpload?"BadInk":"Green");
        public string CapTip=>!CanLimit?"Protected or unknown executable":Limit==null?"Block or limit uploads and downloads":$"Download {Limit.Describe(false)} · Upload {Limit.Describe(true)}\n{Limit.Times.Display}";
        public bool CanChange=>Available && Usage.LooksLikeExe(Key) && (Blocked || !Firewall.IsProtected(Key));
        public string ActionTip=>!Available?"Firewall unavailable":Blocked?"Remove managed block"+BlockDates:CanChange?"Block network access":"Protected or unknown executable";
    }
}




