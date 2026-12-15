namespace NetworkLedger;

enum SetupMode { Install, Upgrade, Modify, Repair, Uninstall }

sealed record SetupOptions(
    SetupMode Mode,
    string InstallDirectory,
    string? SourceDirectory,
    bool AutoStartTray=true,
    bool InstallService=true,
    bool StartMenuShortcut=true,
    bool DesktopShortcut=true,
    bool LaunchAfterInstall=true,
    bool DeleteUserData=false);

sealed record SetupProgress(double Percent,string Stage,string Detail);

sealed record InstalledState(
    bool IsInstalled,
    string? InstallDirectory,
    string? Version,
    bool HasService,
    bool HasAutoStart,
    bool HasDesktopShortcut,
    string? MsiProductCode);

static class SetupRules
{
    public const string AppId="DesignKF.NetworkLedger";
    public const string Publisher="DesignKF";
    public const string ProductName="Network Ledger";
    public const string UninstallRegSubKey=@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DesignKF.NetworkLedger";
    public const string AppRegSubKey=@"Software\DesignKF\NetworkLedger";
    public const string LegacyMsiUpgradeCode="788F003C-1168-46DB-BE5F-3A89E7586E54";

    public static string DefaultInstallDirectory
    {
        get
        {
            var pf=Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return string.IsNullOrWhiteSpace(pf)?@"C:\Program Files\Network Ledger":Path.Combine(pf,"Network Ledger");
        }
    }

    public static bool ValidInstallPath(string? raw,out string normalized,out string? error)
    {
        normalized="";
        error=null;
        if(string.IsNullOrWhiteSpace(raw))
        {
            error="Enter a destination folder.";
            return false;
        }
        var trimmed=raw.Trim().Trim('"');
        if(trimmed.IndexOfAny(['"','<','>','|','*','?','\r','\n'])>=0 ||
           trimmed.StartsWith(@"\\",StringComparison.Ordinal) ||
           !Path.IsPathFullyQualified(trimmed))
        {
            error="Install path must be a full local folder path without special characters.";
            return false;
        }
        try
        {
            normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch(Exception ex)
        {
            error="Invalid folder path: "+ex.Message;
            return false;
        }
        var root=Path.TrimEndingDirectorySeparator(Path.GetPathRoot(normalized)??"");
        if(string.IsNullOrEmpty(root) || string.Equals(normalized,root,StringComparison.OrdinalIgnoreCase))
        {
            error="Choose a subfolder inside a drive rather than the drive root.";
            return false;
        }
        var winDir=Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if(!string.IsNullOrWhiteSpace(winDir))
        {
            var winNorm=Path.TrimEndingDirectorySeparator(Path.GetFullPath(winDir));
            if(string.Equals(normalized,winNorm,StringComparison.OrdinalIgnoreCase) ||
               normalized.StartsWith(winNorm+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase))
            {
                error="Do not install into the Windows system folder.";
                return false;
            }
        }
        return true;
    }

    public static SetupMode RecommendedMode(InstalledState state,Version packageVersion)
    {
        if(!state.IsInstalled) return SetupMode.Install;
        if(!string.IsNullOrWhiteSpace(state.Version) && Version.TryParse(state.Version,out var existing) && packageVersion>existing)
            return SetupMode.Upgrade;
        return SetupMode.Repair;
    }

    public static bool HasValidSourceFiles(string? sourceDir)
    {
        if(string.IsNullOrWhiteSpace(sourceDir) || !Directory.Exists(sourceDir)) return false;
        return File.Exists(Path.Combine(sourceDir,"NetworkLedger.exe"))
            && File.Exists(Path.Combine(sourceDir,"NetworkLedger.dll"));
    }
}
