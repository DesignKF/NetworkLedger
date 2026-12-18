# Run only in disposable GitHub-hosted Windows jobs with a clean user profile.
param([ValidateSet('msi','exe')][string]$Format)
$ErrorActionPreference = 'Stop'
$profileRoot = Join-Path $env:LOCALAPPDATA NetworkLedger
$app = Join-Path $env:ProgramFiles 'Network Ledger\NetworkLedger.exe'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or
    (Test-Path $profileRoot) -or (Test-Path $app)) { throw 'Requires a clean hosted runner' }
Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
function Find-SetupControl([string]$Id) {
    $root=[System.Windows.Automation.AutomationElement]::RootElement
    $condition=[System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty,$Id)
    for ($i=0; $i -lt 180; $i++) {
        $item=$root.FindFirst([System.Windows.Automation.TreeScope]::Descendants,$condition)
        if ($item -and $item.Current.IsEnabled -and !$item.Current.IsOffscreen) { return $item }
        Start-Sleep -Milliseconds 500
    }
    throw "Setup control unavailable $Id"
}
function Invoke-SetupControl($Element) {
    $Element.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}
function Install-PackageFixture([string]$Version) {
    $prefix="dist/NetworkLedger-$Version"
    if ($Format -eq 'msi') {
        $msi=(Resolve-Path -LiteralPath "${prefix}-win-x64.msi").ProviderPath
        $log=Join-Path $env:RUNNER_TEMP "ledger-$Version.log"
        $p=Start-Process msiexec.exe -ArgumentList "/i `"$msi`" /qn /norestart /L*v `"$log`"" -Wait -PassThru
        if ($p.ExitCode -ne 0) {
            if (Test-Path $log) { Select-String -Path $log -Pattern 'Return value 3' -Context 8,2 }
            throw "Installer returned $($p.ExitCode)"
        }
    } else {
        $setup=Start-Process "$prefix-Setup-win-x64.exe" -PassThru
        if ($Version -eq '4.0.1') {
            foreach ($id in 'OptService','OptAutoStart','OptLaunch') {
                $pattern=(Find-SetupControl $id).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
                if ($pattern.Current.ToggleState -eq 'On') { $pattern.Toggle() }
            }
            Invoke-SetupControl (Find-SetupControl PrimaryBtn)
        } else {
            Invoke-SetupControl (Find-SetupControl UpgradeActionBtn)
        }
        for ($i=0; $i -lt 60; $i++) {
            $button=Find-SetupControl PrimaryBtn
            if ($button.Current.Name -eq 'Finish') { break }
            if ($button.Current.Name -eq 'Retry') { throw 'Setup reported failure' }
            Start-Sleep -Seconds 1
        }
        if ($button.Current.Name -ne 'Finish') { throw 'Setup did not finish' }
        if ($Version -eq '4.0.2') {
            $launch=(Find-SetupControl CompleteLaunchCheck).GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
            if ($launch.Current.ToggleState -eq 'On') { $launch.Toggle() }
        }
        Invoke-SetupControl $button
        if (!$setup.WaitForExit(60000)) { throw 'Setup did not exit' }
    }
    $dll=Join-Path (Split-Path $app) NetworkLedger.dll
    if ([Reflection.AssemblyName]::GetAssemblyName($dll).Version.ToString(3) -ne $Version) { throw 'Wrong installed version' }
    Write-Host "Installed $Format $Version"
}
function Measure-InstalledApp($Version) {
    $timer=[Diagnostics.Stopwatch]::StartNew()
    $p=Start-Process $app -ArgumentList '--no-elevate' -PassThru
    do {
        Start-Sleep -Milliseconds 50
        $p.Refresh()
        if ($p.HasExited -or $timer.Elapsed.TotalSeconds -gt 45) { throw 'Application did not open' }
    } until ($p.MainWindowHandle -ne 0 -and $p.Responding)
    $startup=$timer.ElapsedMilliseconds
    Start-Sleep -Seconds 10
    $p.Refresh()
    $cpu=$p.TotalProcessorTime
    $timer.Restart()
    Start-Sleep -Seconds 20
    $p.Refresh()
    $idle=($p.TotalProcessorTime-$cpu).TotalMilliseconds*100/$timer.Elapsed.TotalMilliseconds
    Write-Host ("$Version $Format startup {0} ms CPU {1:N2}% of one core private {2:N1} MiB" -f $startup,$idle,($p.PrivateMemorySize64/1MB))
    $signal=[Threading.EventWaitHandle]::OpenExisting('Local\NetworkLedger.Exit')
    [void]$signal.Set()
    if (!$p.WaitForExit(30000) -or $p.ExitCode -ne 0) { throw 'Application did not exit cleanly' }
    $signal.Dispose()
}
Install-PackageFixture '4.0.1'
$history=New-Item "$profileRoot/History" -ItemType Directory -Force
$sample=@{}
1..250 | ForEach-Object { $sample["C:\Sample\App$_.exe"]=@{ExternalDown=$_*65536;ExternalUp=$_*100} }
$file=Join-Path $history.FullName ((Get-Date).AddDays(-1).ToString('yyyy-MM-dd')+'.json')
$sample | ConvertTo-Json | Set-Content $file
$hash=(Get-FileHash $file).Hash
$view="$profileRoot/view.json"
'{"CustomLayout":true,"WidgetOrder":[4,5,0,1,2,3],"WidgetSpans":[1,1,1,1,4,4],"Units":1,"CheckDays":0}' | Set-Content $view
$grant=Join-Path $profileRoot 'mcp.enabled'
if (Test-Path $grant) { throw 'Unexpected existing permission' }
if ($Format -eq 'msi') {
    $bytes=New-Object byte[] 32
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    [IO.File]::WriteAllBytes($grant,$bytes)
    $originalGrant=(Get-FileHash $grant).Hash
}
foreach ($v in '4.0.1','4.0.2') {
    if ($v -eq '4.0.2') { Install-PackageFixture $v }
    1..3 | ForEach-Object { Measure-InstalledApp $v }
    if ($Format -eq 'msi') {
        if ((Get-FileHash $grant).Hash -ne $originalGrant) { throw 'Permission changed across upgrade' }
    } elseif (Test-Path $grant) { throw 'Permission enabled without consent' }
    $prefs=Get-Content $view -Raw | ConvertFrom-Json
    if ((Get-FileHash $file).Hash -ne $hash -or !$prefs.CustomLayout -or $prefs.Units -ne 1 -or $prefs.WidgetOrder[0] -ne 4) {
        throw 'History or preferences changed'
    }
}
