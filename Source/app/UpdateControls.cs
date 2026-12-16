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
    CancellationTokenSource? updateCts;
    DownloadPauseControl? updatePause;

    void InitializeUpdates()
    {
        var location=Registry.GetValue(@"HKEY_LOCAL_MACHINE\Software\DesignKF\NetworkLedger","InstallLocation",null) as string;
        installed=location!=null && Path.TrimEndingDirectorySeparator(location).Equals(
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),StringComparison.OrdinalIgnoreCase);
        Frequency.ItemsSource=new[]{"Daily","Weekly","Every two weeks","Every 30 days","Disabled"};
        Frequency.SelectedIndex=Array.IndexOf(intervals,view.CheckDays);
        Edition.Text=Releases.Current+"  ·  "+(installed?"Installed":"Portable");
        if(SetupMaintenanceButton!=null) SetupMaintenanceButton.Visibility=ShowIf(installed);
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
    void BusyUpdate(bool active,bool cancellable=false)
    {
        checking=active;
        Frequency.IsEnabled=CheckNow.IsEnabled=UpdateButton.IsEnabled=RollbackButton.IsEnabled=!active;
        UpdateProgressPanel.Visibility=ShowIf(active);
        CancelUpdateButton.Visibility=ShowIf(active && cancellable);
        CancelUpdateButton.IsEnabled=active && cancellable;
        PauseUpdateButton.Visibility=Visibility.Collapsed;
        PauseUpdateButton.IsEnabled=false;
        PauseUpdateButton.Content="Pause";
        if(active)
        {
            UpdateProgress.IsIndeterminate=true;
            UpdateProgress.Value=0;
            UpdateStageText.Text="";
            UpdatePercentText.Text="";
        }
    }
    void PauseUpdateClick(object sender,RoutedEventArgs e)
    {
        var pause=updatePause;
        if(pause==null || updateCts==null || updateCts.IsCancellationRequested) return;
        if(!pause.IsPaused)
        {
            pause.Pause();
            PauseUpdateButton.Content="Resume";
            PauseUpdateButton.IsEnabled=true;
            UpdateStageText.Text="Pausing download…";
            UpdateStatusText.Text="Paused · Step 1 of 3 · Preserving partial download…";
        }
        else
        {
            pause.Resume();
            PauseUpdateButton.Content="Pause";
            PauseUpdateButton.IsEnabled=true;
            UpdateStageText.Text="Resuming download…";
            UpdateStatusText.Text="Downloading · Step 1 of 3 · Validating asset before resuming…";
        }
    }
    void CancelUpdateClick(object sender,RoutedEventArgs e)
    {
        CancelUpdateButton.IsEnabled=false;
        PauseUpdateButton.Visibility=Visibility.Collapsed;
        PauseUpdateButton.IsEnabled=false;
        UpdateStageText.Text="Canceling…";
        try { updateCts?.Cancel(); }
        catch { }
    }
    static string FormatEta(long remainingBytes,double bytesPerSec)
    {
        if(bytesPerSec<1024 || remainingBytes<=0) return "";
        int secs=(int)Math.Ceiling(remainingBytes/bytesPerSec);
        if(secs<60) return $"  ·  ~{secs}s left";
        int mins=secs/60,rem=secs%60;
        return $"  ·  ~{mins}m {rem:D2}s left";
    }
    void RenderUpdateProgress(ReleasePackage package,UpdateProgressReport report)
    {
        if(closed) return;
        switch(report.Stage)
        {
            case UpdateStage.Checking:
                UpdateProgress.IsIndeterminate=true;
                UpdateStageText.Text="Checking GitHub releases…";
                UpdatePercentText.Text="";
                PauseUpdateButton.Visibility=Visibility.Collapsed;
                PauseUpdateButton.IsEnabled=false;
                break;
            case UpdateStage.Downloading:
                UpdateProgress.IsIndeterminate=false;
                UpdateProgress.Value=report.Percent;
                UpdatePercentText.Text=$"{report.Percent:0}%";
                PauseUpdateButton.Visibility=Visibility.Visible;
                PauseUpdateButton.IsEnabled=true;
                PauseUpdateButton.Content="Pause";
                CancelUpdateButton.Visibility=Visibility.Visible;
                CancelUpdateButton.IsEnabled=true;
                string rateText=report.BytesPerSecond>=1024?$"  ·  {Usage.Rate((long)report.BytesPerSecond)}":"";
                string eta=FormatEta(Math.Max(0,report.Total-report.Completed),report.BytesPerSecond);
                string modeLabel=report.Segmented?(report.Resumed?"parallel, resumed":"parallel"):(report.Resumed?"single-stream, resumed":"single-stream");
                UpdateStageText.Text=report.Completed==0
                    ?$"Connecting to GitHub for {package.Version} ({Usage.Size(report.Total)})…"
                    :$"Downloading {package.Version} ({modeLabel})  ·  {Usage.Size(report.Completed)} of {Usage.Size(report.Total)}{rateText}{eta}";
                UpdateStatusText.Text=$"Downloading · Step 1 of 3 · {package.Name}";
                break;
            case UpdateStage.Paused:
                UpdateProgress.IsIndeterminate=false;
                UpdateProgress.Value=report.Percent;
                UpdatePercentText.Text=$"{report.Percent:0}%";
                PauseUpdateButton.Visibility=Visibility.Visible;
                PauseUpdateButton.IsEnabled=true;
                PauseUpdateButton.Content="Resume";
                CancelUpdateButton.Visibility=Visibility.Visible;
                CancelUpdateButton.IsEnabled=true;
                UpdateStageText.Text=string.IsNullOrWhiteSpace(report.Detail)
                    ?$"Paused {package.Version}  ·  {Usage.Size(report.Completed)} of {Usage.Size(report.Total)} saved"
                    :$"Paused {package.Version}  ·  {report.Detail}";
                UpdateStatusText.Text=string.IsNullOrWhiteSpace(report.Detail)
                    ?$"Paused · Step 1 of 3 · Click Resume to continue {package.Name} or Cancel to discard partial files."
                    :$"Paused · Step 1 of 3 · {report.Detail}";
                break;
            case UpdateStage.Verifying:
                UpdateProgress.IsIndeterminate=false;
                UpdateProgress.Value=100;
                UpdatePercentText.Text="100%";
                PauseUpdateButton.Visibility=Visibility.Collapsed;
                PauseUpdateButton.IsEnabled=false;
                CancelUpdateButton.Visibility=Visibility.Visible;
                CancelUpdateButton.IsEnabled=true;
                UpdateStageText.Text="Verifying SHA-256 checksum…";
                UpdateStatusText.Text=$"Verifying · Step 2 of 3 · Checking SHA-256 for {package.Name}…";
                break;
            case UpdateStage.Installing:
                PauseUpdateButton.Visibility=Visibility.Collapsed;
                PauseUpdateButton.IsEnabled=false;
                if(report.Total>0)
                {
                    UpdateProgress.IsIndeterminate=false;
                    UpdateProgress.Value=report.Percent;
                    UpdatePercentText.Text=$"{report.Percent:0}%";
                    UpdateStageText.Text=$"Installing {package.Version}  ·  {report.Completed:N0} of {report.Total:N0} files";
                    UpdateStatusText.Text=$"Installing · Step 3 of 3 · Extracting {package.Version}…";
                }
                else
                {
                    CancelUpdateButton.Visibility=Visibility.Collapsed;
                    CancelUpdateButton.IsEnabled=false;
                    UpdateProgress.IsIndeterminate=false;
                    UpdateProgress.Value=100;
                    UpdatePercentText.Text="100%";
                    UpdateStageText.Text=$"Starting Windows Installer for {package.Version}… Pause and cancel are unavailable once Windows Installer starts.";
                    UpdateStatusText.Text=$"Installing · Step 3 of 3 · Windows Installer starting for {package.Version} (pause and cancel are unavailable).";
                }
                break;
        }
    }
    static void CleanupOldInstallers(string updatesRoot,string keepDir)
    {
        try
        {
            if(!Directory.Exists(updatesRoot)) return;
            foreach(var dir in Directory.GetDirectories(updatesRoot))
            {
                if(string.Equals(Path.GetFullPath(dir),Path.GetFullPath(keepDir),StringComparison.OrdinalIgnoreCase)) continue;
                try { Directory.Delete(dir,true); } catch { }
            }
        }
        catch { }
    }
    bool ApplyCheckResult(ReleaseCheckResult result,DateTime checkedLocalTime,bool automatic=false)
    {
        if(result.State==ReleaseCheckState.Failed)
        {
            retry=DateTimeOffset.UtcNow.AddHours(12);
            if(!closed) UpdateStatusText.Text=Releases.FormatCheckStatus(result,installed);
            return false;
        }
        nextRelease=result.NextRelease;
        previousRelease=result.PreviousRelease;
        view.LastCheck=DateTimeOffset.UtcNow;retry=default;SaveView();
        UpdateButton.Visibility=ShowIf(nextRelease!=null);
        UpdateButton.Content=nextRelease!=null?"Update to "+nextRelease.Version:"Update";
        RollbackButton.Content=previousRelease==null?"Revert to previous version":"Revert to "+previousRelease.Version;
        UpdateStatusText.Text=Releases.FormatCheckStatus(result,installed,checkedLocalTime);
        if(automatic && nextRelease!=null)
        {
            var notice=new Alert(DateTimeOffset.Now,AlertKind.Update,"Network Ledger update","Version "+nextRelease.Version+" is available in Settings.");
            RecordNotice(notice);Notify(notice,"");
        }
        return true;
    }
    async Task<bool> CheckReleases(bool automatic=false)
    {
        if(checking || closed) return false;
        BusyUpdate(true,cancellable:false);
        UpdateStatusText.Text="Checking GitHub releases…";
        UpdateStageText.Text="Connecting to GitHub…";
        try
        {
            var result=await Releases.CheckDetailed(installed,lifetime.Token);
            if(closed) return false;
            return ApplyCheckResult(result,DateTime.Now,automatic);
        }
        catch(Exception ex)
        {
            retry=DateTimeOffset.UtcNow.AddHours(12);
            if(!closed) UpdateStatusText.Text="Update check failed: "+ex.Message;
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
        bool isSetupExe=package.Name.EndsWith(".exe",StringComparison.OrdinalIgnoreCase);
        string mode=installed?(isSetupExe
            ?"After download and mandatory SHA-256 verification, Network Ledger will close and run Network Ledger Setup with live progress. Once Windows Installer starts, Pause and Cancel are no longer available."
            :"After download and mandatory SHA-256 verification, Network Ledger will close and open Windows Installer with a live installation progress window. Once Windows Installer starts, Pause and Cancel are no longer available."):
            "Choose a new destination for this portable copy. Your current copy will remain available.";
        if(!Confirm($"Download {package.Name} ({Usage.Size(package.Bytes)}) from DesignKF/NetworkLedger on GitHub?\n\n{mode}\n\nYour data stays on this PC. "+
            (reverting?"Older versions may lack recent fixes or settings. ":"")+"This release may be unsigned. Check the release notes for signing status.",title)) return;
        string folder;
        string updatesRoot=Path.GetFullPath(Path.Combine(ledger.DirectoryPath,"..","Updates"));
        if(installed) folder=Path.Combine(updatesRoot,"v"+package.Version);
        else
        {
            var dialog=new OpenFolderDialog{Title="Choose a folder for Network Ledger "+package.Version};
            if(dialog.ShowDialog(this)!=true) return;
            folder=Path.Combine(dialog.FolderName,"Network Ledger "+package.Version);
        }
        BusyUpdate(true,cancellable:true);
        using var cancel=CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var pause=new DownloadPauseControl();
        updateCts=cancel;
        updatePause=pause;
        var progress=new Progress<UpdateProgressReport>(r=>RenderUpdateProgress(package,r));
        string? partFile=null;
        try
        {
            if(!installed && (Directory.Exists(folder) || File.Exists(folder)))
                throw new IOException("Destination already exists. Choose another folder.");
            Directory.CreateDirectory(folder);
            if(installed) CleanupOldInstallers(updatesRoot,folder);
            string file=Path.Combine(folder,package.Name);
            partFile=file+".part";
            if(installed && File.Exists(file))
                try { File.Delete(file); } catch { }
            RenderUpdateProgress(package,new(UpdateStage.Downloading,0,package.Bytes,0));
            await using(var output=new FileStream(partFile,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1048576,FileOptions.Asynchronous))
            {
                await Releases.Download(package,output,cancel.Token,progress,pause,Releases.StateFilePath(partFile));
                if(!installed)
                {
                    await Task.Run(()=>Releases.ExtractPortable(output,folder,progress,cancel.Token),cancel.Token);
                }
            }
            if(closed) return;
            if(installed)
            {
                File.Move(partFile,file,overwrite:true);
                Releases.CleanupPartial(partFile,null);
                partFile=null;
                RenderUpdateProgress(package,new(UpdateStage.Installing,0,0,0));
                await Task.Delay(250);
                // Release capture and traffic pipes before setup replaces installed binaries.
                StopCapture();
                bandwidth.Dispose();
                ProcessStartInfo setup;
                if(isSetupExe)
                {
                    setup=new ProcessStartInfo(file){UseShellExecute=true};
                    setup.ArgumentList.Add("--update");
                    setup.ArgumentList.Add("--dir");
                    setup.ArgumentList.Add(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
                }
                else
                {
                    setup=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"msiexec.exe")){UseShellExecute=false};
                    setup.ArgumentList.Add("/i");
                    setup.ArgumentList.Add(file);
                    setup.ArgumentList.Add("/qb");
                }
                using var process=Process.Start(setup)??throw new IOException("Installer could not start.");
                exiting=true;Shutdown();Application.Current.Shutdown();
            }
            else
            {
                Releases.CleanupPartial(partFile,null);
                partFile=null;
                PauseUpdateButton.Visibility=Visibility.Collapsed;
                CancelUpdateButton.Visibility=Visibility.Collapsed;
                UpdateProgress.IsIndeterminate=false;
                UpdateProgress.Value=100;
                UpdatePercentText.Text="100%";
                UpdateStageText.Text="Installation complete.";
                UpdateStatusText.Text="Installed portable version "+package.Version+". Quit this copy before starting NetworkLedger.exe in the new folder.";
                ShowInExplorer(Path.Combine(folder,"Network Ledger","NetworkLedger.exe"));
            }
        }
        catch(OperationCanceledException) when(!closed)
        {
            Releases.CleanupPartial(partFile,installed?folder:null);
            UpdateStatusText.Text="Update canceled. Partial download files were removed.";
        }
        catch(InvalidDataException ex)
        {
            Releases.CleanupPartial(partFile,installed?folder:null);
            if(!closed) UpdateStatusText.Text="Verification failed: "+ex.Message;
        }
        catch(Exception ex)
        {
            bool keepResumable=installed && partFile!=null && File.Exists(partFile) && File.Exists(Releases.StateFilePath(partFile));
            if(!keepResumable) Releases.CleanupPartial(partFile,installed?folder:null);
            if(!closed) UpdateStatusText.Text="Version switch failed: "+ex.Message+(keepResumable?" Partial progress was preserved; click Update to resume.":"");
        }
        finally
        {
            updatePause=null;
            updateCts=null;
            if(!closed) BusyUpdate(false);
        }
    }
}
