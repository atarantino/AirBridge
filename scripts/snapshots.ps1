param(
    [string]$Configuration = 'Release',
    [string]$OutputDirectory = '',
    [switch]$NoBuild,
    [ValidateSet('all', 'flyout', 'dashboard', 'settings', 'activity', 'hud')]
    [string[]]$Surface = @('all'),
    [ValidateSet('all', 'Dark', 'Light')]
    [string[]]$Theme = @('all'),
    [ValidateRange(1, 8)][int]$MaxParallel = 4
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$run = New-AirBridgeRun 'snapshots' $OutputDirectory
Add-AirBridgeProvenance $run
if (-not $NoBuild) {
    $build = Invoke-AirBridgeCheck $run 'build' 'dotnet' @('build', (Join-Path $script:AirBridgeRoot 'src\AirBridge.App\AirBridge.App.csproj'), '-c', $Configuration, '--nologo') 180
    if ($build.status -ne 'passed') { Complete-AirBridgeRun $run | Out-Null; exit 1 }
}
$app = Join-Path $script:AirBridgeRoot ("src\AirBridge.App\bin\$Configuration\net9.0-windows10.0.19041.0\AirBridge.App.exe")
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw "App executable not found: $app. Run without -NoBuild." }
$images = Join-Path $run.outputDirectory 'images'
New-Item -ItemType Directory -Path $images -Force | Out-Null
$selectedThemes = if ($Theme -contains 'all') { @('Dark', 'Light') } else { @($Theme | Select-Object -Unique) }
$selectedSurfaces = if ($Surface -contains 'all') { @('flyout', 'dashboard', 'settings', 'activity', 'hud') } else { @($Surface | Select-Object -Unique) }
$specs = New-Object Collections.ArrayList
function Add-SnapshotSpec([string]$Name, [string]$Flag, [string[]]$Options, [string]$TextScale = '100') {
    $path = Join-Path $images ($Name + '.png')
    # Each concurrent render gets its own isolated profile so parallel processes never contend on airbridge.log.
    $profileDir = Join-Path $run.outputDirectory ('profile\' + $Name)
    $specs.Add(@{
        name = $Name
        filePath = $app
        arguments = (@($Flag, $path) + $Options)
        timeoutSeconds = 20
        environment = @{ AIRBRIDGE_DATA_DIR = $profileDir; AIRBRIDGE_RUN_ID = $run.runId; AIRBRIDGE_TEXT_SCALE_PERCENT = $TextScale }
        postCheck = {
            param($check)
            if ($check.status -eq 'passed' -and -not (Test-Path -LiteralPath $path)) {
                $check.status = 'failed'
                $check.error = 'Snapshot command did not create its image.'
            }
        }.GetNewClosure()
    }) | Out-Null
}
foreach ($themeName in $selectedThemes) {
    if ($selectedSurfaces -contains 'flyout') {
        foreach ($scale in @('1', '1.5', '2')) {
            foreach ($text in @('100', '150')) {
                Add-SnapshotSpec "flyout-$themeName-scale$scale-text$text" '--snapshot-flyout' @($themeName, $scale) $text
            }
        }
    }
    if ($selectedSurfaces -contains 'dashboard') {
        Add-SnapshotSpec "snapshot-$themeName" '--snapshot' @($themeName)
    }
    if ($selectedSurfaces -contains 'settings') {
        Add-SnapshotSpec "snapshot-settings-$themeName" '--snapshot-settings' @($themeName)
        foreach ($text in @('100', '150')) {
            Add-SnapshotSpec "settings-updates-$themeName-text$text" '--snapshot-settings' @($themeName, '5') $text
        }
    }
    if ($selectedSurfaces -contains 'activity') {
        Add-SnapshotSpec "snapshot-activity-$themeName" '--snapshot-activity' @($themeName)
    }
    if ($selectedSurfaces -contains 'hud') {
        foreach ($state in @('listening', 'thinking', 'silence', 'response', 'pairing', 'confirmation')) {
            Add-SnapshotSpec "hud-$themeName-$state" '--snapshot-hud' @($themeName, $state)
        }
    }
}
Invoke-AirBridgeCheckBatch $run $specs.ToArray() -MaxParallel $MaxParallel | Out-Null
Add-AirBridgeSkippedCheck $run 'visual-review' 'Image generation is not visual acceptance. Inspect the PNG matrix for clipping, overlap, contrast and text-size behavior.'
Add-AirBridgeSkippedCheck $run 'native-ui-interactions' 'Snapshots do not prove focus, tray placement, mouse/keyboard input, global shortcuts or screen-reader behavior.'
if (-not (Complete-AirBridgeRun $run)) { exit 1 }
