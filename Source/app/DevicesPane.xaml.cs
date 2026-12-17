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
    internal Func<NetworkView,IEnumerable<string>,CancellationToken,Task<List<Observation>>> VerifyNeighbors=LocalNetwork.VerifyNeighborsAsync;
    internal Action<List<NetworkView>>? CheckGateways;
    internal Action<string,string>? OpenNearbyDiagnostics;
    internal bool AlertsEnabled {get;set;}=true;
    internal SecretVault? Vault=>vault;
    internal IReadOnlyList<(string Display,string Ip,string Mac)> KnownClientsSnapshot()=>
        saved.Values.Append(book).Distinct().SelectMany(b=>b.Clients)
            .Where(c=>!string.IsNullOrWhiteSpace(c.Ip))
            .OrderByDescending(c=>c.Recent).ThenBy(c=>c.Display,StringComparer.CurrentCultureIgnoreCase)
            .Select(c=>(c.Display,c.Ip,c.Mac)).ToList();
    string Store=>Path.Combine(directory,network!.Key+".json");
    static Visibility VisibleIf(bool active)=>active?Visibility.Visible:Visibility.Collapsed;
    static readonly int[] days=[0,7,30,90,180,365];
    sealed record TypeFilterOption(string Group,string Label) { public override string ToString()=>Label; }

    public DevicesPane()
    {
        updating=true;
        InitializeComponent();
        TypeChoice.ItemsSource=Client.TypeChoices;
        ProviderChoice.ItemsSource=new[]{"Home Assistant","OpenWrt (ubus)","UniFi Network","OPNsense","MikroTik RouterOS"};
        ProviderChoice.SelectedIndex=0;
        Mode.ItemsSource=new[]{"All statuses","Online","Offline","Blocked","Limited","Known","Review"};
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

    void UpdateAccessStates()
    {
        foreach(var client in book.Clients)
        {
            string state="";
            if(Verified(client) is { } provider)
            {
                if(provider.Rules.TryGetValue(InternetRule.Pause,out var pause) && pause.Value=="paused")
                    state="Blocked";
                else if((provider.Rules.TryGetValue(InternetRule.Download,out var dl) && !string.IsNullOrEmpty(dl.Value) && dl.Value!="0") ||
                        (provider.Rules.TryGetValue(InternetRule.Upload,out var ul) && !string.IsNullOrEmpty(ul.Value) && ul.Value!="0"))
                    state="Limited";
            }
            else if(mappings.TryGetValue(client.Mac,out var binding) &&
                snapshot?.Switches.FirstOrDefault(s=>s.Id==binding.Id) is {Available:true} sw && !binding.IsAllowed(sw))
            {
                state="Blocked";
            }
            client.AccessState=state;
        }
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
            if(network?.Key!=view?.Key || network?.AdapterId!=view?.AdapterId || network?.Address!=view?.Address || (view?.Key=="" && network?.Label!=view?.Label))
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
                await EnforceLocalSchedules(view);
                if(stopped || suspended) return;
            }
            IEnumerable<Observation> observations=view.Neighbors.Concat(snapshot?.Devices??[]);
            if(IsVisible && view.Key!="")
            {
                var unconfirmedIps=view.Neighbors.Where(n=>!n.Reachable).Select(n=>n.Ip)
                    .Concat(book.Clients.Where(c=>!string.IsNullOrEmpty(c.Ip) && view.OnLink(c.Ip)).Select(c=>c.Ip))
                    .Distinct(StringComparer.Ordinal).ToArray();
                if(unconfirmedIps.Length>0)
                {
                    try
                    {
                        using var arpCts=new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
                        var verified=await VerifyNeighbors(view,unconfirmedIps,arpCts.Token);
                        if(stopped || suspended) return;
                        if(verified.Count>0) observations=observations.Concat(verified);
                    }
                    catch(Exception) { }
                }
            }
            var fresh=book.Update(view,observations,DateTimeOffset.Now);
            InvalidateChangedIps(book);
            UpdateAccessStates();
            RefreshHints(view,networks);
            int onlineCount=book.Clients.Count(c=>c.Connection=="Online");
            SourceText.Text=$"This PC  {view.Address}  ·  {onlineCount} online  ·  {(snapshot==null?"Local network":"Local network + router")}  ·  Updated {DateTime.Now:T}";
            Notice(warning);
            if(remembered && book.Dirty) Persist();
            if(book.Notify && AlertsEnabled && fresh.Count>0)
                notify?.Invoke(fresh.Count==1?$"New device online on {view.DisplayName}: {fresh[0].Display} ({fresh[0].Ip})":
                    $"{fresh.Count} new devices online on {view.DisplayName}.");
            if(book.Notify && AlertsEnabled && book.Returns.Count>0)
                notify?.Invoke(book.Returns.Count==1?$"Device back online on {view.DisplayName}: {book.Returns[0].Display} ({book.Returns[0].Ip})":
                    $"{book.Returns.Count} devices back online on {view.DisplayName}.");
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

    static void TypeChoicesWithCounts(ComboBox box,IEnumerable<Client> clients)
    {
        var counts=clients.GroupBy(c=>c.TypeGroup,StringComparer.OrdinalIgnoreCase)
            .OrderBy(g=>g.Key,StringComparer.CurrentCultureIgnoreCase)
            .Select(g=>new TypeFilterOption(g.Key,$"{g.Key} ({g.Count()})"));
        var options=new[]{new TypeFilterOption("","All types")}.Concat(counts).ToArray();
        string currentGroup=box.SelectedItem switch
        {
            TypeFilterOption opt=>opt.Group,
            string s when s!="All types"=>s,
            _=>""
        };
        if(box.ItemsSource is TypeFilterOption[] prior && prior.SequenceEqual(options)) return;
        box.ItemsSource=options;
        box.SelectedItem=options.FirstOrDefault(o=>string.Equals(o.Group,currentGroup,StringComparison.OrdinalIgnoreCase))??options[0];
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
            var sources=books.Where(b=>Scope.SelectedIndex==0 || b.Title==(string)Scope.SelectedItem).ToList();
            var devices=sources.SelectMany(b=>b.Clients).ToList();
            TypeChoicesWithCounts(Types,devices);
            string selectedType=Types.SelectedItem switch
            {
                TypeFilterOption opt=>opt.Group,
                string s when s!="All types"=>s,
                _=>""
            };
            string query=Query.Text.Trim();
            Hint.Visibility=VisibleIf(Query.Text.Length==0);
            ClearButton.IsEnabled=query.Length>0 || Scope.SelectedIndex>0 || (inTimeline?
                EventKind.SelectedIndex>0 || Since.SelectedDate!=null || Until.SelectedDate!=null:Mode.SelectedIndex>0 || selectedType!="");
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
            string mode=Mode.SelectedItem as string ?? "All statuses";
            var matches=devices.Where(c=>c.Matches(query) &&
                (selectedType=="" || string.Equals(c.TypeGroup,selectedType,StringComparison.OrdinalIgnoreCase)) &&
                (Mode.SelectedIndex==0 || string.Equals(c.Connection,mode,StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(c.Status,mode,StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(c=>c.Connection=="Online")
                .ThenByDescending(c=>c.Connection is "Limited" or "Blocked")
                .ThenBy(c=>c.TypeLabel,StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(c=>c.Display,StringComparer.CurrentCultureIgnoreCase).ToList();
            var old=focus??selected;
            if(!shown.SequenceEqual(matches) || GridClients.ItemsSource==null)
            {
                shown=matches;
                Rows(GridClients,shown);
            }
            else GridClients.Items.Refresh();
            GridClients.SelectedItem=old!=null && shown.Contains(old)?old:null;
            int totalAll=books.Sum(b=>b.Clients.Count);
            int onlineShown=shown.Count(c=>c.Connection=="Online");
            int offlineShown=shown.Count(c=>c.Connection=="Offline");
            Counts.Text=shown.Count==totalAll
                ?$"{onlineShown} online · {offlineShown} offline · {totalAll} total"
                :$"{shown.Count} of {totalAll} devices ({onlineShown} online)";
            Blank.Text=shown.Count!=0?"":devices.Count==0?"No devices detected on this network yet. Click Scan subnet to discover devices.":"No matching devices.";
            ShowDetail(GridClients.SelectedItem as Client);
        }
        finally{updating=false;}
    }

    static string FormatIdReason(IdentityField field)=>
        field.IsUserOverride?$"{field.Reason} · Detected: {field.DetectedValue}":field.Reason;

    void ShowDetail(Client? client)
    {
        if(client!=selected) QuickEdit.Visibility=Visibility.Collapsed;
        DetailCard.Visibility=VisibleIf(client!=null && !inTimeline && QuickEdit.Visibility!=Visibility.Visible);
        RenameButton.IsEnabled=client!=null;
        bool switched=client!=selected;
        if(switched && client!=null)
        {
            Alias.Tag=Alias.Text=client.Display;
            Known.IsChecked=client.Trusted;
            Detail.ScrollToTop();
        }
        selected=client;
        if(client==null) return;
        if(Alias.Text==(string?)Alias.Tag && !Alias.IsKeyboardFocused) Alias.Tag=Alias.Text=client.Display;
        LookupButton.Visibility=VisibleIf(Active(client) && client.Recent);
        LookupButton.IsEnabled=!lookingUp;

        var nameId=client.NameIdentity;
        IdNameValue.Text=nameId.Value;
        IdNameSource.Text=nameId.Source;
        IdNameBadge.Tag=nameId.Source;
        IdNameReason.Text=FormatIdReason(nameId);

        var typeId=client.TypeIdentity;
        IdTypeValue.Text=typeId.Value;
        IdTypeSource.Text=typeId.Source;
        IdTypeBadge.Tag=typeId.Source;
        IdTypeReason.Text=FormatIdReason(typeId);
        ResetTypeButton.Visibility=VisibleIf(typeId.IsUserOverride);
        if(switched || !TypeChoice.IsDropDownOpen)
        {
            string? desiredType=client.CustomType!=""?Client.NormalizeType(client.CustomType)
                :(typeId.DetectedValue!=Client.SourceUnknown?typeId.DetectedValue:null);
            TypeChoice.SelectedItem=desiredType!=null && Client.TypeChoices.Contains(desiredType)?desiredType:null;
        }

        var modelId=client.ModelIdentity;
        IdModelValue.Text=modelId.Value;
        IdModelSource.Text=modelId.Source;
        IdModelBadge.Tag=modelId.Source;
        IdModelReason.Text=FormatIdReason(modelId);
        ResetModelButton.Visibility=VisibleIf(modelId.IsUserOverride);
        if(switched || !ModelEditor.IsKeyboardFocused)
        {
            ModelEditor.Text=client.CustomModel;
            ModelHint.Visibility=VisibleIf(ModelEditor.Text.Length==0);
        }

        Hardware.Text="MAC  "+client.Mac;
        var first=client.FirstConfirmed?.ToLocalTime().ToString("g")??"Unknown";
        var lastBase=client.Recent?"Online now":client.LastConfirmed?.ToLocalTime().ToString("g")??"Unknown";
        var last=client.LastSeenNetwork!=""?$"{lastBase} on {client.LastSeenNetwork}":lastBase;
        var macNote=client.IsPrivateMac?"\nAddress type   Private Wi-Fi address (randomized MAC)":"";
        Info.Text=$"Status   {client.StatusDetail}\nIP   {client.Ip}"+
            (client.Ipv6==""?"":$"\nIPv6   {client.Ipv6}")+
            $"\nManufacturer   {client.Maker}"+
            macNote+
            $"\nLast seen network   {client.LastSeenNetworkDisplay}\n"+
            $"First seen   {first}\nLast seen   {last}"+(client.FirstConfirmed!=client.First?$"\nFirst recorded   {client.First.ToLocalTime():g}":"");
        Timeline.ItemsSource=client.Owner.History(client).ToArray();
        ShowAccess(client);
    }
    void Reload(object sender,RoutedEventArgs e){nextHints=default;_=RefreshNetwork();}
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
    double lastFitWidth;
    int lastFitCount=-1;
    internal Action? CustomColumns;
    internal void FitColumns()
    {
        // Keep Device Name, Type, and Model always visible with visual priority and fit cleanly without a horizontal scrollbar.
        double available=GridClients.ActualWidth;
        bool showAll=AllColumns.IsChecked==true;
        int count=showAll?GridClients.Columns.Count:available switch
        {
            >=900=>6, >=750=>5, >=630=>4, _=>3
        };
        for(int i=3;i<GridClients.Columns.Count;i++)
            GridClients.Columns[i].Visibility=VisibleIf(i<count);
        if(!showAll) CustomColumns?.Invoke();
        if(!showAll && available>0 && (count!=lastFitCount || available<lastFitWidth-2))
        {
            foreach(var col in GridClients.Columns)
            {
                if(col.Visibility==Visibility.Visible && col.Width.IsStar)
                {
                    double weight=col.Width.Value;
                    col.Width=new DataGridLength(col.MinWidth);
                    col.Width=new DataGridLength(weight,DataGridLengthUnitType.Star);
                }
            }
        }
        lastFitWidth=available;
        lastFitCount=count;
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
