using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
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
    void ResetName(object sender,RoutedEventArgs e)=>SaveLabel("");
    void SaveName(object sender,RoutedEventArgs e)
    {
        var editor=QuickEdit.IsVisible?QuickName:Alias;
        SaveLabel(editor.Text==(string?)editor.Tag?selected?.Label??"":editor.Text.Trim());
    }
    void SaveLabel(string name)
    {
        if(selected is not Client client) return;
        var target=client.Owner;
        if(!saved.ContainsValue(target))
        {
            if(target!=book || network==null || !Remember.IsEnabled)
            {Notice("Saving needs a stable, readable network identity. Refresh and try again.");return;}
            RememberClick(Remember,new RoutedEventArgs());
            if(!saved.ContainsValue(target)) return;
        }
        var previous=(client.Label,client.Trusted,client.CustomType);
        client.Label=name;
        if(!QuickEdit.IsVisible)
        {
            client.Trusted=Known.IsChecked==true;
            client.CustomType=TypeChoice.SelectedItem is string type && type!="Automatic"?type:"";
        }
        client.Log(DateTimeOffset.Now,"Label saved · "+client.Status);
        if(!Persist(target))
        {
            (client.Label,client.Trusted,client.CustomType)=previous;
            client.Events.RemoveAt(0);
            return;
        }
        QuickEdit.Visibility=Visibility.Collapsed;
        Known.IsChecked=client.Trusted;
        Alias.Tag=Alias.Text=client.Display;
        ShowList(client);
    }
    void CopyMac(object sender,RoutedEventArgs e)
    {
        try{if(selected!=null) Clipboard.SetText(selected.Mac);}
        catch(Exception ex){Notice(ex.Message);}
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
        writer.WriteLine("Name,IPv4,MAC,Evidence,Trust,First recorded,Last confirmed,Network,Detected name,Type,Manufacturer / model,Status,First seen");
        foreach(var c in GridClients.Items.Cast<Client>()) writer.WriteLine(string.Join(",",new[]{c.Display,c.Ip,c.Mac,c.Evidence,c.Status,
            c.First.ToString("O",CultureInfo.InvariantCulture),c.LastConfirmed?.ToString("O",CultureInfo.InvariantCulture)??"",
            c.Network,c.Detected,c.DeviceType,c.HardwareInfo,c.Connection,c.FirstConfirmed?.ToString("O",CultureInfo.InvariantCulture)??""}.Select(Usage.Csv)));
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
    void OpenSetup(bool mapping)
    {
        ImportText.Clear();ImportPanel.Visibility=Visibility.Collapsed;
        Note.Visibility=Visibility.Collapsed;
        Filters.Visibility=Inventory.Visibility=Visibility.Collapsed;
        Integration.Visibility=Visibility.Visible;
        Mapping.Visibility=MapButton.Visibility=VisibleIf(mapping);
        UnmapButton.Visibility=VisibleIf(mapping && selected!=null && mappings.ContainsKey(selected.Mac));
        SignIn.Visibility=VisibleIf(!mapping && link==null);
        LinkButton.Visibility=VisibleIf(!mapping);
        LinkButton.Content=link==null?"Connect":"Disconnect";
        if(!mapping && link!=null) Notice($"Connected to {Server.Text}. Disconnecting leaves existing router rules in place.");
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
        if(link!=null)
        {
            Disconnect();
            await RefreshNetwork();
            return;
        }
        SetBusy(true);
        RouterLink? draft=null;
        try
        {
            if(!Matches(network)) throw new InvalidOperationException("Network changed. Go back and refresh.");
            draft=new RouterLink(Server.Text,Secret.Password);
            Secret.Clear();
            await draft.Read();
            if(stopped || !Matches(network)) throw new InvalidOperationException("Network changed during sign-in.");
            link=draft;draft=null;
        }
        catch(Exception ex){Notice("Unable to connect. "+ex.Message);}
        finally{draft?.Dispose();SetBusy(false);}
        if(!stopped && link!=null) Back(sender,e);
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
        Back(sender,e);
    }
    void Unmap(object sender,RoutedEventArgs e)
    {
        if(selected!=null) mappings.Remove(selected.Mac);
        Back(sender,e);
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
