using System.Windows;
using System.Windows.Controls;

namespace NetworkLedger;

partial class DevicesPane : UserControl
{
    NetworkView? network;
    DeviceBook book=new();
    RouterLink? link;
    RouterSnapshot? snapshot;
    readonly Dictionary<string,SwitchBinding> mappings=new();
    Client? selected;
    List<Client> shown=[];
    bool busy,updating,stopped,remembered;
    string directory="",desiredAdapter="";
    Action<string>? notify;
    internal Func<List<NetworkView>> Networks=LocalNetwork.Read;
    internal Action<List<NetworkView>>? CheckGateways;
    internal bool AlertsEnabled {get;set;}=true;
    string Store=>Path.Combine(directory,network!.Key+".json");
    static Visibility VisibleIf(bool active)=>active?Visibility.Visible:Visibility.Collapsed;

    public DevicesPane()
    {
        InitializeComponent();
        Mode.ItemsSource=new[]{"All devices","Confirmed","Review","Known","History"};
        Mode.SelectedIndex=0;
        var last=GridClients.Columns[3];
        SizeChanged+=(_,_)=>
        {
            if(ActualWidth<855) GridClients.Columns.Remove(last);
            else if(!GridClients.Columns.Contains(last)) GridClients.Columns.Add(last);
        };
    }

    internal void Initialize(string history,Action<string> alert)
    {
        directory=Path.GetFullPath(Path.Combine(history,"..","Networks"));
        notify=alert;
    }

    internal void Pulse()
    {
        if(IsVisible || AlertsEnabled || CheckGateways!=null || remembered || Directory.Exists(directory)) _=RefreshNetwork();
    }
    void Notice(string text="")
    {
        Feedback.Text=text;
        Note.Visibility=VisibleIf(text!="");
    }
    void SetBusy(bool state)
    {
        busy=state;
        Adapters.IsEnabled=ReloadButton.IsEnabled=LinkButton.IsEnabled=Manage.IsEnabled=Bind.IsEnabled=
            MapButton.IsEnabled=UnmapButton.IsEnabled=Remember.IsEnabled=Alerts.IsEnabled=!state;
        Remember.IsEnabled=!state && network is {Key.Length:>0};
        Alerts.IsEnabled=!state && network!=null;
    }
    void Disconnect()
    {
        link?.Dispose();
        link=null;snapshot=null;mappings.Clear();
        Secret.Clear();Switches.ItemsSource=null;
        ImportText.Clear();ImportPanel.Visibility=Visibility.Collapsed;
        Integration.Visibility=Visibility.Collapsed;
        Inventory.Visibility=Visibility.Visible;
    }
    internal void Stop()
    {
        stopped=true;
        Disconnect();
        if(remembered && book.Dirty) Persist();
    }
    void Persist()
    {
        if(!remembered) return;
        try {book.Save(Store);}
        catch(Exception ex){Notice("Could not save device history. "+ex.Message);}
    }
    void ChangeNetwork(NetworkView? current)
    {
        if(remembered && book.Dirty) Persist();
        Disconnect();
        network=current;book=new(){Notify=true};remembered=false;
        selected=null;Query.Clear();Mode.SelectedIndex=0;
        if(current is {Key.Length:>0} && File.Exists(Store))
        {
            book=DeviceBook.Load(Store);
            remembered=book.Initialized;
        }
    }

    internal async Task RefreshNetwork()
    {
        if(stopped || busy || Integration.Visibility==Visibility.Visible || ImportPanel.Visibility==Visibility.Visible) return;
        SetBusy(true);
        try
        {
            var networks=await Task.Run(Networks);
            if(stopped) return;
            CheckGateways?.Invoke(networks);
            var view=networks.FirstOrDefault(n=>n.AdapterId==desiredAdapter)??networks.FirstOrDefault();
            updating=true;
            Adapters.ItemsSource=networks;
            Adapters.SelectedItem=view;
            if(network?.Key!=view?.Key || network?.Label!=view?.Label || network?.Address!=view?.Address)
                ChangeNetwork(view);
            network=view;
            updating=false;
            Remember.IsChecked=remembered;
            Alerts.IsChecked=book.Notify;
            OpenButton.IsEnabled=view!=null;
            if(view==null)
            {
                SourceText.Text="Connect to Wi-Fi or Ethernet with a private IPv4 gateway.";
                Notice();ShowList();return;
            }
            if(!IsVisible && !AlertsEnabled && !remembered && link==null) return;
            snapshot=null;
            string warning=view.Key==""?"Router identity unavailable. Saving and router linking are disabled.":"";
            if(link!=null)
            {
                try{snapshot=await link.Read();}
                catch(Exception ex){warning="Router link unavailable. "+ex.Message;}
                if(stopped) return;
            }
            var fresh=book.Update(view,view.Neighbors.Concat(snapshot?.Devices??[]),DateTimeOffset.Now);
            SourceText.Text=$"This PC  {view.Address}   ·   {(snapshot==null?"Windows cache":"Windows + router link")}   ·   {DateTime.Now:t}   ·   Cached devices may be offline. The router can show more.";
            Notice(warning);
            if(remembered && book.Dirty) Persist();
            if(book.Notify && AlertsEnabled && fresh.Count>0)
                notify?.Invoke(fresh.Count==1?$"New device observed on {view.Adapter}: {fresh[0].Display} ({fresh[0].Ip})":
                    $"{fresh.Count} new devices observed on {view.Adapter}.");
            if(book.Notify && AlertsEnabled && book.Returns.Count>0)
                notify?.Invoke(book.Returns.Count==1?$"Device seen again on {view.Adapter}: {book.Returns[0].Display} ({book.Returns[0].Ip})":
                    $"{book.Returns.Count} devices seen again on {view.Adapter}.");
            ShowList();
        }
        catch(Exception ex)
        {
            Disconnect();
            network=null;book=new();remembered=false;
            OpenButton.IsEnabled=false;
            SourceText.Text="Device list unavailable.";
            Notice(ex.Message);
            ShowList();
        }
        finally{updating=false;SetBusy(false);}
    }

    void ShowList(string? focus=null)
    {
        if(!IsInitialized || Mode.SelectedIndex<0) return;
        string query=Query.Text.Trim();
        Hint.Visibility=VisibleIf(Query.Text.Length==0);
        var old=focus??selected?.Mac;
        shown=book.Clients.Where(c=>network!=null && !network.Protect(c.Mac,c.Ip) &&
            (c.Display+" "+c.Mac+" "+c.Ip+" "+c.RouterName+" "+c.Vendor).Contains(query,StringComparison.OrdinalIgnoreCase) &&
            (Mode.SelectedIndex switch{1=>c.Recent,2=>!c.Trusted,3=>c.Trusted,4=>c.Evidence=="History",_=>true}))
            .OrderByDescending(c=>c.Recent).ThenBy(c=>c.Trusted).ThenBy(c=>c.Display).ToList();
        updating=true;
        GridClients.ItemsSource=shown;
        GridClients.SelectedItem=shown.FirstOrDefault(c=>c.Mac==old)??shown.FirstOrDefault();
        updating=false;
        Counts.Text=$"{shown.Count} shown    ·    {shown.Count(c=>c.Recent)} confirmed";
        Blank.Text=shown.Count!=0?"":book.Clients.Count==0?
            "No other devices observed yet. Check the router’s client list for devices this PC cannot see.":"No matching devices.";
        ShowDetail(GridClients.SelectedItem as Client);
    }

    void ShowDetail(Client? client)
    {
        Detail.Visibility=VisibleIf(client!=null);
        SelectText.Visibility=VisibleIf(client==null);
        if(client!=selected && client!=null)
        {
            Alias.Text=client.Display;
            Known.IsChecked=client.Trusted;
            Detail.ScrollToTop();
        }
        selected=client;
        if(client==null) return;
        Hardware.Text=client.Mac;
        string vendor=client.Vendor!=""?"MAC vendor · "+client.Vendor:
            (Convert.ToByte(client.Mac[..2],16)&2)!=0?"Locally assigned MAC":"Vendor unknown";
        Info.Text=$"{client.Ip}   ·   {client.Evidence}\n{vendor}\nFirst observed {client.First.ToLocalTime():g}";
        Timeline.ItemsSource=client.Events.ToArray();
        Bind.Visibility=VisibleIf(link!=null);
        Bind.Content=mappings.ContainsKey(client.Mac)?"Change access switch":"Link access switch";
        Manage.Visibility=Visibility.Visible;
        if(!mappings.TryGetValue(client.Mac,out var binding))
        {
            AccessText.Text="Match this address in your router’s client list. Use Access control or Parental controls to pause or allow it.";
            Manage.Content="Copy MAC and open router";
        }
        else
        {
            var current=snapshot?.Switches.FirstOrDefault(x=>x.Id==binding.Id);
            if(current==null || !current.Available)
            {
                AccessText.Text="Switch unavailable. Refresh to check its state.";
                Manage.Visibility=Visibility.Collapsed;
                return;
            }
            bool allowed=binding.IsAllowed(current);
            AccessText.Text=$"Switch reports {(allowed?"allowed":"paused")}\n{current.Name}";
            Manage.Content=allowed?"Pause internet":"Resume internet";
        }
    }
    void Reload(object sender,RoutedEventArgs e)=>_=RefreshNetwork();
    void SwitchNetwork(object sender,SelectionChangedEventArgs e)
    {
        if(updating || busy || Adapters.SelectedItem is not NetworkView view) return;
        desiredAdapter=view.AdapterId;
        Disconnect();
        _=RefreshNetwork();
    }
    void Filtered(object sender,RoutedEventArgs e){if(!updating) ShowList();}
    void Pick(object sender,SelectionChangedEventArgs e){if(!updating) ShowDetail(GridClients.SelectedItem as Client);}
}
