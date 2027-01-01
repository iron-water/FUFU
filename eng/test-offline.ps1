<#
Runs the FUFU monorepo's executable offline regression suites (FuFuCode + Jiii .NET + script suites) without live model probes.
Runs on Windows and Linux; requires .NET 11 and Git.
Reads non-.NET script suites from eng/test-map.psd1 (single source of truth).
Examples: pwsh eng/test-offline.ps1
          pwsh eng/test-offline.ps1 -NoBuild -Suite FuFuCode.Fumo.Tests
          pwsh eng/test-offline.ps1 -NoBuild -Suite Jiii.Core.Tests
          pwsh eng/test-offline.ps1 -Configuration Debug -MaxParallel 1
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [string[]]$Suite = @(),
    [switch]$NoBuild,
    [ValidateRange(1, 3600)][int]$TimeoutSeconds = 600,
    [ValidateRange(0, 16)][int]$MaxParallel = 0,
    [ValidateRange(0, 16)][int]$InnerParallel = 0,
    [ValidateRange(0, 16)][int]$BuildParallel = 0,
    [string]$OutputDirectory = '',
    [string]$ArtifactsPath = ''
)

$ErrorActionPreference = 'Stop'
$Suite = @($Suite | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$isCi = [string]::Equals($env:CI, 'true', [StringComparison]::OrdinalIgnoreCase)
if ([string]::IsNullOrWhiteSpace($ArtifactsPath) -and ![string]::IsNullOrWhiteSpace($env:FUFU_ARTIFACTS_PATH)) {
    $ArtifactsPath = $env:FUFU_ARTIFACTS_PATH
}

function Resolve-DotnetRoot {
    param([string]$RepoRoot, [string]$FallbackCsproj)
    $candidates = [System.Collections.Generic.List[string]]::new()
    $portable = Join-Path $RepoRoot '.dotnet'
    if (Test-Path -LiteralPath $portable -PathType Container) { $candidates.Add($portable) }
    if (![string]::IsNullOrWhiteSpace($env:DOTNET_ROOT)) { $candidates.Add($env:DOTNET_ROOT) }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd -and $cmd.Source) {
        $resolvedSource = $cmd.Source
        try {
            $item = Get-Item -LiteralPath $resolvedSource -ErrorAction SilentlyContinue
            if ($item -and $item.LinkTarget) {
                $target = $item.ResolveLinkTarget($true)
                if ($target) { $resolvedSource = $target.FullName }
            }
        } catch {}
        $cmdDir = Split-Path -Parent $resolvedSource
        if ($cmdDir) { $candidates.Add($cmdDir) }
    }
    foreach ($cand in $candidates) {
        $trimmed = $cand.TrimEnd('\', '/')
        if ($trimmed -and (Test-Path -Path (Join-Path $trimmed 'shared/Microsoft.NETCore.App/11.*') -PathType Container)) {
            return $trimmed
        }
    }
    $msRoot = & dotnet msbuild $FallbackCsproj -nologo -getProperty:NetCoreRoot
    if ($LASTEXITCODE -ne 0 -or !$msRoot -or !(Test-Path -LiteralPath $msRoot.Trim() -PathType Container)) {
        throw 'Cannot locate the selected .NET SDK.'
    }
    return $msRoot.Trim()
}
function Get-SafeFixtureBaseDir {
    $sysTemp = [IO.Path]::GetTempPath()
    $winDir = $env:SystemRoot
    if ($IsWindows -and $winDir -and $sysTemp.StartsWith($winDir.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        $localAppData = [Environment]::GetFolderPath('LocalApplicationData')
        if (![string]::IsNullOrWhiteSpace($localAppData)) {
            $candidate = Join-Path $localAppData 'Temp'
            try {
                [void][IO.Directory]::CreateDirectory($candidate)
                return $candidate
            } catch {}
        }
    }
    return $sysTemp
}

if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('tmp/offline-tests-' + [guid]::NewGuid().ToString('N'))
}
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$fixtures = [IO.Directory]::CreateDirectory((Join-Path (Get-SafeFixtureBaseDir) ('fufu-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$fullArtifactsPath = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { '' }

function Test-ScriptToolReady([string]$ToolName) {
    $cmd = Get-Command $ToolName -ErrorAction SilentlyContinue
    if (!$cmd) {
        return [pscustomobject]@{ Ready = $false; Source = ''; Reason = "$ToolName not installed on PATH." }
    }
    try {
        $psi = [Diagnostics.ProcessStartInfo]::new($cmd.Source)
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $psi.ArgumentList.Add('--version')
        $proc = [Diagnostics.Process]::Start($psi)
        try {
            if (!$proc.WaitForExit(5000)) {
                try { $proc.Kill($true) } catch {}
                return [pscustomobject]@{ Ready = $false; Source = $cmd.Source; Reason = "$ToolName --version timed out." }
            }
            if ($proc.ExitCode -ne 0) {
                return [pscustomobject]@{ Ready = $false; Source = $cmd.Source; Reason = "$ToolName --version exited $($proc.ExitCode)." }
            }
            return [pscustomobject]@{ Ready = $true; Source = $cmd.Source; Reason = '' }
        } finally {
            $proc.Dispose()
        }
    } catch {
        return [pscustomobject]@{ Ready = $false; Source = $cmd.Source; Reason = "$ToolName launcher unusable ($($_.Exception.Message))." }
    }
}

try {
    # Coordinated concurrency budget: outer suites * inner test workers stay within CPU budget
    # to prevent thread oversubscription flakes on 2-4 vCPU CI runners while keeping dev boxes fast.
    $cpu = [Math]::Max(1, [Environment]::ProcessorCount)
    if ($MaxParallel -le 0) {
        $MaxParallel = if ($cpu -le 3) { 1 } elseif ($cpu -le 6) { 2 } else { [Math]::Min(4, [int][Math]::Floor($cpu / 2)) }
    }
    if ($InnerParallel -le 0) {
        $InnerParallel = [Math]::Clamp([int][Math]::Ceiling($cpu / [double]$MaxParallel), 1, 6)
    }
    if ($BuildParallel -le 0) {
        $BuildParallel = if ($isCi) { [Math]::Clamp($cpu, 1, 4) } else { [Math]::Clamp([int][Math]::Floor($cpu * 0.75), 1, 16) }
    }
    Write-Host "Offline regression plan: config=$Configuration, cpu=$cpu, build-m=$BuildParallel, outer=$MaxParallel, inner=$InnerParallel"

    # Discover executable offline test suites from Fufu.slnx:
    #   - FuFuCode custom console suites: apps/FuFuCode/tests/*/*.csproj
    #   - Jiii xUnit suites:          apps/Jiii/tests/*.Tests/*.csproj
    $solutionPath = Join-Path $root 'Fufu.slnx'
    if (!(Test-Path -LiteralPath $solutionPath -PathType Leaf)) { throw "Solution file not found: $solutionPath" }
    try { [xml]$solution = Get-Content -LiteralPath $solutionPath -Raw } catch { throw "Cannot parse ${solutionPath}: $($_.Exception.Message)" }
    $suiteEntries = @($solution.SelectNodes('/Solution//Project') |
        ForEach-Object { $_.GetAttribute('Path').Replace('\', '/') } |
        ForEach-Object {
            if ($_ -match '(^|/)apps/FuFuCode/tests/[^/]+/[^/]+\.csproj$') {
                [pscustomobject]@{ Path = (Join-Path $root $_); Runner = 'console' }
            } elseif ($_ -match '(^|/)apps/(?:Jiii|Amadeus)/tests/[^/]+\.Tests/[^/]+\.csproj$') {
                [pscustomobject]@{ Path = (Join-Path $root $_); Runner = 'xunit' }
            }
        } | Where-Object { $_ -ne $null })
    if ($suiteEntries.Count -eq 0) { throw "No test projects found in $solutionPath." }
    $known = @($suiteEntries | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Path) })
    foreach ($name in $Suite) {
        if ($name -notin $known) { throw "Not an offline suite: $name (known: $($known -join ', '))" }
    }

    if (!$NoBuild) {
        $buildSw = [Diagnostics.Stopwatch]::StartNew()
        $buildArgs = if ($fullArtifactsPath) { @('--artifacts-path', $fullArtifactsPath) } else { @() }
        & dotnet build $solutionPath -c $Configuration --nologo "-m:$BuildParallel" @buildArgs *> (Join-Path $output 'build.log')
        if ($LASTEXITCODE -ne 0) {
            Write-Host "Build failed in $([math]::Round($buildSw.Elapsed.TotalSeconds, 1))s; tail of $output/build.log:" -ForegroundColor Red
            Get-Content -LiteralPath (Join-Path $output 'build.log') -Tail 40 | ForEach-Object { Write-Host "  $_" }
            throw "Build failed; see $output/build.log"
        }
        Write-Host ("Solution build ({0}, -m:{1}) : Passed ({2}s)" -f $Configuration, $BuildParallel, [math]::Round($buildSw.Elapsed.TotalSeconds, 2))
    }

    # A global.json SDK path is not used by a standalone apphost or by fixtures built outside the repo.
    $dotnetRoot = Resolve-DotnetRoot -RepoRoot $root -FallbackCsproj (Join-Path $root 'apps/FuFuCode/src/FuFuCode.Cli/FuFuCode.Cli.csproj')
    $dotnetExe = (Get-Command dotnet -ErrorAction Stop).Source
    $arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()
    $hostExeName = "FumoHost$(if ($IsWindows) { '.exe' })"
    $hostExePath = if ($fullArtifactsPath) {
        Join-Path $fullArtifactsPath "bin/FuFuCode.Daemon/$($Configuration.ToLowerInvariant())/$hostExeName"
    } else {
        Join-Path $root "apps/FuFuCode/src/FuFuCode.Daemon/bin/$Configuration/net11.0/$hostExeName"
    }

    $testMap = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'test-map.psd1')
    $testProjectMeta = if ($testMap.ContainsKey('TestProjects')) { $testMap.TestProjects } else { @{} }
    $jobs = [System.Collections.Generic.List[object]]::new()
    $results = [System.Collections.Generic.List[object]]::new()

    foreach ($se in $suiteEntries) {
        $project = $se.Path
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        if ($Suite.Count -gt 0 -and $name -notin $Suite) { continue }
        $meta = if ($testProjectMeta.ContainsKey($name)) { $testProjectMeta[$name] } else { @{} }
        $suitePriority = if ($meta.ContainsKey('Priority')) { [int]$meta.Priority } else { 9 }
        [xml]$definition = Get-Content -LiteralPath $project -Raw
        $assembly = @($definition.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
        if (!$assembly) { $assembly = $name }
        $tfm = @($definition.Project.PropertyGroup.TargetFramework | Where-Object { $_ }) | Select-Object -First 1
        if (!$tfm -or $tfm -match '\$\(') { $tfm = 'net11.0' }

        if ($se.Runner -eq 'xunit') {
            $binary = if ($fullArtifactsPath) {
                Join-Path $fullArtifactsPath "bin/$name/$($Configuration.ToLowerInvariant())/$assembly.dll"
            } else {
                Join-Path (Split-Path $project -Parent) "bin/$Configuration/$tfm/$assembly.dll"
            }
            $xArgs = @('vstest', $binary, '--nologo')
            $jobs.Add([pscustomobject]@{
                Suite = $name; Slug = $name; Exe = $dotnetExe; ProbeBinary = $binary; Args = $xArgs
                WorkDir = $root; IsDotNet = $true; ForceColor = $false; NeedsHostExe = $false; Priority = $suitePriority
            })
        } else {
            $exe = if ($fullArtifactsPath) {
                Join-Path $fullArtifactsPath "bin/$name/$($Configuration.ToLowerInvariant())/$assembly$(if ($IsWindows) { '.exe' })"
            } else {
                Join-Path (Split-Path $project -Parent) "bin/$Configuration/$tfm/$assembly$(if ($IsWindows) { '.exe' })"
            }
            $extraArgs = if ($meta.ContainsKey('AllArgs')) { @($meta.AllArgs) } elseif ($name -eq 'FuFuCode.Fumo.Tests') { @('--all') } else { @() }
            $forceColor = if ($meta.ContainsKey('ForceColor')) { [bool]$meta.ForceColor } else { $name -eq 'FuFuCode.Fui.Tests' }
            $hasWorkspace = if ($meta.ContainsKey('HasWorkspace')) { [bool]$meta.HasWorkspace } else { $name -eq 'FuFuCode.Host.Tests' }
            $jobs.Add([pscustomobject]@{
                Suite = $name; Slug = $name; Exe = $exe; ProbeBinary = $exe; Args = $extraArgs; WorkDir = $root; IsDotNet = $true
                ForceColor = $forceColor; NeedsHostExe = $true; Priority = $suitePriority
            })
            # Isolate the real Git, checkpoint and crash-recovery fixtures on every platform.
            if ($hasWorkspace) {
                $jobs.Add([pscustomobject]@{
                    Suite = "$name (--workspace)"; Slug = "$name.Workspace"
                    Exe = $exe; ProbeBinary = $exe; Args = @('--workspace'); WorkDir = $root; IsDotNet = $true
                    ForceColor = $false; NeedsHostExe = $false; Priority = [Math]::Max(1, $suitePriority - 3)
                })
            }
        }
    }

    if ($Suite.Count -eq 0) {
        foreach ($entry in @($testMap.ScriptSuites)) {
            $probe = Join-Path $root $entry.Probe
            if (!(Test-Path -LiteralPath $probe)) { continue }
            $toolState = Test-ScriptToolReady -ToolName $entry.Tool
            if (!$toolState.Ready) {
                if ($isCi) {
                    $results.Add([pscustomobject]@{ Suite = $entry.Name; Status = 'Failed'; ExitCode = $null; Seconds = 0; Log = ''; Reason = $toolState.Reason; SkippedChecks = @() })
                    Write-Host "$($entry.Name) : Failed ($($toolState.Reason))" -ForegroundColor Red
                } else {
                    $results.Add([pscustomobject]@{ Suite = $entry.Name; Status = 'Skipped'; ExitCode = $null; Seconds = 0; Reason = $toolState.Reason })
                    Write-Host "$($entry.Name) : Skipped ($($toolState.Reason))" -ForegroundColor Yellow
                }
                continue
            }
            $workDir = if ($entry.WorkDir -eq '.') { $root } else { Join-Path $root $entry.WorkDir }
            $jobs.Add([pscustomobject]@{
                Suite = $entry.Name; Slug = $entry.Name; Exe = $toolState.Source; ProbeBinary = $toolState.Source; Args = @($entry.Args); WorkDir = $workDir
                IsDotNet = $false; ForceColor = $false; NeedsHostExe = $false; Priority = 9
            })
        }
    }

    $resultsPath = Join-Path $output 'results.json'
    $wallClock = [Diagnostics.Stopwatch]::StartNew()
    if (!('FuFuCodeOfflinePipeCapture' -as [type])) {
        Add-Type -TypeDefinition @'
using System.Diagnostics;
using System.Text;

public sealed class FuFuCodeOfflinePipeCapture
{
    private readonly StringBuilder _buffer = new();

    public void Attach(Process process)
    {
        process.OutputDataReceived += (_, e) => { if (e.Data != null) { lock (_buffer) _buffer.AppendLine(e.Data); } };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (_buffer) _buffer.AppendLine(e.Data); } };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
    }

    public string Drain()
    {
        lock (_buffer) return _buffer.ToString();
    }
}
'@
    }
    # Match the short fixture paths in test.ps1. Logs and reports retain the full suite name.
    for ($i = 0; $i -lt $jobs.Count; $i++) {
        $jobs[$i] | Add-Member -NotePropertyName FixturePath -NotePropertyValue (Join-Path $fixtures "j$i")
    }
    $queue = [System.Collections.Generic.Queue[object]]::new()
    foreach ($job in ($jobs | Sort-Object Priority, Suite)) {
        $queue.Enqueue($job)
    }
    $active = [System.Collections.Generic.List[object]]::new()

    function Start-OfflineJob([object]$job) {
        $log = Join-Path $output "$($job.Slug).log"
        $fixtureRoot = [IO.Directory]::CreateDirectory($job.FixturePath).FullName
        $fixtureTmp = [IO.Directory]::CreateDirectory((Join-Path $fixtureRoot '_tmp')).FullName
        if ($job.IsDotNet -and !(Test-Path -LiteralPath $job.ProbeBinary)) {
            [IO.File]::WriteAllText($log, "Missing test binary: $($job.ProbeBinary); build before using -NoBuild.`n")
            $results.Add([pscustomobject]@{
                Suite = $job.Suite; Status = 'Failed'; ExitCode = $null; Seconds = 0
                Log = $log; FixtureRoot = $fixtureRoot; SkippedChecks = @()
            })
            Write-Host "$($job.Suite) : Failed (missing binary)"
            return $null
        }
        try {
            $start = [Diagnostics.ProcessStartInfo]::new($job.Exe)
            $start.WorkingDirectory = $job.WorkDir
            $start.UseShellExecute = $false
            $start.CreateNoWindow = $true
            $start.RedirectStandardInput = $job.IsDotNet
            $start.RedirectStandardOutput = $true
            $start.RedirectStandardError = $true
            foreach ($arg in $job.Args) { $start.ArgumentList.Add($arg) }
            if ($job.IsDotNet) {
                $start.Environment['DOTNET_ROOT'] = $dotnetRoot
                $start.Environment["DOTNET_ROOT_$arch"] = $dotnetRoot
                $start.Environment['PATH'] = $dotnetRoot + [IO.Path]::PathSeparator + $env:PATH
                $start.Environment['TEMP'] = $fixtureTmp
                $start.Environment['TMP'] = $fixtureTmp
                if (!$IsWindows) { $start.Environment['TMPDIR'] = $fixtureTmp }
                if ($job.ForceColor) {
                    # These rendering fixtures exercise color terminals even when the CI runner is a dumb pipe.
                    $start.Environment.Remove('NO_COLOR') | Out-Null
                    $start.Environment['TERM'] = 'xterm-256color'
                }
                $start.Environment['FUFUCODE_DATA_ROOT'] = Join-Path $output "data/$($job.Slug)"
                $start.Environment['FUFUCODE_TEST_ROOT'] = $fixtureRoot
                $start.Environment['FUFUCODE_GIT_TEST_ROOT'] = $fixtureRoot
                $start.Environment['FUFUCODE_SKIP_UI_GROUP'] = '1'
                $start.Environment['FUFUCODE_TEST_PARALLEL'] = [string]$InnerParallel
                if ($job.NeedsHostExe -and (Test-Path -LiteralPath $hostExePath -PathType Leaf)) {
                    $start.Environment['FUFUCODE_HOST_EXE'] = $hostExePath
                }
                foreach ($key in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY')) {
                    $start.Environment.Remove($key) | Out-Null
                }
            }
            $capture = [FuFuCodeOfflinePipeCapture]::new()
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $process = [Diagnostics.Process]::Start($start)
            $capture.Attach($process)
            if ($job.IsDotNet) { $process.StandardInput.Close() }
            return [pscustomobject]@{
                Job = $job; Log = $log; FixtureRoot = $fixtureRoot; Timer = $timer
                Process = $process; Capture = $capture
            }
        } catch {
            $_ | Out-String | Set-Content -LiteralPath $log
            $results.Add([pscustomobject]@{
                Suite = $job.Suite; Status = 'Failed'; ExitCode = $null; Seconds = 0
                Log = $log; FixtureRoot = $fixtureRoot; SkippedChecks = @()
            })
            Write-Host "$($job.Suite) : Failed (start error)"
            return $null
        }
    }

    function Get-FailureExcerpt([string]$LogPath) {
        if ([string]::IsNullOrWhiteSpace($LogPath) -or !(Test-Path -LiteralPath $LogPath -PathType Leaf)) { return @() }
        $lines = Get-Content -LiteralPath $LogPath
        $hits = [System.Collections.Generic.List[string]]::new()
        for ($k = 0; $k -lt $lines.Count; $k++) {
            if ($lines[$k] -match '^(FAIL |\[FAIL\]|CASE .*: FAIL|TOTAL FAILED:|Failed!|\s*Failed\s+\S|Error Message:)') {
                $end = [Math]::Min($lines.Count - 1, $k + 5)
                for ($j = $k; $j -le $end; $j++) {
                    $hits.Add($lines[$j])
                    if ($hits.Count -ge 25) { return @($hits) }
                }
            }
        }
        if ($hits.Count -eq 0 -and $lines.Count -gt 0) {
            return @($lines | Select-Object -Last 20)
        }
        return @($hits)
    }

    while ($queue.Count -gt 0 -or $active.Count -gt 0) {
        while ($queue.Count -gt 0 -and $active.Count -lt $MaxParallel) {
            $launched = Start-OfflineJob $queue.Dequeue()
            if ($launched) { $active.Add($launched) }
        }
        if ($active.Count -eq 0) { break }
        Start-Sleep -Milliseconds 150
        for ($i = $active.Count - 1; $i -ge 0; $i--) {
            $entry = $active[$i]
            $timedOut = !$entry.Process.HasExited -and ($entry.Timer.Elapsed.TotalSeconds -ge $TimeoutSeconds)
            if (!$entry.Process.HasExited -and !$timedOut) { continue }
            $status = 'Failed'
            $exitCode = $null
            try {
                if ($timedOut) {
                    $entry.Process.Kill($true)
                    $entry.Process.WaitForExit()
                    $status = 'TimedOut'
                } else {
                    $entry.Process.WaitForExit(1000) | Out-Null
                }
                try { $entry.Process.CancelOutputRead() } catch {}
                try { $entry.Process.CancelErrorRead() } catch {}
                $exitCode = $entry.Process.ExitCode
                [IO.File]::WriteAllText($entry.Log, $entry.Capture.Drain())
                if (!$timedOut -and $exitCode -eq 0) { $status = 'Passed' }
            } catch {
                $_ | Out-String | Add-Content -LiteralPath $entry.Log
            } finally {
                $entry.Process.Dispose()
            }
            $elapsed = [math]::Round($entry.Timer.Elapsed.TotalSeconds, 2)
            $results.Add([pscustomobject]@{
                Suite = $entry.Job.Suite; Status = $status; ExitCode = $exitCode
                Seconds = $elapsed; Log = $entry.Log; FixtureRoot = $entry.FixtureRoot
                SkippedChecks = @(Select-String -LiteralPath $entry.Log -Pattern '^\s*SKIP' | ForEach-Object { $_.Line })
            })
            Write-Host "$($entry.Job.Suite) : $status (exit $exitCode, ${elapsed}s)"
            ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content $resultsPath
            $active.RemoveAt($i)
        }
    }

    $totalWall = [math]::Round($wallClock.Elapsed.TotalSeconds, 2)
    ConvertTo-Json -InputObject @($results.ToArray()) -Depth 5 | Set-Content $resultsPath
    $results | Group-Object Status | Format-Table Name, Count
    Write-Host ("Total wall time: {0}s" -f $totalWall)
    Write-Host "Evidence: $output"

    $failedEntries = @($results | Where-Object { $_.Status -in @('Failed', 'TimedOut') })
    if ($failedEntries.Count -gt 0) {
        Write-Host "`n=== Failure Summary ===" -ForegroundColor Red
        foreach ($f in $failedEntries) {
            Write-Host "--- $($f.Suite) ($($f.Status), exit $($f.ExitCode), $($f.Seconds)s) ---" -ForegroundColor Red
            if ($f.Reason) { Write-Host "  $($f.Reason)" }
            foreach ($line in (Get-FailureExcerpt $f.Log)) { Write-Host "  $line" }
        }
    }

    $slowest = @($results | Where-Object { $_.Seconds -gt 0 } | Sort-Object Seconds -Descending | Select-Object -First 8)
    if ($slowest.Count -gt 0) {
        Write-Host "`n=== Slowest Suites ===" -ForegroundColor Cyan
        foreach ($s in $slowest) { Write-Host ("  {0,7:N2}s  [{1}] {2}" -f $s.Seconds, $s.Status, $s.Suite) }
    }

    if (![string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
        $md = [System.Collections.Generic.List[string]]::new()
        $md.Add("### Offline Regression Suites ($Configuration, cpu=$cpu, outer=$MaxParallel x inner=$InnerParallel)")
        $md.Add('')
        $md.Add('| Suite | Status | Seconds | Exit |')
        $md.Add('| --- | --- | ---: | ---: |')
        foreach ($r in ($results | Sort-Object Seconds -Descending)) {
            $md.Add("| ``$($r.Suite)`` | $($r.Status) | $($r.Seconds) | $($r.ExitCode) |")
        }
        $md.Add('')
        $md.Add("**Total wall time**: ${totalWall}s")
        if ($failedEntries.Count -gt 0) {
            $md.Add('')
            $md.Add('#### Failures')
            foreach ($f in $failedEntries) {
                $md.Add("<details><summary><code>$($f.Suite)</code> ($($f.Status))</summary>")
                $md.Add('')
                $md.Add('```text')
                foreach ($line in (Get-FailureExcerpt $f.Log)) { $md.Add($line) }
                $md.Add('```')
                $md.Add('</details>')
            }
        }
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($md -join "`n") -Encoding utf8
    }

    if ($failedEntries.Count -gt 0) { exit 1 }
} finally {
    try { Remove-Item -LiteralPath $fixtures -Recurse -Force -ErrorAction SilentlyContinue } catch {}
}
