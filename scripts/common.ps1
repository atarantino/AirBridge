# Shared PowerShell 5.1-compatible development helpers. Dot-source this file.
Set-StrictMode -Version 2.0
$script:AirBridgeRoot = [IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))

function Get-AirBridgeHash([string]$Value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { return ([BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)))).Replace('-', '').ToLowerInvariant() }
    finally { $sha.Dispose() }
}

function Get-AirBridgeProfile {
    return Join-Path $script:AirBridgeRoot ('artifacts\profiles\' + (Get-AirBridgeHash $script:AirBridgeRoot.ToLowerInvariant()).Substring(0, 12))
}

function New-AirBridgeRun([string]$Kind, [string]$OutputDirectory = '') {
    $id = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
    if (-not $OutputDirectory) { $OutputDirectory = Join-Path $script:AirBridgeRoot ('artifacts\qa\' + $Kind + '-' + $id) }
    $directory = [IO.Path]::GetFullPath($OutputDirectory)
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
    return [ordered]@{ schemaVersion = 1; kind = $Kind; runId = $id; startedUtc = [DateTime]::UtcNow.ToString('o'); repository = $script:AirBridgeRoot; outputDirectory = $directory; profile = (Join-Path $directory 'profile'); commit = $null; dirty = $null; diffSha256 = $null; checks = New-Object Collections.ArrayList }
}

function ConvertTo-AirBridgeArgument([string]$Value) {
    # CommandLineToArgvW escaping, including trailing backslashes before a quote.
    if ($Value -ne '' -and $Value -notmatch '[\s"]') { return $Value }
    $escaped = [regex]::Replace($Value, '(\\*)"', '$1$1\"')
    $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
    return '"' + $escaped + '"'
}

function New-AirBridgeProcess([string]$FilePath, [string[]]$Arguments = @(), [string]$WorkingDirectory = $script:AirBridgeRoot, [hashtable]$Environment = @{}) {
    $command = Get-Command $FilePath -ErrorAction Stop
    $info = New-Object Diagnostics.ProcessStartInfo
    $info.FileName = $command.Source
    $info.Arguments = (($Arguments | ForEach-Object { ConvertTo-AirBridgeArgument $_ }) -join ' ')
    $info.WorkingDirectory = $WorkingDirectory
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    # Do not inherit the parent console code page: nested PowerShell can default
    # to OEM 437, corrupting UTF-8 Git diffs and their provenance hashes.
    $info.StandardOutputEncoding = [Text.UTF8Encoding]::new($false)
    $info.StandardErrorEncoding = [Text.UTF8Encoding]::new($false)
    $hasInputEncoding = $null -ne $info.GetType().GetProperty('StandardInputEncoding')
    if ($hasInputEncoding) { $info.StandardInputEncoding = [Text.UTF8Encoding]::new($false) }
    # The default verification tiers must never inherit paid API/hardware opt-ins.
    $info.EnvironmentVariables.Remove('OPENAI_API_KEY')
    $info.EnvironmentVariables.Remove('AIRBRIDGE_RUN_HARDWARE_TESTS')
    $info.EnvironmentVariables.Remove('AIRBRIDGE_MODEL_EVALS')
    $info.EnvironmentVariables['AIRBRIDGE_DATA_DIR'] = Get-AirBridgeProfile
    $info.EnvironmentVariables['PYTHONUTF8'] = '1'
    $info.EnvironmentVariables['PYTHONIOENCODING'] = 'utf-8'
    foreach ($key in $Environment.Keys) { $info.EnvironmentVariables[$key] = [string]$Environment[$key] }
    $process = New-Object Diagnostics.Process
    $process.StartInfo = $info
    try {
        if ($hasInputEncoding) {
            if (-not $process.Start()) { throw "Could not start $FilePath" }
        }
        else {
            # Framework creates an autoflushing stdin writer during Start and
            # has no per-process encoding setting. Normalize only this
            # synchronous startup; restore the caller's encoding on every exit.
            $previousInputEncoding = [Console]::InputEncoding
            try {
                [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
                if (-not $process.Start()) { throw "Could not start $FilePath" }
            }
            finally { [Console]::InputEncoding = $previousInputEncoding }
        }
    }
    catch { $process.Dispose(); throw }
    return $process
}

function Stop-AirBridgeOwnedProcess($Process) {
    if ($Process.HasExited) { return }
    # PID came from our Process.Start, never from a process-name search.
    $killer = New-Object Diagnostics.ProcessStartInfo
    $killer.FileName = Join-Path $env:SystemRoot 'System32\taskkill.exe'
    $killer.Arguments = '/PID ' + $Process.Id + ' /T /F'
    $killer.UseShellExecute = $false
    $killer.CreateNoWindow = $true
    $killer.RedirectStandardOutput = $true
    $killer.RedirectStandardError = $true
    $killProcess = [Diagnostics.Process]::Start($killer)
    try { $killProcess.StandardOutput.ReadToEnd() | Out-Null; $killProcess.StandardError.ReadToEnd() | Out-Null; $killProcess.WaitForExit(5000) | Out-Null }
    finally { $killProcess.Dispose() }
    if (-not $Process.WaitForExit(5000)) { throw "Owned process $($Process.Id) did not terminate." }
}

function Invoke-AirBridgeCheck($Run, [string]$Name, [string]$FilePath, [string[]]$Arguments = @(), [int]$TimeoutSeconds = 180, [string]$WorkingDirectory = $script:AirBridgeRoot, [hashtable]$Environment = @{}, [string]$StandardInput = '', [switch]$Quiet) {
    $stdoutPath = Join-Path $Run.outputDirectory ($Name + '.stdout.log')
    $stderrPath = Join-Path $Run.outputDirectory ($Name + '.stderr.log')
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $check = [ordered]@{ name = $Name; status = 'failed'; executable = $FilePath; arguments = $Arguments; exitCode = $null; timedOut = $false; durationMs = 0; stdout = $stdoutPath; stderr = $stderrPath; error = $null }
    $process = $null
    try {
        $childEnvironment = @{ AIRBRIDGE_DATA_DIR = $Run.profile; AIRBRIDGE_RUN_ID = $Run.runId; AIRBRIDGE_BUILD_COMMIT = $Run.commit }
        foreach ($key in $Environment.Keys) { $childEnvironment[$key] = $Environment[$key] }
        $process = New-AirBridgeProcess -FilePath $FilePath -Arguments $Arguments -WorkingDirectory $WorkingDirectory -Environment $childEnvironment
        $check.executable = $process.StartInfo.FileName
        $outTask = $process.StandardOutput.ReadToEndAsync()
        $errTask = $process.StandardError.ReadToEndAsync()
        # .NET Framework's redirected StreamWriter can emit the console UTF-8
        # preamble. JSON-lines peers require BOM-free UTF-8 regardless of shell.
        $inputStream = $process.StandardInput.BaseStream
        if ($StandardInput) {
            $inputBytes = [Text.UTF8Encoding]::new($false).GetBytes($StandardInput + "`n")
            $inputStream.Write($inputBytes, 0, $inputBytes.Length)
            $inputStream.Flush()
        }
        # Closing the StreamWriter can append its preamble even when unused.
        $inputStream.Close()
        if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
            $check.timedOut = $true
            $check.error = "Exceeded deadline of $TimeoutSeconds seconds."
            Stop-AirBridgeOwnedProcess $process
        }
        $check.exitCode = $process.ExitCode
        [IO.File]::WriteAllText($stdoutPath, $outTask.GetAwaiter().GetResult())
        [IO.File]::WriteAllText($stderrPath, $errTask.GetAwaiter().GetResult())
        if (-not $check.timedOut -and $check.exitCode -eq 0) { $check.status = 'passed' }
        elseif (-not $check.error) { $check.error = "Native command exited with $($check.exitCode)." }
    }
    catch { $check.error = $_.Exception.Message; if ($process -and -not $process.HasExited) { Stop-AirBridgeOwnedProcess $process } }
    finally { if ($process) { $process.Dispose() }; $watch.Stop(); $check.durationMs = $watch.ElapsedMilliseconds }
    $Run.checks.Add($check) | Out-Null
    if (-not $Quiet) { Write-Host ("{0}: {1} ({2} ms)" -f $Name, $check.status, $check.durationMs) }
    return $check
}

function Invoke-AirBridgeCheckBatch($Run, [object[]]$Specs, [int]$MaxParallel = 4, [switch]$Quiet) {
    if ($null -eq $Specs -or $Specs.Count -eq 0) { return @() }
    if ($MaxParallel -lt 1) { $MaxParallel = 1 }
    $results = New-Object object[] $Specs.Count
    $active = New-Object Collections.ArrayList
    $nextIndex = 0
    try {
        while ($nextIndex -lt $Specs.Count -or $active.Count -gt 0) {
            while ($nextIndex -lt $Specs.Count -and $active.Count -lt $MaxParallel) {
                $index = $nextIndex++
                $spec = $Specs[$index]
                $name = [string]$spec.name
                $filePath = [string]$spec.filePath
                $arguments = if ($spec.ContainsKey('arguments') -and $null -ne $spec.arguments) { [string[]]$spec.arguments } else { @() }
                $timeoutSeconds = if ($spec.ContainsKey('timeoutSeconds') -and $spec.timeoutSeconds) { [int]$spec.timeoutSeconds } else { 180 }
                $workingDirectory = if ($spec.ContainsKey('workingDirectory') -and $spec.workingDirectory) { [string]$spec.workingDirectory } else { $script:AirBridgeRoot }
                $environment = if ($spec.ContainsKey('environment') -and $null -ne $spec.environment) { $spec.environment } else { @{} }
                $stdoutPath = Join-Path $Run.outputDirectory ($name + '.stdout.log')
                $stderrPath = Join-Path $Run.outputDirectory ($name + '.stderr.log')
                $check = [ordered]@{ name = $name; status = 'failed'; executable = $filePath; arguments = $arguments; exitCode = $null; timedOut = $false; durationMs = 0; stdout = $stdoutPath; stderr = $stderrPath; error = $null }
                $watch = [Diagnostics.Stopwatch]::StartNew()
                $process = $null
                try {
                    $childEnvironment = @{ AIRBRIDGE_DATA_DIR = $Run.profile; AIRBRIDGE_RUN_ID = $Run.runId; AIRBRIDGE_BUILD_COMMIT = $Run.commit }
                    foreach ($key in $environment.Keys) { $childEnvironment[$key] = $environment[$key] }
                    $process = New-AirBridgeProcess -FilePath $filePath -Arguments $arguments -WorkingDirectory $workingDirectory -Environment $childEnvironment
                    $check.executable = $process.StartInfo.FileName
                    $outTask = $process.StandardOutput.ReadToEndAsync()
                    $errTask = $process.StandardError.ReadToEndAsync()
                    $inputStream = $process.StandardInput.BaseStream
                    if ($spec.ContainsKey('standardInput') -and $spec.standardInput) {
                        $inputBytes = [Text.UTF8Encoding]::new($false).GetBytes(([string]$spec.standardInput) + "`n")
                        $inputStream.Write($inputBytes, 0, $inputBytes.Length)
                        $inputStream.Flush()
                    }
                    $inputStream.Close()
                    $active.Add([pscustomobject]@{
                        index = $index; spec = $spec; check = $check; process = $process;
                        outTask = $outTask; errTask = $errTask; watch = $watch;
                        timeoutSeconds = $timeoutSeconds; deadlineMs = $timeoutSeconds * 1000
                    }) | Out-Null
                }
                catch {
                    $check.error = $_.Exception.Message
                    if ($process) {
                        if (-not $process.HasExited) { Stop-AirBridgeOwnedProcess $process }
                        $process.Dispose()
                    }
                    $watch.Stop()
                    $check.durationMs = $watch.ElapsedMilliseconds
                    $results[$index] = $check
                }
            }
            $completedAny = $false
            for ($slotIndex = $active.Count - 1; $slotIndex -ge 0; $slotIndex--) {
                $slot = $active[$slotIndex]
                $timedOut = -not $slot.process.HasExited -and $slot.watch.ElapsedMilliseconds -ge $slot.deadlineMs
                if (-not $slot.process.HasExited -and -not $timedOut) { continue }
                $completedAny = $true
                try {
                    if ($timedOut) {
                        $slot.check.timedOut = $true
                        $slot.check.error = "Exceeded deadline of $($slot.timeoutSeconds) seconds."
                        Stop-AirBridgeOwnedProcess $slot.process
                    }
                    else {
                        $slot.process.WaitForExit()
                    }
                    $slot.check.exitCode = $slot.process.ExitCode
                    [IO.File]::WriteAllText($slot.check.stdout, $slot.outTask.GetAwaiter().GetResult())
                    [IO.File]::WriteAllText($slot.check.stderr, $slot.errTask.GetAwaiter().GetResult())
                    if (-not $slot.check.timedOut -and $slot.check.exitCode -eq 0) { $slot.check.status = 'passed' }
                    elseif (-not $slot.check.error) { $slot.check.error = "Native command exited with $($slot.check.exitCode)." }
                    if ($slot.spec.ContainsKey('postCheck') -and $null -ne $slot.spec.postCheck) {
                        & $slot.spec.postCheck $slot.check
                    }
                }
                catch {
                    $slot.check.status = 'failed'
                    $slot.check.error = $_.Exception.Message
                    if (-not $slot.process.HasExited) { Stop-AirBridgeOwnedProcess $slot.process }
                }
                finally {
                    $slot.process.Dispose()
                    $slot.watch.Stop()
                    $slot.check.durationMs = $slot.watch.ElapsedMilliseconds
                    $results[$slot.index] = $slot.check
                    $active.RemoveAt($slotIndex)
                }
            }
            if (-not $completedAny -and $active.Count -gt 0) { Start-Sleep -Milliseconds 25 }
        }
    }
    finally {
        foreach ($slot in @($active)) {
            try { if (-not $slot.process.HasExited) { Stop-AirBridgeOwnedProcess $slot.process } } catch { }
            try { $slot.process.Dispose() } catch { }
        }
    }
    foreach ($check in $results) {
        if ($null -eq $check) { continue }
        $Run.checks.Add($check) | Out-Null
        if (-not $Quiet) { Write-Host ("{0}: {1} ({2} ms)" -f $check.name, $check.status, $check.durationMs) }
    }
    return $results
}

function Add-AirBridgeSkippedCheck($Run, [string]$Name, [string]$Reason) {
    $Run.checks.Add([ordered]@{ name = $Name; status = 'skipped'; reason = $Reason }) | Out-Null
}

function Add-AirBridgeProvenance($Run) {
    $gitHead = Invoke-AirBridgeCheck $Run 'git-head' 'git' @('rev-parse', 'HEAD') 10
    if ($gitHead.status -eq 'passed') { $Run.commit = ([IO.File]::ReadAllText($gitHead.stdout)).Trim() }
    $gitStatus = Invoke-AirBridgeCheck $Run 'git-status' 'git' @('status', '--porcelain=v1') 10
    $gitDiff = Invoke-AirBridgeCheck $Run 'git-diff' 'git' @('diff', '--binary', 'HEAD') 10
    $untracked = Invoke-AirBridgeCheck $Run 'git-untracked' 'git' @('ls-files', '--others', '--exclude-standard', '-z') 10
    if ($gitStatus.status -eq 'passed') { $Run.dirty = -not [string]::IsNullOrWhiteSpace([IO.File]::ReadAllText($gitStatus.stdout)) }
    $Run.untrackedFiles = @()
    if ($untracked.status -eq 'passed') {
        foreach ($relative in ([IO.File]::ReadAllText($untracked.stdout)).Split([char]0)) {
            if (-not $relative) { continue }
            $file = [IO.Path]::GetFullPath((Join-Path $script:AirBridgeRoot $relative))
            if (-not $file.StartsWith($script:AirBridgeRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Git returned an untracked path outside the checkout.' }
            if (Test-Path -LiteralPath $file -PathType Leaf) {
                $Run.untrackedFiles += [ordered]@{ path = $relative; sha256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() }
            }
        }
    }
    if ($gitDiff.status -eq 'passed') {
        $diff = [IO.File]::ReadAllText($gitDiff.stdout)
        $Run.trackedDiffSha256 = Get-AirBridgeHash $diff
        $Run.diffSha256 = Get-AirBridgeHash ($diff + "`n" + ($Run.untrackedFiles | ConvertTo-Json -Depth 5 -Compress))
    }
    $Run.os = [Environment]::OSVersion.VersionString
    $Run.powerShell = $PSVersionTable.PSVersion.ToString()
}

function Complete-AirBridgeRun($Run) {
    $Run.completedUtc = [DateTime]::UtcNow.ToString('o')
    $failed = @($Run.checks | Where-Object { $_.status -eq 'failed' })
    $Run.status = if ($failed.Count -gt 0) { 'failed' } else { 'passed' }
    $path = Join-Path $Run.outputDirectory 'report.json'
    [IO.File]::WriteAllText($path, ($Run | ConvertTo-Json -Depth 20))
    Write-AirBridgeRunSummary $Run
    Write-Host "Report: $path"
    return $failed.Count -eq 0
}

function Write-AirBridgeRunSummary($Run) {
    # Checks can be re-graded after their progress line was printed, so the
    # summary is the authoritative console view of the report.
    $notable = @($Run.checks | Where-Object { $_['status'] -eq 'failed' -or $_['status'] -eq 'warning' })
    foreach ($check in $notable) {
        $message = if ($check['error']) { $check['error'] } else { $check['reason'] }
        Write-Host ("{0}: {1} - {2}" -f $check['status'].ToUpperInvariant(), $check['name'], $message)
        if ($check['status'] -ne 'failed') { continue }
        foreach ($stream in @('stderr', 'stdout')) {
            $log = $check[$stream]
            if (-not $log -or -not (Test-Path -LiteralPath $log)) { continue }
            $tail = @([IO.File]::ReadAllLines($log) | Where-Object { $_.Trim() } | Select-Object -Last 5)
            if ($tail.Count -eq 0) { continue }
            Write-Host "  $stream ($log):"
            foreach ($line in $tail) { Write-Host "    $line" }
            break
        }
    }
    $counts = @('passed', 'warning', 'failed', 'skipped') | ForEach-Object { $status = $_; "$(@($Run.checks | Where-Object { $_['status'] -eq $status }).Count) $status" }
    Write-Host ("Result: {0} ({1})" -f $Run.status.ToUpperInvariant(), ($counts -join ', '))
}

function Test-AirBridgeNodeVersion($Run) {
    # CI pins .node-version exactly. Locally, a different minor/patch of the
    # same major is a recorded warning so global version switching is not
    # needed; a different major still fails.
    $check = Invoke-AirBridgeCheck $Run 'node-version' 'node' @('--version') 15 -Quiet
    if ($check.status -eq 'passed') {
        $expected = ([IO.File]::ReadAllText((Join-Path $script:AirBridgeRoot '.node-version'))).Trim()
        $actual = ([IO.File]::ReadAllText($check.stdout)).Trim().TrimStart('v')
        $check.expected = $expected
        if ($actual -ne $expected) {
            $sameMajor = $actual.Split('.')[0] -eq $expected.Split('.')[0]
            $check.status = if ($sameMajor) { 'warning' } else { 'failed' }
            $check.error = "Node $actual differs from .node-version $expected (CI uses $expected)."
        }
    }
    Write-Host ("node-version: {0} ({1} ms)" -f $check.status, $check.durationMs)
    return $check
}

function Test-AirBridgePythonVersion($Run, [string]$Python) {
    $check = Invoke-AirBridgeCheck $Run 'python-version' $Python @('-c', 'import sys; print(sys.version); sys.exit(0 if sys.version_info[:2] == (3, 12) else 1)') 15 -Quiet
    if ($check.status -ne 'passed') {
        $found = if ($check.exitCode -eq 1 -and (Test-Path -LiteralPath $check.stdout)) { ([IO.File]::ReadAllText($check.stdout)).Trim().Split(' ')[0] } else { 'missing or unusable' }
        $check.error = "Checkout .venv must be Python 3.12 (found: $found). Run scripts\bootstrap.ps1 -RecreateVenv, which uses 'py -3.12'."
    }
    Write-Host ("python-version: {0} ({1} ms)" -f $check.status, $check.durationMs)
    return $check
}

function Test-AirBridgeHostPing($Run, [string]$Executable = '', [string]$Name = 'python-host-ping') {
    $arguments = @()
    if (-not $Executable) { $Executable = Join-Path $script:AirBridgeRoot '.venv\Scripts\python.exe'; $arguments = @('-u', (Join-Path $script:AirBridgeRoot 'src\AirBridge.RaopHost\host.py')) }
    $check = Invoke-AirBridgeCheck $Run $Name $Executable $arguments 30 -StandardInput '{"request_id":"agent-ping","command":"ping"}'
    if ($check.status -eq 'passed') {
        try {
            $lines = @([IO.File]::ReadAllLines($check.stdout) | Where-Object { $_.Trim() })
            if ($lines.Count -ne 1) { throw "Expected exactly one host response, got $($lines.Count)." }
            $response = $lines[0] | ConvertFrom-Json
            if ($response.request_id -ne 'agent-ping' -or $response.ok -ne $true -or $response.result.ok -ne $true) { throw 'Host ping response did not match the protocol contract.' }
            $check.response = $response
        }
        catch { $check.status = 'failed'; $check.error = $_.Exception.Message }
    }
    return $check
}

function Get-AirBridgeNpmArguments([string[]]$Arguments) {
    # Run npm's JavaScript entrypoint directly, avoiding cmd.exe shell quoting.
    $npm = Get-Command npm.cmd -ErrorAction Stop
    $cli = Join-Path (Split-Path -Parent $npm.Source) 'node_modules\npm\bin\npm-cli.js'
    if (-not (Test-Path -LiteralPath $cli)) { throw "Cannot locate npm-cli.js next to $($npm.Source). Use the standard Node installation selected by .node-version." }
    return @($cli) + $Arguments
}
