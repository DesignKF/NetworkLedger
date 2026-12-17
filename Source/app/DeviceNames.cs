using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

sealed record NameHint(string Name,string Source,string Model="",string DeviceType="");

partial class DevicesPane
{
    internal Func<Dictionary<string,NameHint>> ReadHints=WindowsNames;
    internal Func<string,Task<string>> ResolveName=Lookup;
    internal Func<NetworkView,IReadOnlyList<(string Ip,bool NeedName,bool NeedType)>,CancellationToken,Task<Dictionary<string,LanHint>>> DiscoverLan=LanDiscovery.DiscoverAsync;
    readonly LanDiscoveryCache hintCache=new();
    DateTimeOffset nextHints;
    bool readingHints,lookingUp;

    static string CleanPrinterDriverModel(string? driver)
    {
        string value=(driver??"").Trim();
        if(value=="") return "";
        string lower=value.ToLowerInvariant();
        if(lower.Contains("microsoft") || lower.Contains("generic") || lower.Contains("ipp class") ||
            lower.Contains("onenote") || lower.Contains("print to pdf") || lower.Contains("xps document") || lower.Contains("fax"))
            return "";
        value=Regex.Replace(value,@"\b(Class Driver|PCL\s*-?\s*6|PCL\s*-?\s*5[ce]?|PostScript|PS\s*Driver|XPS\s*Driver|Universal\s*Print(?:ing)?|v4|Series|Driver)\b","",RegexOptions.IgnoreCase);
        value=Regex.Replace(value,@"\s{2,}"," ").Trim(' ','-','_','(',')',',');
        return Client.CleanModel(value);
    }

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
                foreach(dynamic printer in service.ExecQuery("SELECT Name,PortName,DriverName FROM Win32_Printer"))
                    if(printer.PortName is string id && ports.TryGetValue(id,out string? ip) &&
                       Client.CleanName((string?)printer.Name) is {Length:>0} name)
                    {
                        string model=CleanPrinterDriverModel((string?)printer.DriverName);
                        hints[ip]=new(name,"Windows printer port",model,"Printer");
                    }
        }
        catch(Exception) { }
        return hints;
    }

    // Only use unambiguous local hints for a currently observed address on a single network.
    // Never transfer hints when an IP is shared or reassigned to a different MAC.
    static bool Unique(List<NetworkView> views,NetworkView expected,string ip,string mac)
    {
        var routes=views.Where(v=>v.OnLink(ip)).ToList();
        if(routes.Count!=1 || expected.Key=="" || routes[0].Key!=expected.Key) return false;
        var entries=routes[0].Neighbors.Where(n=>n.Ip==ip).ToList();
        return entries.Any(n=>n.Mac==mac && n.Reachable) && entries.All(n=>n.Mac==mac);
    }

    static bool CanTrustIpOwner(List<NetworkView> views,NetworkView expected,DeviceBook target,Client client,string ip)
    {
        if(!client.Recent || client.Ip!=ip || expected.Key=="" || !expected.OnLink(ip)) return false;
        if(views.Count(v=>v.OnLink(ip))>1) return false;
        if(expected.Neighbors.Any(n=>n.Ip==ip && n.Mac!=client.Mac)) return false;
        if(target.Clients.Any(c=>c!=client && c.Recent && c.Ip==ip)) return false;
        return true;
    }

    internal static bool ApplyLanHint(Client client,LanHint extra,bool persist=true)
    {
        string friendly=extra.FriendlyName;
        string friendlySource=extra.FriendlyNameSource!=""?extra.FriendlyNameSource
            :(extra.Source is "UPnP" or "mDNS"?Client.SourceDevice:Client.SourceLocalService);
        string friendlyReason=extra.FriendlyNameReason!=""?extra.FriendlyNameReason
            :(extra.Source=="UPnP"?"UPnP device description":extra.Source=="mDNS"?"mDNS advertisement":extra.Source);

        string host=extra.Hostname;
        string hostSource=extra.HostnameSource!=""?extra.HostnameSource
            :(extra.Source is "mDNS" or "NetBIOS"?Client.SourceDevice:Client.SourceLocalService);
        string hostReason=extra.HostnameReason!=""?extra.HostnameReason
            :(extra.Source=="mDNS"?"mDNS hostname":extra.Source=="NetBIOS"?"NetBIOS name":extra.Source);

        string model=extra.Model;
        string modelSource=extra.ModelSource!=""?extra.ModelSource
            :(extra.Source is "UPnP" or "mDNS"?Client.SourceDevice:Client.SourceLocalService);
        string modelReason=extra.ModelReason!=""?extra.ModelReason
            :(extra.Source=="UPnP"?"UPnP device description":extra.Source=="mDNS"?"mDNS advertisement":extra.Source);

        string type=extra.DeviceType;
        string typeSource=extra.TypeSource!=""?extra.TypeSource
            :(extra.Source=="UPnP"?Client.SourceDevice:Client.SourceLocalService);
        string typeReason=extra.TypeReason!=""?extra.TypeReason
            :(extra.Source=="UPnP"?"UPnP device description":extra.Source!=""?extra.Source:"Local service advertisement");

        return client.ApplyDetectedEvidence(
            friendlyName:friendly,friendlySource:friendlySource,friendlyReason:friendlyReason,
            hostname:host,hostnameSource:hostSource,hostnameReason:hostReason,
            model:model,modelSource:modelSource,modelReason:modelReason,
            deviceType:type,typeSource:typeSource,typeReason:typeReason,
            manufacturer:extra.Manufacturer,persist:persist);
    }

    void InvalidateChangedIps(DeviceBook target)
    {
        foreach(var ip in target.ChangedIps)
        {
            lanDiscovery?.InvalidateIp(ip);
            hintCache.InvalidateIp(ip);
        }
    }

    async void RefreshHints(NetworkView view,List<NetworkView> views,bool force=false)
    {
        if(readingHints || !IsVisible || (!force && DateTimeOffset.UtcNow<nextHints) || view.Key=="") return;
        var target=book;
        InvalidateChangedIps(target);
        var candidates=target.Clients.Where(c=>CanTrustIpOwner(views,view,target,c,c.Ip))
            .Select(c=>(Client:c,c.Ip,c.Mac)).ToArray();
        if(candidates.Length==0) return;
        readingHints=true;
        nextHints=DateTimeOffset.UtcNow.AddSeconds(45);
        try
        {
            var hints=await Task.Run(ReadHints);
            var passiveLan=lanDiscovery?.Snapshot();
            if(stopped || suspended || book!=target || network?.Key!=view.Key) return;
            var now=DateTimeOffset.UtcNow;
            bool changed=false;
            var toProbe=new List<(Client Client,string Ip,string Mac)>();

            foreach(var (client,ip,mac) in candidates)
            {
                if(!CanTrustIpOwner(views,view,target,client,ip)) continue;
                var hint=hints.GetValueOrDefault(ip);
                if(hint!=null)
                {
                    if(hint.Source=="Windows printer port")
                    {
                        if(client.ApplyDetectedEvidence(
                            friendlyName:hint.Name,friendlySource:Client.SourceLocalService,friendlyReason:"Windows printer port",
                            model:hint.Model,modelSource:Client.SourceLocalService,modelReason:"Windows printer port",
                            deviceType:hint.DeviceType!=""?hint.DeviceType:"Printer",typeSource:Client.SourceLocalService,typeReason:"Windows printer port",
                            persist:true))
                            changed=true;
                    }
                    else
                    {
                        if(client.WindowsHint!=hint.Name || client.HintSource!=hint.Source)
                        {
                            client.WindowsHint=hint.Name;
                            client.HintSource=hint.Source;
                            changed=true;
                        }
                    }
                }
                if(passiveLan!=null && passiveLan.TryGetValue(ip,out var passive))
                {
                    if(ApplyLanHint(client,passive,persist:true)) changed=true;
                    hintCache.Set(view.Key,mac,ip,passive,now);
                }
                if(!force && hintCache.TryGet(view.Key,mac,ip,now,out var cached))
                {
                    if(cached!=null && ApplyLanHint(client,cached,persist:true)) changed=true;
                }
                else
                {
                    toProbe.Add((client,ip,mac));
                }
            }
            if(changed)
            {
                if(remembered && target.Dirty) Persist(target);
                if(IsVisible) ShowList();
            }

            if(DiscoveryCheck.IsChecked==true && toProbe.Count>0)
            {
                // Keep detecting in the background regardless of user overrides so Reset reveals the latest detected value.
                var probeTargets=toProbe.Select(x=>(
                    x.Ip,
                    NeedName:x.Client.NameIdentity.DetectedValue==Client.UnnamedLabel ||
                             (x.Client.DetectedNameSource!=Client.SourceDevice && x.Client.HostnameSource!=Client.SourceDevice),
                    NeedType:x.Client.TypeIdentity.DetectedValue==Client.SourceUnknown ||
                             x.Client.DetectedTypeSource!=Client.SourceDevice
                )).ToArray();
                using var cts=new CancellationTokenSource(TimeSpan.FromSeconds(4));
                var activeLan=await DiscoverLan(view,probeTargets,cts.Token);
                if(stopped || suspended || book!=target || network?.Key!=view.Key) return;
                var after=DateTimeOffset.UtcNow;
                bool updated=false;
                foreach(var (client,ip,mac) in toProbe)
                {
                    if(!CanTrustIpOwner(views,view,target,client,ip)) continue;
                    if(activeLan.TryGetValue(ip,out var extra))
                    {
                        hintCache.Set(view.Key,mac,ip,extra,after);
                        if(ApplyLanHint(client,extra,persist:true)) updated=true;
                    }
                    else
                    {
                        hintCache.Set(view.Key,mac,ip,null,after);
                    }
                }
                if(updated)
                {
                    if(remembered && target.Dirty) Persist(target);
                    if(IsVisible) ShowList();
                }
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
            client.ApplyDetectedEvidence(
                hostname:name,hostnameSource:Client.SourceLocalService,hostnameReason:"Windows DNS lookup",
                persist:true);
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
