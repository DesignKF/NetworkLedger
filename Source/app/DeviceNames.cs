using System.Net;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

sealed record NameHint(string Name,string Source);

partial class DevicesPane
{
    internal Func<Dictionary<string,NameHint>> ReadHints=WindowsNames;
    internal Func<string,Task<string>> ResolveName=Lookup;
    internal Func<NetworkView,IReadOnlyList<(string Ip,bool NeedName,bool NeedType)>,CancellationToken,Task<Dictionary<string,LanHint>>> DiscoverLan=LanDiscovery.DiscoverAsync;
    DateTimeOffset nextHints;
    bool readingHints,lookingUp;

    static Dictionary<string,NameHint> WindowsNames()
    {
        var hints=new Dictionary<string,NameHint>();
        try
        {
            foreach(var (ip,names) in Dashboard.DnsSnapshot())
            {
                var local=names.Select(n=>n.TrimEnd('.')).Where(n=>!n.Contains('.') ||
                    n.EndsWith(".local",StringComparison.OrdinalIgnoreCase) || n.EndsWith(".lan",StringComparison.OrdinalIgnoreCase) ||
                    n.EndsWith(".home.arpa",StringComparison.OrdinalIgnoreCase))
                    .Select(Client.CleanName).Where(n=>n!="").Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if(local.Count==1) hints[ip]=new(local[0],"Windows DNS cache");
            }
        }
        catch(Exception) { } // Optional Windows providers can be disabled.
        try
        {
            dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator",true)!)!;
            dynamic service=locator.ConnectServer(".",@"root\cimv2");
            var ports=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(dynamic port in service.ExecQuery("SELECT Name,HostAddress FROM Win32_TCPIPPrinterPort"))
                if(port.Name is string id && port.HostAddress is string address && IPAddress.TryParse(address,out _))
                    ports[id]=address;
            if(ports.Count!=0)
                foreach(dynamic printer in service.ExecQuery("SELECT Name,PortName FROM Win32_Printer"))
                    if(printer.PortName is string id && ports.TryGetValue(id,out string? ip) &&
                       Client.CleanName((string?)printer.Name) is {Length:>0} name)
                        hints[ip]=new(name,"Windows printer port");
        }
        catch(Exception) { }
        return hints;
    }

    // Only use unambiguous local hints for a currently observed address. Do not
    // copy an IP-based hint into a saved alias or carry it across a network change.
    static bool Unique(List<NetworkView> views,NetworkView expected,string ip,string mac)
    {
        var routes=views.Where(v=>v.OnLink(ip)).ToList();
        if(routes.Count!=1 || expected.Key=="" || routes[0].Key!=expected.Key) return false;
        var entries=routes[0].Neighbors.Where(n=>n.Ip==ip).ToList();
        return entries.Any(n=>n.Mac==mac && n.Reachable) && entries.All(n=>n.Mac==mac);
    }

    static void ApplyLanHint(Client client,LanHint extra)
    {
        if(extra.Hostname!="" && client.WindowsHint=="")
        {
            client.WindowsHint=extra.Hostname;
            client.HintSource=extra.Source;
        }
        if(extra.Model!="" && client.TransientModel=="") client.TransientModel=extra.Model;
        if(extra.Manufacturer!="" && client.TransientManufacturer=="") client.TransientManufacturer=extra.Manufacturer;
        if(extra.DeviceType!="" && client.TransientType=="") client.TransientType=extra.DeviceType;
    }

    async void RefreshHints(NetworkView view,List<NetworkView> views,bool force=false)
    {
        if(readingHints || !IsVisible || (!force && DateTimeOffset.UtcNow<nextHints) || view.Key=="") return;
        var target=book;
        var candidates=target.Clients.Where(c=>c.Recent && (Unique(views,view,c.Ip,c.Mac) || view.OnLink(c.Ip)))
            .Select(c=>(Client:c,c.Ip)).ToArray();
        if(candidates.Length==0) return;
        readingHints=true;
        nextHints=DateTimeOffset.UtcNow.AddSeconds(45);
        try
        {
            var hints=await Task.Run(ReadHints);
            var passiveLan=lanDiscovery?.Snapshot();
            if(stopped || suspended || book!=target || network?.Key!=view.Key) return;
            foreach(var (client,ip) in candidates)
            {
                if(!client.Recent || client.Ip!=ip) continue;
                var hint=hints.GetValueOrDefault(ip);
                if(hint!=null)
                {
                    client.WindowsHint=hint.Name;
                    client.HintSource=hint.Source;
                }
                if(passiveLan!=null && passiveLan.TryGetValue(ip,out var extra))
                    ApplyLanHint(client,extra);
            }
            if(IsVisible) ShowList();

            if(DiscoveryCheck.IsChecked==true)
            {
                var probeTargets=candidates.Select(x=>(
                    x.Ip,
                    NeedName:string.IsNullOrEmpty(x.Client.RouterName) && string.IsNullOrEmpty(x.Client.ImportedName) &&
                             string.IsNullOrEmpty(x.Client.ResolvedName) && string.IsNullOrEmpty(x.Client.WindowsHint),
                    NeedType:string.IsNullOrEmpty(x.Client.CustomType) && string.IsNullOrEmpty(x.Client.ReportedType) &&
                             string.IsNullOrEmpty(x.Client.TransientType) && x.Client.TypeLabel=="Device"
                )).ToArray();
                using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var activeLan=await DiscoverLan(view,probeTargets,cts.Token);
                if(stopped || suspended || book!=target || network?.Key!=view.Key) return;
                bool updated=false;
                foreach(var (client,ip) in candidates)
                {
                    if(!client.Recent || client.Ip!=ip) continue;
                    if(activeLan.TryGetValue(ip,out var extra))
                    {
                        ApplyLanHint(client,extra);
                        updated=true;
                    }
                }
                if(updated && IsVisible) ShowList();
            }
        }
        catch(Exception){ /* Names are optional. Keep the observed addresses available. */ }
        finally{readingHints=false;}
    }

    static async Task<string> Lookup(string ip)
    {
        try
        {
            var result=await Dns.GetHostEntryAsync(IPAddress.Parse(ip)).WaitAsync(TimeSpan.FromSeconds(4));
            var name=result.AddressList.Any(a=>a.ToString()==ip)?Client.CleanName(result.HostName):"";
            if(name!="") return name;
        }
        catch(Exception) { }
        return await LanDiscovery.QueryNetBiosAsync(ip,CancellationToken.None);
    }

    async void LookupClick(object sender,RoutedEventArgs e)
    {
        if(lookingUp || selected is not {} client || network is not {} view || !Active(client) || !client.Recent) return;
        lookingUp=true;
        LookupButton.IsEnabled=false;
        LookupButton.Content="Looking up…";
        var ip=client.Ip;
        bool MatchesNow()=>Unique(Networks(),view,ip,client.Mac);
        try
        {
            if(!await Task.Run(MatchesNow)) {Notice("Windows cannot confirm this address on a single network.");return;}
            var name=await ResolveName(ip);
            if(!await Task.Run(MatchesNow) || stopped || suspended || client.Owner!=book || client.Ip!=ip || !client.Recent) return;
            if(name==""){Notice("No matching hostname found. You can import a router list or enter a name and type.");return;}
            client.ResolvedName=name;
            book.Changed();
            if(remembered && !Persist()) return;
            Notice("Resolved "+name+" for "+ip+".");
            ShowList();
        }
        catch(Exception){if(!stopped) Notice("Could not resolve a hostname for this device. You can import a router list or enter a name.");}
        finally
        {
            lookingUp=false;
            LookupButton.Content="Look up name";
            ShowDetail(selected);
        }
    }
    void ChooseType(object sender,RoutedEventArgs e)
    {
        if(sender is not Button {DataContext:Client client}) return;
        GridClients.SelectedItem=client;
        QuickEdit.Visibility=Visibility.Collapsed;
        ShowDetail(client);
        Detail.ScrollToTop();
        TypeChoice.Focus();
        TypeChoice.IsDropDownOpen=true;
    }
}
