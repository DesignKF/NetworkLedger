using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace NetworkLedger;

public partial class SetupWindow : Window
{
    readonly string? sourceDirectory;
    readonly InstalledState detected;
    SetupMode activeMode;
    CancellationTokenSource? runCts;
    bool allowBackToMaintenance;
    bool completedSuccess;
    string? completedInstallDir;
    (SetupOptions Options,bool AutoFinish,bool Tray)? retry;
    internal Func<SetupOptions,IProgress<SetupProgress>,CancellationToken,Task> ExecuteSetup {get;init;}=SetupEngine.ExecuteAsync;

    internal SetupWindow(string? sourceDirectory=null,InstalledState? state=null,SetupMode? forcedMode=null)
    {
        this.sourceDirectory=sourceDirectory;
        detected=state??SetupEngine.DetectState();
        InitializeComponent();
        SetupVersionBadge.Text="v"+Releases.Current;
        SourceInitialized+=(_,_)=>Appearance.Backdrop(this,2);

        InstallPathBox.Text=detected.InstallDirectory??SetupRules.DefaultInstallDirectory;
        OptAutoStart.IsChecked=detected.IsInstalled?detected.HasAutoStart:true;
        OptService.IsChecked=detected.IsInstalled?detected.HasService:true;
        OptDesktop.IsChecked=detected.IsInstalled?detected.HasDesktopShortcut:true;
        UpdateSpaceInfo();
        Closing+=(_,e)=>
        {
            if(runCts==null) return;
            e.Cancel=true;
            CancelClick(CancelBtn,new RoutedEventArgs());
        };

        if(forcedMode==SetupMode.Modify)
        {
            allowBackToMaintenance=detected.IsInstalled;
            ShowConfigureView(SetupMode.Modify);
        }
        else if(forcedMode==SetupMode.Uninstall)
        {
            ShowMaintenanceView(highlightUninstall:true);
        }
        else if(detected.IsInstalled)
        {
            allowBackToMaintenance=true;
            ShowMaintenanceView(highlightUninstall:false);
        }
        else
        {
            allowBackToMaintenance=false;
            ShowConfigureView(SetupMode.Install);
        }
    }

    internal void ShowConfigureView(SetupMode mode)
    {
        activeMode=mode;
        ConfigureView.Visibility=Visibility.Visible;
        MaintenanceView.Visibility=Visibility.Collapsed;
        ProgressView.Visibility=Visibility.Collapsed;
        CompleteView.Visibility=Visibility.Collapsed;
        BackBtn.Visibility=allowBackToMaintenance?Visibility.Visible:Visibility.Collapsed;
        CancelBtn.Visibility=Visibility.Visible;
        CancelBtn.IsEnabled=true;
        PrimaryBtn.Visibility=Visibility.Visible;
        PrimaryBtn.Content=mode switch
        {
            SetupMode.Upgrade=>"Upgrade",
            SetupMode.Modify=>"Save changes",
            SetupMode.Repair=>"Repair",
            _=>"Install"
        };
        ConfigureHeadingText.Text=mode switch
        {
            SetupMode.Upgrade=>$"Upgrade to Network Ledger {Releases.Current}",
            SetupMode.Modify=>"Modify location, startup, and shortcuts",
            SetupMode.Repair=>"Repair installation",
            _=>"Choose where to install and configure options"
        };
        if(mode==SetupMode.Modify && !SetupRules.HasValidSourceFiles(sourceDirectory))
            FooterHintText.Text="Updates service, tray startup, and shortcuts cleanly";
        else
            FooterHintText.Text="Per-machine installation · Clean single-step setup";
        ValidatePathState();
    }

    internal void ShowMaintenanceView(bool highlightUninstall=false)
    {
        ConfigureView.Visibility=Visibility.Collapsed;
        MaintenanceView.Visibility=Visibility.Visible;
        ProgressView.Visibility=Visibility.Collapsed;
        CompleteView.Visibility=Visibility.Collapsed;
        BackBtn.Visibility=Visibility.Collapsed;
        CancelBtn.Visibility=Visibility.Visible;
        CancelBtn.IsEnabled=true;
        PrimaryBtn.Visibility=Visibility.Collapsed;

        bool canCopyPayload=SetupRules.HasValidSourceFiles(sourceDirectory) &&
            !string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDirectory!)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(detected.InstallDirectory??SetupRules.DefaultInstallDirectory)),
                StringComparison.OrdinalIgnoreCase);
        bool newer=canCopyPayload && Version.TryParse(detected.Version,out var curVer) && Releases.Current>curVer;
        UpgradeCard.Visibility=newer?Visibility.Visible:Visibility.Collapsed;
        UpgradeCardTitle.Text=$"Upgrade to Network Ledger {Releases.Current}";

        InstalledHeadlineText.Text=string.IsNullOrWhiteSpace(detected.Version)
            ?"Network Ledger is installed"
            :$"Installed: Network Ledger {detected.Version}";
        InstalledDetailText.Text=$"Location: {detected.InstallDirectory??SetupRules.DefaultInstallDirectory}  ·  "+
            $"Service: {(detected.HasService?"Installed":"Off")}  ·  "+
            $"Logon tray: {(detected.HasAutoStart?"Enabled":"Off")}";
        FooterHintText.Text=highlightUninstall?"Choose Uninstall or Repair below":"Manage existing installation";
    }

    internal void ShowProgressView(string stage,double percent,string detail)
    {
        ConfigureView.Visibility=Visibility.Collapsed;
        MaintenanceView.Visibility=Visibility.Collapsed;
        ProgressView.Visibility=Visibility.Visible;
        CompleteView.Visibility=Visibility.Collapsed;
        BackBtn.Visibility=Visibility.Collapsed;
        PrimaryBtn.Visibility=Visibility.Collapsed;
        CancelBtn.Visibility=Visibility.Visible;
        CancelBtn.Content="Cancel";
        FooterHintText.Text="Network Ledger Setup";
        CancelBtn.IsEnabled=runCts!=null;
        UpdateProgressUi(new(percent,stage,detail));
    }

    internal void ShowCompleteView(bool ok,string title,string subtitle,string detail,bool showLaunchOption)
    {
        ConfigureView.Visibility=Visibility.Collapsed;
        MaintenanceView.Visibility=Visibility.Collapsed;
        ProgressView.Visibility=Visibility.Collapsed;
        CompleteView.Visibility=Visibility.Visible;
        BackBtn.Visibility=Visibility.Collapsed;
        CancelBtn.Visibility=Visibility.Collapsed;
        PrimaryBtn.Visibility=Visibility.Visible;
        PrimaryBtn.IsEnabled=true;
        if(ok) retry=null;
        PrimaryBtn.Content=retry==null?"Finish":"Retry";
        FooterHintText.Text=ok?"Network Ledger":retry==null?"Setup stopped":"Retry uses the same installation options.";
        if(retry!=null)
        {
            CancelBtn.Content="Close";
            CancelBtn.Visibility=Visibility.Visible;
            CancelBtn.IsEnabled=true;
        }
        completedSuccess=ok;
        CompleteTitleText.Text=title;
        CompleteSubtitleText.Text=subtitle;
        CompleteDetailText.Text=detail;
        CompleteLaunchCheck.Visibility=showLaunchOption?Visibility.Visible:Visibility.Collapsed;
        CompleteBadge.SetResourceReference(BackgroundProperty,ok?"OnlineFill":"BadFill");
        CompleteGlyph.Text=ok?"\uE73E":"\uE783";
        CompleteGlyph.SetResourceReference(ForegroundProperty,ok?"Green":"BadInk");
    }

    void UpdateProgressUi(SetupProgress report)
    {
        double clamped=Math.Clamp(report.Percent,0d,100d);
        ProgressStageText.Text=report.Stage;
        SetupProgressBar.Value=clamped;
        ProgressPercentText.Text=$"{clamped:0}%";
        ProgressDetailText.Text=report.Detail;
    }

    void UpdateSpaceInfo()
    {
        bool ok=ValidatePathState();
        if(!ok) return;
        try
        {
            var root=Path.GetPathRoot(Path.GetFullPath(InstallPathBox.Text));
            if(!string.IsNullOrWhiteSpace(root))
            {
                var di=new DriveInfo(root);
                if(di.IsReady)
                {
                    double freeGb=di.AvailableFreeSpace/(1024d*1024d*1024d);
                    SpaceInfoText.SetResourceReference(ForegroundProperty,"Muted");
                    SpaceInfoText.Text=$"Available disk space on {root.TrimEnd('\\')}: {freeGb:0.0} GB (requires ~190 MB)";
                    return;
                }
            }
        }
        catch { }
        SpaceInfoText.SetResourceReference(ForegroundProperty,"Muted");
        SpaceInfoText.Text="Requires ~190 MB free disk space.";
    }

    bool ValidatePathState()
    {
        bool valid=SetupRules.ValidInstallPath(InstallPathBox.Text,out _,out var err);
        if(!valid)
        {
            SpaceInfoText.SetResourceReference(ForegroundProperty,"BadInk");
            SpaceInfoText.Text=err??"Invalid install path.";
        }
        if(ConfigureView.Visibility==Visibility.Visible)
            PrimaryBtn.IsEnabled=valid;
        return valid;
    }

    void BrowsePathClick(object sender,RoutedEventArgs e)
    {
        var dialog=new OpenFolderDialog{Title="Choose destination folder for Network Ledger"};
        if(dialog.ShowDialog(this)!=true) return;
        var picked=dialog.FolderName.TrimEnd('\\');
        if(!picked.EndsWith("Network Ledger",StringComparison.OrdinalIgnoreCase))
            picked=Path.Combine(picked,"Network Ledger");
        InstallPathBox.Text=picked;
    }

    void PathChanged(object sender,System.Windows.Controls.TextChangedEventArgs e)
    {
        if(IsLoaded) UpdateSpaceInfo();
    }

    void BackClick(object sender,RoutedEventArgs e)=>ShowMaintenanceView();
    void OpenModifyClick(object sender,RoutedEventArgs e)=>ShowConfigureView(SetupMode.Modify);

    async void UpgradeNowClick(object sender,RoutedEventArgs e)
    {
        var opts=new SetupOptions(
            SetupMode.Upgrade,
            detected.InstallDirectory??SetupRules.DefaultInstallDirectory,
            sourceDirectory,
            AutoStartTray:detected.IsInstalled?detected.HasAutoStart:true,
            InstallService:detected.IsInstalled?detected.HasService:true,
            StartMenuShortcut:true,
            DesktopShortcut:detected.IsInstalled?detected.HasDesktopShortcut:true,
            LaunchAfterInstall:true);
        await RunSetupAsync(opts);
    }

    async void RepairNowClick(object sender,RoutedEventArgs e)
    {
        var opts=new SetupOptions(
            SetupMode.Repair,
            detected.InstallDirectory??SetupRules.DefaultInstallDirectory,
            sourceDirectory,
            AutoStartTray:true,
            InstallService:true,
            StartMenuShortcut:true,
            DesktopShortcut:detected.HasDesktopShortcut,
            LaunchAfterInstall:true);
        await RunSetupAsync(opts);
    }

    async void UninstallNowClick(object sender,RoutedEventArgs e)
    {
        bool delData=OptDeleteData.IsChecked==true;
        var msg=delData
            ?"Uninstall Network Ledger AND permanently delete all saved traffic history, firewall rules list, and settings?"
            :"Uninstall Network Ledger from this PC? Your traffic history and preferences stay preserved in AppData.";
        if(!DecisionDialog.Ask(this,"Uninstall Network Ledger",msg)) return;
        var opts=new SetupOptions(
            SetupMode.Uninstall,
            detected.InstallDirectory??SetupRules.DefaultInstallDirectory,
            sourceDirectory,
            DeleteUserData:delData);
        await RunSetupAsync(opts);
    }

    async void PrimaryClick(object sender,RoutedEventArgs e)
    {
        if(CompleteView.Visibility==Visibility.Visible)
        {
            if(retry is {} previous)
            {
                await RunSetupAsync(previous.Options,previous.AutoFinish,previous.Tray);
                return;
            }
            if(completedSuccess && CompleteLaunchCheck.Visibility==Visibility.Visible && CompleteLaunchCheck.IsChecked==true && completedInstallDir!=null)
            {
                try{SetupEngine.LaunchInstalled(completedInstallDir,tray:false);}catch{}
            }
            Close();
            return;
        }
        if(!ValidatePathState()) return;
        var opts=new SetupOptions(
            activeMode,
            InstallPathBox.Text.Trim(),
            sourceDirectory,
            AutoStartTray:OptAutoStart.IsChecked==true,
            InstallService:OptService.IsChecked==true,
            StartMenuShortcut:OptStartMenu.IsChecked==true,
            DesktopShortcut:OptDesktop.IsChecked==true,
            LaunchAfterInstall:OptLaunch.IsChecked==true);
        await RunSetupAsync(opts);
    }

    void CancelClick(object sender,RoutedEventArgs e)
    {
        if(runCts!=null)
        {
            CancelBtn.IsEnabled=false;
            ProgressDetailText.Text="Canceling setup…";
            runCts.Cancel();
            return;
        }
        Close();
    }

    public async Task RunAutoUpdateAsync(string targetDir,bool launchInTray=false)
    {
        var prev=SetupEngine.DetectState();
        var opts=new SetupOptions(
            SetupMode.Upgrade,
            targetDir,
            sourceDirectory,
            AutoStartTray:prev.IsInstalled?prev.HasAutoStart:true,
            InstallService:prev.IsInstalled?prev.HasService:true,
            StartMenuShortcut:true,
            DesktopShortcut:prev.IsInstalled?prev.HasDesktopShortcut:true,
            LaunchAfterInstall:true);
        await RunSetupAsync(opts,autoFinishLaunch:true,launchTray:launchInTray);
    }

    async Task RunSetupAsync(SetupOptions opts,bool autoFinishLaunch=false,bool launchTray=false)
    {
        if(runCts!=null) return;
        retry=null;
        runCts=new CancellationTokenSource();
        var title=opts.Mode switch
        {
            SetupMode.Uninstall=>"Uninstalling Network Ledger…",
            SetupMode.Upgrade=>$"Upgrading to Network Ledger {Releases.Current}…",
            SetupMode.Repair=>"Repairing Network Ledger…",
            SetupMode.Modify=>"Updating configuration…",
            _=>$"Installing Network Ledger {Releases.Current}…"
        };
        ShowProgressView(title,2,"Preparing installation steps…");
        var progress=new Progress<SetupProgress>(p=>UpdateProgressUi(p));
        try
        {
            await ExecuteSetup(opts,progress,runCts.Token);
            runCts.Dispose();
            runCts=null;
            completedInstallDir=opts.InstallDirectory;
            if(autoFinishLaunch && opts.Mode!=SetupMode.Uninstall)
            {
                SetupEngine.LaunchInstalled(opts.InstallDirectory,launchTray);
                Close();
                return;
            }
            if(opts.Mode==SetupMode.Uninstall)
            {
                ShowCompleteView(true,"Uninstall complete","Network Ledger has been removed.",
                    opts.DeleteUserData?"Application files, services, shortcuts, and local history have been deleted."
                        :"Application files, services, and shortcuts were removed. Your saved traffic history stays in AppData.",
                    showLaunchOption:false);
            }
            else
            {
                CompleteLaunchCheck.IsChecked=opts.LaunchAfterInstall;
                ShowCompleteView(true,
                    opts.Mode==SetupMode.Modify?"Changes saved":"Installation complete",
                    $"Network Ledger {Releases.Current} is ready.",
                    $"Location: {opts.InstallDirectory}\nWindows logon tray auto-start: {(opts.AutoStartTray?"Enabled":"Off")}  ·  Background service: {(opts.InstallService?"Running":"Off")}",
                    showLaunchOption:true);
            }
        }
        catch(OperationCanceledException)
        {
            runCts?.Dispose();
            runCts=null;
            ShowCompleteView(false,"Setup canceled","The operation was canceled before finishing.",
                "If any partial files were modified, run Repair to restore a clean state.",showLaunchOption:false);
        }
        catch(Exception ex)
        {
            runCts?.Dispose();
            runCts=null;
            Program.LogCrash("Setup",ex);
            ShowFailure(opts,autoFinishLaunch,launchTray,ex);
        }
    }

    internal void ShowFailure(SetupOptions options,bool autoFinish,bool tray,Exception ex)
    {
        if(!completedSuccess && options.Mode!=SetupMode.Uninstall) retry=(options,autoFinish,tray);
        ShowCompleteView(false,completedSuccess?"Installed, but could not launch":"Setup could not finish",ex.Message,
        ex is SetupFileBusyException?"Administrator access cannot override a file lock.":
        ex is UnauthorizedAccessException?"Check write access to the installation folder.":
        "Check the error above and try again.",showLaunchOption:false);
    }
}

static class SetupRunner
{
    public static int Run(string[] args)
    {
        if(args.Contains("--post-install",StringComparer.OrdinalIgnoreCase))
            return SetupEngine.PostInstall(args);
        if(args.Contains("--pre-uninstall",StringComparer.OrdinalIgnoreCase))
            return SetupEngine.PreUninstall(args);

        if(OperatingSystem.IsWindows() && !Program.IsAdministrator())
        {
            try
            {
                var psi=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=true,Verb="runas"};
                foreach(var a in args) psi.ArgumentList.Add(a);
                var proc=Process.Start(psi);
                proc?.WaitForExit();
                return proc?.ExitCode??0;
            }
            catch
            {
                return 1;
            }
        }

        string? sourceDir=SetupEngine.ReadArg(args,"--source");
        if(string.IsNullOrWhiteSpace(sourceDir))
        {
            var baseDir=Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            if(SetupRules.HasValidSourceFiles(baseDir)) sourceDir=baseDir;
        }
        string? explicitDir=SetupEngine.ReadArg(args,"--dir");
        bool silent=args.Contains("--silent",StringComparer.OrdinalIgnoreCase);

        if(silent)
        {
            return RunSilent(args,sourceDir,explicitDir);
        }

        var app=Program.CreateApplication();
        SetupMode? forced=args.Contains("--modify",StringComparer.OrdinalIgnoreCase)?SetupMode.Modify
            :args.Contains("--uninstall",StringComparer.OrdinalIgnoreCase)?SetupMode.Uninstall
            :null;
        var win=new SetupWindow(sourceDir,forcedMode:forced);
        app.MainWindow=win;
        win.Closed+=(_,_)=>app.Shutdown();
        win.Show();
        if(args.Contains("--update",StringComparer.OrdinalIgnoreCase))
        {
            var target=explicitDir??SetupEngine.DetectState().InstallDirectory??SetupRules.DefaultInstallDirectory;
            _ = win.RunAutoUpdateAsync(target);
        }
        app.Run();
        return 0;
    }

    static int RunSilent(string[] args,string? sourceDir,string? explicitDir)
    {
        try
        {
            var state=SetupEngine.DetectState();
            SetupMode mode=args.Contains("--uninstall",StringComparer.OrdinalIgnoreCase)?SetupMode.Uninstall
                :args.Contains("--repair",StringComparer.OrdinalIgnoreCase)?SetupMode.Repair
                :args.Contains("--modify",StringComparer.OrdinalIgnoreCase)?SetupMode.Modify
                :state.IsInstalled?SetupMode.Upgrade:SetupMode.Install;
            string dir=explicitDir??state.InstallDirectory??SetupRules.DefaultInstallDirectory;
            bool noLaunch=args.Contains("--no-launch",StringComparer.OrdinalIgnoreCase);
            bool noService=args.Contains("--no-service",StringComparer.OrdinalIgnoreCase);
            bool noAuto=args.Contains("--no-autostart",StringComparer.OrdinalIgnoreCase);
            bool noDesk=args.Contains("--no-desktop",StringComparer.OrdinalIgnoreCase);
            bool delData=args.Contains("--delete-data",StringComparer.OrdinalIgnoreCase);

            var opts=new SetupOptions(mode,dir,sourceDir,
                AutoStartTray:!noAuto,
                InstallService:!noService,
                StartMenuShortcut:true,
                DesktopShortcut:!noDesk,
                LaunchAfterInstall:!noLaunch,
                DeleteUserData:delData);

            var progress=new Progress<SetupProgress>(p=>Console.WriteLine($"[{p.Percent:0}%] {p.Stage} - {p.Detail}"));
            SetupEngine.ExecuteAsync(opts,progress,CancellationToken.None).GetAwaiter().GetResult();
            if(!noLaunch && mode!=SetupMode.Uninstall)
                SetupEngine.LaunchInstalled(dir,tray:false);
            return 0;
        }
        catch(Exception ex)
        {
            Program.LogCrash("SilentSetup",ex);
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
