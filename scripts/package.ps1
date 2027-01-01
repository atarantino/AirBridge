param([string]$Configuration = 'Release', [switch]$SkipTests, [string]$OutputDirectory = '', [string]$ReleaseVersion = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$run = New-AirBridgeRun 'package' $OutputDirectory
Add-AirBridgeProvenance $run
$python = Join-Path $script:AirBridgeRoot '.venv\Scripts\python.exe'
$publish = Join-Path $script:AirBridgeRoot 'artifacts\publish'
$raopPublish = Join-Path $publish 'RaopHost'
$installer = Join-Path $script:AirBridgeRoot 'artifacts\AirBridge-Setup.exe'
$toolManifest = Join-Path $script:AirBridgeRoot '.config\dotnet-tools.json'
$previousReleaseVersion = $env:AIRBRIDGE_RELEASE_VERSION

function Invoke-PackageCheck([string]$Name, [string]$FilePath, [string[]]$Arguments, [int]$TimeoutSeconds = 240) {
    $check = Invoke-AirBridgeCheck $run $Name $FilePath $Arguments $TimeoutSeconds
    if ($check.status -ne 'passed') { throw "$Name failed. Inspect $($run.outputDirectory)." }
}

try {
    # One version for the application, MSI and bootstrapper, so real upgrades advance together.
    $versionProperties = [xml]([IO.File]::ReadAllText((Join-Path $script:AirBridgeRoot 'Directory.Build.props')))
    $productVersion = [string]@($versionProperties.Project.PropertyGroup.Version)[0]
    if ($ReleaseVersion) { $productVersion = $ReleaseVersion }
    if ($productVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Directory.Build.props must define a three-part release Version.' }
    $parsedVersion = [Version]$productVersion
    if ($parsedVersion.Major -gt 255 -or $parsedVersion.Minor -gt 255 -or $parsedVersion.Build -gt 65535) { throw 'Release Version exceeds Windows Installer limits.' }
    # All child builds/tests use the planned version without modifying the checkout.
    $env:AIRBRIDGE_RELEASE_VERSION = $productVersion
    $versionDefine = 'ProductVersion=' + $productVersion
    $run.productVersion = $productVersion
    $wixVersion = (ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($toolManifest))).tools.wix.version
    $wixExtension = 'WixToolset.BootstrapperApplications.wixext/' + $wixVersion
    $shell = Join-Path $PSHOME 'powershell.exe'
    if (-not (Test-Path -LiteralPath $shell)) { $shell = Join-Path $PSHOME 'pwsh.exe' }
    Invoke-PackageCheck 'bootstrap' $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'bootstrap.ps1'), '-OutputDirectory', (Join-Path $run.outputDirectory 'bootstrap')) 360
    if (-not $SkipTests) {
        Invoke-PackageCheck 'verify' $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'verify.ps1'), '-Configuration', $Configuration, '-OutputDirectory', (Join-Path $run.outputDirectory 'verify')) 900
    }
    else { Add-AirBridgeSkippedCheck $run 'verify' 'Explicit -SkipTests bypass; this package has not passed the release gate.' }
    Invoke-PackageCheck 'packaging-dependencies' $python @('-m', 'pip', 'install', '--disable-pip-version-check', 'pyinstaller==6.16.0')
    if (Test-Path -LiteralPath $publish) {
        $resolvedPublish = (Resolve-Path -LiteralPath $publish).ProviderPath
        if ($resolvedPublish -ne [IO.Path]::GetFullPath((Join-Path $script:AirBridgeRoot 'artifacts\publish'))) { throw "Refusing to clean unexpected directory: $resolvedPublish" }
        Remove-Item -LiteralPath $resolvedPublish -Recurse -Force
    }
    Invoke-PackageCheck 'dotnet-publish' 'dotnet' @('publish', (Join-Path $script:AirBridgeRoot 'src\AirBridge.App\AirBridge.App.csproj'), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:PublishReadyToRun=true', '-o', $publish)
    $appVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $publish 'AirBridge.App.exe')).ProductVersion.Split('+')[0]
    if ($appVersion -ne $productVersion) { throw "Published app version $appVersion differs from planned version $productVersion." }
    $run.checks.Add([ordered]@{ name = 'packaged-app-version'; status = 'passed'; productVersion = $appVersion }) | Out-Null
    New-Item -ItemType Directory -Force -Path $raopPublish | Out-Null
    # One-directory, not --onefile: a one-file host unpacks its whole ~50 MB
    # bundle to %TEMP% on every launch, which made it ~1.5 s slower to answer
    # its first command and ~0.4 s slower to exit.
    $raopDist = Join-Path $script:AirBridgeRoot 'artifacts\pyinstaller-dist'
    if (Test-Path -LiteralPath $raopDist) { Remove-Item -LiteralPath $raopDist -Recurse -Force }
    Invoke-PackageCheck 'raop-publish' $python @('-m', 'PyInstaller', '--noconfirm', '--clean', '--onedir', '--name', 'AirBridge.RaopHost', '--collect-all', 'pyatv', '--collect-all', 'miniaudio', '--distpath', $raopDist, '--workpath', (Join-Path $script:AirBridgeRoot 'artifacts\pyinstaller-work'), '--specpath', (Join-Path $script:AirBridgeRoot 'artifacts'), (Join-Path $script:AirBridgeRoot 'src\AirBridge.RaopHost\host.py')) 360
    # The executable and its _internal runtime sit beside the bundled host sources.
    Get-ChildItem -LiteralPath (Join-Path $raopDist 'AirBridge.RaopHost') | Move-Item -Destination $raopPublish
    $ping = Test-AirBridgeHostPing $run (Join-Path $raopPublish 'AirBridge.RaopHost.exe') 'packaged-host-ping'
    if ($ping.status -ne 'passed') { throw 'Packaged RAOP host failed its protocol handshake.' }
    Invoke-PackageCheck 'wix-restore' 'dotnet' @('tool', 'restore', '--tool-manifest', $toolManifest)
    Invoke-PackageCheck 'wix-extension' 'dotnet' @('wix', 'extension', 'add', $wixExtension)
    $sourceDefine = 'SourceRoot=' + $script:AirBridgeRoot
    Invoke-PackageCheck 'msi-build' 'dotnet' @('wix', 'build', (Join-Path $script:AirBridgeRoot 'installer\wix\Package.wxs'), '-d', $sourceDefine, '-d', $versionDefine, '-arch', 'x64', '-out', (Join-Path $script:AirBridgeRoot 'artifacts\AirBridge.msi'))
    Invoke-PackageCheck 'installer-build' 'dotnet' @('wix', 'build', (Join-Path $script:AirBridgeRoot 'installer\wix\Bundle.wxs'), '-d', $sourceDefine, '-d', $versionDefine, '-arch', 'x64', '-ext', $wixExtension, '-out', $installer)
    $run.artifacts = @((Join-Path $script:AirBridgeRoot 'artifacts\AirBridge.msi'), $installer, $publish)
    $run.artifactHashes = @()
    foreach ($artifact in @((Join-Path $script:AirBridgeRoot 'artifacts\AirBridge.msi'), $installer, (Join-Path $raopPublish 'AirBridge.RaopHost.exe'))) {
        $run.artifactHashes += [ordered]@{ path = $artifact; bytes = (Get-Item -LiteralPath $artifact).Length; sha256 = (Get-FileHash -LiteralPath $artifact -Algorithm SHA256).Hash.ToLowerInvariant() }
    }
    Add-AirBridgeSkippedCheck $run 'install-upgrade-uninstall' 'Build and host ping do not prove installation; run on a disposable Windows VM.'
    Write-Host "Installer: $installer"
}
catch { $run.checks.Add([ordered]@{ name = 'package'; status = 'failed'; error = $_.Exception.Message }) | Out-Null }
finally { $env:AIRBRIDGE_RELEASE_VERSION = $previousReleaseVersion }
if (-not (Complete-AirBridgeRun $run)) { exit 1 }
