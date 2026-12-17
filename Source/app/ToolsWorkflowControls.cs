using System.Collections.ObjectModel;
using System.Globalization;
using System.Net;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NetworkLedger;

public partial class ToolsPane
{
    sealed record KnownDeviceOption(string Display,string Ip,string Mac)
    {
        public override string ToString()=>string.IsNullOrWhiteSpace(Ip)?Display:$"{Display}  ·  {Ip}";
    }

    sealed record PrivateInterfaceOption(string AdapterName,string Ip,string Status)
    {
        public override string ToString()=>$"{AdapterName}  ·  {Ip}";
    }

    readonly ObservableCollection<DropTimelineEntry> dropRows=new();
    readonly LocalSpeedReceiver speedReceiver=new();
    DropRecorderSession? dropSession;
    CancellationTokenSource? dropCts;
    CancellationTokenSource? speedCts;
    CancellationTokenSource? loadCts;
    bool dropPowerHooked;


    internal Func<IReadOnlyList<(string Display,string Ip,string Mac)>>? KnownDevices;
    internal Func<string,int,IReadOnlyList<string>>? CheckLedgerRules;

    // Injectable delegates for deterministic test verification (defaults call live Windows runners).
    internal Func<string,string,CancellationToken,Task<DropProbeInput>> CaptureDropProbe=NetworkToolsRunner.CaptureDropProbeAsync;
    internal Func<string,int,CancellationToken,Task<NearbyDiagnosticReport>>? NearbyFixture;
    internal Func<bool> CheckMetered=NetworkToolsRunner.IsActiveConnectionMetered;
    internal Func<string,CancellationToken,Task<double?>> ProbeLoadLatency=NetworkToolsRunner.ProbeLatencyMsAsync;

    void InitializeWorkflowTabs()
    {
        DropTimelineGrid.ItemsSource=dropRows;
        var services=NearbyDiagnostics.ServicePresets.Prepend(new NearbyServiceOption("Ping only",-1)).Append(new NearbyServiceOption("Custom TCP port…",0)).ToList();
        NearbyServiceCombo.ItemsSource=services;
        NearbyServiceCombo.SelectedIndex=0;
        speedReceiver.StatusChanged+=msg=>Dispatcher.BeginInvoke(()=>
        {
            LanReceiverStatusText.Text=msg;
            LanReceiverStartBtn.IsEnabled=!speedReceiver.IsRunning;
            LanReceiverStopBtn.IsEnabled=speedReceiver.IsRunning;
        });
    }

    internal void StopTransfers()
    {
        CancelLanSpeed();
        CancelLoadLatency();
        speedReceiver.Stop();
    }

    void StopWorkflowTabs()
    {
        StopDropRecorder();
        StopTransfers();
    }

    void OnWorkflowTabSelected(int index)
    {
        switch(index)
        {
            case 9:
                if(dropSession!=null) RefreshDropSummaryUi();
                break;
            case 10:
                RefreshNearbyKnownDevices();
                UpdateNearbyAdapterBanner();
                break;
            case 11:
                RefreshLanSpeedInterfaces();
                break;
            case 12:
                RefreshLoadLatencyPlan();
                break;
        }
    }

    public void OpenNearbyForDevice(string ip,string label="")
    {
        SelectTab(10);
        RefreshNearbyKnownDevices();
        NearbyDeviceCombo.SelectedIndex=0;
        NearbyIpBox.Text=ip;
        if(NearbyDeviceCombo.ItemsSource is IEnumerable<KnownDeviceOption> opts)
        {
            var match=opts.FirstOrDefault(o=>string.Equals(o.Ip,ip,StringComparison.OrdinalIgnoreCase));
            if(match!=null) NearbyDeviceCombo.SelectedItem=match;
        }
        UpdateNearbyAdapterBanner();
    }

    // =========================================================================
    // 9. CONNECTION DROP RECORDER
    // =========================================================================
    int SelectedDropMinutes()=>DropDurationBox.SelectedIndex switch
    {
        0=>2,
        1=>5,
        2=>15,
        3=>30,
        _=>60
    };

    async void DropStartClick(object sender,RoutedEventArgs e)
    {
        string target=DropTargetBox.Text.Trim();
        string dnsDomain=DropDnsBox.Text.Trim();
        if(!NetworkTools.ValidHostOrIp(target)){ToolNotice.Show("Enter a valid internet endpoint (IP or hostname).");return;}
        if(!NetworkTools.ValidHostOrIp(dnsDomain)){ToolNotice.Show("Enter a valid DNS domain to test (e.g. cloudflare.com).");return;}
        await StartDropRecorderAsync(target,dnsDomain,TimeSpan.FromSeconds(2),TimeSpan.FromMinutes(SelectedDropMinutes()),isSimulated:false);
    }

    internal async Task StartDropRecorderAsync(string target,string dnsDomain,TimeSpan interval,TimeSpan duration,bool isSimulated=false)
    {
        StopDropRecorder();
        dropRows.Clear();
        dropSession=new DropRecorderSession(target,dnsDomain,interval,duration,isSimulated);
        var sessionCts=dropCts=new CancellationTokenSource(duration);
        var token=dropCts.Token;

        DropStartBtn.IsEnabled=false;
        DropStopBtn.IsEnabled=true;
        DropExportBtn.IsEnabled=false;
        DropDurationBox.IsEnabled=DropTargetBox.IsEnabled=DropDnsBox.IsEnabled=false;
        DropStatusText.Text=$"Recording… checking gateway, {target}, and DNS ({dnsDomain}) every {interval.TotalSeconds:F0} s (auto-stops after {duration.TotalMinutes:0.#} min).";
        RefreshDropSummaryUi();

        if(!dropPowerHooked)
        {
            SystemEvents.PowerModeChanged+=DropPowerModeChanged;
            dropPowerHooked=true;
        }

        try
        {
            while(!token.IsCancellationRequested && dropSession.SampleCount<1800 && dropSession.Entries.Count<7200 &&
                  DateTimeOffset.Now-dropSession.StartedAt<duration)
            {
                DropProbeInput probe;
                try
                {
                    probe=await Task.Run(()=>CaptureDropProbe(target,dnsDomain,token),token);
                }
                catch(OperationCanceledException){break;}
                if(token.IsCancellationRequested || dropSession==null) break;

                var added=dropSession.RecordSample(probe);
                foreach(var entry in added) dropRows.Insert(0,entry);
                while(dropRows.Count>2000) dropRows.RemoveAt(dropRows.Count-1);
                RefreshDropSummaryUi();

                try{await Task.Delay(interval,token);}
                catch(OperationCanceledException){break;}
            }
        }
        catch(OperationCanceledException){}
        catch(Exception ex){ToolNotice.Show("Drop recorder stopped: "+ex.Message);}
        finally
        {
            if(dropCts==sessionCts)
            {
                dropCts=null;
                sessionCts.Dispose();
                FinishDropRecorder("Recording finished.");
            }
        }
    }

    void DropPowerModeChanged(object sender,PowerModeChangedEventArgs e)
    {
        if(e.Mode is not (PowerModes.Suspend or PowerModes.Resume)) return;
        var current=dropCts;
        Dispatcher.BeginInvoke(()=>
        {
            if(dropSession==null || dropCts==null || dropCts!=current) return;
            if(dropSession.Entries.Count>=7200){StopDropRecorder();return;}
            string reason=e.Mode==PowerModes.Suspend
                ?"PC entering sleep — recording paused (gap)."
                :"PC resumed from sleep — samples during sleep are marked as a gap.";
            var gap=dropSession.RecordSleepGap(DateTimeOffset.Now,reason);
            dropRows.Insert(0,gap);
            RefreshDropSummaryUi();
        });
    }

    void DropStopClick(object sender,RoutedEventArgs e)=>StopDropRecorder();

    internal void StopDropRecorder()
    {
        var cts=dropCts;
        dropCts=null;
        if(cts==null) return;
        cts.Cancel();
        cts.Dispose();
        FinishDropRecorder("Recording stopped.");
    }

    void FinishDropRecorder(string status)
    {
        if(dropPowerHooked)
        {
            SystemEvents.PowerModeChanged-=DropPowerModeChanged;
            dropPowerHooked=false;
        }
        dropSession?.Stop();
        DropStartBtn.IsEnabled=true;
        DropStopBtn.IsEnabled=false;
        DropExportBtn.IsEnabled=dropSession!=null && dropSession.Entries.Count>0;
        DropDurationBox.IsEnabled=DropTargetBox.IsEnabled=DropDnsBox.IsEnabled=true;
        if(dropSession!=null)
        {
            DropStatusText.Text=$"{status} ({dropSession.SampleCount} samples collected).";
            RefreshDropSummaryUi();
        }
    }

    void RefreshDropSummaryUi()
    {
        if(dropSession==null) return;
        DropSummaryText.Text=dropSession.BuildSummaryText();
        DropTechBox.Text=dropSession.BuildTechnicalDetails();
    }

    void DropExportClick(object sender,RoutedEventArgs e)
    {
        if(dropSession==null || dropSession.Entries.Count==0) return;
        bool redact=DropRedactCheck.IsChecked==true;
        var dlg=new SaveFileDialog
        {
            FileName=$"NetworkLedger-DropReport-{DateTime.Now:yyyy-MM-dd-HHmm}{(redact?"-redacted":"")}.txt",
            Filter="Text report (*.txt)|*.txt|All files (*.*)|*.*"
        };
        if(dlg.ShowDialog(Window.GetWindow(this))!=true) return;
        try
        {
            File.WriteAllText(dlg.FileName,dropSession.FormatReport(redact),new UTF8Encoding(false));
            ToolNotice.Show($"Saved local report to {Path.GetFileName(dlg.FileName)}{(redact?" (network names and IP addresses redacted)":"")}.",false);
        }
        catch(Exception ex){ToolNotice.Show("Could not export report: "+ex.Message);}
    }

    // =========================================================================
    // 10. NEARBY DEVICE DIAGNOSTICS
    // =========================================================================
    void RefreshNearbyKnownDevices()
    {
        var list=new List<KnownDeviceOption>{new("(Enter local IP manually)","","")};
        if(KnownDevices!=null)
        {
            foreach(var d in KnownDevices().Where(x=>!string.IsNullOrWhiteSpace(x.Ip)).DistinctBy(x=>x.Ip))
                list.Add(new(d.Display,d.Ip,d.Mac));
        }
        var currentIp=NearbyIpBox.Text.Trim();
        NearbyDeviceCombo.ItemsSource=list;
        var match=string.IsNullOrEmpty(currentIp)?null:list.FirstOrDefault(x=>string.Equals(x.Ip,currentIp,StringComparison.OrdinalIgnoreCase));
        NearbyDeviceCombo.SelectedItem=match??list[0];
    }

    void NearbyRefreshDevicesClick(object sender,RoutedEventArgs e)
    {
        RefreshAdapters();
        RefreshNearbyKnownDevices();
        UpdateNearbyAdapterBanner();
    }

    void NearbyDeviceSelected(object sender,SelectionChangedEventArgs e)
    {
        if(NearbyDeviceCombo.SelectedItem is KnownDeviceOption opt && !string.IsNullOrWhiteSpace(opt.Ip))
        {
            NearbyIpBox.Text=opt.Ip;

        }
    }

    void NearbyServiceChanged(object sender,SelectionChangedEventArgs e)
    {
        if(NearbyCustomPortBox==null) return;
        bool isCustom=NearbyServiceCombo.SelectedItem is NearbyServiceOption {Port:0};
        NearbyCustomPortBox.Visibility=isCustom?Visibility.Visible:Visibility.Collapsed;
    }

    void UpdateNearbyAdapterBanner()
    {
        if(adapters.Count==0) RefreshAdapters();
        var active=adapters.FirstOrDefault(a=>a.Status=="Up" && a.Gateways!="—")??adapters.FirstOrDefault(a=>a.Status=="Up");
        NearbyAdapterText.Text=active==null
            ?"No active IPv4 adapter detected. Read-only single-target check; no broad scanning, firewall edits, or automatic fixes."
            :$"Active adapter: {active.Name} ({active.Status}) · IPv4 {active.Ipv4Addresses} · Mask {active.SubnetMasks} · Gateway {active.Gateways}. Read-only check (no firewall changes or broad scanning).";
    }

    async void NearbyRunClick(object sender,RoutedEventArgs e)
    {
        string targetIp=NearbyIpBox.Text.Trim();
        if(!NearbyDiagnostics.IsPrivateOrLocalIpv4(targetIp))
        {
            ToolNotice.Show("Enter a valid local IPv4 address (e.g. 192.168.1.50).");
            return;
        }
        int port;
        string svcLabel;
        if(NearbyServiceCombo.SelectedItem is NearbyServiceOption opt && opt.Port!=0)
        {
            port=Math.Max(0,opt.Port);
            svcLabel=opt.Label;
        }
        else
        {
            if(!int.TryParse(NearbyCustomPortBox.Text.Trim(),NumberStyles.Integer,CultureInfo.InvariantCulture,out port) || port is <1 or >65535)
            {
                ToolNotice.Show("Enter a valid single TCP port (1–65535).");
                return;
            }
            svcLabel=$"TCP port {port}";
        }

        var cts=BeginOp();
        var token=cts.Token;
        var label=NearbyDeviceCombo.SelectedItem is KnownDeviceOption device && device.Ip==targetIp?device.Display:"";
        NearbyRunBtn.IsEnabled=false;
        NearbyVerdictText.Text=$"Running read-only check against {targetIp} ({svcLabel})…";
        try
        {
            if(NearbyFixture!=null)
            {
                ApplyNearbyReport(await NearbyFixture(targetIp,port,token));
                return;
            }
            var available=await Task.Run(NetworkToolsRunner.GetAdapters,token);
            token.ThrowIfCancellationRequested();
            var active=NearbyDiagnostics.AdapterForPeer(available,targetIp);
            if(NearbyDiagnostics.IsBroadcastOrNetwork(available,targetIp))
                throw new ArgumentException("Choose a single device address.");
            var pingTask=NetworkToolsRunner.PingOnceDetailedAsync(targetIp,1500,token);
            var portTask=port==0?Task.FromResult(new List<PortCheckRow>()):NetworkToolsRunner.CheckPortsAsync(targetIp,[port],token);
            var shareTask=Task.Run(()=>NetworkToolsRunner.DiagnoseFileSharingAsync(token,profileAndFirewallOnly:true),token);
            await Task.WhenAll(pingTask,portTask,shareTask);
            token.ThrowIfCancellationRequested();

            var ping=pingTask.Result;
            var portRow=portTask.Result.FirstOrDefault();
            bool tcpOpen=portRow?.Open==true;
            bool tcpRefused=portRow!=null && !portRow.Open && portRow.Status.Contains("Refused",StringComparison.OrdinalIgnoreCase);
            var ledgerHits=CheckLedgerRules?.Invoke(targetIp,port)??[];

            var report=NearbyDiagnostics.Evaluate(
                active,targetIp,label,svcLabel,port,
                ping.Ok,ping.Ms,ping.Status,
                tcpOpen,tcpRefused,portRow?.LatencyMs,portRow?.Status??"No response",
                shareTask.Result.Checks,ledgerHits,isSimulated:false);

            ApplyNearbyReport(report);
        }
        catch(OperationCanceledException){NearbyVerdictText.Text="Diagnostic canceled.";}
        catch(Exception ex){NearbyVerdictText.Text="Diagnostic stopped.";ToolNotice.Show("Nearby diagnostic failed: "+ex.Message);}
        finally{NearbyRunBtn.IsEnabled=true;CancelIfSelf(cts);}
    }

    internal void ApplyNearbyReport(NearbyDiagnosticReport report)
    {
        NearbyAdapterText.Text=report.ActiveAdapterSummary;
        NearbyVerdictText.Text=report.PlainVerdict;
        NearbyChecksGrid.ItemsSource=report.Checks;
        NearbyQuickShareGrid.ItemsSource=report.QuickShareChecklist;
        NearbyTechBox.Text=report.TechnicalDetails;
    }

    // =========================================================================
    // 11. LOCAL NETWORK SPEED TEST + OPT-IN RECEIVER
    // =========================================================================
    void RefreshLanSpeedInterfaces()
    {
        if(adapters.Count==0) RefreshAdapters();
        var list=new List<PrivateInterfaceOption>();
        foreach(var a in adapters.Where(a=>a.Status=="Up" && a.SupportsIpv4))
        {
            foreach(var ip in a.Ipv4Addresses.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
                if(NearbyDiagnostics.IsPrivateOrLocalIpv4(ip))
                    list.Add(new(a.Name,ip,a.Status));
        }
        var prev=(LanSpeedInterfaceCombo.SelectedItem as PrivateInterfaceOption)?.Ip;
        LanSpeedInterfaceCombo.ItemsSource=list;
        LanSpeedInterfaceCombo.SelectedItem=list.FirstOrDefault(x=>x.Ip==prev)??list.FirstOrDefault();
        UpdateLanPeerScriptBox();
    }

    void LanSpeedInterfaceChanged(object sender,SelectionChangedEventArgs e)=>UpdateLanPeerScriptBox();

    void UpdateLanPeerScriptBox()
    {
        if(LanPeerScriptBox==null) return;
        string localIp=(LanSpeedInterfaceCombo.SelectedItem as PrivateInterfaceOption)?.Ip??"<THIS_PC_LAN_IP>";
        string peerIp=string.IsNullOrWhiteSpace(LanSpeedPeerBox.Text)?"<PEER_LAN_IP>":LanSpeedPeerBox.Text.Trim();
        if(!int.TryParse(LanSpeedPortBox.Text.Trim(),out int port) || port is <1 or >65535) port=LocalSpeedPeerInstructions.DefaultPort;
        LanPeerScriptBox.Text=LocalSpeedPeerInstructions.BuildPythonPeerScript(peerIp,port,localIp);
    }

    void LanCopyPeerScriptClick(object sender,RoutedEventArgs e)
    {
        UpdateLanPeerScriptBox();
        try{Clipboard.SetText(LanPeerScriptBox.Text);ToolNotice.Show("Copied interoperable Python 3 peer command.",false);}
        catch(Exception ex){ToolNotice.Show(ex.Message);}
    }

    async void LanSpeedStartClick(object sender,RoutedEventArgs e)
    {
        string peer=LanSpeedPeerBox.Text.Trim();
        if(!NearbyDiagnostics.IsPrivateOrLocalIpv4(peer,allowLoopback:true))
        {
            ToolNotice.Show("Enter a private local IPv4 address for the peer device (this tool does not use internet speed-test servers).");
            return;
        }
        if(!int.TryParse(LanSpeedPortBox.Text.Trim(),out int port) || port is <1 or >65535)
        {
            ToolNotice.Show("Enter a valid port (1–65535).");
            return;
        }
        var iface=LanSpeedInterfaceCombo.SelectedItem as PrivateInterfaceOption;
        IPAddress? bindIp=iface!=null && !peer.StartsWith("127.",StringComparison.Ordinal) && IPAddress.TryParse(iface.Ip,out var bip)?bip:null;
        string ifaceLabel=bindIp==null?"Loopback":iface!.ToString();
        if(bindIp==null && !IPAddress.IsLoopback(IPAddress.Parse(peer))){ToolNotice.Show("Select a private interface.");return;}
        var dir=LanSpeedDirectionCombo.SelectedIndex switch
        {
            1=>LocalSpeedDirection.ThisPcToPeer,
            2=>LocalSpeedDirection.PeerToThisPc,
            _=>LocalSpeedDirection.Both
        };
        int secs=LanSpeedDurationCombo.SelectedIndex switch{0=>5,2=>15,_=>8};

        if(speedCts!=null || loadCts!=null){ToolNotice.Show("A transfer is already running. Wait for it to finish.");return;}
        speedCts=new CancellationTokenSource();
        var token=speedCts.Token;
        LanSpeedStartBtn.IsEnabled=false;
        LanSpeedCancelBtn.IsEnabled=true;
        LanSpeedStatusText.Text=$"Starting local speed test with {peer}:{port}…";
        try
        {
            var progress=new Progress<string>(msg=>LanSpeedStatusText.Text=msg);
            var res=await LocalSpeedClient.RunAsync(bindIp,peer,port,dir,TimeSpan.FromSeconds(secs),ifaceLabel,progress,token);
            ApplyLanSpeedResult(res);
        }
        catch(OperationCanceledException)
        {
            LanSpeedStatusText.Text="Local speed test canceled.";
        }
        catch(Exception ex)
        {
            LanSpeedStatusText.Text=ex.Message;
            ToolNotice.Show(ex.Message);
        }
        finally
        {
            LanSpeedStartBtn.IsEnabled=true;
            LanSpeedCancelBtn.IsEnabled=false;
            speedCts?.Dispose();
            speedCts=null;
        }
    }

    internal void ApplyLanSpeedResult(LocalSpeedResult res)
    {
        LanSpeedStatusText.Text=res.PlainSummary;
        LanSpeedIfaceValue.Text=res.InterfaceUsed;
        LanSpeedCaveatText.Text=res.Caveat;
        LanSpeedTechBox.Text=res.TechnicalDetails;
        if(res.UploadLeg is { } up)
        {
            LanSpeedUpValue.Text=$"{up.Mbps:F1} Mbps";
            LanSpeedUpMeta.Text=$"{up.DurationSeconds:F1} s · {Usage.Size(up.BytesTransferred)}";
        }
        else
        {
            LanSpeedUpValue.Text="—";
            LanSpeedUpMeta.Text="Not run";
        }
        if(res.DownloadLeg is { } dn)
        {
            LanSpeedDownValue.Text=$"{dn.Mbps:F1} Mbps";
            LanSpeedDownMeta.Text=$"{dn.DurationSeconds:F1} s · {Usage.Size(dn.BytesTransferred)}";
        }
        else
        {
            LanSpeedDownValue.Text="—";
            LanSpeedDownMeta.Text="Not run";
        }
    }

    void LanSpeedCancelClick(object sender,RoutedEventArgs e)=>CancelLanSpeed();

    void CancelLanSpeed()
    {
        speedCts?.Cancel();
        LanSpeedCancelBtn.IsEnabled=false;
    }

    void LanReceiverStartClick(object sender,RoutedEventArgs e)
    {
        if(LanSpeedInterfaceCombo.SelectedItem is not PrivateInterfaceOption iface || !IPAddress.TryParse(iface.Ip,out var bindIp))
        {
            ToolNotice.Show("Select a private local network interface first.");
            return;
        }
        string allowText=LanReceiverAllowIpBox.Text.Trim();
        if(!NearbyDiagnostics.IsPrivateOrLocalIpv4(allowText) || !IPAddress.TryParse(allowText,out var allowIp))
        {
            ToolNotice.Show("Enter the specific private IPv4 address of the intended peer device before starting Receiver Mode.");
            return;
        }
        if(!int.TryParse(LanSpeedPortBox.Text.Trim(),out int port) || port is <1024 or >65535)
        {
            ToolNotice.Show("Receiver port must be between 1024 and 65535.");
            return;
        }
        int mins=LanReceiverTimeoutBox.SelectedIndex switch{0=>2,2=>10,_=>5};
        try
        {
            var available=NetworkToolsRunner.GetAdapters();
            var selected=available.FirstOrDefault(a=>a.Status=="Up" && a.Ipv4Addresses.Split(',',StringSplitOptions.TrimEntries).Contains(iface.Ip));
            if(selected==null || NearbyDiagnostics.IsBroadcastOrNetwork(available,allowText) ||
               !NetworkToolsRunner.IsPrivateProfile(selected.Id))
                throw new InvalidOperationException("Select an active Windows Private network and a single peer.");
            speedReceiver.Start(bindIp,port,allowIp,TimeSpan.FromMinutes(mins),LanReceiverAutoStopAfterCheck.IsChecked==true);
            LanReceiverStartBtn.IsEnabled=false;
            LanReceiverStopBtn.IsEnabled=true;
        }
        catch(Exception ex){ToolNotice.Show(ex.Message);}
    }

    void LanReceiverStopClick(object sender,RoutedEventArgs e)=>speedReceiver.Stop("Receiver stopped by user.");

    // =========================================================================
    // 12. LATENCY UNDER LOAD (OPT-IN)
    // =========================================================================
    LatencyUnderLoadPlan BuildLoadLatencyPlan()
    {
        string target=LoadLatencyTargetBox?.Text.Trim()??"1.1.1.1";
        if(string.IsNullOrWhiteSpace(target)) target="1.1.1.1";
        bool useLocal=LoadLatencyPathCombo?.SelectedIndex==1;
        bool metered=CheckMetered();
        string pathLabel=useLocal
            ?$"Local Speed Peer ({(string.IsNullOrWhiteSpace(LanSpeedPeerBox?.Text)?"configure peer in LAN Speed tab":LanSpeedPeerBox.Text.Trim())})"
            :"Internet HTTPS (Cloudflare, capped)";
        return new(target,pathLabel,IdleSeconds:4,DownloadSeconds:7,UploadSeconds:7,
            DownloadCapBytes:useLocal?200_000_000:100_000_000,
            UploadCapBytes:useLocal?100_000_000:40_000_000,
            IsMetered:metered);
    }

    void RefreshLoadLatencyPlan()
    {
        if(!IsInitialized || LoadLatencyPlanText==null || activeTab!=12) return;
        var plan=BuildLoadLatencyPlan();
        LoadLatencyPlanText.Text=plan.PreStartSummary;
        LoadLatencyMeteredBanner.Visibility=plan.IsMetered?Visibility.Visible:Visibility.Collapsed;
    }

    void LoadLatencyPlanChanged(object sender,TextChangedEventArgs e)=>RefreshLoadLatencyPlan();
    void LoadLatencyPathChanged(object sender,SelectionChangedEventArgs e)=>RefreshLoadLatencyPlan();

    async void LoadLatencyStartClick(object sender,RoutedEventArgs e)
    {
        var plan=BuildLoadLatencyPlan();
        LoadLatencyMeteredBanner.Visibility=plan.IsMetered?Visibility.Visible:Visibility.Collapsed;
        if(plan.IsMetered){LoadLatencyProgressText.Text="An unmetered connection is required.";return;}
        if(!NetworkTools.ValidHostOrIp(plan.LatencyTarget))
        {
            ToolNotice.Show("Enter a valid latency target (IP or hostname).");
            return;
        }
        bool useLocal=LoadLatencyPathCombo.SelectedIndex==1;
        string localPeer=LanSpeedPeerBox.Text.Trim();
        int localPort=int.TryParse(LanSpeedPortBox.Text.Trim(),out int lp) && lp is >=1 and <=65535?lp:LocalSpeedPeerInstructions.DefaultPort;
        if(useLocal && (!NearbyDiagnostics.IsPrivateOrLocalIpv4(localPeer,allowLoopback:true) || (!localPeer.StartsWith("127.",StringComparison.Ordinal) && LanSpeedInterfaceCombo.SelectedItem==null)))
        {
            ToolNotice.Show("Configure a local peer IP in the LAN Speed tab first, or switch Load path to Internet HTTPS.");
            return;
        }

        if(speedCts!=null || loadCts!=null){ToolNotice.Show("A transfer is already running. Wait for it to finish.");return;}
        loadCts=new CancellationTokenSource(TimeSpan.FromSeconds(plan.TotalSeconds+10));
        var token=loadCts.Token;
        LoadLatencyStartBtn.IsEnabled=false;
        LoadLatencyCancelBtn.IsEnabled=true;
        LoadLatencyPlanText.Text=plan.PreStartSummary;
        LoadLatencyMeteredBanner.Visibility=plan.IsMetered?Visibility.Visible:Visibility.Collapsed;
        try
        {
            Func<TimeSpan,long,CancellationToken,Task<(long Bytes,double Seconds)>> dlLoad;
            Func<TimeSpan,long,CancellationToken,Task<(long Bytes,double Seconds)>> ulLoad;
            if(useLocal)
            {
                var iface=LanSpeedInterfaceCombo.SelectedItem as PrivateInterfaceOption;
                IPAddress? bindIp=iface!=null && !localPeer.StartsWith("127.",StringComparison.Ordinal) && IPAddress.TryParse(iface.Ip,out var bip)?bip:null;
                dlLoad=async (dur,cap,ct)=>
                {
                    var res=await LocalSpeedClient.RunAsync(bindIp,localPeer,localPort,LocalSpeedDirection.PeerToThisPc,dur,iface?.ToString()??"LAN",null,ct,maxBytesPerLeg:cap);
                    return (res.DownloadLeg?.BytesTransferred??0,res.DownloadLeg?.DurationSeconds??dur.TotalSeconds);
                };
                ulLoad=async (dur,cap,ct)=>
                {
                    var res=await LocalSpeedClient.RunAsync(bindIp,localPeer,localPort,LocalSpeedDirection.ThisPcToPeer,dur,iface?.ToString()??"LAN",null,ct,maxBytesPerLeg:cap);
                    return (res.UploadLeg?.BytesTransferred??0,res.UploadLeg?.DurationSeconds??dur.TotalSeconds);
                };
            }
            else
            {
                dlLoad=NetworkToolsRunner.RunInternetDownloadLoadAsync;
                ulLoad=NetworkToolsRunner.RunInternetUploadLoadAsync;
            }

            var progress=new Progress<string>(msg=>LoadLatencyProgressText.Text=msg);
            // Resolve once so DNS rotation cannot change the measured endpoint between phases.
            if(!IPAddress.TryParse(plan.LatencyTarget,out _))
            {
                var addresses=await Dns.GetHostAddressesAsync(plan.LatencyTarget,token);
                plan=plan with { LatencyTarget=addresses.First().ToString() };
            }
            var result=await LatencyUnderLoadEngine.RunAsync(plan,ProbeLoadLatency,dlLoad,ulLoad,progress,token);
            ApplyLoadLatencyResult(result);
        }
        catch(OperationCanceledException)
        {
            LoadLatencyProgressText.Text="Latency under load test canceled.";
        }
        catch(Exception ex)
        {
            LoadLatencyProgressText.Text="Test failed: "+ex.Message;
            ToolNotice.Show(ex.Message);
        }
        finally
        {
            LoadLatencyStartBtn.IsEnabled=true;
            LoadLatencyCancelBtn.IsEnabled=false;
            loadCts?.Dispose();
            loadCts=null;
        }
    }

    internal void ApplyLoadLatencyResult(LatencyUnderLoadResult res)
    {
        static string FmtMs(double? v)=>v is { } x?$"{x:F1} ms":"—";
        static string FmtDelta(double? v)=>v is { } x?$"{(x>=0?"+":"")}{x:F1} ms over idle":"—";

        LoadLatencyProgressText.Text=$"Completed using latency target {res.LatencyTarget} ({res.LoadPathLabel}).";
        LoadIdleMsText.Text=FmtMs(res.Idle.MedianMs);
        LoadIdleMetaText.Text=$"{res.Idle.SampleCount} samples · min/max {FmtMs(res.Idle.MinMs)} / {FmtMs(res.Idle.MaxMs)}";
        LoadDlMsText.Text=FmtMs(res.DownloadLoaded.MedianMs);
        LoadDlDeltaText.Text=FmtDelta(res.DownloadIncreaseMs)+(res.DownloadLoaded.ThroughputMbps is { } dm?$" · {dm:F1} Mbps":"");
        LoadUlMsText.Text=FmtMs(res.UploadLoaded.MedianMs);
        LoadUlDeltaText.Text=FmtDelta(res.UploadIncreaseMs)+(res.UploadLoaded.ThroughputMbps is { } um?$" · {um:F1} Mbps":"");
        LoadLatencySummaryText.Text=res.PlainSummary;
        LoadLatencyCaveatText.Text=res.Caveat;
        LoadLatencyTechBox.Text=res.TechnicalDetails;
    }

    void LoadLatencyCancelClick(object sender,RoutedEventArgs e)=>CancelLoadLatency();

    void CancelLoadLatency()
    {
        loadCts?.Cancel();
        LoadLatencyCancelBtn.IsEnabled=false;
    }
}
