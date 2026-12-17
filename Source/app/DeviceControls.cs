using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NetworkLedger;

partial class DevicesPane
{
    bool Confirm(string prompt)
    {
        confirming=true;
        try{return DecisionDialog.Ask(Window.GetWindow(this),"Devices",prompt);}
        finally{confirming=false;}
    }

    void RememberClick(object sender,RoutedEventArgs e)
    {
        if(network==null || network.Key=="" || busy || unreadable.Contains(network.Key)) return;
        try
        {
            if(!remembered)
            {
                if(Confirm("Save device names, MAC and IP addresses, trust labels and activity locally for this network? Only enable this on a network you administer."))
                {book.Save(Store);saved[network.Key]=book;remembered=true;}
            }
            else if(Confirm("Turn off alerts and clear the saved device history for this network? Router settings will stay unchanged."))
            {
                new DeviceBook().Save(Store);
                saved.Remove(network.Key);
                remembered=false;
                book=new();
                Disconnect();
                _=RefreshNetwork();
            }
        }
        catch(Exception ex){Notice(ex.Message);}
        Remember.IsChecked=remembered;Alerts.IsEnabled=!busy;Alerts.IsChecked=book.Notify;
        Retention.IsEnabled=!busy && remembered;
    }
    void AlertsClick(object sender,RoutedEventArgs e)
    {
        book.Notify=Alerts.IsChecked==true;Persist();
        if(!AlertsEnabled && book.Notify) Notice("Turn on device notifications in Notification settings to receive Windows notifications.");
        else if(!remembered) Notice("This preference applies to this session. Save history to remember it on this network.");
    }
    bool EnsureSavedBook(DeviceBook target)
    {
        if(saved.ContainsValue(target)) return true;
        if(target!=book || network==null || !Remember.IsEnabled)
        {Notice("Saving needs a stable, readable network identity. Refresh and try again.");return false;}
        RememberClick(Remember,new RoutedEventArgs());
        return saved.ContainsValue(target);
    }
    void ResetName(object sender,RoutedEventArgs e)=>SaveLabel("");
    void SaveName(object sender,RoutedEventArgs e)
    {
        var editor=QuickEdit.IsVisible?QuickName:Alias;
        string raw=editor.Text==(string?)editor.Tag?selected?.Label??"":editor.Text.Trim();
        if(string.Equals(raw,Client.UnnamedLabel,StringComparison.OrdinalIgnoreCase)) raw="";
        SaveLabel(raw);
    }
    void SaveLabel(string name)
    {
        if(selected is not Client client) return;
        var target=client.Owner;
        if(!EnsureSavedBook(target)) return;
        var previous=(client.Label,client.Trusted);
        client.Label=name;
        if(!QuickEdit.IsVisible) client.Trusted=Known.IsChecked==true;
        client.Log(DateTimeOffset.Now,"Label saved · "+client.Status);
        if(!Persist(target))
        {
            (client.Label,client.Trusted)=previous;
            client.Events.RemoveAt(0);
            return;
        }
        QuickEdit.Visibility=Visibility.Collapsed;
        Known.IsChecked=client.Trusted;
        Alias.Tag=Alias.Text=client.Display;
        ShowList(client);
    }
    void SaveTypeClick(object sender,RoutedEventArgs e)
    {
        if(selected is not Client client || TypeChoice.SelectedItem is not string chosen) return;
        string normalized=Client.NormalizeKnownType(chosen);
        if(normalized=="") return;
        var target=client.Owner;
        if(!EnsureSavedBook(target)) return;
        string previous=client.CustomType;
        client.CustomType=normalized;
        target.Changed();
        if(!Persist(target))
        {
            client.CustomType=previous;
            return;
        }
        ShowList(client);
    }
    void ResetTypeClick(object sender,RoutedEventArgs e)
    {
        if(selected is not Client client || client.CustomType=="") return;
        var target=client.Owner;
        if(!EnsureSavedBook(target)) return;
        string previous=client.CustomType;
        client.CustomType="";
        target.Changed();
        if(!Persist(target))
        {
            client.CustomType=previous;
            return;
        }
        ShowList(client);
    }
    void ModelEditorChanged(object sender,TextChangedEventArgs e)
    {
        if(ModelHint!=null) ModelHint.Visibility=VisibleIf(ModelEditor.Text.Length==0);
    }
    void ModelKey(object sender,System.Windows.Input.KeyEventArgs e)
    {
        if(e.Key==System.Windows.Input.Key.Enter){e.Handled=true;SaveModelClick(sender,e);}
    }
    void SaveModelClick(object sender,RoutedEventArgs e)
    {
        if(selected is not Client client) return;
        string model=ModelEditor.Text.Trim();
        if(string.Equals(model,Client.SourceUnknown,StringComparison.OrdinalIgnoreCase)) model="";
        var target=client.Owner;
        if(!EnsureSavedBook(target)) return;
        string previous=client.CustomModel;
        client.CustomModel=model;
        target.Changed();
        if(!Persist(target))
        {
            client.CustomModel=previous;
            return;
        }
        ModelEditor.Text=client.CustomModel;
        ModelHint.Visibility=VisibleIf(ModelEditor.Text.Length==0);
        ShowList(client);
    }
    void ResetModelClick(object sender,RoutedEventArgs e)
    {
        if(selected is not Client client || client.CustomModel=="") return;
        var target=client.Owner;
        if(!EnsureSavedBook(target)) return;
        string previous=client.CustomModel;
        client.CustomModel="";
        target.Changed();
        if(!Persist(target))
        {
            client.CustomModel=previous;
            return;
        }
        ModelEditor.Text="";
        ModelHint.Visibility=Visibility.Visible;
        ShowList(client);
    }
    void CopyMac(object sender,RoutedEventArgs e)
    {
        try{if(selected!=null) Clipboard.SetText(selected.Mac);}
        catch(Exception ex){Notice(ex.Message);}
    }
    async void PingDeviceClick(object sender,RoutedEventArgs e)
    {
        if(selected is not {} client || !System.Net.IPAddress.TryParse(client.Ip,out _)) return;
        PingButton.IsEnabled=false;
        Notice("Pinging "+client.Ip+"…");
        try
        {
            var res=await LocalNetwork.PingAsync(client.Ip,CancellationToken.None);
            if(!stopped) Notice(res.Success?$"{client.Display} ({client.Ip}) replied in {res.RoundtripMs} ms.":$"No ping reply from {client.Ip} ({res.Status}).");
        }
        catch(Exception ex){if(!stopped) Notice("Ping failed. "+ex.Message);}
        finally{PingButton.IsEnabled=true;}
    }
    void DiagnoseDeviceClick(object sender,RoutedEventArgs e)
    {
        if(selected is not {} client || !System.Net.IPAddress.TryParse(client.Ip,out _)) return;
        OpenNearbyDiagnostics?.Invoke(client.Ip,client.Display);
    }
    void WolDeviceClick(object sender,RoutedEventArgs e)
    {
        if(selected is not {} client) return;
        if(!Confirm($"Send Wake-on-LAN magic packet to {client.Display} ({client.Mac})?")) return;
        try
        {
            LocalNetwork.SendWakeOnLan(client.Mac);
            Notice($"Sent Wake-on-LAN packet to {client.Mac}.");
        }
        catch(Exception ex){Notice("Wake-on-LAN failed. "+ex.Message);}
    }
    void WebUiDeviceClick(object sender,RoutedEventArgs e)
    {
        if(selected is not {} client || !System.Net.IPAddress.TryParse(client.Ip,out _)) return;
        try{Process.Start(new ProcessStartInfo($"http://{client.Ip}/"){UseShellExecute=true});}
        catch(Exception ex){Notice(ex.Message);}
    }
    void ForgetDeviceClick(object sender,RoutedEventArgs e)
    {
        if(selected is not {} client || busy) return;
        if(!Confirm($"Remove {client.Display} ({client.Mac}) from this network's device history?")) return;
        var owner=client.Owner;
        if(owner.Forget(client.Mac))
        {
            Persist(owner);
            GridClients.SelectedItem=null;
            ShowList();
        }
    }
    async void ScanSubnetClick(object sender,RoutedEventArgs e)
    {
        if(busy || network==null) return;
        var current=network;
        SetBusy(true);
        Notice("Scanning active subnet and identifying devices…");
        try
        {
            var discovered=await LocalNetwork.ScanSubnetAsync(current,CancellationToken.None);
            if(stopped || suspended || network?.Key!=current.Key) return;
            var fresh=book.Update(current,discovered.Concat(snapshot?.Devices??[]),DateTimeOffset.Now);
            InvalidateChangedIps(book);
            UpdateAccessStates();
            if(remembered && book.Dirty) Persist();
            Notice($"Scan complete · {discovered.Count} online device{(discovered.Count==1?"":"s")} found{(fresh.Count>0?$" ({fresh.Count} new)":"")}.");
            ShowList();
            RefreshHints(current,[current],force:true);
        }
        catch(Exception ex){if(!stopped) Notice("Subnet scan failed. "+ex.Message);}
        finally{SetBusy(false);}
    }
    void ToggleDiscovery(object sender,RoutedEventArgs e)
    {
        if(DiscoveryCheck.IsChecked==true)
        {
            lanDiscovery??=new LanDiscoveryListener();
            if(network!=null && IsVisible) RefreshHints(network,[network],force:true);
        }
        else
        {
            lanDiscovery?.Dispose();
            lanDiscovery=null;
        }
    }
    bool Matches(NetworkView expected)=>Networks().Any(n=>n.AdapterId==expected.AdapterId &&
        n.Gateway==expected.Gateway && n.Key==expected.Key && n.Address==expected.Address);
    void OpenRouter(object sender,RoutedEventArgs e)
    {
        try
        {
            if(network==null || !Matches(network)) throw new InvalidOperationException("Network changed. Refresh the list.");
            Process.Start(new ProcessStartInfo($"http://{network.Gateway}/"){UseShellExecute=true});
        }
        catch(Exception ex){Notice(ex.Message);}
    }
    void ExportDevices(object sender,RoutedEventArgs e)
    {
        var dialog=new SaveFileDialog{FileName=$"NetworkLedger-{(inTimeline?"timeline":"devices")}-{DateTime.Today:yyyy-MM-dd}.csv",Filter="CSV (*.csv)|*.csv"};
        if(dialog.ShowDialog(Window.GetWindow(this))!=true) return;
        try
        {
            using var writer=new StreamWriter(dialog.FileName,false,new UTF8Encoding(true));
            WriteCsv(writer);
        }
        catch(Exception ex){Notice(ex.Message);}
    }

    internal void WriteCsv(TextWriter writer)
    {
        if(inTimeline)
        {
            writer.WriteLine("Time,Event,Device,MAC,Network,Details");
            foreach(var row in EventGrid.Items.Cast<TimelineRow>()) writer.WriteLine(string.Join(",",new[]{
                row.Event.Time.ToString("O",CultureInfo.InvariantCulture),row.Event.Kind,row.Name,row.Mac,row.Network,row.Event.Text}.Select(Usage.Csv)));
            return;
        }
        writer.WriteLine("Device Name,Type,Model,Status,IP Address,Last Seen,MAC Address,Last Seen Network,Trust,Detected Name,Name Source,Type Source,Model Source,Manufacturer,First Seen,First Recorded");
        foreach(var c in GridClients.Items.Cast<Client>()) writer.WriteLine(string.Join(",",new[]{
            c.Display,c.TypeLabel,c.ModelDisplay,c.Connection,c.Ip,
            c.LastConfirmed?.ToString("O",CultureInfo.InvariantCulture)??"",c.Mac,c.LastSeenNetwork,c.Status,
            c.Detected,c.NameIdentity.Source,c.TypeIdentity.Source,c.ModelIdentity.Source,c.Maker,
            c.FirstConfirmed?.ToString("O",CultureInfo.InvariantCulture)??"",
            c.First.ToString("O",CultureInfo.InvariantCulture)}.Select(Usage.Csv)));
    }

    void StartImport(object sender,RoutedEventArgs e)
    {
        if(busy || network==null) return;
        Secret.Clear();Notice();
        Integration.Visibility=Filters.Visibility=Inventory.Visibility=Visibility.Collapsed;
        ImportPanel.Visibility=Visibility.Visible;
        ImportText.Focus();
    }
    void ImportDevices(object sender,RoutedEventArgs e)
    {
        try
        {
            if(network==null || !Matches(network)) throw new InvalidOperationException("Network changed. Cancel and refresh.");
            int count=book.Import(network,ImportText.Text,DateTimeOffset.Now);
            if(count==0){Notice("No new clients or name updates found. Include a local IPv4 address and a MAC like AA:BB:CC:DD:EE:FF per line.");return;}
            Notice($"Added or updated {count} devices."+(remembered?"":" Enable Save history to retain them."));
            Persist();
            ImportText.Clear();ImportPanel.Visibility=Visibility.Collapsed;
            Filters.Visibility=Inventory.Visibility=Visibility.Visible;
            ClearFilters(sender,e);
        }
        catch(Exception ex){Notice(ex.Message);}
    }
    void ProviderChanged(object sender,SelectionChangedEventArgs e)
    {
        if(ProviderChoice==null || RouterUserPanel==null || RouterSitePanel==null) return;
        var kind=(RouterProviderKind)Math.Max(0,ProviderChoice.SelectedIndex);
        RouterUserPanel.Visibility=VisibleIf(kind!=RouterProviderKind.HomeAssistant);
        RouterSitePanel.Visibility=VisibleIf(kind==RouterProviderKind.UniFi);
        ServerLabel.Text=kind switch
        {
            RouterProviderKind.OpenWrt=>"OpenWrt LuCI address (HTTPS)",
            RouterProviderKind.UniFi=>"UniFi Network / OS URL (HTTPS)",
            RouterProviderKind.OpnSense=>"OPNsense web URL (HTTPS)",
            RouterProviderKind.MikroTik=>"MikroTik REST URL (HTTPS)",
            _=>"Home Assistant server (HTTPS)"
        };
        SecretLabel.Text=kind switch
        {
            RouterProviderKind.OpnSense=>"API secret",
            RouterProviderKind.UniFi=>"Password or API key",
            RouterProviderKind.HomeAssistant=>"Long-lived access token",
            _=>"Password"
        };
        RouterUserLabel.Text=kind==RouterProviderKind.OpnSense?"API key":"Username";
    }
    void OpenSetup(bool mapping)
    {
        ImportText.Clear();ImportPanel.Visibility=Visibility.Collapsed;
        Note.Visibility=Visibility.Collapsed;
        Filters.Visibility=Inventory.Visibility=Visibility.Collapsed;
        Integration.Visibility=Visibility.Visible;
        bool connected=link!=null || routerClient!=null;
        Mapping.Visibility=MapButton.Visibility=VisibleIf(mapping);
        UnmapButton.Visibility=VisibleIf(mapping && selected!=null && mappings.ContainsKey(selected.Mac));
        SignIn.Visibility=VisibleIf(!mapping && !connected);
        LinkButton.Visibility=VisibleIf(!mapping);
        LinkButton.Content=connected?"Disconnect":"Connect";
        if(!mapping && connected) Notice($"Connected to {(routerClient?.DisplayName??"Home Assistant")} at {Server.Text}. Disconnecting leaves existing router rules in place.");
    }
    void Setup(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        if(network==null || network.Key==""){Notice("Wait for a router identity before connecting.");return;}
        OpenSetup(false);
    }
    void Back(object sender,RoutedEventArgs e)
    {
        if(busy) return;
        Secret.Clear();
        ImportText.Clear();ImportPanel.Visibility=Visibility.Collapsed;
        Integration.Visibility=Visibility.Collapsed;
        Filters.Visibility=Inventory.Visibility=Visibility.Visible;
        _=RefreshNetwork();
    }
    async void Connect(object sender,RoutedEventArgs e)
    {
        if(busy || network==null) return;
        if(link!=null || routerClient!=null)
        {
            if(vault!=null && network.Key!="")
                try { vault.Remove("router:"+network.Key); } catch(Exception) { }
            Disconnect();
            await RefreshNetwork();
            return;
        }
        SetBusy(true);
        RouterLink? draftLink=null;
        IRouterClient? draftClient=null;
        var kind=(RouterProviderKind)Math.Max(0,ProviderChoice.SelectedIndex);
        try
        {
            if(!Matches(network)) throw new InvalidOperationException("Network changed. Go back and refresh.");
            var creds=new RouterCredentials(kind,Server.Text,RouterUser.Text,Secret.Password,RouterSite.Text);
            Secret.Clear();
            if(kind==RouterProviderKind.HomeAssistant)
            {
                draftLink=new RouterLink(creds.BaseUrl,creds.Secret);
                draftClient=new HomeAssistantClient(creds.BaseUrl,creds.Secret);
                await draftLink.Read();
                try { await draftClient.Read(); } catch(Exception) { }
            }
            else
            {
                draftClient=RouterClientFactory.Create(creds);
                await draftClient.Read();
            }
            if(stopped || !Matches(network)) throw new InvalidOperationException("Network changed during sign-in.");
            link=draftLink;draftLink=null;
            routerClient=draftClient;draftClient=null;
            if(RememberCreds.IsChecked==true && vault!=null)
                try { vault.Set("router:"+network.Key,JsonSerializer.Serialize(creds)); } catch(Exception) { }
        }
        catch(Exception ex){Notice("Unable to connect. "+ex.Message);}
        finally{draftLink?.Dispose();draftClient?.Dispose();SetBusy(false);}
        if(!stopped && (link!=null || routerClient!=null)) Back(sender,e);
    }
    void StartMap(object sender,RoutedEventArgs e)
    {
        if(selected==null || selected.Owner!=book || busy) return;
        if(snapshot==null || !snapshot.Switches.Any(s=>s.Available))
        {Notice("No available switches. Enable a per-client access switch in your router integration and refresh.");return;}
        var prior=mappings.GetValueOrDefault(selected.Mac);
        MappingName.Text=$"{selected.Display}   ·   {selected.Mac}";
        Switches.ItemsSource=snapshot.Switches.Where(s=>s.Available).OrderBy(s=>s.Name).ToList();
        Switches.SelectedItem=snapshot.Switches.FirstOrDefault(s=>s.Id==prior?.Id);
        OnAllows.IsChecked=prior?.OnAllows??true;
        OpenSetup(true);
    }
    void SaveMapping(object sender,RoutedEventArgs e)
    {
        if(selected==null || selected.Owner!=book || Switches.SelectedItem is not AccessSwitch choice){Notice("Select a per-device access switch.");return;}
        if(mappings.Any(pair=>pair.Key!=selected.Mac && pair.Value.Id==choice.Id))
        {Notice("That switch is linked to another device.");return;}
        mappings[selected.Mac]=new(choice.Id,OnAllows.IsChecked==true);
        SaveMappings();
        Back(sender,e);
    }
    void Unmap(object sender,RoutedEventArgs e)
    {
        if(selected!=null) { mappings.Remove(selected.Mac); SaveMappings(); }
        Back(sender,e);
    }
    void SaveMappings()
    {
        if(vault==null || network==null || network.Key=="" || RememberCreds.IsChecked!=true) return;
        try { vault.Set("switches:"+network.Key,JsonSerializer.Serialize(mappings)); }
        catch(Exception) { }
    }

    async void ManageDevice(object sender,RoutedEventArgs e)
    {
        if(busy || selected is not Client device || network is not NetworkView original || original.Protect(device.Mac,device.Ip)) return;
        if(!CanManage()) return;
        if(Verified(device) is { } provider)
        {
            await SendRule(provider,device,new(InternetRule.Pause,provider.Rules[InternetRule.Pause].Value=="paused"?"allowed":"paused"));
            return;
        }
        if(!mappings.TryGetValue(device.Mac,out var binding)) return;
        var access=snapshot?.Switches.FirstOrDefault(s=>s.Id==binding.Id);
        if(link==null || access==null || !access.Available) return;
        bool allow=!binding.IsAllowed(access);
        string action=allow?"Resume":"Pause";
        SetBusy(true);
        try
        {
            if(!Confirm($"{action} internet for {device.Display}?\n\n{device.Mac} · {device.Ip}\n{access.Description}\n\nCheck this switch controls only this device. The change remains in effect after quitting.")) return;
            await link.Set(binding,allow,()=>!stopped && Matches(original));
            device.Log(DateTimeOffset.Now,allow?"Access switch confirmed allowed":"Access switch confirmed paused");
            Persist();
        }
        catch(Exception ex)
        {
            snapshot=null;ShowDetail(selected);
            Notice("Access change unconfirmed. "+ex.Message);
            return;
        }
        finally{SetBusy(false);}
        await RefreshNetwork();
    }
}
