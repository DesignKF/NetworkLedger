using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

partial class Dashboard
{
    int firewallTab; // 0 = Programs, 1 = Endpoints, 2 = Windows rules
    bool loadingSystemRules;
    List<EndpointRule> endpointRules=[];
    List<SystemFirewallRule> systemRules=[];

    void UpdateFirewallPills()
    {
        StylePill(FwTabPrograms,firewallTab==0);
        StylePill(FwTabEndpoints,firewallTab==1);
        StylePill(FwTabSystem,firewallTab==2);
    }

    void SwitchFirewallTab(object sender,RoutedEventArgs e)
    {
        firewallTab=sender==FwTabEndpoints?1:sender==FwTabSystem?2:0;
        UpdateFirewallPills();
        if(firewallTab!=2 && systemRules.Count>0)
        {
            systemRules=[];
            SystemRulesGrid.ItemsSource=null;
        }
        if(firewallTab==1) RefreshEndpointRules();
        else if(firewallTab==2) RefreshSystemRulesAsync();
        Refresh();
    }

    void InitializeFirewallControls()
    {
        UpdateFirewallPills();
        if(EndpointProto.Items.Count>0) return;
        EndpointProto.ItemsSource=new[]{"Any","TCP","UDP"};
        EndpointProto.SelectedIndex=0;
        EndpointDir.ItemsSource=new[]{"Both","Outbound","Inbound"};
        EndpointDir.SelectedIndex=0;
        EndpointProf.ItemsSource=new[]{"All profiles","Public only","Private & Domain"};
        EndpointProf.SelectedIndex=0;
    }

    void RefreshEndpointRules()
    {
        if(firewall==null) return;
        try
        {
            endpointRules=firewall.ReadEndpointRules();
            ShowEndpointRules();
        }
        catch(Exception ex){firewallError=ex.Message;}
    }

    void ShowEndpointRules()
    {
        var term=Search.Text.Trim();
        var rows=endpointRules.Where(r=>term=="" ||
            $"{r.RemoteAddress} {r.RemotePort} {r.Protocol} {r.Note}".Contains(term,StringComparison.OrdinalIgnoreCase)).ToList();
        EndpointGrid.ItemsSource=rows;
        TableTitle.Text=$"Blocked endpoints  ·  {rows.Count:N0}";
        Empty.Text=rows.Count==0?(term==""?"No IP or port blocks managed by Network Ledger.":"No matching endpoint rules."):"";
    }

    void AddEndpointRuleClick(object sender,RoutedEventArgs e)
    {
        if(!Available) return;
        string addr=EndpointAddress.Text.Trim();
        string port=EndpointPort.Text.Trim();
        string proto=(string?)EndpointProto.SelectedItem??"Any";
        int dir=EndpointDir.SelectedIndex switch { 1=>2, 2=>1, _=>3 };
        int prof=EndpointProf.SelectedIndex switch { 1=>4, 2=>3, _=>7 };
        var spec=new EndpointRule("",addr,port,proto,dir,prof,EndpointNote.Text.Trim());
        if(!Confirm($"Block {spec.TargetSummary} ({spec.DirectionText}, {spec.ProfileText} profiles)?\nThis rule persists in Windows Defender Firewall until removed.","Block IP / port")) return;
        Try(()=>
        {
            firewall!.BlockEndpoint(spec);
            EndpointAddress.Clear();EndpointPort.Clear();EndpointNote.Clear();
            RefreshEndpointRules();
            Refresh();
        });
    }

    void RemoveEndpointClick(object sender,RoutedEventArgs e)
    {
        if(!Available || ((Button)sender).DataContext is not EndpointRule rule) return;
        if(!Confirm($"Remove Windows Firewall block for {rule.TargetSummary}?","Remove endpoint block")) return;
        Try(()=>
        {
            firewall!.UnblockEndpoint(rule.Id);
            RefreshEndpointRules();
            Refresh();
        });
    }

    void BlockEndpointIp(string ip,string appName)
    {
        if(!Available) return;
        var spec=new EndpointRule("",ip,"","Any",3,7,"Blocked from "+appName);
        if(!Confirm($"Add a persistent Windows Firewall block for remote address {ip}?\nThis blocks all apps from communicating with {ip} until removed.","Block remote IP")) return;
        Try(()=>
        {
            firewall!.BlockEndpoint(spec);
            RefreshEndpointRules();
            Feedback.Show($"Blocked remote IP {ip} in Windows Defender Firewall.",false);
        });
    }

    async void RefreshSystemRulesAsync()
    {
        if(loadingSystemRules || firewall==null) return;
        loadingSystemRules=true;
        TableTitle.Text="Windows Firewall rules  ·  Loading…";
        try
        {
            var list=await Task.Run(()=>new Firewall().ReadAllSystemRules());
            if(closed) return;
            systemRules=list;
            ShowSystemRules();
        }
        catch(Exception ex){if(!closed) firewallError=ex.Message;}
        finally{loadingSystemRules=false;}
    }

    void ShowSystemRules()
    {
        var term=Search.Text.Trim();
        var rows=systemRules.Where(r=>term=="" ||
            $"{r.Name} {r.Group} {r.Application} {r.Action} {r.Direction} {r.Profiles}".Contains(term,StringComparison.OrdinalIgnoreCase)).ToList();
        SystemRulesGrid.ItemsSource=rows;
        TableTitle.Text=$"Windows Defender Firewall  ·  {rows.Count:N0} rules";
        Empty.Text=rows.Count==0?"No matching Windows Firewall rules.":"";
    }

    void BlockProgramWithOptions(string path)
    {
        if(!Available) return;
        var existing=firewall!.ReadProfiles().GetValueOrDefault(path);
        var dialog=new FirewallRuleDialog(path,existing.Directions==0?3:existing.Directions,existing.Profiles==0?7:existing.Profiles){Owner=this};
        if(dialog.ShowDialog()!=true) return;
        Try(()=>firewall!.Block(path,dialog.DirectionMask,dialog.ProfileMask));
        ReadFirewall();
        Refresh();
    }
}
