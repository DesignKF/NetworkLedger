using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

public partial class ToolsPane : UserControl
{
    readonly ObservableCollection<PingRow> pingRows=new();
    readonly ObservableCollection<TraceHop> traceRows=new();
    readonly Button[] tabButtons;
    readonly Grid[] tabPanels;
    CancellationTokenSource? opCts;
    List<AdapterIpDetail> adapters=[];
    int activeTab;
    bool initialized;
    string? lastPrinterWebHost;

    public ToolsPane()
    {
        InitializeComponent();
        tabButtons=[TabDns,TabIp,TabSharing,TabPrinters,TabPing,TabTrace,TabWhois,TabPortsDns,TabWifi,TabDropRecorder,TabNearby,TabLanSpeed,TabLoadLatency];
        tabPanels=[DnsPanel,IpRepairPanel,SharingPanel,PrinterPanel,PingPanel,TracePanel,WhoisPanel,PortsDnsPanel,WifiPanel,DropRecorderPanel,NearbyPanel,LanSpeedPanel,LoadLatencyPanel];
        PingGrid.ItemsSource=pingRows;
        TraceGrid.ItemsSource=traceRows;
        InitializeWorkflowTabs();
        ApplyTheme();
        SelectTab(0);
    }

    public void OnActivated()
    {
        if(!initialized)
        {
            initialized=true;
            RefreshAdapters();
            if(DnsGrid.ItemsSource==null) LoadDnsPresetTable();
            IpRefreshLog("Ready. Select any repair button above or click Auto-Fix Connectivity.");
        }
        OnWorkflowTabSelected(activeTab);
    }

    public void OpenPingTab(string target)
    {
        SelectTab(4);
        if(NetworkTools.ValidHostOrIp(target)) PingHostBox.Text=target.Trim();
        if(opCts==null) StartPing();
    }

    public void ApplyTheme()
    {
        for(int i=0;i<tabButtons.Length;i++) Dashboard.StylePill(tabButtons[i],i==activeTab);
    }

    public void Stop()
    {
        opCts?.Cancel();
        opCts?.Dispose();
        opCts=null;
        StopWorkflowTabs();
    }

    public void SelectTab(int index)
    {
        if(index<0 || index>=tabPanels.Length) return;
        CancelActive();
        if(activeTab!=index && activeTab is 11 or 12) StopTransfers();
        activeTab=index;
        for(int i=0;i<tabPanels.Length;i++)
            tabPanels[i].Visibility=i==index?Visibility.Visible:Visibility.Collapsed;
        ApplyTheme();
        if(!initialized) return;
        switch(index)
        {
            case 0:
            case 1:
                RefreshAdapters();
                break;
            case 2 when SharingChecksGrid.ItemsSource==null:
                _=ScanSharingAsync();
                break;
            case 3 when PrintersGrid.ItemsSource==null:
                RefreshPrinters();
                break;
            case 8 when WifiSsidText.Text=="—":
                _=RefreshWifiAsync();
                break;
            default:
                OnWorkflowTabSelected(index);
                break;
        }
    }

    void TabClick(object sender,RoutedEventArgs e)=>SelectTab(Convert.ToInt32(((Button)sender).Tag,CultureInfo.InvariantCulture));

    CancellationTokenSource BeginOp()
    {
        CancelActive();
        opCts=new CancellationTokenSource();
        return opCts;
    }

    void CancelActive()
    {
        if(opCts==null) return;
        opCts.Cancel();
        opCts.Dispose();
        opCts=null;
        PingStartBtn.Content="Start Ping";
        TraceStartBtn.Content="Start Traceroute";
    }

    // ---- 0: Custom DNS & Speed Benchmark ----
    void RefreshAdapters()
    {
        try
        {
            var prevName=(DnsAdapterCombo.SelectedItem as AdapterIpDetail)?.Name;
            adapters=NetworkToolsRunner.GetAdapters();
            AdaptersGrid.ItemsSource=adapters;
            var v4Adapters=adapters.Where(a=>a.SupportsIpv4).ToList();
            DnsAdapterCombo.ItemsSource=v4Adapters;
            var match=prevName==null?null:v4Adapters.FirstOrDefault(a=>a.Name==prevName);
            DnsAdapterCombo.SelectedItem=match??v4Adapters.FirstOrDefault(a=>a.Status=="Up")??v4Adapters.FirstOrDefault();
            UpdateDnsAdapterSummary();
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
    }

    List<DnsPreset> BuildDnsPresetList()
    {
        var list=new List<DnsPreset>();
        string? sysDns=NetworkToolsRunner.DefaultSystemDnsIpv4();
        if(!string.IsNullOrWhiteSpace(sysDns) && !NetworkTools.DnsPresets.Any(p=>p.Primary==sysDns))
            list.Add(new("Current / ISP DNS",sysDns,"","Currently active DNS resolver on this PC",true));
        list.AddRange(NetworkTools.DnsPresets);
        return list;
    }

    void LoadDnsPresetTable()
    {
        DnsGrid.ItemsSource=BuildDnsPresetList()
            .Select(p=>new DnsBenchmarkRow(p,null,false,"Not tested",false))
            .ToList();
    }

    void DnsAdapterChanged(object sender,SelectionChangedEventArgs e)=>UpdateDnsAdapterSummary();

    void UpdateDnsAdapterSummary()
    {
        if(DnsAdapterCombo.SelectedItem is AdapterIpDetail ni)
            DnsCurrentSummary.Text=$"{ni.Description} ({ni.Status})  ·  Current DNS: {ni.DnsServers}  ·  DHCP: {ni.DhcpEnabled}";
        else
            DnsCurrentSummary.Text="No IPv4 network adapters detected.";
    }

    async void DnsBenchmarkClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        DnsBenchmarkBtn.IsEnabled=false;
        try
        {
            var presets=BuildDnsPresetList();
            DnsCurrentSummary.Text="Benchmarking DNS response speeds (3 live queries per resolver)…";
            var ranked=await NetworkToolsRunner.BenchmarkDnsAsync(presets,null,cts.Token);
            DnsGrid.ItemsSource=ranked;
            if(ranked.FirstOrDefault(r=>r.IsFastest) is { } best)
                ToolNotice.Show($"Fastest DNS from this location: {best.Name} ({best.Preset.Primary}) at {best.LatencyText}.",false);
            UpdateDnsAdapterSummary();
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{DnsBenchmarkBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    async void DnsApplySelectedClick(object sender,RoutedEventArgs e)
    {
        if(DnsAdapterCombo.SelectedItem is not AdapterIpDetail ni){ToolNotice.Show("Select a network adapter first.");return;}
        if(DnsGrid.SelectedItem is not DnsBenchmarkRow row){ToolNotice.Show("Select a DNS provider from the list.");return;}
        await ApplyDnsInternalAsync(ni.Name,row.Preset.Primary,row.Preset.Secondary);
    }

    async void DnsApplyCustomClick(object sender,RoutedEventArgs e)
    {
        if(DnsAdapterCombo.SelectedItem is not AdapterIpDetail ni){ToolNotice.Show("Select a network adapter first.");return;}
        await ApplyDnsInternalAsync(ni.Name,DnsCustomPrimary.Text,DnsCustomSecondary.Text);
    }

    async Task ApplyDnsInternalAsync(string adapterName,string primary,string? secondary)
    {
        var cts=BeginOp();
        try
        {
            var msg=await NetworkToolsRunner.ApplyDnsAsync(adapterName,primary,secondary,cts.Token);
            RefreshAdapters();
            ToolNotice.Show(msg,false);
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    async void DnsResetDhcpClick(object sender,RoutedEventArgs e)
    {
        if(DnsAdapterCombo.SelectedItem is not AdapterIpDetail ni){ToolNotice.Show("Select a network adapter first.");return;}
        var cts=BeginOp();
        try
        {
            var msg=await NetworkToolsRunner.ResetDnsDhcpAsync(ni.Name,cts.Token);
            RefreshAdapters();
            ToolNotice.Show(msg,false);
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    // ---- 1: IPConfig & Connectivity Repair ----
    void IpRefreshLog(string text)
    {
        if(IpRepairLog.Text.Length>0) IpRepairLog.AppendText(Environment.NewLine);
        IpRepairLog.AppendText($"[{DateTime.Now:HH:mm:ss}] {text}");
        IpRepairLog.ScrollToEnd();
    }

    void IpRefreshClick(object sender,RoutedEventArgs e)
    {
        RefreshAdapters();
        IpRefreshLog($"Refreshed {adapters.Count} adapters.");
    }

    async void IpAutoFixClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        IpAutoFixBtn.IsEnabled=false;
        try
        {
            var selected=(AdaptersGrid.SelectedItem as AdapterIpDetail)?.Name??adapters.FirstOrDefault(a=>a.Status=="Up")?.Name;
            var summary=await NetworkToolsRunner.AutoFixConnectivityAsync(selected,new Progress<string>(IpRefreshLog),cts.Token);
            RefreshAdapters();
            ToolNotice.Show(summary,false);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){IpRefreshLog("Error: "+ex.Message);ToolNotice.Show(ex.Message);}
        finally{IpAutoFixBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    async void IpFlushDnsClick(object sender,RoutedEventArgs e)=>await RunIpStepAsync("ipconfig.exe",["/flushdns"],"DNS resolver cache flushed.");
    async void IpClearArpClick(object sender,RoutedEventArgs e)=>await RunIpStepAsync("arp.exe",["-d","*"],"ARP table cleared.");
    async void IpResetWinsockClick(object sender,RoutedEventArgs e)=>await RunIpStepAsync("netsh.exe",["winsock","reset"],"Winsock catalog reset. Restart Windows to finish.");
    async void IpResetTcpClick(object sender,RoutedEventArgs e)=>await RunIpStepAsync("netsh.exe",["int","ip","reset"],"TCP/IP stack reset. Restart Windows to finish.");

    async void IpRenewClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        try
        {
            IpRefreshLog("Releasing & renewing IP addresses…");
            var (_,rel)=await NetworkToolsRunner.RunCommandAsync("ipconfig.exe",["/release"],cts.Token,20000);
            if(!string.IsNullOrWhiteSpace(rel)) IpRefreshLog(rel);
            var (ok,ren)=await NetworkToolsRunner.RunCommandAsync("ipconfig.exe",["/renew"],cts.Token,30000);
            IpRefreshLog(ren==""?"Renew finished.":ren);
            RefreshAdapters();
            ToolNotice.Show(ok?"IP lease renewed successfully.":"IP renew reported issues; see log below.",!ok);
        }
        catch(Exception ex){IpRefreshLog("Error: "+ex.Message);ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    async void IpRestartAdapterClick(object sender,RoutedEventArgs e)
    {
        var target=(AdaptersGrid.SelectedItem as AdapterIpDetail)??adapters.FirstOrDefault(a=>a.Status=="Up");
        if(target==null){ToolNotice.Show("Select a network adapter first.");return;}
        var cts=BeginOp();
        try
        {
            IpRefreshLog($"Restarting adapter \"{target.Name}\"…");
            var (ok1,out1)=await NetworkToolsRunner.RunCommandAsync("netsh.exe",["interface","set","interface",$"name={target.Name}","admin=disabled"],cts.Token);
            if(!ok1) throw new InvalidOperationException(out1==""?"Could not disable adapter (Administrator required).":out1);
            await Task.Delay(1200,cts.Token);
            var (ok2,out2)=await NetworkToolsRunner.RunCommandAsync("netsh.exe",["interface","set","interface",$"name={target.Name}","admin=enabled"],cts.Token);
            if(!ok2) throw new InvalidOperationException(out2==""?"Could not re-enable adapter.":out2);
            await Task.Delay(1500,cts.Token);
            RefreshAdapters();
            IpRefreshLog($"Adapter \"{target.Name}\" restarted.");
            ToolNotice.Show($"Restarted {target.Name}.",false);
        }
        catch(Exception ex){IpRefreshLog("Error: "+ex.Message);ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    async void IpPublicCheckClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        try
        {
            IpPublicText.Text="Checking public IP…";
            var pub=await NetworkToolsRunner.FetchPublicIpAsync(cts.Token);
            IpPublicText.Text="Public IP: "+pub;
        }
        catch(Exception ex){IpPublicText.Text="Public IP lookup failed: "+ex.Message;}
        finally{CancelIfSelf(cts);}
    }

    void IpCopyClick(object sender,RoutedEventArgs e)
    {
        var sb=new StringBuilder();
        foreach(var a in adapters)
            sb.AppendLine($"{a.Name} ({a.Status}) | IPv4: {a.Ipv4Addresses} | Mask: {a.SubnetMasks} | GW: {a.Gateways} | DNS: {a.DnsServers} | DHCP: {a.DhcpEnabled} | MAC: {a.MacAddress}");
        sb.AppendLine(IpPublicText.Text);
        Clipboard.SetText(sb.ToString());
        ToolNotice.Show("Copied adapter IP information to clipboard.",false);
    }

    async Task RunIpStepAsync(string exe,string[] args,string successMsg)
    {
        var cts=BeginOp();
        try
        {
            var (ok,output)=await NetworkToolsRunner.RunCommandAsync(exe,args,cts.Token);
            IpRefreshLog(string.IsNullOrWhiteSpace(output)?successMsg:output);
            RefreshAdapters();
            ToolNotice.Show(ok?successMsg:(output==""?"Operation failed (Administrator required).":output),!ok);
        }
        catch(Exception ex){IpRefreshLog("Error: "+ex.Message);ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    // ---- 2: File Sharing Troubleshooter & Auto-Fixer ----
    async void SharingScanClick(object sender,RoutedEventArgs e)=>await ScanSharingAsync();

    readonly ObservableCollection<SharingCheckItem> sharingRows=new();
    void SharingBusy(bool busy)
    {
        SharingScanBtn.IsEnabled=SharingFixAllBtn.IsEnabled=SharingChecksGrid.IsEnabled=!busy;
        SharingFixAllBtn.Visibility=sharingRows.Any(row=>row.ShowFix)?Visibility.Visible:Visibility.Collapsed;
    }
    async Task ScanSharingAsync()
    {
        var cts=BeginOp();
        SharingBusy(true);
        SharingSummaryText.Text="Checking local sharing settings…";
        try
        {
            var (checks,shares)=await NetworkToolsRunner.DiagnoseFileSharingAsync(cts.Token);
            if(cts!=opCts)return;
            sharingRows.Clear();
            foreach(var row in checks)sharingRows.Add(row);
            SharingChecksGrid.ItemsSource=sharingRows;
            LocalSharesGrid.ItemsSource=shares;
            int issues=checks.Count(c=>c.Severity!=ShareHealthSeverity.Ok);
            SharingSummaryText.Text=issues==0?"All sharing checks passed.":$"{issues} items need attention. Review the details before making changes.";
        }
        catch(Exception ex){SharingSummaryText.Text=cts.IsCancellationRequested?"Check cancelled.":ex.Message;}
        finally{SharingBusy(false);CancelIfSelf(cts);}
    }
    async void SharingFixOneClick(object sender,RoutedEventArgs e)
    {
        if(((Button)sender).DataContext is SharingCheckItem {ShowFix:true} item)await RepairSharing([item]);
    }
    async void SharingFixAllClick(object sender,RoutedEventArgs e)=>
        await RepairSharing(sharingRows.Where(c=>c.ShowFix).ToList());

    async Task RepairSharing(List<SharingCheckItem> items)
    {
        if(items.Count==0 || !SharingScanBtn.IsEnabled)return;
        var changes=items.Select(i=>i.Title+(i.Key.StartsWith("profile:")?" → Private":
            i.Key.StartsWith("svc:")?" → Automatic and running":" → Enabled"));
        if(MessageBox.Show(Window.GetWindow(this),"Apply these changes on a trusted network? Sharing can make this PC visible to other devices.\n\n"+
            string.Join("\n",changes),"Confirm sharing repairs",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)!=MessageBoxResult.Yes)return;
        var cts=BeginOp();
        SharingBusy(true);
        int completed=0;
        void Report(SharingCheckItem item)
        {
            var previous=sharingRows.First(c=>c.Key==item.Key);
            sharingRows[sharingRows.IndexOf(previous)]=item;
            if(item.Progress==null)completed++;
            else SharingSummaryText.Text=$"{item.Progress} {completed+1} of {items.Count} · {item.Title}";
        }
        try
        {
            var results=await SharingRepairs.Run(items,NetworkToolsRunner.FixSharingIssueAsync,
                async token=>(await NetworkToolsRunner.DiagnoseFileSharingAsync(token)).Checks,Report,cts.Token);
            int passed=results.Count(r=>r.Severity==ShareHealthSeverity.Ok);
            SharingSummaryText.Text=$"{passed} of {items.Count} repairs verified. "+(passed==items.Count?"All requested checks passed.":"Review remaining issues below. Hover over details for the full message.");
        }
        catch(Exception ex){SharingSummaryText.Text=cts.IsCancellationRequested?"Repair interrupted. Scan again to verify.":ex.Message;}
        finally
        {
            foreach(var row in sharingRows.Where(r=>r.Progress!=null).ToArray())
                sharingRows[sharingRows.IndexOf(row)]=row with {Progress=null,Retry=true};
            SharingBusy(false);CancelIfSelf(cts);
        }
    }

    async void TestRemoteShareClick(object sender,RoutedEventArgs e)
    {
        var host=RemoteShareHostBox.Text.Trim().TrimStart('\\');
        if(!NetworkTools.ValidHostOrIp(host)){ToolNotice.Show("Enter a valid computer name or IP address.");return;}
        var cts=BeginOp();
        try
        {
            RemoteShareResultText.Text=$"Testing reachability to {host}…";
            var ports=await NetworkToolsRunner.CheckPortsAsync(host,[445,139],cts.Token);
            var smb=ports.First(p=>p.Port==445);
            var nb=ports.First(p=>p.Port==139);
            RemoteShareResultText.Text=smb.Open
                ?$"SMB port 445 is OPEN ({smb.LatencyText}) on {host}. File sharing traffic can reach this device."
                :$"SMB port 445 is {smb.Status} and NetBIOS 139 is {nb.Status}. Check that {host} is powered on, on Private network, and File & Printer Sharing is enabled there.";
        }
        catch(Exception ex){RemoteShareResultText.Text="Test failed: "+ex.Message;}
        finally{CancelIfSelf(cts);}
    }

    // ---- 3: Network Printer Helper ----
    void RefreshPrinters()
    {
        try
        {
            var list=NetworkToolsRunner.GetPrinters();
            PrintersGrid.ItemsSource=list;
            if(string.IsNullOrWhiteSpace(PrinterHostBox.Text))
            {
                var firstHost=list.FirstOrDefault(p=>!string.IsNullOrWhiteSpace(p.HostAddress))?.HostAddress;
                if(firstHost!=null) PrinterHostBox.Text=firstHost;
            }
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
    }

    void PrinterRefreshClick(object sender,RoutedEventArgs e)=>RefreshPrinters();

    void PrinterSelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(PrintersGrid.SelectedItem is PrinterEntry p && !string.IsNullOrWhiteSpace(p.HostAddress))
            PrinterHostBox.Text=p.HostAddress;
    }

    async void PrinterRestartSpoolerClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        try
        {
            await NetworkToolsRunner.RestartPrintSpoolerAsync(cts.Token);
            RefreshPrinters();
            ToolNotice.Show("Print Spooler service restarted successfully.",false);
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    async void PrinterClearQueueClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        try
        {
            int count=await NetworkToolsRunner.ClearPrintQueueAsync(cts.Token);
            RefreshPrinters();
            ToolNotice.Show($"Cleared {count} stuck print job file{(count==1?"":"s")} and restarted Print Spooler.",false);
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    async void PrinterEnableFirewallClick(object sender,RoutedEventArgs e)
    {
        var cts=BeginOp();
        try
        {
            await NetworkToolsRunner.FixSharingIssueAsync("fw_discovery",cts.Token);
            await NetworkToolsRunner.FixSharingIssueAsync("fw_fileshare",cts.Token);
            await NetworkToolsRunner.FixSharingIssueAsync("svc:FDResPub",cts.Token);
            await NetworkToolsRunner.FixSharingIssueAsync("svc:SSDPSRV",cts.Token);
            ToolNotice.Show("Enabled Printer Discovery services and Windows Firewall rules.",false);
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{CancelIfSelf(cts);}
    }

    void PrinterOpenSettingsClick(object sender,RoutedEventArgs e)
    {
        try{Process.Start(new ProcessStartInfo("ms-settings:printers"){UseShellExecute=true});}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
    }

    async void PrinterTestConnectionClick(object sender,RoutedEventArgs e)
    {
        var host=PrinterHostBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(host)){ToolNotice.Show("Select a network printer or enter a valid printer IP/hostname.");return;}
        var cts=BeginOp();
        try
        {
            PrinterTestResultText.Text=$"Testing {host} (Ping + Ports 9100, 631, 515, 80, 443)…";
            PrinterWebButton.Visibility=Visibility.Collapsed;
            var results=await NetworkToolsRunner.CheckPortsAsync(host,[9100,631,515,80,443],cts.Token);
            var open=results.Where(r=>r.Open).Select(r=>$"{r.Port} ({r.Service})").ToArray();
            bool hasHttp=results.Any(r=>r.Open && r.Port is 80 or 443);
            if(hasHttp)
            {
                lastPrinterWebHost=(results.Any(r=>r.Open && r.Port==443)?"https://":"http://")+host;
                PrinterWebButton.Visibility=Visibility.Visible;
            }
            PrinterTestResultText.Text=open.Length>0
                ?$"Printer {host} is reachable! Responding ports: {string.Join(", ",open)}."
                :$"Printer {host} did not answer on standard print ports (9100/631/515). Check that the printer is powered on and on the same subnet/Wi-Fi.";
        }
        catch(Exception ex){PrinterTestResultText.Text="Printer test failed: "+ex.Message;}
        finally{CancelIfSelf(cts);}
    }

    void PrinterOpenWebClick(object sender,RoutedEventArgs e)
    {
        if(!string.IsNullOrWhiteSpace(lastPrinterWebHost))
            try{Process.Start(new ProcessStartInfo(lastPrinterWebHost){UseShellExecute=true});}catch{}
    }

    // ---- 4: Ping & Latency Monitor ----
    void PingQuickGatewayClick(object sender,RoutedEventArgs e)
    {
        var gw=NetworkToolsRunner.ActiveGatewayIpv4();
        if(gw==null){ToolNotice.Show("No active IPv4 gateway found.");return;}
        PingHostBox.Text=gw;
        StartPing();
    }

    void PingQuickPresetClick(object sender,RoutedEventArgs e)
    {
        PingHostBox.Text=(string)((Button)sender).Tag;
        StartPing();
    }

    void PingStartStopClick(object sender,RoutedEventArgs e)
    {
        if(opCts!=null){CancelActive();return;}
        StartPing();
    }

    async void StartPing()
    {
        var host=PingHostBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(host)){ToolNotice.Show("Enter a valid hostname or IP address.");return;}
        int count=PingCountBox.SelectedIndex switch { 0=>4, 1=>10, 2=>25, _=>0 };
        var cts=BeginOp();
        pingRows.Clear();
        UpdatePingStats();
        PingStartBtn.Content="Stop Ping";
        try
        {
            await NetworkToolsRunner.RunPingLoopAsync(host,count,async row=>
            {
                await Dispatcher.InvokeAsync(()=>
                {
                    pingRows.Add(row);
                    UpdatePingStats();
                });
            },cts.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally
        {
            if(ReferenceEquals(opCts,cts)) { PingStartBtn.Content="Start Ping"; opCts.Dispose(); opCts=null; }
        }
    }

    void UpdatePingStats()
    {
        var s=NetworkTools.SummarizePing(pingRows);
        PingStatLatest.Text=s.LatestMs is { } l?$"{l} ms":s.Sent>0?"Timeout":"—";
        PingStatAvg.Text=s.AvgMs is { } a?$"{a:F1} ms":"—";
        PingStatMinMax.Text=s.MinMs.HasValue && s.MaxMs.HasValue?$"{s.MinMs}/{s.MaxMs} ms":"—";
        PingStatJitter.Text=s.JitterMs is { } j?$"{j:F1} ms":"—";
        PingStatLoss.Text=$"{s.LossPercent:0.#}%";
    }

    void PingCopyClick(object sender,RoutedEventArgs e)
    {
        if(pingRows.Count==0) return;
        Clipboard.SetText(string.Join(Environment.NewLine,pingRows.Select(r=>$"#{r.SequenceText} {r.Address} {r.LatencyText} TTL={r.TtlText} ({r.Status})")));
        ToolNotice.Show("Copied ping results to clipboard.",false);
    }

    // ---- 5: Traceroute ----
    void TraceStartStopClick(object sender,RoutedEventArgs e)
    {
        if(opCts!=null){CancelActive();return;}
        StartTrace();
    }

    async void StartTrace()
    {
        var host=TraceHostBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(host)){ToolNotice.Show("Enter a valid hostname or IP address.");return;}
        if(!int.TryParse(TraceHopsBox.Text,NumberStyles.Integer,CultureInfo.InvariantCulture,out int hops) || hops is <1 or >64)
            hops=30;
        var cts=BeginOp();
        traceRows.Clear();
        TraceStartBtn.Content="Stop Trace";
        try
        {
            await NetworkToolsRunner.RunTracerouteAsync(host,hops,async hop=>
            {
                await Dispatcher.InvokeAsync(()=>traceRows.Add(hop));
            },cts.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally
        {
            if(ReferenceEquals(opCts,cts)) { TraceStartBtn.Content="Start Traceroute"; opCts.Dispose(); opCts=null; }
        }
    }

    void TraceCopyClick(object sender,RoutedEventArgs e)
    {
        if(traceRows.Count==0) return;
        Clipboard.SetText(string.Join(Environment.NewLine,traceRows.Select(h=>$"{h.HopText,2}  {h.Address,-16} {h.Hostname,-32} {h.Rtt1Text,7} {h.Rtt2Text,7} {h.Rtt3Text,7}  ({h.Status})")));
        ToolNotice.Show("Copied traceroute results to clipboard.",false);
    }

    // ---- 6: WHOIS & RDAP Info ----
    async void WhoisLookupClick(object sender,RoutedEventArgs e)
    {
        var query=WhoisQueryBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(query)){ToolNotice.Show("Enter a valid domain name or IP address.");return;}
        var cts=BeginOp();
        WhoisLookupBtn.IsEnabled=false;
        try
        {
            WhoisRawBox.Text="Querying RDAP / WHOIS…";
            var res=await NetworkToolsRunner.LookupWhoisAsync(query,cts.Token);
            WhoisOwnerText.Text=res.OwnerOrg;
            WhoisRegistrarText.Text=res.RegistrarOrRir;
            WhoisCountryText.Text=$"{res.Country} · {res.Source}";
            WhoisIpsText.Text=res.ResolvedIps;
            WhoisNetworkText.Text=res.NetworkOrAsn;
            WhoisReverseText.Text=res.ReverseDns;
            WhoisDatesText.Text=$"Created: {res.Created}  |  Expires: {res.Expires}";
            WhoisNsText.Text=res.NameServers;
            WhoisAbuseText.Text=res.AbuseContact;
            WhoisRawBox.Text=res.RawText;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){WhoisRawBox.Text="Lookup failed: "+ex.Message;ToolNotice.Show(ex.Message);}
        finally{WhoisLookupBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    void WhoisCopyClick(object sender,RoutedEventArgs e)
    {
        if(!string.IsNullOrWhiteSpace(WhoisRawBox.Text))
        {
            Clipboard.SetText(WhoisRawBox.Text);
            ToolNotice.Show("Copied WHOIS record to clipboard.",false);
        }
    }

    // ---- 7: Port Checker & DNS Lookup ----
    void PortPresetClick(object sender,RoutedEventArgs e)=>PortListBox.Text=(string)((Button)sender).Tag;

    async void PortScanClick(object sender,RoutedEventArgs e)
    {
        var host=PortHostBox.Text.Trim();
        var ports=NetworkTools.ParsePorts(PortListBox.Text);
        if(!NetworkTools.ValidHostOrIp(host) || ports.Count==0)
        {
            ToolNotice.Show("Enter a valid host and up to 64 TCP ports (e.g. 80, 443, 3389).");
            return;
        }
        var cts=BeginOp();
        PortScanBtn.IsEnabled=false;
        try
        {
            PortsGrid.ItemsSource=await NetworkToolsRunner.CheckPortsAsync(host,ports,cts.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{PortScanBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    async void DnsLookupClick(object sender,RoutedEventArgs e)
    {
        var query=DnsLookupQueryBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(query)){ToolNotice.Show("Enter a valid domain name or IP address.");return;}
        var typeText=(DnsLookupTypeBox.SelectedItem as ComboBoxItem)?.Content?.ToString()??"All Common";
        var qtype=typeText switch
        {
            "A"=>DnsQType.A,"AAAA"=>DnsQType.AAAA,"MX"=>DnsQType.MX,"TXT"=>DnsQType.TXT,
            "NS"=>DnsQType.NS,"CNAME"=>DnsQType.CNAME,"SOA"=>DnsQType.SOA,"PTR"=>DnsQType.PTR,_=>DnsQType.ANY
        };
        var srvText=(DnsLookupServerBox.SelectedItem as ComboBoxItem)?.Content?.ToString();
        string? server=srvText=="System Default"?null:srvText;
        var cts=BeginOp();
        DnsLookupBtn.IsEnabled=false;
        try
        {
            var res=await NetworkToolsRunner.LookupDnsAsync(query,qtype,server,cts.Token);
            DnsLookupGrid.ItemsSource=res.Records;
            DnsLookupSummaryText.Text=$"Server {res.ServerUsed} · {res.ResponseCode} · {res.Records.Count} record{(res.Records.Count==1?"":"s")} in {res.ElapsedMs:F0} ms";
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
        finally{DnsLookupBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    // ---- 8: Wi-Fi Signal & MTU Diagnostics ----
    async void WifiRefreshClick(object sender,RoutedEventArgs e)=>await RefreshWifiAsync();

    async Task RefreshWifiAsync()
    {
        var cts=BeginOp();
        try
        {
            var w=await NetworkToolsRunner.GetWifiStatusAsync(cts.Token);
            WifiTitleText.Text=string.IsNullOrWhiteSpace(w.Description)?"Wi-Fi Adapter":w.Description;
            WifiSubtitleText.Text=w.Connected?$"{w.AdapterName} · Connected to {w.Ssid}":$"{w.AdapterName} · {w.State}";
            WifiSignalBar.Value=w.SignalPercent;
            WifiSsidText.Text=w.Ssid==""?"—":w.Ssid;
            WifiSignalText.Text=w.Connected?$"{w.SignalPercent}% ({w.SignalRating})":w.SignalRating;
            WifiChannelText.Text=w.Band==""&&w.Channel==""?"—":$"{w.Band} (Ch {w.Channel})";
            WifiSpeedText.Text=w.RxMbps==""&&w.TxMbps==""?"—":$"{w.RxMbps} / {w.TxMbps} Mbps";
            WifiRadioText.Text=w.RadioType==""?"—":w.RadioType;
            WifiAuthText.Text=w.Authentication==""?"—":w.Authentication;
            WifiBssidText.Text=w.Bssid==""?"—":w.Bssid;
            WifiStateText.Text=w.State;
        }
        catch(OperationCanceledException){}
        catch(Exception ex){WifiSubtitleText.Text=ex.Message;}
        finally{CancelIfSelf(cts);}
    }

    async void MtuTestClick(object sender,RoutedEventArgs e)
    {
        var host=MtuHostBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(host)){ToolNotice.Show("Enter a valid hostname or IP address.");return;}
        var cts=BeginOp();
        MtuTestBtn.IsEnabled=false;
        try
        {
            MtuResultText.Text="Testing non-fragmented ICMP packet sizes (1500 down to 1280)…";
            MtuResultText.Text=await NetworkToolsRunner.ProbePathMtuAsync(host,cts.Token);
        }
        catch(OperationCanceledException){}
        catch(Exception ex){MtuResultText.Text="MTU probe failed: "+ex.Message;}
        finally{MtuTestBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    void CancelIfSelf(CancellationTokenSource cts)
    {
        if(ReferenceEquals(opCts,cts)) { cts.Dispose(); opCts=null; }
    }
}
