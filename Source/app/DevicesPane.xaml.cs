using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;

namespace NetworkLedger;

sealed record TimelineRow(DeviceBook Book,Client? Device,Activity Event)
{
    public string Network=>Book.Title;
    public string Name=>Device?.Display??"Network";
    public string Mac=>Device?.Mac??"—";
}

partial class DevicesPane : UserControl
{
    NetworkView? network;
    DeviceBook book=new();
    readonly Dictionary<string,DeviceBook> saved=new();
    readonly HashSet<string> unreadable=new();
    RouterLink? link;
    IRouterClient? routerClient;
    LanDiscoveryListener? lanDiscovery;
    SecretVault? vault;
    readonly HashSet<string> attemptedAutoLink=new(StringComparer.Ordinal);
    RouterSnapshot? snapshot;
    readonly Dictionary<string,SwitchBinding> mappings=new();
    Client? selected;
    List<Client> shown=[];
    List<TimelineRow> events=[];
    bool confirming,busy,updating,stopped,remembered,loaded,inTimeline,suspended;
    string directory="",desiredAdapter="";
    DateTimeOffset nextPrune;
    Action<string>? notify;
    internal Func<List<NetworkView>> Networks=LocalNetwork.Read;
    internal Action<List<NetworkView>>? CheckGateways;
    internal bool AlertsEnabled {get;set;}=true;
    internal SecretVault? Vault=>vault;
    string Store=>Path.Combine(directory,network!.Key+".json");
    static Visibility VisibleIf(bool active)=>active?Visibility.Visible:Visibility.Collapsed;
    static readonly int[] days=[0,7,30,90,180,365];

    public DevicesPane()
    {
        updating=true;
        InitializeComponent();
        TypeChoice.ItemsSource=Client.TypeChoices;
        ProviderChoice.ItemsSource=new[]{"Home Assistant","OpenWrt (ubus)","UniFi Network","OPNsense","MikroTik RouterOS"};
        ProviderChoice.SelectedIndex=0;
        Mode.ItemsSource=new[]{"All statuses","Observed","Seen recently","Not seen recently","Cached only","Unknown","Review","Known","History"};
        EventKind.ItemsSource=new[]{"All events","First seen","Seen again","IP change","Recording gap","Cached entry","Import","Name or trust","Internet access"};
        Retention.ItemsSource=days.Select(d=>d==0?"All time":d+" days").ToArray();
        Mode.SelectedIndex=EventKind.SelectedIndex=Retention.SelectedIndex=0;
        updating=false;
        ShowList();
    }

    internal void Initialize(string history,Action<string> alert,SecretVault? secretVault=null)
    {
        directory=Path.GetFullPath(Path.Combine(history,"..","Networks"));
        vault=secretVault??new SecretVault(history);
        notify=alert;
        SystemEvents.PowerModeChanged+=PowerChanged;
    }

    void PowerChanged(object sender,PowerModeChangedEventArgs e)
    {
        var at=DateTimeOffset.Now;
        Dispatcher.BeginInvoke(new Action(()=>
        {
            if(stopped) return;
            if(e.Mode==PowerModes.Suspend)
            {
                suspended=true;
                Interrupt(at,"PC sleep");
            }
            if(e.Mode==PowerModes.Resume)
            {
                suspended=false;
                if(!book.Interrupted) Interrupt(book.LastSample??at,"PC sleep");
                Pulse();
            }
        }));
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
        Adapters.IsEnabled=ReloadButton.IsEnabled=ScanButton.IsEnabled=LinkButton.IsEnabled=Bind.IsEnabled=RuleEditor.IsEnabled=
            MapButton.IsEnabled=UnmapButton.IsEnabled=!state;
        Remember.IsEnabled=!state && network is {Key.Length:>0} && !unreadable.Contains(network.Key);
        Alerts.IsEnabled=!state && network!=null;
        Retention.IsEnabled=!state && remembered;
        Retention.ToolTip=remembered?"Keep events for "+book.Title:"Enable Save history on the active network first.";
        Manage.IsEnabled=!state && CanManage();
    }
    void Disconnect()
    {
        link?.Dispose();
        link=null;
        routerClient?.Dispose();
        routerClient=null;
        snapshot=null;mappings.Clear();
        Secret.Clear();Switches.ItemsSource=null;
        ImportText.Clear();ImportPanel.Visibility=Visibility.Collapsed;
        Integration.Visibility=Visibility.Collapsed;
        Filters.Visibility=Inventory.Visibility=Visibility.Visible;
    }
    internal void Stop()
    {
        stopped=true;
        SystemEvents.PowerModeChanged-=PowerChanged;
        lanDiscovery?.Dispose();
        lanDiscovery=null;
        Disconnect();
        Interrupt(DateTimeOffset.Now,"App closed");
    }
    void Interrupt(DateTimeOffset at,string reason)
    {
        book.Gap(at,reason);
        if(remembered && book.Dirty) Persist();
    }
    bool Persist(DeviceBook? target=null)
    {
        var source=target??book;
        if(!saved.ContainsValue(source)) return false;
        try {source.Save(Path.Combine(directory,source.Key+".json"));return true;}
        catch(Exception ex){Notice("Could not save device history. "+ex.Message);return false;}
    }
    (Dictionary<string,DeviceBook> Books,HashSet<string> Invalid) LoadBooks()
    {
        var books=new Dictionary<string,DeviceBook>();
        var invalid=new HashSet<string>();
        if(!Directory.Exists(directory)) return (books,invalid);
        foreach(var file in Directory.GetFiles(directory,"*.json"))
        {
            string key=Path.GetFileNameWithoutExtension(file).ToUpperInvariant();
            if(key.Length!=64 || !key.All(char.IsAsciiHexDigit)) continue;
            try
            {
                var item=DeviceBook.Load(file);
                if(!item.Initialized) continue;
                item.Attach(key);
                if(!item.Interrupted && item.LastSample is {} last) item.Gap(last,"App stopped recording");
                item.Prune(DateTimeOffset.Now);
                books[key]=item;
            }
            catch(Exception){invalid.Add(key);}
        }
        return (books,invalid);
    }
    void MaintainHistory(DateTimeOffset now)
    {
        if(now<nextPrune) return;
        nextPrune=now.AddHours(1);
        foreach(var archive in saved.Values.Where(b=>b!=book && b.RetentionDays>0))
        {
            archive.Prune(now);
            if(archive.Dirty) Persist(archive);
        }
    }
    void ChangeNetwork(NetworkView? current)
    {
        Interrupt(DateTimeOffset.Now,"Active network changed");
        Disconnect();
        nextHints=default;
        network=current;
        book=current!=null?saved.GetValueOrDefault(current.Key)??new():new();
        remembered=saved.ContainsValue(book);
    }

    internal async Task RefreshNetwork()
    {
        if(stopped || busy || confirming || suspended || Integration.Visibility==Visibility.Visible || ImportPanel.Visibility==Visibility.Visible) return;
        SetBusy(true);
        try
        {
            if(!loaded)
            {
                var archive=await Task.Run(LoadBooks);
                foreach(var pair in archive.Books) saved.Add(pair.Key,pair.Value);
                unreadable.UnionWith(archive.Invalid);
                loaded=true;
            }
            var networks=await Task.Run(Networks);
            if(stopped || suspended) return;
            CheckGateways?.Invoke(networks);
            var view=networks.FirstOrDefault(n=>n.AdapterId==desiredAdapter)??networks.FirstOrDefault();
            updating=true;
            Adapters.ItemsSource=networks;
            Adapters.SelectedItem=view;
            if(network?.Key!=view?.Key || network?.Label!=view?.Label || network?.Address!=view?.Address)
                ChangeNetwork(view);
            network=view;
            Remember.IsChecked=remembered;
            Alerts.IsChecked=book.Notify;
            Retention.SelectedIndex=Array.IndexOf(days,book.RetentionDays);
            updating=false;
            MaintainHistory(DateTimeOffset.Now);
            OpenButton.IsEnabled=view!=null;
            ScanButton.IsEnabled=view!=null;
            string warning=unreadable.Count==0?"":"Some saved device history is unreadable. Those files are preserved.";
            if(view==null)
            {
                SourceText.Text="No active private IPv4 network. Showing saved history.";
                Notice(warning);ShowList();return;
            }
            if(!IsVisible && !AlertsEnabled && !remembered && link==null && routerClient==null) return;
            snapshot=null;
            if(view.Key=="") warning="Router identity unavailable. Saving and router linking are disabled.";
            if(view.Key!="" && link==null && routerClient==null && vault!=null && IsVisible && attemptedAutoLink.Add(view.Key))
            {
                try
                {
                    if(vault.Get("router:"+view.Key) is string json &&
                        System.Text.Json.JsonSerializer.Deserialize<RouterCredentials>(json) is { } creds)
                    {
                        Server.Text=creds.BaseUrl;
                        if(creds.Kind==RouterProviderKind.HomeAssistant)
                        {
                            link=new RouterLink(creds.BaseUrl,creds.Secret);
                            routerClient=new HomeAssistantClient(creds.BaseUrl,creds.Secret);
                        }
                        else routerClient=RouterClientFactory.Create(creds);
                        if(vault.Get("switches:"+view.Key) is string mapJson &&
                            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string,SwitchBinding>>(mapJson) is { } savedMaps)
                            foreach(var kv in savedMaps) mappings[kv.Key]=kv.Value;
                    }
                }
                catch(Exception ex){Disconnect();warning="Saved router link unavailable. "+ex.Message;}
            }
            if(link!=null || routerClient!=null)
            {
                try
                {
                    if(link!=null)
                    {
                        snapshot=await link.Read();
                        if(routerClient!=null) try{await routerClient.Read();}catch(Exception){}
                    }
                    else if(routerClient!=null) snapshot=await routerClient.Read();
                }
                catch(Exception ex){warning="Router link unavailable. "+ex.Message;}
                if(stopped || suspended) return;
            }
            var fresh=book.Update(view,view.Neighbors.Concat(snapshot?.Devices??[]),DateTimeOffset.Now);
            RefreshHints(view,networks);
            SourceText.Text=$"This PC  {view.Address}  ·  {(snapshot==null?"Windows":"Windows + router")}  ·  {DateTime.Now:T}  ·  Partial visibility. Cached entries may be offline.";
            Notice(warning);
            if(remembered && book.Dirty) Persist();
            if(book.Notify && AlertsEnabled && fresh.Count>0)
                notify?.Invoke(fresh.Count==1?$"New device observed on {view.Adapter}: {fresh[0].Display} ({fresh[0].Ip})":
                    $"{fresh.Count} new devices observed on {view.Adapter}.");
            if(book.Notify && AlertsEnabled && book.Returns.Count>0)
                notify?.Invoke(book.Returns.Count==1?$"Device seen again on {view.Adapter}: {book.Returns[0].Display} ({book.Returns[0].Ip})":
                    $"{book.Returns.Count} devices seen again on {view.Adapter}.");
            if(IsVisible) ShowList();
        }
        catch(Exception ex)
        {
            Interrupt(DateTimeOffset.Now,"Observation unavailable");
            Disconnect();
            network=null;book=new();remembered=false;
            OpenButton.IsEnabled=false;
            ScanButton.IsEnabled=false;
            SourceText.Text="Device list unavailable.";
            Notice(ex.Message);
            ShowList();
        }
        finally{updating=false;SetBusy(false);}
    }

    static void Choices(ComboBox box,string all,IEnumerable<string> values)
    {
        var options=values.Distinct().Order().Prepend(all).ToArray();
        if(box.ItemsSource is string[] prior && prior.SequenceEqual(options)) return;
        var current=box.SelectedItem as string;
        box.ItemsSource=options;
        box.SelectedItem=current!=null && options.Contains(current)?current:all;
    }

    static void Rows<T>(DataGrid grid,List<T> rows)
    {
        var sorts=grid.Items.SortDescriptions.ToArray();
        grid.ItemsSource=rows;
        if(sorts.Length>0) grid.Items.SortDescriptions.Clear();
        foreach(var sort in sorts)
        {
            grid.Items.SortDescriptions.Add(sort);
            var column=grid.Columns.FirstOrDefault(c=>c.SortMemberPath==sort.PropertyName);
            if(column!=null) column.SortDirection=sort.Direction;
        }
    }
    void ShowList(Client? focus=null)
    {
        if(updating || !IsInitialized || stopped) return;
        updating=true;
        try
        {
            var books=saved.Values.Append(book).Distinct().Where(b=>b.Initialized).ToList();
            Choices(Scope,"All networks",books.Select(b=>b.Title));
            Choices(Types,"All types",books.SelectMany(b=>b.Clients).Select(c=>c.TypeGroup));
            var sources=books.Where(b=>Scope.SelectedIndex==0 || b.Title==(string)Scope.SelectedItem);
            string query=Query.Text.Trim();
            Hint.Visibility=VisibleIf(Query.Text.Length==0);
            ClearButton.IsEnabled=query.Length>0 || Scope.SelectedIndex>0 || (inTimeline?
                EventKind.SelectedIndex>0 || Since.SelectedDate!=null || Until.SelectedDate!=null:Mode.SelectedIndex>0 || Types.SelectedIndex>0);
            if(inTimeline)
            {
                events=sources.SelectMany(b=>b.Clients.SelectMany(c=>c.Events.Select(e=>new TimelineRow(b,c,e)))
                    .Concat(b.Gaps.Select(e=>new TimelineRow(b,null,e))))
                    .Where(r=>(Since.SelectedDate==null || r.Event.Time.LocalDateTime.Date>=Since.SelectedDate) &&
                        (Until.SelectedDate==null || r.Event.Time.LocalDateTime.Date<=Until.SelectedDate) &&
                        (EventKind.SelectedIndex==0 || r.Event.Kind==(string)EventKind.SelectedItem) &&
                        (r.Device?.Matches(query)==true || $"{r.Network} {r.Event.Kind} {r.Event.Text}".Contains(query,StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(r=>r.Event.Time).ToList();
                Rows(EventGrid,events);
                Counts.Text=$"{events.Count} events";
                Blank.Text=events.Count==0?"No matching events.":"";
                return;
            }
            var devices=sources.SelectMany(b=>b.Clients).ToList();
            var matches=devices.Where(c=>c.Matches(query) && (Types.SelectedIndex==0 || c.TypeGroup==(string)Types.SelectedItem) &&
                (Mode.SelectedIndex==0 || c.Connection==(string)Mode.SelectedItem || c.Status==(string)Mode.SelectedItem ||
                 (string)Mode.SelectedItem=="History" && c.Evidence=="History"))
                .OrderByDescending(c=>c.Recent).ThenBy(c=>c.Trusted).ThenBy(c=>c.Display).ToList();
            var old=focus??selected;
            if(!shown.SequenceEqual(matches) || GridClients.ItemsSource==null)
            {
                shown=matches;
                Rows(GridClients,shown);
            }
            else GridClients.Items.Refresh();
            GridClients.SelectedItem=old!=null && shown.Contains(old)?old:null;
            Counts.Text=$"{shown.Count} of {books.Sum(b=>b.Clients.Count)} devices";
            Blank.Text=shown.Count!=0?"":devices.Count==0?"No devices observed here yet.":"No matching devices.";
            ShowDetail(GridClients.SelectedItem as Client);
        }
        finally{updating=false;}
    }

    void ShowDetail(Client? client)
    {
        if(client!=selected) QuickEdit.Visibility=Visibility.Collapsed;
        DetailCard.Visibility=VisibleIf(client!=null && !inTimeline && QuickEdit.Visibility!=Visibility.Visible);
        RenameButton.IsEnabled=client!=null;
        if(client!=selected && client!=null)
        {
            TypeChoice.SelectedItem=client.CustomType==""?"Automatic":client.CustomType;
            Alias.Tag=Alias.Text=client.Display;
            Known.IsChecked=client.Trusted;
            Detail.ScrollToTop();
        }
        selected=client;
        if(client==null) return;
        if(Alias.Text==(string?)Alias.Tag && !Alias.IsKeyboardFocused) Alias.Tag=Alias.Text=client.Display;
        LookupButton.Visibility=VisibleIf(Active(client) && client.Recent);
        LookupButton.IsEnabled=!lookingUp;
        Hardware.Text="MAC  "+client.Mac;
        var first=client.FirstConfirmed?.ToLocalTime().ToString("g")??"Unknown";
        var last=client.LastConfirmed?.ToLocalTime().ToString("g")??"Unknown";
        var source=client.NameSource==""?"":$" ({client.NameSource})";
        Info.Text=$"Detected name   {client.Detected}{source}\nType   {client.DeviceType}\nManufacturer / model   {client.HardwareInfo}\n"+
            $"Status   {client.Connection} · {client.Evidence}\nIP   {client.Ip}"+
            (client.Ipv6==""?"":$"\nIPv6   {client.Ipv6}")+
            $"\nNetwork   {client.Network}\n"+
            $"First seen   {first}\nLast seen   {last}"+(client.FirstConfirmed!=client.First?$"\nFirst recorded   {client.First.ToLocalTime():g}":"");
        Timeline.ItemsSource=client.Owner.History(client).ToArray();
        ShowAccess(client);
    }
    void Reload(object sender,RoutedEventArgs e)=>_=RefreshNetwork();
    void SwitchNetwork(object sender,SelectionChangedEventArgs e)
    {
        if(updating || busy || Adapters.SelectedItem is not NetworkView view) return;
        desiredAdapter=view.AdapterId;
        Disconnect();
        _=RefreshNetwork();
    }
    void Filtered(object sender,RoutedEventArgs e)=>ShowList();
    void Pick(object sender,SelectionChangedEventArgs e){if(!updating) ShowDetail(GridClients.SelectedItem as Client);}
    void ColumnsClick(object sender,RoutedEventArgs e)=>FitColumns();
    void FitColumns(object sender,SizeChangedEventArgs e)=>FitColumns();
    void FitColumns()
    {
        // Keep core fields readable beside the details card. IP is also under the name.
        double available=GridClients.ActualWidth;
        int count=AllColumns.IsChecked==true?9:available switch
        {
            >=920=>6, >=770=>5, >=620=>4, >=445=>3, _=>2
        };
        for(int i=2;i<GridClients.Columns.Count;i++)
            GridClients.Columns[i].Visibility=VisibleIf(i<count);
    }
    void ChangePage(object sender,RoutedEventArgs e)
    {
        QuickEdit.Visibility=Visibility.Collapsed;
        inTimeline=sender==EventsButton;
        AllColumns.Visibility=GridClients.Visibility=Types.Visibility=Mode.Visibility=RenameButton.Visibility=VisibleIf(!inTimeline);
        EventGrid.Visibility=EventKind.Visibility=Dates.Visibility=RetentionPanel.Visibility=VisibleIf(inTimeline);
        DetailCard.Visibility=VisibleIf(!inTimeline && selected!=null);
        ListButton.FontWeight=inTimeline?FontWeights.Normal:FontWeights.Bold;
        EventsButton.FontWeight=inTimeline?FontWeights.Bold:FontWeights.Normal;
        Hint.Text=inTimeline?"Search devices or events":"Name, model, IP or MAC";
        ShowList();
    }
    void ClearFilters(object sender,RoutedEventArgs e)
    {
        updating=true;
        Query.Clear();
        Mode.SelectedIndex=Scope.SelectedIndex=Types.SelectedIndex=EventKind.SelectedIndex=0;
        Since.SelectedDate=Until.SelectedDate=null;
        updating=false;
        ShowList();
    }
    void OpenEvent(object sender,RoutedEventArgs e)
    {
        if(EventGrid.SelectedItem is not TimelineRow {Device:{} client}) return;
        ChangePage(ListButton,e);
        if(!shown.Contains(client)) ClearFilters(sender,e);
        GridClients.SelectedItem=client;
        GridClients.ScrollIntoView(client);
    }
    void EventKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter){e.Handled=true;OpenEvent(sender,e);}
    }
    void ListKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.F2 && selected!=null){e.Handled=true;RenameRow(sender,e);}
    }
    void PaneKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Escape && QuickEdit.IsVisible){e.Handled=true;CancelEdit(sender,e);return;}
        if(e.Key==Key.Escape && DetailCard.IsVisible && !Scope.IsDropDownOpen && !Mode.IsDropDownOpen &&
            !TypeChoice.IsDropDownOpen && !Types.IsDropDownOpen && !RuleKind.IsDropDownOpen && !Adapters.IsDropDownOpen)
        {e.Handled=true;CloseDetail(sender,e);}
    }
    void AliasKey(object sender,KeyEventArgs e)
    {
        if(e.Key==Key.Enter){e.Handled=true;SaveName(sender,e);}
    }
    void CloseDetail(object sender,RoutedEventArgs e)
    {
        GridClients.SelectedItem=null;
        GridClients.Focus();
    }
    void RenameRow(object sender,RoutedEventArgs e)
    {
        if(selected==null) return;
        QuickName.Tag=QuickName.Text=selected.Display;
        QuickEdit.Visibility=Visibility.Visible;
        DetailCard.Visibility=Visibility.Collapsed;
        QuickName.Focus();QuickName.SelectAll();
    }
    void CancelEdit(object sender,RoutedEventArgs e)
    {
        QuickEdit.Visibility=Visibility.Collapsed;
        ShowDetail(selected);
        GridClients.Focus();
    }
    void ChangeRetention(object sender,SelectionChangedEventArgs e)
    {
        if(updating || busy || !remembered || Retention.SelectedIndex<0) return;
        int next=days[Retention.SelectedIndex];
        if(next>0 && !Confirm($"Permanently remove events older than {next} days on {book.Title}? Device names and first/last observations will be kept."))
        {
            updating=true;
            Retention.SelectedIndex=Array.IndexOf(days,book.RetentionDays);
            updating=false;
            return;
        }
        book.RetentionDays=next;
        book.Changed();
        book.Prune(DateTimeOffset.Now);
        Persist();
        ShowList();
    }
}
