param([string]$Configuration = 'Release', [switch]$Snapshots, [switch]$BrowserQA, [switch]$NativeUI, [string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'common.ps1')
$run = New-AirBridgeRun 'verify' $OutputDirectory
Add-AirBridgeProvenance $run
Invoke-AirBridgeCheck $run 'dotnet-version' 'dotnet' @('--version') 15 | Out-Null
Test-AirBridgeNodeVersion $run | Out-Null
$python = Join-Path $script:AirBridgeRoot '.venv\Scripts\python.exe'
$pythonVersion = Test-AirBridgePythonVersion $run $python
$testDirectory = Join-Path $run.outputDirectory 'test-results'
$solutionBuild = Invoke-AirBridgeCheck $run 'dotnet-build' 'dotnet' @('build', (Join-Path $script:AirBridgeRoot 'AirBridge.sln'), '-c', $Configuration, '--nologo') 180
$diagProject = Join-Path $script:AirBridgeRoot 'tools\AirBridge.Diagnostics\AirBridge.Diagnostics.csproj'
$diagBuild = $null
if ($solutionBuild.status -eq 'passed') {
    $diagBuild = Invoke-AirBridgeCheck $run 'diagnostics-build' 'dotnet' @('build', $diagProject, '-c', $Configuration, '--nologo') 120
    Invoke-AirBridgeCheck $run 'dotnet-tests' 'dotnet' @('test', (Join-Path $script:AirBridgeRoot 'tests\AirBridge.Tests\AirBridge.Tests.csproj'), '-c', $Configuration, '--no-build', '--filter', 'Category!=Hardware', '--logger', 'trx;LogFileName=AirBridge.Tests.trx', '--results-directory', $testDirectory, '--blame-hang-timeout', '90s') 300 | Out-Null
    Invoke-AirBridgeCheck $run 'deterministic-agent-evals' 'dotnet' @('test', (Join-Path $script:AirBridgeRoot 'tests\AirBridge.Evals\AirBridge.Evals.csproj'), '-c', $Configuration, '--no-build', '--logger', 'trx;LogFileName=AirBridge.Evals.trx', '--results-directory', $testDirectory, '--blame-hang-timeout', '90s') 180 | Out-Null
}
else {
    Add-AirBridgeSkippedCheck $run 'diagnostics-build' 'Skipped because dotnet-build failed.'
    Add-AirBridgeSkippedCheck $run 'dotnet-tests' 'Skipped because dotnet-build failed.'
    Add-AirBridgeSkippedCheck $run 'deterministic-agent-evals' 'Skipped because dotnet-build failed.'
}
if ($pythonVersion.status -eq 'passed') {
    Invoke-AirBridgeCheck $run 'python-tests' $python @('-m', 'unittest', 'discover', '-s', (Join-Path $script:AirBridgeRoot 'src\AirBridge.RaopHost'), '-p', 'test_*.py', '-v') 120 | Out-Null
    Invoke-AirBridgeCheck $run 'release-policy-tests' $python @('-m', 'unittest', 'discover', '-s', (Join-Path $script:AirBridgeRoot 'tests'), '-p', 'test_release.py', '-v') 30 | Out-Null
}
else {
    Add-AirBridgeSkippedCheck $run 'python-tests' 'A valid tree-local Python 3.12 interpreter is required.'
    Add-AirBridgeSkippedCheck $run 'release-policy-tests' 'A valid tree-local Python 3.12 interpreter is required.'
}
Invoke-AirBridgeCheck $run 'browser-extension-tests' 'node' @('--test', (Join-Path $script:AirBridgeRoot 'tests\browser-extension.test.js'), (Join-Path $script:AirBridgeRoot 'tests\firefox-extension.test.js')) 120 | Out-Null
if ($pythonVersion.status -eq 'passed') { Test-AirBridgeHostPing $run | Out-Null }
else { Add-AirBridgeSkippedCheck $run 'python-host-ping' 'A valid tree-local Python 3.12 interpreter is required.' }
if ($null -ne $diagBuild -and $diagBuild.status -eq 'passed' -and $pythonVersion.status -eq 'passed') {
    Invoke-AirBridgeCheck $run 'managed-host-ping' 'dotnet' @('run', '--project', $diagProject, '-c', $Configuration, '--no-build', '--', '--ping') 120 | Out-Null
}
else {
    Add-AirBridgeSkippedCheck $run 'managed-host-ping' 'Requires passing diagnostics-build and a tree-local Python 3.12 interpreter.'
}
$shell = Join-Path $PSHOME 'powershell.exe'
if (-not (Test-Path -LiteralPath $shell)) { $shell = Join-Path $PSHOME 'pwsh.exe' }
if ($pythonVersion.status -eq 'passed') {
    Invoke-AirBridgeCheck $run 'tooling-tests' $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'test-tooling.ps1'), '-OutputDirectory', (Join-Path $run.outputDirectory 'tooling')) 30 | Out-Null
}
else { Add-AirBridgeSkippedCheck $run 'tooling-tests' 'A valid tree-local Python 3.12 interpreter is required.' }
if ($solutionBuild.status -eq 'passed') {
    Invoke-AirBridgeCheck $run 'fixture-qa' $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'fixture-qa.ps1'), '-Configuration', $Configuration, '-NoBuild', '-OutputDirectory', (Join-Path $run.outputDirectory 'fixture')) 120 | Out-Null
}
else { Add-AirBridgeSkippedCheck $run 'fixture-qa' 'Skipped because dotnet-build failed.' }
if ($BrowserQA) {
    try { Invoke-AirBridgeCheck $run 'browser-e2e' 'node' (Get-AirBridgeNpmArguments @('run', 'test:e2e')) 180 -Environment @{ AIRBRIDGE_BROWSER_OUTPUT = (Join-Path $run.outputDirectory 'browser') } | Out-Null }
    catch { $run.checks.Add([ordered]@{ name = 'browser-e2e'; status = 'failed'; error = $_.Exception.Message }) | Out-Null }
}
else { Add-AirBridgeSkippedCheck $run 'browser-e2e' 'Run bootstrap.ps1 -BrowserQA, then verify.ps1 -BrowserQA for actual Chromium extension QA.' }
if ($NativeUI) {
    if ($solutionBuild.status -eq 'passed') {
        Invoke-AirBridgeCheck $run 'native-ui' $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'ui-qa.ps1'), '-Configuration', $Configuration, '-NoBuild', '-OutputDirectory', (Join-Path $run.outputDirectory 'native-ui'), '-RequireAvailable') 180 | Out-Null
    }
    else { Add-AirBridgeSkippedCheck $run 'native-ui' 'Skipped because dotnet-build failed.' }
}
else { Add-AirBridgeSkippedCheck $run 'native-ui' 'Run verify.ps1 -NativeUI with WinAppCLI installed for native accessibility/invoke/input assertions.' }
if ($Snapshots) {
    if ($solutionBuild.status -eq 'passed') {
        Invoke-AirBridgeCheck $run 'snapshot-matrix' $shell @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $PSScriptRoot 'snapshots.ps1'), '-Configuration', $Configuration, '-NoBuild', '-OutputDirectory', (Join-Path $run.outputDirectory 'snapshots')) 180 | Out-Null
    }
    else { Add-AirBridgeSkippedCheck $run 'snapshot-matrix' 'Skipped because dotnet-build failed.' }
}
else { Add-AirBridgeSkippedCheck $run 'snapshot-matrix' 'Run verify.ps1 -Snapshots for the optional visual matrix.' }
Add-AirBridgeSkippedCheck $run 'windows-audio' 'Requires explicit AIRBRIDGE_RUN_HARDWARE_TESTS=1 and a working Windows audio device.'
Add-AirBridgeSkippedCheck $run 'receiver-and-acoustic' 'Requires reserved receivers, selected microphone and explicit hardware opt-in; software checks do not prove audible output.'
Add-AirBridgeSkippedCheck $run 'live-model' 'Paid model evals are separate, explicit runs outside the solution.'
Add-AirBridgeSkippedCheck $run 'install-upgrade-uninstall' 'Requires a disposable Windows VM and packaged artifacts.'
if (-not (Complete-AirBridgeRun $run)) { exit 1 }
