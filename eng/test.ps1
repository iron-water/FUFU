<#
Default Test-Impact-Analysis (TIA) runner for the FUFU monorepo (FuFuCode + Jiii .NET + scripts).
  T0 (default): changed files -> minimal fast targeted cases (parallel incremental build + parallel execution)
  T1 (-Impact): changed files -> broader impacted & cross-product cases (escalates core contracts to T2)
  T2 (-Full):   full offline regression via eng/test-offline.ps1 (target <= 60s -NoBuild)
Docs-only changes run eng/check-docs.ps1 with 0 .NET builds or tests.
Examples:
  pwsh eng/test.ps1
  pwsh eng/test.ps1 -Impact -Files apps/FuFuCode/src/FuFuCode.Daemon/Labmem/TeamHooks.cs
  pwsh eng/test.ps1 -Full -NoBuild -ArtifactsPath tmp/artifacts-my-session
  pwsh eng/test.ps1 -Suite FuFuCode.Fumo.Tests -Case elevation,permission-locks
  pwsh eng/test.ps1 -Suite Jiii.Core.Tests
  pwsh eng/test.ps1 -List
#>
param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Impact,
    [switch]$Full,
    [switch]$NoBuild,
    [string[]]$Files = @(),
    [string[]]$Suite = @(),
    [string[]]$Case = @(),
    [ValidateSet('', 'fast', 'heavy')][string]$Tag = '',
    [ValidateRange(0, 16)][int]$Parallel = 0,
    [string]$ArtifactsPath = '',
    [string]$OutputDirectory = '',
    [switch]$List,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$Files = @($Files | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Suite = @($Suite | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$Case = @($Case | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$appRoot = Join-Path $root 'apps/FuFuCode'
$appSrcRoot = Join-Path $appRoot 'src'
$map = Import-PowerShellDataFile -Path (Join-Path $PSScriptRoot 'test-map.psd1')
$wallClock = [Diagnostics.Stopwatch]::StartNew()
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

function ConvertTo-GlobRegex([string]$glob) {
    $norm = $glob.Replace('\', '/')
    $sb = [System.Text.StringBuilder]::new('^')
    for ($i = 0; $i -lt $norm.Length; $i++) {
        $c = $norm[$i]
        if ($c -eq '*') {
            if ($i + 1 -lt $norm.Length -and $norm[$i + 1] -eq '*') {
                $i++
                if ($i + 1 -lt $norm.Length -and $norm[$i + 1] -eq '/') {
                    $i++
                    [void]$sb.Append('(?:.*/)?')
                } else {
                    [void]$sb.Append('.*')
                }
            } else {
                [void]$sb.Append('[^/]*')
            }
        } elseif ($c -eq '?') {
            [void]$sb.Append('[^/]')
        } else {
            [void]$sb.Append([regex]::Escape($c))
        }
    }
    [void]$sb.Append('$')
    return [regex]::new($sb.ToString(), [Text.RegularExpressions.RegexOptions]::IgnoreCase)
}

function ConvertTo-RepoRelativePath([string]$path) {
    # 只剥掉前导 './'：TrimStart('./') 会把 '.github/...' 的首字符也吃掉。
    $norm = $path.Replace('\', '/').Trim()
    while ($norm.StartsWith('./')) { $norm = $norm.Substring(2) }
    return $norm
}

function Test-AnyGlob([string]$path, [string[]]$globs) {
    foreach ($g in $globs) {
        if ((ConvertTo-GlobRegex $g).IsMatch($path)) { return $true }
    }
    return $false
}

function Get-ChangedFiles {
    $set = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    Push-Location $root
    try {
        foreach ($line in (& git diff --name-only HEAD 2>$null)) {
            if ($line) { [void]$set.Add($line.Replace('\', '/').Trim()) }
        }
        foreach ($line in (& git ls-files --others --exclude-standard 2>$null)) {
            if ($line) { [void]$set.Add($line.Replace('\', '/').Trim()) }
        }
    } finally {
        Pop-Location
    }
    return @($set | Sort-Object)
}

function Get-SuiteSpec([string]$projectName) {
    if ($map.TestProjects -and $map.TestProjects.Contains($projectName)) {
        $entry = $map.TestProjects[$projectName]
        return [pscustomobject]@{
            Name         = $projectName
            ProjectPath  = Join-Path $root ($entry.Path -replace '/', [IO.Path]::DirectorySeparatorChar)
            RelPath      = $entry.Path
            Runner       = if ($entry.Runner) { [string]$entry.Runner } else { 'console' }
            ForceColor   = [bool]$entry.ForceColor
            HasWorkspace = [bool]$entry.HasWorkspace
        }
    }
    $fallback = Join-Path $appRoot "tests/$projectName/$projectName.csproj"
    if (Test-Path -LiteralPath $fallback -PathType Leaf) {
        return [pscustomobject]@{
            Name         = $projectName
            ProjectPath  = $fallback
            RelPath      = "apps/FuFuCode/tests/$projectName/$projectName.csproj"
            Runner       = 'console'
            ForceColor   = ($projectName -eq 'FuFuCode.Fui.Tests')
            HasWorkspace = ($projectName -eq 'FuFuCode.Host.Tests')
        }
    }
    throw "Unknown test suite: $projectName"
}

function Get-ProjectMetadata([string]$projPath) {
    [xml]$def = Get-Content -LiteralPath $projPath -Raw
    $assembly = @($def.Project.PropertyGroup.AssemblyName | Where-Object { $_ }) | Select-Object -First 1
    if (!$assembly) { $assembly = [IO.Path]::GetFileNameWithoutExtension($projPath) }
    $tfm = @($def.Project.PropertyGroup.TargetFramework | Where-Object { $_ }) | Select-Object -First 1
    if (!$tfm -or $tfm -match '\$\(') { $tfm = 'net11.0' }
    return [pscustomobject]@{ Assembly = $assembly; Tfm = $tfm }
}

function Get-SuiteExe([object]$spec) {
    $meta = Get-ProjectMetadata $spec.ProjectPath
    $ext = if ($spec.Runner -eq 'xunit') { '.dll' } elseif ($IsWindows) { '.exe' } else { '' }
    if ($ArtifactsPath) {
        return Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/$($spec.Name)/$($Configuration.ToLowerInvariant())/$($meta.Assembly)$ext"
    }
    return Join-Path (Split-Path $spec.ProjectPath -Parent) "bin/$Configuration/$($meta.Tfm)/$($meta.Assembly)$ext"
}

function Get-HostExe {
    $name = "FumoHost$(if ($IsWindows) { '.exe' })"
    if ($ArtifactsPath) {
        return Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/FuFuCode.Daemon/$($Configuration.ToLowerInvariant())/$name"
    }
    return Join-Path $appSrcRoot "FuFuCode.Daemon/bin/$Configuration/net11.0/$name"
}

function Test-NeedsRestore([string]$projectPath, [string[]]$changed) {
    foreach ($f in $changed) {
        if ($f -like '*.csproj' -or $f -eq 'Directory.Packages.props' -or $f -eq 'Directory.Build.props' -or $f -eq 'Directory.Build.targets' -or $f -eq 'build/FuFuCode.props' -or $f -eq 'global.json') {
            return $true
        }
    }
    $projName = [IO.Path]::GetFileNameWithoutExtension($projectPath)
    $assets = if ($ArtifactsPath) {
        Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "obj/$projName/project.assets.json"
    } else {
        Join-Path (Split-Path $projectPath -Parent) 'obj/project.assets.json'
    }
    return !(Test-Path -LiteralPath $assets -PathType Leaf)
}

function Test-ScriptToolReady([string]$ToolName) {
    $cmd = Get-Command $ToolName -ErrorAction SilentlyContinue
    if (!$cmd) {
        return [pscustomobject]@{ Ready = $false; Source = ''; Reason = "$ToolName not installed on PATH" }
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
                return [pscustomobject]@{ Ready = $false; Source = $cmd.Source; Reason = "$ToolName --version timed out" }
            }
            if ($proc.ExitCode -ne 0) {
                return [pscustomobject]@{ Ready = $false; Source = $cmd.Source; Reason = "$ToolName --version exited $($proc.ExitCode)" }
            }
            return [pscustomobject]@{ Ready = $true; Source = $cmd.Source; Reason = '' }
        } finally {
            $proc.Dispose()
        }
    } catch {
        return [pscustomobject]@{ Ready = $false; Source = $cmd.Source; Reason = "$ToolName launcher unusable ($($_.Exception.Message))" }
    }
}

function Invoke-FullSuite([string]$reason) {
    Write-Host "Tier: T2 (Full) — $reason"
    $argsList = @(
        '-NoProfile', '-File', (Join-Path $PSScriptRoot 'test-offline.ps1'),
        '-Configuration', $Configuration,
        '-MaxParallel', $(if ($Parallel -gt 0) { $Parallel } else { 6 })
    )
    if ($NoBuild) { $argsList += '-NoBuild' }
    if ($ArtifactsPath) { $argsList += @('-ArtifactsPath', $ArtifactsPath) }
    if ($OutputDirectory) { $argsList += @('-OutputDirectory', $OutputDirectory) }
    if ($DryRun) {
        Write-Host ("DRYRUN: pwsh " + ($argsList -join ' '))
        exit 0
    }
    & pwsh @argsList
    exit $LASTEXITCODE
}

if ($List) {
    $allSuites = if ($map.TestProjects) { @($map.TestProjects.Keys) } else { @('FuFuCode.Fumo.Tests', 'FuFuCode.Host.Tests', 'FuFuCode.Fui.Tests', 'FuFuCode.App.Tests', 'FuFuCode.Extensions.Tests') }
    $targets = if ($Suite.Count -gt 0) { $Suite } else { $allSuites }
    foreach ($s in $targets) {
        $spec = Get-SuiteSpec $s
        $exe = Get-SuiteExe $spec
        if (!(Test-Path -LiteralPath $exe)) {
            Write-Host "=== $s ($($spec.Runner), not built: $exe) ==="
            continue
        }
        Write-Host "=== $s ($($spec.Runner)) ==="
        if ($spec.Runner -eq 'xunit') {
            & dotnet vstest $exe --nologo --ListTests
        } else {
            & $exe --list
        }
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    exit 0
}

if ($Full) {
    Invoke-FullSuite 'explicit -Full requested'
}

$planSuites = [ordered]@{}
$planScripts = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$runWorkspace = $false
$changed = @()

function Ensure-SuitePlan([string]$project) {
    if (!$planSuites.Contains($project)) {
        $planSuites[$project] = [ordered]@{
            Cases = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            Tags = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
            RunAll = $false
        }
    }
    return $planSuites[$project]
}

if ($Suite.Count -gt 0) {
    foreach ($s in $Suite) {
        $null = Get-SuiteSpec $s
        $p = Ensure-SuitePlan $s
        if ($Case.Count -gt 0) {
            foreach ($c in $Case) { [void]$p.Cases.Add($c) }
        }
        if ($Tag) {
            [void]$p.Tags.Add($Tag)
        }
        if ($Case.Count -eq 0 -and !$Tag) {
            $p.RunAll = $true
        }
    }
} else {
    $changed = if ($Files.Count -gt 0) {
        @($Files | ForEach-Object { ConvertTo-RepoRelativePath $_ } | Where-Object { $_ } | Sort-Object -Unique)
    } else {
        Get-ChangedFiles
    }
    if ($changed.Count -eq 0) {
        Write-Host 'No changed files detected. Running docs check + smoke (use -Full for T2 or -Files <path> to target).'
        $p = Ensure-SuitePlan 'FuFuCode.Fumo.Tests'
        [void]$p.Cases.Add('contracts')
    } else {
        $nonDocs = @($changed | Where-Object { !(Test-AnyGlob $_ $map.DocsOnlyGlobs) })
        if ($nonDocs.Count -eq 0) {
            Write-Host ("Tier: T0 (Docs-only) — {0} file(s); 0 .NET tests scheduled." -f $changed.Count)
            if ($DryRun) { Write-Host 'DRYRUN: pwsh -NoProfile -File eng/check-docs.ps1'; exit 0 }
            & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-docs.ps1')
            $code = $LASTEXITCODE
            Write-Host ("Total wall time: {0}s" -f [math]::Round($wallClock.Elapsed.TotalSeconds, 2))
            exit $code
        }

        $globalHit = @($nonDocs | Where-Object { Test-AnyGlob $_ $map.GlobalEscalationGlobs })
        if ($globalHit.Count -gt 0 -and $Impact) {
            Invoke-FullSuite ("global build/config change: " + ($globalHit -join ', '))
        }
        if ($globalHit.Count -gt 0) {
            Write-Host ("Note: global change ({0}); T0 runs minimal contract smoke (pass -Impact or -Full to escalate)." -f ($globalHit -join ', '))
            $p = Ensure-SuitePlan 'FuFuCode.Fumo.Tests'
            foreach ($c in @('kernel', 'microkernel', 'contracts')) { [void]$p.Cases.Add($c) }
        }

        $unmatched = [System.Collections.Generic.List[string]]::new()
        foreach ($file in $nonDocs) {
            $matched = $false
            foreach ($rule in $map.Rules) {
                if (!(Test-AnyGlob $file $rule.Globs)) { continue }
                $matched = $true
                if ($Impact -and $rule.EscalateToFull) {
                    Invoke-FullSuite ("rule '$($rule.Name)' escalated on $file")
                }
                if ($rule.Scripts) {
                    foreach ($sc in $rule.Scripts) { [void]$planScripts.Add($sc) }
                }
                if ($rule.Suites) {
                    foreach ($entry in $rule.Suites) {
                        if ($entry.Tier -eq 'impact' -and !$Impact) { continue }
                        $p = Ensure-SuitePlan $entry.Project
                        $selectedCases = if ($Impact -and $entry.ImpactCases) { $entry.ImpactCases } elseif ($entry.FastCases) { $entry.FastCases } else { @() }
                        $selectedTags = if ($Impact -and $entry.ImpactTags) { $entry.ImpactTags } elseif ($entry.FastTags) { $entry.FastTags } else { @() }
                        if ($Impact -and $entry.Workspace) { $runWorkspace = $true }
                        foreach ($c in $selectedCases) { [void]$p.Cases.Add($c) }
                        foreach ($t in $selectedTags) { [void]$p.Tags.Add($t) }
                        if ($selectedCases.Count -eq 0 -and $selectedTags.Count -eq 0) { $p.RunAll = $true }
                    }
                }
                break
            }
            if (!$matched -and !(Test-AnyGlob $file $map.GlobalEscalationGlobs)) {
                $unmatched.Add($file)
            }
        }
        if ($unmatched.Count -gt 0) {
            if ($Impact) {
                Invoke-FullSuite ("unmapped file(s): " + ($unmatched -join ', '))
            }
            Write-Host ("Note: unmapped file(s) ({0}); T0 runs minimal kernel smoke (pass -Impact to run T2)." -f ($unmatched -join ', '))
            $p = Ensure-SuitePlan 'FuFuCode.Fumo.Tests'
            foreach ($c in @('contracts', 'kernel')) { [void]$p.Cases.Add($c) }
        }
        if ($Tag) {
            foreach ($k in @($planSuites.Keys)) {
                $planSuites[$k].Tags.Clear()
                [void]$planSuites[$k].Tags.Add($Tag)
                $planSuites[$k].RunAll = $false
            }
        }
        if ($Case.Count -gt 0) {
            foreach ($k in @($planSuites.Keys)) {
                $planSuites[$k].Cases.Clear()
                foreach ($c in $Case) { [void]$planSuites[$k].Cases.Add($c) }
                $planSuites[$k].RunAll = $false
            }
        }
    }
}

$tierLabel = if ($Impact) { 'T1 (Impact)' } else { 'T0 (Fast)' }
Write-Host ("Tier: $tierLabel — {0} suite(s), {1} script(s){2}" -f $planSuites.Count, $planScripts.Count, $(if ($runWorkspace) { ' + workspace' } else { '' }))
foreach ($k in $planSuites.Keys) {
    $entry = $planSuites[$k]
    $spec = Get-SuiteSpec $k
    $desc = if ($entry.RunAll) { 'all' } else {
        $parts = @()
        if ($entry.Cases.Count -gt 0) { $parts += 'cases=[' + (($entry.Cases | Sort-Object) -join ',') + ']' }
        if ($entry.Tags.Count -gt 0) { $parts += 'tags=[' + (($entry.Tags | Sort-Object) -join ',') + ']' }
        $parts -join ' '
    }
    $runnerTag = if ($spec.Runner -ne 'console') { " ($($spec.Runner))" } else { '' }
    Write-Host "  - $k$runnerTag : $desc"
}
foreach ($sc in ($planScripts | Sort-Object)) { Write-Host "  - script:$sc" }
if ($DryRun) { exit 0 }

$dotnetRoot = Resolve-DotnetRoot -RepoRoot $root -FallbackCsproj (Join-Path $appSrcRoot 'FuFuCode.Cli/FuFuCode.Cli.csproj')
$dotnetExe = (Get-Command dotnet -ErrorAction Stop).Source
$arch = [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString().ToUpperInvariant()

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
    $OutputDirectory = Join-Path $root ('tmp/tia-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
}
$output = [IO.Directory]::CreateDirectory([IO.Path]::GetFullPath($OutputDirectory)).FullName
$fixtures = [IO.Directory]::CreateDirectory((Join-Path (Get-SafeFixtureBaseDir) ('fufu-tia-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$failed = [System.Collections.Generic.List[string]]::new()
$cpu = [Math]::Max(1, [Environment]::ProcessorCount)
$fullArtifactsPath = if ($ArtifactsPath) { [IO.Path]::GetFullPath($ArtifactsPath) } else { '' }

try {
    # Parallel incremental build across targeted suites in a single MSBuild invocation.
    if (!$NoBuild -and $planSuites.Count -gt 0) {
        $buildSw = [Diagnostics.Stopwatch]::StartNew()
        $buildPar = if ($isCi) { [Math]::Clamp($cpu, 1, 4) } else { [Math]::Clamp([int][Math]::Floor($cpu * 0.75), 1, 16) }
        $targetSpecs = @($planSuites.Keys | ForEach-Object { Get-SuiteSpec $_ })
        if ($targetSpecs.Count -eq 1) {
            $spec = $targetSpecs[0]
            $bArgs = @('build', $spec.ProjectPath, '-c', $Configuration, '--nologo', '-v:q', "-m:$buildPar")
            if ($fullArtifactsPath) { $bArgs += @('--artifacts-path', $fullArtifactsPath) }
            if (!(Test-NeedsRestore $spec.ProjectPath $changed)) { $bArgs += '--no-restore' }
            & dotnet @bArgs
            if ($LASTEXITCODE -ne 0) { throw "Build failed for $($spec.Name)" }
        } else {
            foreach ($spec in $targetSpecs) {
                if (Test-NeedsRestore $spec.ProjectPath $changed) {
                    $rArgs = @('restore', $spec.ProjectPath, '--nologo', '-v:q')
                    if ($fullArtifactsPath) { $rArgs += @('--artifacts-path', $fullArtifactsPath) }
                    & dotnet @rArgs
                    if ($LASTEXITCODE -ne 0) { throw "Restore failed for $($spec.Name)" }
                }
            }
            $tiaBuildProj = Join-Path $output 'tia-build.proj'
            $projItems = ($targetSpecs | ForEach-Object { "    <TiaProj Include=`"$($_.ProjectPath)`" />" }) -join "`r`n"
            $tiaBuildXml = @"
<Project>
  <ItemGroup>
$projItems
  </ItemGroup>
  <Target Name="Build">
    <MSBuild Projects="@(TiaProj)" Targets="Build" BuildInParallel="true" />
  </Target>
</Project>
"@
            Set-Content -LiteralPath $tiaBuildProj -Value $tiaBuildXml -Encoding UTF8
            $mArgs = @('msbuild', $tiaBuildProj, '/t:Build', "-m:$buildPar", '--nologo', '-v:q', "-p:Configuration=$Configuration")
            if ($fullArtifactsPath) {
                $mArgs += @('-p:UseArtifactsOutput=true', "-p:ArtifactsPath=$fullArtifactsPath")
            }
            & dotnet @mArgs
            if ($LASTEXITCODE -ne 0) { throw "Parallel incremental build failed for: $(($targetSpecs.Name) -join ', ')" }
        }
        Write-Host ("Incremental build ({0} suite(s), -m:{1}): {2}s" -f $targetSpecs.Count, $buildPar, [math]::Round($buildSw.Elapsed.TotalSeconds, 2))
    }

    $hostExePath = Get-HostExe

    # Build unified job list (.NET console suites, xUnit suites, optional workspace pass, and script suites).
    $jobs = [System.Collections.Generic.List[object]]::new()
    foreach ($projName in $planSuites.Keys) {
        $entry = $planSuites[$projName]
        $spec = Get-SuiteSpec $projName
        $artifact = Get-SuiteExe $spec
        if (!(Test-Path -LiteralPath $artifact -PathType Leaf)) {
            throw "Missing test binary: $artifact (build first or omit -NoBuild)."
        }
        if ($spec.Runner -eq 'xunit') {
            $xArgs = [System.Collections.Generic.List[string]]::new()
            $xArgs.Add('vstest')
            $xArgs.Add($artifact)
            $xArgs.Add('--nologo')
            if ($entry.Cases.Count -gt 0) {
                $filter = (@($entry.Cases | Sort-Object | ForEach-Object { "FullyQualifiedName~$_" })) -join '|'
                $xArgs.Add("--TestCaseFilter:$filter")
            }
            $jobs.Add([pscustomobject]@{
                Label = $projName; Slug = $projName; Exe = $dotnetExe; Args = @($xArgs.ToArray())
                WorkDir = $root; Kind = 'xunit'; ForceColor = $false; NeedsHostExe = $false
            })
        } else {
            $cliArgs = [System.Collections.Generic.List[string]]::new()
            if ($entry.Cases.Count -gt 0) {
                foreach ($c in ($entry.Cases | Sort-Object)) {
                    $cliArgs.Add('--case')
                    $cliArgs.Add($c)
                }
            }
            if ($entry.Tags.Count -eq 1) {
                $cliArgs.Add('--tag')
                $cliArgs.Add(@($entry.Tags)[0])
            }
            $jobs.Add([pscustomobject]@{
                Label = $projName; Slug = $projName; Exe = $artifact; Args = @($cliArgs.ToArray())
                WorkDir = $root; Kind = 'console'; ForceColor = $spec.ForceColor; NeedsHostExe = $true
            })
            if ($runWorkspace -and $spec.HasWorkspace) {
                $jobs.Add([pscustomobject]@{
                    Label = "$projName (--workspace)"; Slug = "$projName.Workspace"; Exe = $artifact
                    Args = @('--workspace'); WorkDir = $root; Kind = 'console'; ForceColor = $false; NeedsHostExe = $false
                })
            }
        }
    }

    $scriptDefs = @{}
    foreach ($entry in @($map.ScriptSuites)) {
        $scriptDefs[$entry.Name] = @{
            Tool = $entry.Tool
            Args = @($entry.Args)
            WorkDir = if ($entry.WorkDir -eq '.') { $root } else { Join-Path $root $entry.WorkDir }
        }
    }
    foreach ($sc in ($planScripts | Sort-Object)) {
        $def = $scriptDefs[$sc]
        if (!$def -or !(Test-Path -LiteralPath $def.WorkDir)) { continue }
        $probe = Test-ScriptToolReady -ToolName $def.Tool
        if (!$probe.Ready) {
            if ($isCi) {
                $failed.Add("script:$sc ($($probe.Reason))")
                Write-Host "script:$sc : Failed ($($probe.Reason))" -ForegroundColor Red
            } else {
                Write-Host "script:$sc : Skipped ($($probe.Reason))" -ForegroundColor Yellow
            }
            continue
        }
        $jobs.Add([pscustomobject]@{
            Label = "script:$sc"; Slug = "script-$sc"; Exe = $probe.Source; Args = @($def.Args)
            WorkDir = $def.WorkDir; Kind = 'script'; ForceColor = $false; NeedsHostExe = $false
        })
    }

    # Keep the full suite name in logs. A long fixture root can push Git for Windows past its --work-tree limit.
    for ($i = 0; $i -lt $jobs.Count; $i++) {
        $jobs[$i] | Add-Member -NotePropertyName FixturePath -NotePropertyValue (Join-Path $fixtures "j$i")
    }
    $maxOuter = if ($Parallel -gt 0) { $Parallel } else { [Math]::Clamp([int][Math]::Floor($cpu / 2), 1, 6) }
    $outerPar = [Math]::Max(1, [Math]::Min($jobs.Count, $maxOuter))
    $innerPar = if ($Parallel -gt 0 -and $jobs.Count -eq 1) { $Parallel } else { [Math]::Clamp([int][Math]::Ceiling($cpu / [double]$outerPar), 1, 6) }

    if ($jobs.Count -eq 1) {
        # Single job: stream output directly to console with zero overhead.
        $job = $jobs[0]
        $runArgs = [System.Collections.Generic.List[string]]::new()
        if ($job.Kind -eq 'console' -and $job.Args -notcontains '--workspace') {
            $runArgs.Add('--parallel'); $runArgs.Add($innerPar.ToString())
        }
        foreach ($a in $job.Args) { $runArgs.Add($a) }

        $prev = @{}
        $fRoot = [IO.Directory]::CreateDirectory($job.FixturePath).FullName
        $fTmp = [IO.Directory]::CreateDirectory((Join-Path $fRoot '_tmp')).FullName
        $overrides = @{}
        if ($job.Kind -in @('console', 'xunit')) {
            $overrides['DOTNET_ROOT'] = $dotnetRoot
            $overrides["DOTNET_ROOT_$arch"] = $dotnetRoot
            $overrides['TEMP'] = $fTmp
            $overrides['TMP'] = $fTmp
            if (!$IsWindows) { $overrides['TMPDIR'] = $fTmp }
            $overrides['FUFUCODE_DATA_ROOT'] = (Join-Path $output "data/$($job.Slug)")
            $overrides['FUFUCODE_TEST_ROOT'] = $fRoot
            $overrides['FUFUCODE_GIT_TEST_ROOT'] = $fRoot
            $overrides['FUFUCODE_SKIP_UI_GROUP'] = '1'
            $overrides['FUFUCODE_TEST_PARALLEL'] = $innerPar.ToString()
            if ($job.NeedsHostExe -and (Test-Path -LiteralPath $hostExePath -PathType Leaf)) { $overrides['FUFUCODE_HOST_EXE'] = $hostExePath }
            if ($job.ForceColor) { $overrides['TERM'] = 'xterm-256color' }
        }
        foreach ($k in $overrides.Keys) {
            $prev[$k] = [Environment]::GetEnvironmentVariable($k)
            [Environment]::SetEnvironmentVariable($k, $overrides[$k])
        }
        foreach ($rk in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY', 'NO_COLOR')) {
            $prev[$rk] = [Environment]::GetEnvironmentVariable($rk)
            [Environment]::SetEnvironmentVariable($rk, $null)
        }
        $sw = [Diagnostics.Stopwatch]::StartNew()
        Push-Location $job.WorkDir
        try {
            & $job.Exe @($runArgs.ToArray())
            $ec = $LASTEXITCODE
        } finally {
            Pop-Location
            foreach ($k in $prev.Keys) { [Environment]::SetEnvironmentVariable($k, $prev[$k]) }
        }
        $elapsed = [math]::Round($sw.Elapsed.TotalSeconds, 2)
        if ($ec -ne 0) {
            $failed.Add("$($job.Label) (exit $ec)")
            Write-Host "$($job.Label) : Failed (exit $ec, ${elapsed}s)" -ForegroundColor Red
        } else {
            Write-Host "$($job.Label) : Passed (${elapsed}s)"
        }
    } elseif ($jobs.Count -gt 1) {
        Write-Host ("Executing {0} jobs in parallel (outer={1}, inner={2})..." -f $jobs.Count, $outerPar, $innerPar)
        if (!('FuFuCodeTiaPipeCapture' -as [type])) {
            Add-Type -TypeDefinition @'
using System.Diagnostics;
using System.Text;

public sealed class FuFuCodeTiaPipeCapture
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
        $queue = [System.Collections.Generic.Queue[object]]::new()
        foreach ($j in $jobs) { $queue.Enqueue($j) }
        $active = [System.Collections.Generic.List[object]]::new()

        while ($queue.Count -gt 0 -or $active.Count -gt 0) {
            while ($queue.Count -gt 0 -and $active.Count -lt $outerPar) {
                $job = $queue.Dequeue()
                $log = Join-Path $output "$($job.Slug).log"
                $fRoot = [IO.Directory]::CreateDirectory($job.FixturePath).FullName
                $fTmp = [IO.Directory]::CreateDirectory((Join-Path $fRoot '_tmp')).FullName
                $psi = [Diagnostics.ProcessStartInfo]::new($job.Exe)
                $psi.WorkingDirectory = $job.WorkDir
                $psi.UseShellExecute = $false
                $psi.CreateNoWindow = $true
                $psi.RedirectStandardInput = ($job.Kind -in @('console', 'xunit'))
                $psi.RedirectStandardOutput = $true
                $psi.RedirectStandardError = $true
                if ($job.Kind -eq 'console' -and $job.Args -notcontains '--workspace') {
                    $psi.ArgumentList.Add('--parallel')
                    $psi.ArgumentList.Add($innerPar.ToString())
                }
                foreach ($a in $job.Args) { $psi.ArgumentList.Add($a) }
                if ($job.Kind -in @('console', 'xunit')) {
                    $psi.Environment['DOTNET_ROOT'] = $dotnetRoot
                    $psi.Environment["DOTNET_ROOT_$arch"] = $dotnetRoot
                    $psi.Environment['PATH'] = $dotnetRoot + [IO.Path]::PathSeparator + $env:PATH
                    $psi.Environment['TEMP'] = $fTmp
                    $psi.Environment['TMP'] = $fTmp
                    if (!$IsWindows) { $psi.Environment['TMPDIR'] = $fTmp }
                    $psi.Environment['FUFUCODE_DATA_ROOT'] = Join-Path $output "data/$($job.Slug)"
                    $psi.Environment['FUFUCODE_TEST_ROOT'] = $fRoot
                    $psi.Environment['FUFUCODE_GIT_TEST_ROOT'] = $fRoot
                    $psi.Environment['FUFUCODE_SKIP_UI_GROUP'] = '1'
                    $psi.Environment['FUFUCODE_TEST_PARALLEL'] = $innerPar.ToString()
                    if ($job.NeedsHostExe -and (Test-Path -LiteralPath $hostExePath -PathType Leaf)) {
                        $psi.Environment['FUFUCODE_HOST_EXE'] = $hostExePath
                    }
                    if ($job.ForceColor) {
                        $psi.Environment.Remove('NO_COLOR') | Out-Null
                        $psi.Environment['TERM'] = 'xterm-256color'
                    }
                    foreach ($rk in @('FUFUCODE_REAL_MODEL_TEST', 'FUFUCODE_REAL_PERSISTENCE_MODEL_TEST', 'FUFUCODE_TEST_SHUSHENG_API_KEY')) {
                        $psi.Environment.Remove($rk) | Out-Null
                    }
                }
                $capture = [FuFuCodeTiaPipeCapture]::new()
                $sw = [Diagnostics.Stopwatch]::StartNew()
                $proc = [Diagnostics.Process]::Start($psi)
                $capture.Attach($proc)
                if ($psi.RedirectStandardInput) { $proc.StandardInput.Close() }
                $active.Add([pscustomobject]@{ Job = $job; Log = $log; Timer = $sw; Process = $proc; Capture = $capture })
            }
            if ($active.Count -eq 0) { break }
            Start-Sleep -Milliseconds 100
            for ($i = $active.Count - 1; $i -ge 0; $i--) {
                $item = $active[$i]
                if (!$item.Process.HasExited) { continue }
                try {
                    $item.Process.WaitForExit(1000) | Out-Null
                    try { $item.Process.CancelOutputRead() } catch {}
                    try { $item.Process.CancelErrorRead() } catch {}
                    $ec = $item.Process.ExitCode
                    $text = $item.Capture.Drain()
                    [IO.File]::WriteAllText($item.Log, $text)
                } finally {
                    $item.Process.Dispose()
                }
                $elapsed = [math]::Round($item.Timer.Elapsed.TotalSeconds, 2)
                if ($ec -ne 0) {
                    $failed.Add("$($item.Job.Label) (exit $ec)")
                    Write-Host "$($item.Job.Label) : Failed (exit $ec, ${elapsed}s)" -ForegroundColor Red
                    $lines = $text -split "`r?`n" | Where-Object { $_ -ne '' }
                    foreach ($l in ($lines | Select-Object -Last 20)) { Write-Host "  $l" }
                } else {
                    Write-Host "$($item.Job.Label) : Passed (${elapsed}s)"
                }
                $active.RemoveAt($i)
            }
        }
    }
} finally {
    try { Remove-Item -LiteralPath $fixtures -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    if ($failed.Count -eq 0 -and !$PSBoundParameters.ContainsKey('OutputDirectory')) {
        try { Remove-Item -LiteralPath $output -Recurse -Force -ErrorAction SilentlyContinue } catch {}
    }
}

Write-Host ("Total wall time: {0}s" -f [math]::Round($wallClock.Elapsed.TotalSeconds, 2))
if ($failed.Count -gt 0) {
    Write-Error ("Failed: " + ($failed -join ', '))
    exit 1
}
