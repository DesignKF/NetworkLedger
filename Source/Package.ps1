# Windows x64, PowerShell 7, .NET 10 SDK and WiX 4.
param([string]$Root=(Split-Path $PSScriptRoot),[string]$Wix='wix',[string]$Output='dist')
$ErrorActionPreference='Stop'
$Root=(Resolve-Path $Root).Path
$Output=[IO.Directory]::CreateDirectory($Output).FullName
$source=Join-Path $Root 'Source'
$project=Join-Path $source 'app/NetworkLedger.csproj'
$version=([xml](Get-Content -Raw $project)).Project.PropertyGroup.Version
if($version -notmatch '^\d+\.\d+\.\d+$'){throw 'Invalid version.'}
$build=[IO.Directory]::CreateDirectory((Join-Path $Output ("build-$version-"+[guid]::NewGuid().ToString("N").Substring(0,8)))).FullName
$target=Join-Path $build 'Network Ledger'
dotnet publish $project -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true -p:NuGetAudit=false -o $target --source https://api.nuget.org/v3/index.json
if($LASTEXITCODE){throw 'Publish failed'}
Copy-Item -LiteralPath (Join-Path $Root 'Licenses'),(Join-Path $Root 'THIRD-PARTY.txt'),(Join-Path $Root 'START HERE.txt') -Destination $target -Recurse
$runtime=(Get-Content (Join-Path $target 'NetworkLedger.runtimeconfig.json') -Raw|ConvertFrom-Json).runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App'
$cache=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{Join-Path $HOME '.nuget/packages'}
$licenses=Join-Path $target 'Licenses/.NET'
[void][IO.Directory]::CreateDirectory($licenses)
Copy-Item (Join-Path $cache "microsoft.netcore.app.runtime.win-x64/$($runtime.version)/*.txt") -Destination $licenses
Copy-Item (Join-Path $cache "microsoft.windowsdesktop.app.runtime.win-x64/$($runtime.version)/LICENSE") -Destination (Join-Path $licenses 'WindowsDesktop-LICENSE.txt')
foreach($name in 'NetworkLedger.exe','NetworkLedger.dll','WinDivert/WinDivert64.sys','coreclr.dll','PresentationFramework.dll','Licenses/.NET/LICENSE.TXT'){
    if(!(Test-Path -LiteralPath (Join-Path $target $name))){throw "Missing $name"}
}
$portable=Join-Path $Output "NetworkLedger-$version-portable-win-x64.zip"
$msi=Join-Path $Output "NetworkLedger-$version-win-x64.msi"
if((Test-Path $portable) -or (Test-Path $msi)){throw 'Use an empty release output directory.'}
[IO.Compression.ZipFile]::CreateFromDirectory($target,$portable,[IO.Compression.CompressionLevel]::Optimal,$true)
$xml=[Text.StringBuilder]::new()
function Write-PackageDirectory([string]$path){
    foreach($item in (Get-ChildItem -LiteralPath $path | Sort-Object Name)){
        $name=[Security.SecurityElement]::Escape($item.Name)
        $relative=[IO.Path]::GetRelativePath($target,$item.FullName)
        $id='N'+[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($relative))).Substring(0,32)
        if($item.PSIsContainer){
            [void]$xml.AppendLine("<Directory Id=""$id"" Name=""$name"">")
            Write-PackageDirectory $item.FullName
            [void]$xml.AppendLine('</Directory>')
        }else{
            $file=[Security.SecurityElement]::Escape($item.FullName)
            $fileId=if($relative -eq 'NetworkLedger.exe'){'LedgerExe'}else{"F$id"}
            [void]$xml.AppendLine("<Component Id=""$id"" Guid=""*""><File Id=""$fileId"" Source=""$file"" KeyPath=""yes"" /></Component>")
        }
    }
}
Write-PackageDirectory $target
$icon=[Security.SecurityElement]::Escape((Join-Path $source 'app/Ledger.ico'))
$wxs=Join-Path $build 'Setup.wxs'
@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">
 <Package Name="Network Ledger" Manufacturer="DesignKF" Version="$version" Language="1033" UpgradeCode="788F003C-1168-46DB-BE5F-3A89E7586E54" Scope="perMachine">
  <MajorUpgrade AllowDowngrades="yes" Schedule="afterInstallInitialize"/>
  <MediaTemplate EmbedCab="yes" CompressionLevel="high"/>
  <Icon Id="LedgerIcon" SourceFile="$icon"/>
  <Property Id="ARPPRODUCTICON" Value="LedgerIcon"/>
  <StandardDirectory Id="ProgramFiles64Folder">
   <Directory Id="INSTALLFOLDER" Name="Network Ledger">
    $xml
    <Component Id="StartMenu" Guid="C6CE8558-AD33-4BE4-9430-1421EC04879F">
     <RegistryValue Root="HKLM" Key="Software\DesignKF\NetworkLedger" Name="InstallLocation" Type="string" Value="[INSTALLFOLDER]" KeyPath="yes"/>
     <Shortcut Id="StartLink" Directory="ProgramMenuFolder" Name="Network Ledger" Target="[#LedgerExe]" WorkingDirectory="INSTALLFOLDER" Icon="LedgerIcon"/>
    </Component>
   </Directory>
  </StandardDirectory>
  <StandardDirectory Id="ProgramMenuFolder"/>
  <Feature Id="Main" Title="Network Ledger" Level="1"><ComponentGroupRef Id="Payload"/></Feature>
 </Package>
 <Fragment><ComponentGroup Id="Payload">$([regex]::Replace(($xml.ToString() -split "\r?\n" | Where-Object {$_ -like '<Component *'}) -join '', '<Component Id="([^"]+)".*?</Component>', '<ComponentRef Id="$1"/>'))<ComponentRef Id="StartMenu"/></ComponentGroup></Fragment>
</Wix>
"@ | Set-Content -LiteralPath $wxs -Encoding utf8
& $Wix build $wxs -arch x64 -intermediateFolder $build -pdbtype none -o $msi
if($LASTEXITCODE){throw 'Windows Installer build failed'}
Get-FileHash -LiteralPath $portable,$msi | ForEach-Object {"$($_.Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($_.Path))"} | Set-Content (Join-Path $Output "NetworkLedger-$version-SHA256.txt") -Encoding ascii
