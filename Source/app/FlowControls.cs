using System.Net;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

partial class Dashboard
{
    readonly CancellationTokenSource lifetime=new();
    readonly Threats threats=new();
    FlowBook flowBook=null!;
    string ListFile=>Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..","threats.txt"));
    Dictionary<string,List<string>> dns=new();
    bool readingDns,selecting;
    string? dnsWarning;
    Flow? chosen;
    int inspectionVersion;
    FlowKey? inspected;
    void ResetInspection()
    {
        inspectionVersion++;
        inspected=null;
        InspectionNotice.Clear();
    }
    readonly Queue<Sample> trend=new();
    List<Flow> filtered=[];
    void InitializeFlows()
    {
        flowBook=new(ledger.DirectoryPath);
        FlowMode.ItemsSource=new[]{"Recent","Active · 10 sec","By application","By address","By port"};
        FlowMode.SelectedIndex=0;RememberFlows.IsChecked=flowBook.SaveEnabled;
        Devices.CheckGateways=networks=>
        {
            if(!alerts.Options.Review || closed) return;
            foreach(var n in networks)
                if(IPAddress.TryParse(n.Address,out var ip) && threats.Gateway(n,profiles.Resolve(ip),DateTimeOffset.Now) is Alert a) AddAlert(a);
        };
        try { if(File.Exists(ListFile)) threats.List=new(File.ReadLines(ListFile));ShowListStatus(); }
        catch(Exception ex){ListStatus.Text=ex.Message;}
        if(File.Exists(CountryFile)) LoadCountry(false);
    }
    void ShowListStatus()
    {
        ListStatus.Text=threats.List.Count==0?"No threat list yet. Update to enable IP and host checks.":
            $"{threats.List.Count:N0} indicators · downloaded {File.GetLastWriteTime(ListFile):g}. Refresh regularly. "+dnsWarning;
    }
    async void UpdateList(object sender,RoutedEventArgs e)
    {
        ListUpdate.IsEnabled=false;ListStatus.Text="Downloading IP and domain lists…";
        try
        {
            threats.List=await Task.Run(()=>Indicators.Update(ListFile,lifetime.Token));
            if(!closed){ShowListStatus();ReadDns();}
        }
        catch(Exception ex){if(!closed) ListStatus.Text="Update failed. "+ex.Message;}
        finally{ListUpdate.IsEnabled=true;}
    }
    internal static Dictionary<string,List<string>> DnsSnapshot()
    {
        var result=new Dictionary<string,List<string>>();
        dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!;
        dynamic service=locator.ConnectServer(".",@"root\StandardCimv2");
        foreach(dynamic item in service.ExecQuery("SELECT Name,Data FROM MSFT_DNSClientCache WHERE Type=1 OR Type=28"))
        {
            string? name=item.Name;
            if(string.IsNullOrWhiteSpace(name) || !IPAddress.TryParse((string?)item.Data,out var address)) continue;
            string ip=address.ToString();
            if(!result.TryGetValue(ip,out var names)) result[ip]=names=new();
            if(names.Count<64) names.Add(name);
        }
        return result;
    }
    async void ReadDns()
    {
        if(readingDns) return;
        readingDns=true;
        try
        {
            dns=await Task.Run(DnsSnapshot);
            dnsWarning=null;
            if(!closed && alerts.Options.Review && threats.List.Count>0)
            {
                var now=DateTimeOffset.Now;
                foreach(var a in threats.CheckFlows(flowBook.Records.Where(f=>now-f.Last<TimeSpan.FromSeconds(35)),dns,now)) AddAlert(a);
            }
        }
        catch(Exception){dns=new();dnsWarning="DNS cache unavailable. Only IP addresses are checked.";}
        finally{bandwidth.Dns=dns;readingDns=false;if(!closed && ListUpdate.IsEnabled) ShowListStatus();}
    }
    void ProcessFlows(Dictionary<string,Counters> bytes,double elapsed)
    {
        if(ticks%20==1 && (FlowNav.IsChecked==true || threats.List.Count>0 || bandwidth.Limits.Any(c=>c.Host))) ReadDns();
        if(capture==null) return;
        var now=DateTimeOffset.Now;
        var changes=flowBook.Record(capture.Flows,now,bandwidth.Quotas.Counter(bandwidth.Limits,bandwidth.Dns,DateTime.Today));
        if(alerts.Options.Review)
        {
            foreach(var a in threats.CheckFlows(changes,dns,now)) AddAlert(a);
            foreach(var a in threats.Spikes(bytes,elapsed,now)) AddAlert(a);
        }
        if(chosen!=null && FlowNav.IsChecked==true)
        {
            var next=changes.FirstOrDefault(x=>x.Key==chosen.Key);
            long up=next==null?0:Math.Max(0,next.Sent-chosen.Sent),down=next==null?0:Math.Max(0,next.Received-chosen.Received);
            if(next!=null) chosen=next;
            trend.Enqueue(new(lastTick,AppChart.IsChecked==true?bytes.GetValueOrDefault(chosen.Key.App):new(up,down,0,0),Math.Max(.001,elapsed)));
            while(trend.Count>61) trend.Dequeue();
        }
    }
    void ToggleFlows(object sender,RoutedEventArgs e)
    {
        bool save=RememberFlows.IsChecked==true;
        if(Confirm(save?"Save up to 10,000 recent connections including IP addresses, ports and executable paths on this PC?":
            "Stop saving and delete the saved connection log? Current rows remain in memory.","Connection history"))
            Try(()=>flowBook.Toggle(save));
        RememberFlows.IsChecked=flowBook.SaveEnabled;
    }
    void ClearFlows(object sender,RoutedEventArgs e)
    {
        if(!Confirm("Clear recent connections, including any saved connection log? Usage totals stay unchanged.","Clear connections")) return;
        ResetInspection();flowBook.Clear();chosen=null;trend.Clear();ShowFlows();
    }
    void FlowChanged(object sender,RoutedEventArgs e)
    {
        if(!ready) return;
        ResetInspection();chosen=null;trend.Clear();ShowFlows();
    }
    IEnumerable<string> Hosts(Flow f)=>dns.GetValueOrDefault(f.Key.Ip)??[];
    void FilterMenuClick(object sender,RoutedEventArgs e)
    {
        var menu=new ContextMenu{PlacementTarget=FilterMenu,Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom};
        var query=FlowQuery.Text.Trim();
        bool existing=view.Searches.Contains(query,StringComparer.OrdinalIgnoreCase);
        var save=new MenuItem{Header=existing?"Remove current filter":"Save current search on this PC",
            IsEnabled=query!="" && (existing || view.Searches.Count<30)};
        save.Click+=(_,_)=>
        {
            if(existing) view.Searches.RemoveAll(s=>s.Equals(query,StringComparison.OrdinalIgnoreCase));
            else view.Searches.Add(query);
            SaveView();
        };
        menu.Items.Add(save);
        foreach(var term in view.Searches)
        {
            var item=new MenuItem{Header=new TextBlock{Text=term,MaxWidth=400,TextTrimming=TextTrimming.CharacterEllipsis}};
            item.Click+=(_,_)=>FlowQuery.Text=term;
            menu.Items.Add(item);
        }
        menu.IsOpen=true;
    }
    internal void ShowFlows(DateTimeOffset? at=null)
    {
        int mode=FlowMode.SelectedIndex;
        var query=FlowQuery.Text.Trim();
        var now=at??DateTimeOffset.Now;
        var scope=Scope;
        filtered=flowBook.Records.Where(f=>(scope==Scope.All || (scope==Scope.Local)==f.Local) &&
            (mode!=1 || now-f.Last<TimeSpan.FromSeconds(10)) && (query=="" ||
             $"{f.Key.App} {f.Key.Pid} {f.Endpoint} {f.Key.LocalPort} {f.Protocol}".Contains(query,StringComparison.OrdinalIgnoreCase)
             || Hosts(f).Any(name=>name.Contains(query,StringComparison.OrdinalIgnoreCase)))).OrderByDescending(f=>f.Last).ToList();
        selecting=true;
        int count=filtered.Count;
        bool retained=false;
        if(mode>=2)
        {
            var groups=filtered.GroupBy(f=>mode==2?f.Key.App:mode==3?f.Key.Ip:f.Key.Port.ToString(),StringComparer.OrdinalIgnoreCase)
                .Select(g=>new{Name=mode==2?g.First().Name:"All apps",Endpoint=mode==2?"All addresses":g.Key,Protocol=g.Count()+" rows",
                    Network=Scope==Scope.External?"Internet":Scope.ToString(),Bytes=g.Sum(f=>f.Received+f.Sent),When=g.First().When})
                .OrderByDescending(x=>x.Bytes).Select(x=>new{Individual=false,x.Name,x.Endpoint,x.Protocol,x.Network,Total=Usage.Size(x.Bytes),x.When}).ToArray();
            if(FlowTable.ItemsSource is not IEnumerable<object> old || !old.SequenceEqual(groups)) FlowTable.ItemsSource=groups;
            count=groups.Length;chosen=null;
        }
        else
        {
            // Retain an inspected record even when it ages out of the active window.
            var visible=filtered;
            if(chosen is {} pinned && inspected==pinned.Key && !filtered.Any(f=>f.Key==pinned.Key) &&
                (scope==Scope.All || (scope==Scope.Local)==pinned.Local))
            {
                visible=[pinned,..filtered];
                retained=true;
            }
            if(FlowTable.ItemsSource is not List<Flow> old || !old.SequenceEqual(visible)) FlowTable.ItemsSource=visible;
            chosen=visible.FirstOrDefault(f=>f.Key==chosen?.Key);
            FlowTable.SelectedItem=chosen;
            if(chosen==null && inspected!=null) ResetInspection();
            if(retained) FlowTable.ScrollIntoView(chosen);
        }
        selecting=false;
        FlowSummary.Text=(retained?"Showing recorded selection · ":"")+$"{count:N0} {(mode>=2?"groups":"connections")} · {Usage.Size(filtered.Sum(f=>f.Sent+f.Received))} · Search by app, cached host, IP, port or PID · {(flowBook.SaveEnabled?"Saved locally":"In memory only")}";
        ShowFlowDetail();
    }
    void SelectFlow(object sender,SelectionChangedEventArgs e)
    {
        if(selecting || !ready) return;
        ResetInspection();
        chosen=FlowTable.SelectedItem as Flow;trend.Clear();ShowFlowDetail();
    }
    void ShowFlowDetail()
    {
        var f=chosen;
        FlowGraph.Visibility=ShowIf(f!=null);
        FlowRule.IsEnabled=f!=null && Usage.LooksLikeExe(f.Key.App) && !Firewall.IsProtected(f.Key.App) && File.Exists(f.Key.App);
        FlowBlock.IsEnabled=FlowRule.IsEnabled && Available;
        if(f==null){FlowDetail.Text=FlowMode.SelectedIndex>=2?"Switch to Recent to inspect individual connections.":"Select a row to inspect the connection and its live rate.";return;}
        FlowBlock.Content=blocked.ContainsKey(f.Key.App)?"Unblock app":"Block app";
        var names=string.Join(", ",Hosts(f).Take(2));
        FlowDetail.Text=$"{f.Key.App} · PID {f.Key.Pid}\nLocal port {f.Key.LocalPort} · {f.Endpoint} · ↓ {Usage.Size(f.Received)}   ↑ {Usage.Size(f.Sent)}"+
            (names==""?"":"\nCached names · "+names);
        if(countries!=null && !f.Local) FlowDetail.Text+=" · "+countries.Lookup(f.Key.Ip);
        FlowGraph.Live(trend,AppChart.IsChecked==true?Scope:Scope.All,60,lastTick,false);
    }
    void ChangeTrend(object sender,RoutedEventArgs e){trend.Clear();ShowFlowDetail();}
    Countries? countries;
    string CountryFile=>Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..","dbip-country.csv.gz"));
    void CountryUpdate(object sender,RoutedEventArgs e)=>LoadCountry(true);
    async void LoadCountry(bool download)
    {
        CountryButton.IsEnabled=false;CountryStatus.Text="Loading country data…";
        Countries? loaded=null;
        string status;
        try
        {
            var path=CountryFile;
            loaded=download?await Task.Run(()=>Countries.Download(path,lifetime.Token)):await Task.Run(()=>Countries.Load(path));
            status=$"IP geolocation by DB-IP.com · CC BY 4.0 · Updated {File.GetLastWriteTime(path):d}";
        }
        catch(Exception ex){status="Country data unavailable · "+ex.Message;}
        if(Dispatcher.HasShutdownStarted) return;
        _=Dispatcher.BeginInvoke(new Action(()=>
        {
            if(closed) return;
            if(loaded!=null) countries=loaded;
            CountryStatus.Text=status;
            CountryButton.IsEnabled=true;
        }));
    }
    async void InspectFlow(object sender,RoutedEventArgs e)
    {
        if(chosen is not { } f) return;
        int version=++inspectionVersion;
        inspected=f.Key;
        InspectionNotice.Show("Checking this process…",false);
        try
        {
            string result=await Task.Run(()=>Inspection.Describe(f));
            if(!closed && version==inspectionVersion && chosen?.Key==f.Key)
            {
                InspectionNotice.Show(result,result==Inspection.Unverified);
                FlowTable.ScrollIntoView(chosen);
            }
        }
        catch(Exception ex)
        {
            if(!closed && version==inspectionVersion && chosen?.Key==f.Key)
                InspectionNotice.Show("Cannot inspect this process. "+ex.Message);
        }
    }
    async void AuditClick(object sender,RoutedEventArgs e)
    {
        var button=(Button)sender;
        button.IsEnabled=false;
        try
        {
            var decisions=await Task.Run(Inspection.FirewallEvents);
            if(closed) return;
            if(decisions.Count==0){Feedback.Show("No firewall decisions were found. Windows must already audit Filtering Platform connections. Network Ledger does not change audit policy.",false);return;}
            var table=new DataGrid{ItemsSource=decisions,IsReadOnly=true,CanUserAddRows=false,AutoGenerateColumns=true,
                ColumnWidth=new DataGridLength(1,DataGridLengthUnitType.Star),CanUserResizeColumns=true};
            new Window{Owner=this,Background=Appearance.Brush("BaseFill"),Foreground=Appearance.Brush("Ink"),Title="Windows filtering audit · Up to 500 recent decisions",Content=table,
                Width=Math.Min(1120,ActualWidth),Height=540,WindowStartupLocation=WindowStartupLocation.CenterOwner}.Show();
        }
        catch(Exception ex){if(!closed) ShowError("Cannot read the Windows Security log. "+ex.Message);}
        finally{button.IsEnabled=true;}
    }
    void RuleForFlow(object sender,RoutedEventArgs e)
    {
        if(chosen is not { } f) return;
        ShowCap(f.Key.App);
        CapAddress.Text=f.Key.Ip;CapPort.Text=f.Key.Port.ToString();CapLocal.Text=f.Key.LocalPort.ToString();
        CapProtocol.SelectedItem=f.Key.Tcp?"TCP":"UDP";
    }
    void BlockForFlow(object sender,RoutedEventArgs e){if(chosen!=null) ApplyBlock(chosen.Key.App,!blocked.ContainsKey(chosen.Key.App));}
    void ExportFlows(StreamWriter writer)
    {
        writer.WriteLine("Start,Last,Executable,PID,Remote IP,Port,Local port,Protocol,Network,Sent,Received");
        foreach(var f in filtered) writer.WriteLine(string.Join(",",f.Start.ToString("O"),f.Last.ToString("O"),Usage.Csv(f.Key.App),f.Key.Pid,
            Usage.Csv(f.Key.Ip),f.Key.Port,f.Key.LocalPort,f.Protocol,f.Network,f.Sent,f.Received));
    }
}
