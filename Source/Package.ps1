# Windows x64, PowerShell 7, .NET 10 SDK and WiX 4.
param([string]$Root=(Split-Path $PSScriptRoot),[string]$Wix='wix',[string]$Output='dist',
      [string]$CertificateThumbprint=$env:NETWORKLEDGER_SIGNING_THUMBPRINT,
      [ValidateSet('CurrentUser','LocalMachine')][string]$CertificateStore='CurrentUser',
      [switch]$RequireSignature)
$ErrorActionPreference='Stop'
if($CertificateThumbprint){
    $CertificateThumbprint=$CertificateThumbprint -replace '\s',''
    if($CertificateThumbprint -notmatch '^[a-fA-F0-9]{40}$'){throw 'Invalid certificate thumbprint.'}
    $cert=Get-ChildItem "Cert:\$CertificateStore\My" -CodeSigningCert |
        Where-Object Thumbprint -eq $CertificateThumbprint | Select-Object -First 1
    if(!$cert -or !$cert.HasPrivateKey -or !$cert.Verify() -or $cert.Subject -eq $cert.Issuer){
        throw 'A valid, trusted code-signing certificate with a private key is required.'
    }
    $tool=Get-Command signtool.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source
    if(!$tool){
        $tool=Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe" -ErrorAction SilentlyContinue |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1 -ExpandProperty FullName
    }
    if(!$tool){throw 'Install the Windows SDK signing tools before making a signed release.'}
}elseif($RequireSignature -or $PSBoundParameters.ContainsKey('CertificateThumbprint')){
    throw 'No signing thumbprint provided. Refusing to create an unsigned release.'
}else{
    Write-Warning 'No certificate configured. Creating an unsigned build.'
}
function Add-ReleaseSignature([string]$Path){
    if(!$CertificateThumbprint){return}
    $storeArgs=@()
    if($CertificateStore -eq 'LocalMachine'){$storeArgs+='/sm'}
    & $tool sign @storeArgs /s My /sha1 $CertificateThumbprint /fd SHA256 /tr http://timestamp.digicert.com /td SHA256 /d 'Network Ledger' $Path
    if($LASTEXITCODE){throw "Signing failed for $Path"}
    & $tool verify /pa /tw $Path
    if($LASTEXITCODE){throw "Timestamp or signature verification failed for $Path"}
    $signature=Get-AuthenticodeSignature -LiteralPath $Path
    if($signature.Status -ne 'Valid' -or !$signature.TimeStamperCertificate -or $signature.SignerCertificate.Thumbprint -ne $CertificateThumbprint){
        throw "Unexpected signer or missing timestamp for $Path"
    }
}
$Root=(Resolve-Path $Root).Path
$Output=[IO.Directory]::CreateDirectory($Output).FullName
$source=Join-Path $Root 'Source'
$project=Join-Path $source 'app/NetworkLedger.csproj'
$version=([xml](Get-Content -Raw $project)).Project.PropertyGroup.Version
if($version -notmatch '^\d+\.\d+\.\d+$'){throw 'Invalid version.'}
$build=[IO.Directory]::CreateDirectory((Join-Path $Output ("build-$version-"+[guid]::NewGuid().ToString("N").Substring(0,8)))).FullName
$target=Join-Path $build 'Network Ledger'
dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:DebugType=None -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true -p:NuGetAudit=false -o $target --source https://api.nuget.org/v3/index.json
if($LASTEXITCODE){throw 'Publish failed'}
dotnet publish (Join-Path $source 'mcp/NetworkLedger.Mcp.csproj') -c Release -r win-x64 --self-contained true -p:DebugType=None -p:DebugSymbols=false -o (Join-Path $target 'MCP')
if($LASTEXITCODE){throw 'MCP publish failed'}
Add-ReleaseSignature (Join-Path $target 'MCP/NetworkLedger.Mcp.exe')
Copy-Item -LiteralPath (Join-Path $Root 'Licenses'),(Join-Path $Root 'THIRD-PARTY.txt'),(Join-Path $Root 'START HERE.txt') -Destination $target -Recurse
$runtime=(Get-Content (Join-Path $target 'NetworkLedger.runtimeconfig.json') -Raw|ConvertFrom-Json).runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App'
$cache=if($env:NUGET_PACKAGES){$env:NUGET_PACKAGES}else{Join-Path $HOME '.nuget/packages'}
$licenses=Join-Path $target 'Licenses/.NET'
[void][IO.Directory]::CreateDirectory($licenses)
Copy-Item (Join-Path $cache "microsoft.netcore.app.runtime.win-x64/$($runtime.version)/*.txt") -Destination $licenses
Copy-Item (Join-Path $cache "microsoft.windowsdesktop.app.runtime.win-x64/$($runtime.version)/LICENSE") -Destination (Join-Path $licenses 'WindowsDesktop-LICENSE.txt')
foreach($name in 'NetworkLedger.exe','NetworkLedger.dll','hostfxr.dll','hostpolicy.dll','WinDivert/WinDivert64.sys','coreclr.dll','PresentationFramework.dll','Licenses/.NET/LICENSE.TXT'){
    if(!(Test-Path -LiteralPath (Join-Path $target $name))){throw "Missing $name"}
}
$portable=Join-Path $Output "NetworkLedger-$version-portable-win-x64.zip"
$msi=Join-Path $Output "NetworkLedger-$version-win-x64.msi"
$setup=Join-Path $Output "NetworkLedger-$version-Setup-win-x64.exe"
if((Test-Path $portable) -or (Test-Path $msi) -or (Test-Path $setup)){throw 'Use an empty release output directory.'}
Add-ReleaseSignature (Join-Path $target 'NetworkLedger.dll')
Add-ReleaseSignature (Join-Path $target 'NetworkLedger.exe')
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
  <SetProperty Id="REINSTALLMODE" Value="amus" Before="CostInitialize" Sequence="both" Condition="NOT REINSTALLMODE"/>
  <MajorUpgrade AllowDowngrades="yes" Schedule="afterInstallInitialize"/>
  <MediaTemplate EmbedCab="yes" CompressionLevel="high"/>
  <Icon Id="LedgerIcon" SourceFile="$icon"/>
  <Property Id="ARPPRODUCTICON" Value="LedgerIcon"/>
  <StandardDirectory Id="ProgramFiles64Folder">
   <Directory Id="INSTALLFOLDER" Name="Network Ledger">
    $xml
    <Component Id="StartMenu" Guid="C6CE8558-AD33-4BE4-9430-1421EC04879F">
     <RegistryValue Root="HKLM" Key="Software\DesignKF\NetworkLedger" Name="InstallLocation" Type="string" Value="[INSTALLFOLDER]" KeyPath="yes"/>
     <ServiceControl Id="CollectorSvcCtrl" Name="NetworkLedgerCollector" Stop="both" Remove="uninstall" Wait="yes"/>
     <Shortcut Id="StartLink" Directory="ProgramMenuFolder" Name="Network Ledger" Target="[#LedgerExe]" WorkingDirectory="INSTALLFOLDER" Icon="LedgerIcon">
      <ShortcutProperty Key="System.AppUserModel.ID" Value="DesignKF.NetworkLedger"/>
     </Shortcut>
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
Add-ReleaseSignature $msi

$csc="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if(!(Test-Path -LiteralPath $csc)){throw "Missing .NET Framework compiler at $csc"}
$bootRaw=Join-Path $build 'SetupBootRaw.exe'
& $csc /nologo /target:winexe /platform:x64 /optimize+ `
    "/win32icon:$(Join-Path $source 'app/Ledger.ico')" `
    "/win32manifest:$(Join-Path $source 'setup/setup.manifest')" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll `
    "/out:$bootRaw" (Join-Path $source 'setup/SetupBootstrapper.cs')
if($LASTEXITCODE){throw 'Setup bootstrapper build failed'}
$stubBytes=[IO.File]::ReadAllBytes($bootRaw)
$zipBytes=[IO.File]::ReadAllBytes($portable)
$lenBytes=[BitConverter]::GetBytes([Int64]$zipBytes.Length)
$magicBytes=[Text.Encoding]::ASCII.GetBytes('NLSTP360')
$fs=[IO.File]::Create($setup)
try {
    $fs.Write($stubBytes,0,$stubBytes.Length)
    $fs.Write($zipBytes,0,$zipBytes.Length)
    $fs.Write($lenBytes,0,$lenBytes.Length)
    $fs.Write($magicBytes,0,$magicBytes.Length)
} finally {
    $fs.Dispose()
}
Add-ReleaseSignature $setup
Get-FileHash -LiteralPath $setup,$portable,$msi | ForEach-Object {"$($_.Hash.ToLowerInvariant())  $([IO.Path]::GetFileName($_.Path))"} | Set-Content (Join-Path $Output "NetworkLedger-$version-SHA256.txt") -Encoding ascii
