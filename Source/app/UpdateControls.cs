using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace NetworkLedger;

partial class Dashboard
{
    static readonly int[] intervals=[1,7,14,30,0];
    bool checking,installed;
    DateTimeOffset retry;
    ReleasePackage? nextRelease,previousRelease;
    void InitializeUpdates()
    {
        var location=Registry.GetValue(@"HKEY_LOCAL_MACHINE\Software\DesignKF\NetworkLedger","InstallLocation",null) as string;
        installed=location!=null && Path.TrimEndingDirectorySeparator(location).Equals(
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),StringComparison.OrdinalIgnoreCase);
        Frequency.ItemsSource=new[]{"Daily","Weekly","Every two weeks","Every 30 days","Disabled"};
        Frequency.SelectedIndex=Array.IndexOf(intervals,view.CheckDays);
        Edition.Text=Releases.Current+"  ·  "+(installed?"Installed":"Portable");
        ShowSchedule();
    }
    void ShowSchedule()
    {
        UpdateStatusText.Text=view.CheckDays==0?"Automatic checks are off. You can still check or revert manually.":
            view.LastCheck is { } last?$"Last checked {last.LocalDateTime:g}. Only approved downloads are installed.":
            "Checks GitHub for stable releases while running. You choose when to download.";
    }
    void FrequencyChanged(object sender,SelectionChangedEventArgs e)
    {
        if(!ready || Frequency.SelectedIndex<0) return;
        view.CheckDays=intervals[Frequency.SelectedIndex];SaveView();ShowSchedule();
        if(timer.IsEnabled) ScheduledCheck();
    }
    async void ScheduledCheck()
    {
        var now=DateTimeOffset.UtcNow;
        if(!invalidView && !checking && now>=retry && Releases.Due(now,view.LastCheck,view.CheckDays)) await CheckReleases(true);
    }
    void BusyUpdate(bool active)
    {
        checking=active;
        Frequency.IsEnabled=CheckNow.IsEnabled=UpdateButton.IsEnabled=RollbackButton.IsEnabled=!active;
        UpdateProgress.Visibility=ShowIf(active);
    }
    async Task<bool> CheckReleases(bool automatic=false)
    {
        if(checking || closed) return false;
        BusyUpdate(true);
        UpdateStatusText.Text="Checking GitHub releases…";
        try
        {
            var list=await Releases.Check(installed,lifetime.Token);
            if(closed) return false;
            nextRelease=list.FirstOrDefault(x=>x.Version>Releases.Current);
            previousRelease=list.FirstOrDefault(x=>x.Version<Releases.Current);
            view.LastCheck=DateTimeOffset.UtcNow;retry=default;SaveView();
            UpdateButton.Visibility=ShowIf(nextRelease!=null);
            UpdateButton.Content="Update to "+nextRelease?.Version;
            RollbackButton.Content=previousRelease==null?"Revert to previous version":"Revert to "+previousRelease.Version;
            UpdateStatusText.Text=(nextRelease==null?"You’re up to date.":"Version "+nextRelease.Version+" is available.")+
                " Last checked "+DateTime.Now.ToString("g")+".";
            if(automatic && nextRelease!=null)
            {
                var notice=new Alert(DateTimeOffset.Now,AlertKind.Update,"Network Ledger update","Version "+nextRelease.Version+" is available in Settings.");
                RecordNotice(notice);Notify(notice,"");
            }
            return true;
        }
        catch(Exception ex)
        {
            retry=DateTimeOffset.UtcNow.AddHours(12);
            if(!closed) UpdateStatusText.Text="Update check failed. "+ex.Message;
            return false;
        }
        finally{BusyUpdate(false);}
    }
    async void ManualCheck(object sender,RoutedEventArgs e)=>await CheckReleases();
    void OpenReleases(object sender,RoutedEventArgs e)=>Try(()=>Browse(Releases.Repository+"/releases"));
    async void UpdateClick(object sender,RoutedEventArgs e)
    {
        if(nextRelease!=null) await SwitchVersion(nextRelease);
    }
    async void RevertClick(object sender,RoutedEventArgs e)
    {
        if(previousRelease==null && !await CheckReleases()) return;
        if(previousRelease==null){UpdateStatusText.Text="No older compatible release was found.";return;}
        await SwitchVersion(previousRelease);
    }
    async Task SwitchVersion(ReleasePackage package)
    {
        if(closed || checking) return;
        bool reverting=package.Version<Releases.Current;
        string title=(reverting?"Revert to ":"Update to ")+package.Version;
        string mode=installed?"After verification, Network Ledger will quit and open Windows Installer.":
            "Choose a new destination for this portable copy. Your current copy will remain available.";
        if(!Confirm($"Download {package.Name} ({Usage.Size(package.Bytes)}) from DesignKF/NetworkLedger on GitHub?\n\n{mode}\n\nYour data stays on this PC. "+
            (reverting?"Older versions may lack recent fixes or settings. ":"")+"This release may be unsigned. Check the release notes for signing status.",title)) return;
        string folder;
        if(installed) folder=Path.Combine(AppContext.BaseDirectory,"Updates",Guid.NewGuid().ToString("N"));
        else
        {
            var dialog=new OpenFolderDialog{Title="Choose a folder for Network Ledger "+package.Version};
            if(dialog.ShowDialog(this)!=true) return;
            folder=Path.Combine(dialog.FolderName,"Network Ledger "+package.Version);
        }
        BusyUpdate(true);
        try
        {
            if(Directory.Exists(folder) || File.Exists(folder)) throw new IOException("Destination already exists. Choose another folder.");
            Directory.CreateDirectory(folder);
            string file=Path.Combine(folder,package.Name);
            UpdateStatusText.Text="Downloading and verifying "+package.Version+"…";
            using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            cancel.CancelAfter(TimeSpan.FromMinutes(30));
            await using(var output=new FileStream(file+".part",FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,
                FileOptions.Asynchronous|(installed?FileOptions.None:FileOptions.DeleteOnClose)))
            {
                await Releases.Download(package,output,cancel.Token);
                if(!installed) await Task.Run(()=>Releases.ExtractPortable(output,folder),cancel.Token);
            }
            if(closed) return;
            if(installed)
            {
                File.Move(file+".part",file);
                var setup=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe")){UseShellExecute=false};
                setup.ArgumentList.Add("/i");setup.ArgumentList.Add(file);
                using var process=Process.Start(setup)??throw new IOException("Windows Installer could not start.");
                exiting=true;Shutdown();Application.Current.Shutdown();
            }
            else
            {
                UpdateStatusText.Text="Verified version "+package.Version+". Quit this copy before starting NetworkLedger.exe in the new folder.";
                ShowInExplorer(Path.Combine(folder,"Network Ledger","NetworkLedger.exe"));
            }
        }
        catch(Exception ex){if(!closed) UpdateStatusText.Text="Version switch failed. "+ex.Message;}
        finally{if(!closed) BusyUpdate(false);}
    }
}
