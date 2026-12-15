using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

partial class ManagementWindow : Window
{
    const string VaultKey="remote-hosts";
    readonly Func<Request,bool,Reply> respond;
    readonly SecretVault? vault;
    readonly CancellationTokenSource stop=new();
    readonly Dictionary<string,string> hosts=new(StringComparer.OrdinalIgnoreCase);
    Management? host;
    bool allowed,loadingHosts;
    string target="",pin="";
    internal ManagementWindow(Func<Request,bool,Reply> respond,SecretVault? vault=null)
    {
        InitializeComponent();
        this.respond=respond;
        this.vault=vault;
        Account.Text=WindowsIdentity.GetCurrent().Name;
        Closed+=(_,_)=>{stop.Cancel();host?.Dispose();};
        Computer.TextChanged+=Reset;Expected.TextChanged+=Reset;
        LoadSavedHosts();
    }
    void LoadSavedHosts()
    {
        hosts.Clear();
        if(vault?.Get(VaultKey) is string json)
        {
            try
            {
                var loaded=JsonSerializer.Deserialize<Dictionary<string,string>>(json);
                if(loaded!=null) foreach(var (k,v) in loaded) if(!string.IsNullOrWhiteSpace(k) && v?.Length==64) hosts[k.Trim()]=v;
            }
            catch(Exception){}
        }
        RefreshSavedHostsCombo();
    }
    void RefreshSavedHostsCombo()
    {
        loadingHosts=true;
        var items=new List<string>{"Saved hosts…"};
        items.AddRange(hosts.Keys.OrderBy(k=>k,StringComparer.OrdinalIgnoreCase));
        SavedHosts.ItemsSource=items;
        SavedHosts.SelectedIndex=0;
        loadingHosts=false;
    }
    void SaveHostsToVault()
    {
        if(vault==null) return;
        try{vault.Set(VaultKey,JsonSerializer.Serialize(hosts));}
        catch(Exception ex){Status.Text="Could not save hosts. "+ex.Message;}
    }
    void SelectSavedHost(object sender,SelectionChangedEventArgs e)
    {
        if(loadingHosts || SavedHosts.SelectedIndex<=0 || SavedHosts.SelectedItem is not string name) return;
        if(hosts.TryGetValue(name,out var savedPin))
        {
            Computer.Text=name;
            Expected.Text=savedPin;
        }
    }
    void SaveHostClick(object sender,RoutedEventArgs e)
    {
        string c=Computer.Text.Trim(),p=Expected.Text.Trim();
        if(string.IsNullOrWhiteSpace(c) || p.Length!=64 || !p.All(char.IsAsciiHexDigit))
        {Status.Text="Enter a valid host name and 64-character SHA-256 fingerprint before saving.";return;}
        hosts[c]=p.ToUpperInvariant();
        SaveHostsToVault();
        RefreshSavedHostsCombo();
        Status.Text="Saved "+c+" to encrypted vault.";
    }
    void RemoveHostClick(object sender,RoutedEventArgs e)
    {
        string c=Computer.Text.Trim();
        if(hosts.Remove(c))
        {
            SaveHostsToVault();
            RefreshSavedHostsCombo();
            Status.Text="Removed "+c+" from saved hosts.";
        }
    }
    void Reset(object sender,TextChangedEventArgs args)
    {
        Apps.ItemsSource=RemoteFlowsGrid.ItemsSource=RemoteAlertsGrid.ItemsSource=RemoteRulesGrid.ItemsSource=null;
        RemoteStatusBanner.Visibility=Visibility.Collapsed;
        Edit.IsEnabled=allowed=false;
    }
    async void Toggle(object sender,RoutedEventArgs e)
    {
        if(host!=null){host.Dispose();return;}
        try
        {
            var sid=(SecurityIdentifier)new NTAccount(Account.Text.Trim()).Translate(typeof(SecurityIdentifier));
            if(!sid.IsAccountSid()) throw new ArgumentException("Choose a Windows account.");
            bool manage=Manage.IsChecked==true;
            host=new(sid);
            Account.IsEnabled=Manage.IsEnabled=false;
            Start.Content="Stop session";Fingerprint.Text=host.Pin;
            HostStatus.Text="Sharing on "+Environment.MachineName+" as "+Account.Text;
            await host.Serve(req=>respond(req,manage),s=>HostStatus.Text=DateTime.Now.ToShortTimeString()+" · "+s);
            HostStatus.Text="Sharing stopped.";
        }
        catch(Exception ex){HostStatus.Text=ex.Message;}
        finally
        {
            host?.Dispose();host=null;
            Start.Content="Start session";Fingerprint.Clear();Account.IsEnabled=Manage.IsEnabled=true;
        }
    }
    void SelectApp(object sender,SelectionChangedEventArgs e)
    {
        var item=Apps.SelectedItem as RemoteApp;
        Selected.Text=item?.Path??"";
        Edit.IsEnabled=allowed && RemoteTabs.SelectedIndex==0 && item is {Editable:true};
        Down.Text=item?.Download.ToString()??"";Up.Text=item?.Upload.ToString()??"";
    }
    void RemoteTabChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!IsLoaded || sender!=RemoteTabs) return;
        Edit.IsEnabled=allowed && RemoteTabs.SelectedIndex==0 && Apps.SelectedItem is RemoteApp {Editable:true};
        if(target!="" && pin.Length==64) Send(new(TabAction()));
    }
    string TabAction()=>RemoteTabs.SelectedIndex switch
    {
        1=>"connections",
        2=>"alerts",
        3=>"firewall",
        _=>"snapshot"
    };
    void Read(object sender,RoutedEventArgs e)
    {
        target=Computer.Text.Trim();pin=Expected.Text.Trim();Send(new(TabAction()));
    }
    void Apply(object sender,RoutedEventArgs e)
    {
        if(Apps.SelectedItem is not RemoteApp app || !allowed) return;
        if(!int.TryParse(Down.Text,out int down)|| !int.TryParse(Up.Text,out int up) || down is <0 or >1000000 || up is <0 or >1000000)
        {Status.Text="Use 0 to 1,000,000 KiB/s. Zero is unlimited.";return;}
        if(DecisionDialog.Ask(this,"Change remote rates",$"Change rates on {target} for {app.Path}?\nDownload {Cap.Format(down)} · Upload {Cap.Format(up)}"))
            Send(new("rates",app.Path,down,up));
    }
    async void Send(Request request)
    {
        Refresh.IsEnabled=Computer.IsEnabled=Expected.IsEnabled=allowed=false;
        Status.Text="Connecting…";
        try
        {
            var result=await Management.Call(target,pin,request,stop.Token);
            allowed=result.Manage;
            if(result.Status is { } s)
            {
                RemoteStatusBanner.Text=$"{s.Machine}  ·  {(s.Recording?"Recording":"Paused")}  ·  ↓ {Usage.Rate(s.DownBps)}  ↑ {Usage.Rate(s.UpBps)}  ·  {s.ActiveApps} active apps  ·  {s.ActiveRules} firewall rules  ·  {s.AlertCount} alerts";
                RemoteStatusBanner.Visibility=Visibility.Visible;
            }
            if(request.Action is "snapshot" or "rates") Apps.ItemsSource=result.Apps;
            else if(request.Action=="connections") RemoteFlowsGrid.ItemsSource=result.Flows??[];
            else if(request.Action=="alerts") RemoteAlertsGrid.ItemsSource=result.Alerts??[];
            else if(request.Action=="firewall") RemoteRulesGrid.ItemsSource=result.FirewallRules??[];
            Edit.IsEnabled=allowed && RemoteTabs.SelectedIndex==0 && Apps.SelectedItem is RemoteApp {Editable:true};
            Status.Text=result.Error??(allowed?"Can edit basic rates. Zero is unlimited. Advanced and protected rules stay read-only.":"Read only");
        }
        catch(Exception ex){Status.Text=ex.Message;}
        finally{Refresh.IsEnabled=Computer.IsEnabled=Expected.IsEnabled=true;}
    }
}

partial class Dashboard
{
    ManagementWindow? management;
    void OpenManagement(object sender,RoutedEventArgs e)
    {
        if(management!=null){management.Activate();return;}
        management=new(Respond,Devices.Vault){Owner=this};
        management.Closed+=(_,_)=>management=null;
        management.Show();
    }
    internal Reply Respond(Request request,bool manage)
    {
        var liveRate=meter.Latest?.Rate(Scope.All)??default;
        var status=new RemoteStatus(Environment.MachineName,Recording,Available,liveRate.Down,liveRate.Up,
            meter.ActivePaths.Count(),blocked.Count,recent.Count);
        if(request.Action=="status")
            return new([],manage,null,Status:status);
        if(request.Action=="connections")
        {
            var flows=flowBook.Records.OrderByDescending(f=>f.Last).Take(1000)
                .Select(f=>new RemoteFlow(f.Name,f.Key.App,f.Endpoint,Hosts(f).FirstOrDefault()??"",f.Protocol,f.Received,f.Sent,f.RateBytes,f.Last))
                .ToArray();
            return new([],manage,null,Status:status,Flows:flows);
        }
        if(request.Action=="alerts")
        {
            var list=recent.Take(500).Select(a=>new RemoteAlert(a.Time,a.Kind,a.Title,a.Detail,a.Path)).ToArray();
            return new([],manage,null,Status:status,Alerts:list);
        }
        if(request.Action=="firewall")
        {
            var rules=new List<RemoteRule>();
            foreach(var (path,mask) in blocked.OrderBy(p=>p.Key,StringComparer.OrdinalIgnoreCase))
            {
                string dir=mask==3?"In & Out":mask==2?"Out":"In";
                rules.Add(new RemoteRule(Usage.FileName(path),dir,"Block",true,path));
            }
            if(Available && firewall!=null)
                foreach(var ep in firewall.ReadEndpointRules())
                    rules.Add(new RemoteRule(ep.RemoteAddress,ep.DirectionText,"Block",true,ep.TargetSummary));
            return new([],manage,null,Status:status,FirewallRules:rules.ToArray());
        }

        var today=DateOnly.FromDateTime(DateTime.Today);
        var data=ledger.Read(today,today);
        var caps=bandwidth.Limits.Where(c=>!c.Group).ToDictionary(c=>c.Path,StringComparer.OrdinalIgnoreCase);
        foreach(var path in caps.Keys) data.TryAdd(path,default);
        bool Editable(string path)
        {
            var old=caps.GetValueOrDefault(path);
            return !Firewall.IsProtected(path) && (old==null || (old with {Times=default})==new Cap(old.Path,old.Download,old.Upload)) && File.Exists(path);
        }
        if(request.Action=="rates")
        {
            var path=data.Keys.FirstOrDefault(p=>string.Equals(p,request.Path,StringComparison.OrdinalIgnoreCase));
            if(!manage || path==null || !Usage.LooksLikeExe(path) || !Editable(path) ||
                request.Download is <0 or >1000000 || request.Upload is <0 or >1000000)
                return new([],false,"Rate change denied.",Status:status);
            var change=new Cap(path,request.Download,request.Upload);
            bandwidth.Save(change);caps[path]=change;
            AddAlert(new(DateTimeOffset.Now,AlertKind.Device,"Remote rate change",change.Name+" · "+change.Describe(false)+" / "+change.Describe(true)));
        }
        else if(request.Action!="snapshot") return new([],false,"Unsupported request.");
        return new(data.Where(p=>Usage.LooksLikeExe(p.Key)).OrderByDescending(p=>p.Value.Sent(Scope.All)+p.Value.Received(Scope.All))
            .Take(2000).Select(p=>new RemoteApp(p.Key,p.Value.Received(Scope.All),p.Value.Sent(Scope.All),
                caps.GetValueOrDefault(p.Key)?.Download??0,caps.GetValueOrDefault(p.Key)?.Upload??0,manage && Editable(p.Key))).ToArray(),manage,Status:status);
    }
}
