<# Offline payload test. Use real manifests, the real stage/zip path and synthetic build outputs; no SDK build. #>
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$catalog = Import-PowerShellDataFile (Join-Path $PSScriptRoot 'plugins-catalog.psd1')
$public = @($catalog.Plugins | Where-Object { !$_.LocalOnly })
$bundled = @('agent.browser-use', 'diagram.drawio', 'diagram.plantuml', 'island.token-meter', 'sidebar.context', 'sidebar.info', 'sidebar.plan', 'sidebar.sessions', 'tool.antifufu', 'tool.sound')
$optional = @('backend.acp', 'backend.antigravity', 'tool.headless-ui')
$stage = Join-Path $PSScriptRoot 'stage-plugins.ps1'
$verify = Join-Path $PSScriptRoot 'assert-native-plugins.ps1'

function Assert-Set([string]$label, [string[]]$expected, [string[]]$actual) {
    if (($expected.Count -ne $actual.Count) -or (Compare-Object $expected $actual -CaseSensitive)) {
        throw "$label mismatch: $($actual -join ', ')"
    }
}

function Assert-Property([hashtable]$values, [string]$name, [string]$expected, [string]$context) {
    $actual = if ($values.ContainsKey($name)) { [string]$values[$name] } else { '' }
    if ($actual -cne $expected) { throw "${context}: expected $name='$expected', got '$actual'" }
}

function Invoke-DotnetMSBuild([string]$project, [string[]]$arguments, [hashtable]$environment, [string]$logPath) {
    $cliArgs = @('msbuild', $project, '-nologo', '-noAutoResponse', '-nr:false', '-v:q') + $arguments
    $line = ($cliArgs | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '
    $result = Start-Process dotnet -ArgumentList $line -WorkingDirectory (Split-Path -Path $project -Parent) `
        -Environment $environment -RedirectStandardOutput $logPath -NoNewWindow -Wait -PassThru
    return [pscustomobject]@{ ExitCode = $result.ExitCode; Output = [IO.File]::ReadAllText($logPath) }
}

function Get-EvaluatedProperties([string]$project, [string[]]$names, [hashtable]$environment, [string]$logDir, [string[]]$arguments = @()) {
    $log = Join-Path $logDir ('eval-' + [guid]::NewGuid().ToString('N') + '.log')
    $allArgs = @("-getProperty:$($names -join ',')") + $arguments
    $r = Invoke-DotnetMSBuild -project $project -arguments $allArgs -environment $environment -logPath $log
    if ($r.ExitCode -ne 0) { throw "MSBuild evaluation failed for ${project}: $($r.Output)" }
    $parsed = $r.Output | ConvertFrom-Json
    $values = @{}
    foreach ($p in $parsed.Properties.PSObject.Properties) { $values[$p.Name] = [string]$p.Value }
    return $values
}

Assert-Set 'public plugins' ($bundled + $optional) $public.Id
Assert-Set 'bundled plugins' $bundled @($public | Where-Object BundledInNativeSetup | ForEach-Object Id)
$expectedProjects = @($public | ForEach-Object { @($_.Project) + @($_.ExtraProjects) } | Where-Object { $_ })
$outsideActiveTree = @($expectedProjects | Where-Object { $_ -notlike 'extensions/fufucode/*' })
if ($outsideActiveTree.Count) { throw "Plugins outside extensions/fufucode/: $($outsideActiveTree -join ', ')" }
if (@($catalog.Plugins | Where-Object { $_.Project -like 'extensions/shared/*' -or $_.Project -like 'extensions/jiii/*' }).Count) {
    throw 'Shared or Jiii extension registered to the FuFuCode catalog.'
}
[xml]$build = Get-Content (Join-Path $root 'build/Plugins.Build.csproj') -Raw
$projects = @($build.Project.ItemGroup.ProjectReference | ForEach-Object { $_.Include.Replace('\', '/').Substring(3) })
Assert-Set 'MSBuild projects' $expectedProjects $projects
$slnx = Join-Path $root 'Fufu.slnx'
if (!(Test-Path -LiteralPath $slnx -PathType Leaf)) { throw "Missing solution file: $slnx" }
[xml]$solution = Get-Content -LiteralPath $slnx -Raw
$allSolutionProjects = @($solution.SelectNodes('/Solution//Project') | ForEach-Object { $_.GetAttribute('Path').Replace('\', '/') })
$solutionProjects = @($allSolutionProjects | Where-Object { $_ -like 'extensions/*' })
Assert-Set 'solution plugins' $expectedProjects $solutionProjects
if (@($allSolutionProjects | Where-Object { $_ -match 'FuFuCode\.(AutoDev|Store)' -or $_ -like 'extensions/future/*' -or $_ -like 'extensions/shared/*' -or $_ -like 'extensions/jiii/*' }).Count) {
    throw 'Retired, archived or other-product project still in solution.'
}

$tmp = [IO.Directory]::CreateTempSubdirectory('ffc-plugin-staging-').FullName
try {
    # Mirror both real imports so MSBuildThisFileDirectory and any out/ext writes stay in the fixture.
    $extensions = [IO.Directory]::CreateDirectory((Join-Path $tmp 'extensions')).FullName
    Copy-Item -LiteralPath (Join-Path $root 'Directory.Build.targets') -Destination $tmp
    Copy-Item -LiteralPath (Join-Path $root 'Directory.Build.props') -Destination $tmp
    Copy-Item -LiteralPath (Join-Path $root 'extensions/Directory.Build.targets') -Destination $extensions
    $fixtureBuild = [IO.Directory]::CreateDirectory((Join-Path $tmp 'build')).FullName
    $fixtureEngPackaging = [IO.Directory]::CreateDirectory((Join-Path $tmp 'eng/packaging')).FullName
    Copy-Item -LiteralPath (Join-Path $root 'eng/packaging/host-strip-patterns.txt') -Destination $fixtureEngPackaging
    foreach ($name in 'FuFuCode.props', 'Version.props') {
        Copy-Item -LiteralPath (Join-Path $root "build/$name") -Destination $fixtureBuild
    }
    $probe = @'
<Project>
  <Import Project="../../Directory.Build.targets" />
  <Target Name="Probe"><WriteLinesToFile File="ran" Lines="ok" /></Target>
</Project>
'@
    $cliEnv = @{
        DOTNET_CLI_HOME = $tmp
        DOTNET_NOLOGO = '1'
        DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        DOTNET_GENERATE_ASPNET_CERTIFICATE = '0'
        DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE = '1'
    }
    foreach ($tree in 'future', 'future-preview') {
        $dir = [IO.Directory]::CreateDirectory((Join-Path $extensions "$tree/sample")).FullName
        [IO.File]::WriteAllText((Join-Path $dir 'probe.proj'), $probe)
        $log = Join-Path $dir 'msbuild.log'
        $result = Start-Process dotnet -ArgumentList 'msbuild probe.proj -t:Probe -nologo -noAutoResponse -nr:false -v:q' `
            -WorkingDirectory $dir -Environment $cliEnv -RedirectStandardOutput $log -NoNewWindow -Wait -PassThru
        $output = [IO.File]::ReadAllText($log)
        $ran = [IO.File]::Exists((Join-Path $dir 'ran'))
        if ($tree -eq 'future') {
            if ($result.ExitCode -eq 0 -or $output -notmatch '\bFUFU001\b' -or $ran) {
                throw "Expected FUFU001 before Probe in future/: $output"
            }
        } elseif ($result.ExitCode -ne 0 -or !$ran) { throw "Probe failed in future-preview/: $output" }
    }

    # Product build partition: only apps/FuFuCode, packages, extensions/fufucode and archived future inherit product props.
    # Local overrides must be explicit: a fake USERPROFILE/HOME Directory.Build.props is ignored; -p:FuFuCodeLocalProps or
    # FUFUCODE_LOCAL_PROPS applies to product projects only and is disabled on the github release channel.
    $fakeHome = [IO.Directory]::CreateDirectory((Join-Path $tmp 'fake-home')).FullName
    [IO.File]::WriteAllText((Join-Path $fakeHome 'Directory.Build.props'), @'
<Project>
  <PropertyGroup>
    <FuFuCodeProbeMarker>implicit</FuFuCodeProbeMarker>
    <LocalPreviewFeatures>true</LocalPreviewFeatures>
  </PropertyGroup>
</Project>
'@)
    $localProps = Join-Path $tmp 'local-overrides.props'
    [IO.File]::WriteAllText($localProps, @'
<Project>
  <PropertyGroup>
    <FuFuCodeProbeMarker>explicit</FuFuCodeProbeMarker>
    <LocalPreviewFeatures>true</LocalPreviewFeatures>
  </PropertyGroup>
</Project>
'@)
    $evalEnv = $cliEnv + @{
        USERPROFILE = $fakeHome
        HOME = $fakeHome
        FUFUCODE_BUILD_CHANNEL = 'local'
        FUFUCODE_LOCAL_PROPS = ''
        FuFuCodeLocalProps = ''
    }
    $probeDirs = @(
        @{ Dir = 'apps/FuFuCode/src/Sample'; Depth = 4 },
        @{ Dir = 'extensions/fufucode/sample'; Depth = 3 },
        @{ Dir = 'extensions/shared/sample'; Depth = 3 },
        @{ Dir = 'extensions/jiii/sample'; Depth = 3 }
    )
    foreach ($item in $probeDirs) {
        $dir = [IO.Directory]::CreateDirectory((Join-Path $tmp $item.Dir)).FullName
        $import = ('../' * $item.Depth) + 'Directory.Build.props'
        [IO.File]::WriteAllText((Join-Path $dir 'eval.proj'), "<Project>`n  <Import Project=`"$import`" />`n</Project>`n")
    }
    $productProbes = @(
        (Join-Path $tmp 'apps/FuFuCode/src/Sample/eval.proj'),
        (Join-Path $tmp 'extensions/fufucode/sample/eval.proj')
    )
    $otherProbes = @(
        (Join-Path $tmp 'extensions/shared/sample/eval.proj'),
        (Join-Path $tmp 'extensions/jiii/sample/eval.proj')
    )
    [xml]$versionPropsXml = Get-Content -LiteralPath (Join-Path $root 'build/Version.props') -Raw
    $expectedRepoVersion = ($versionPropsXml.SelectSingleNode('/Project/PropertyGroup/Version')).InnerText.Trim()
    if ([string]::IsNullOrWhiteSpace($expectedRepoVersion)) { throw 'build/Version.props has no <Version> value.' }
    $expectedStableMinorVersion = [regex]::Replace($expectedRepoVersion, '^(\d+\.\d+)\.\d+.*$', '$1.0')
    $propNames = @('Version', 'EnableDevTooling', 'LocalPreviewFeatures', 'FuFuCodeProbeMarker', 'FuFuCodeTargetFramework', 'IncludeSourceRevisionInInformationalVersion')
    foreach ($probePath in $productProbes) {
        $p = Get-EvaluatedProperties -project $probePath -names $propNames -environment $evalEnv -logDir $tmp
        Assert-Property $p 'Version' $expectedStableMinorVersion "$probePath default (incremental library lock)"
        Assert-Property $p 'IncludeSourceRevisionInInformationalVersion' 'false' "$probePath default (incremental library lock)"
        Assert-Property $p 'EnableDevTooling' 'false' "$probePath default"
        Assert-Property $p 'LocalPreviewFeatures' '' "$probePath implicit USERPROFILE import"
        Assert-Property $p 'FuFuCodeProbeMarker' '' "$probePath implicit USERPROFILE import"
        Assert-Property $p 'FuFuCodeTargetFramework' 'net11.0' "$probePath default"

        $p = Get-EvaluatedProperties -project $probePath -names $propNames -environment $evalEnv -logDir $tmp -arguments @("-p:FuFuCodeLocalProps=$localProps")
        Assert-Property $p 'Version' $expectedStableMinorVersion "$probePath explicit local props"
        Assert-Property $p 'EnableDevTooling' 'true' "$probePath explicit local props"
        Assert-Property $p 'LocalPreviewFeatures' 'true' "$probePath explicit local props"
        Assert-Property $p 'FuFuCodeProbeMarker' 'explicit' "$probePath explicit local props"

        $envWithLocal = $evalEnv.Clone()
        $envWithLocal['FUFUCODE_LOCAL_PROPS'] = $localProps
        $p = Get-EvaluatedProperties -project $probePath -names $propNames -environment $envWithLocal -logDir $tmp
        Assert-Property $p 'FuFuCodeProbeMarker' 'explicit' "$probePath env local props"
        Assert-Property $p 'EnableDevTooling' 'true' "$probePath env local props"

        $p = Get-EvaluatedProperties -project $probePath -names $propNames -environment $evalEnv -logDir $tmp -arguments @("-p:FuFuCodeLocalProps=$localProps", '-p:FUFUCODE_BUILD_CHANNEL=github')
        Assert-Property $p 'Version' $expectedRepoVersion "$probePath github channel exact version"
        Assert-Property $p 'IncludeSourceRevisionInInformationalVersion' 'true' "$probePath github channel"
        Assert-Property $p 'EnableDevTooling' 'false' "$probePath github channel"
        Assert-Property $p 'LocalPreviewFeatures' '' "$probePath github channel"
        Assert-Property $p 'FuFuCodeProbeMarker' '' "$probePath github channel"
    }
    $localPropArg = "-p:FuFuCodeLocalProps=$localProps"
    foreach ($probePath in $otherProbes) {
        foreach ($mode in 'default', 'explicit') {
            [string[]]$extra = @()
            if ($mode -eq 'explicit') { $extra = @($localPropArg) }
            $p = Get-EvaluatedProperties -project $probePath -names $propNames -environment $evalEnv -logDir $tmp -arguments $extra
            $label = if ($mode -eq 'explicit') { 'explicit local props' } else { 'default' }
            Assert-Property $p 'Version' '' "$probePath $label"
            Assert-Property $p 'EnableDevTooling' '' "$probePath $label"
            Assert-Property $p 'LocalPreviewFeatures' '' "$probePath $label"
            Assert-Property $p 'FuFuCodeProbeMarker' '' "$probePath $label"
            Assert-Property $p 'FuFuCodeTargetFramework' 'net11.0' "$probePath $label"
        }
    }

    # Payload staging: host-owned contracts (Fumo.*, FuFuCode.Extensions.Sdk, Core/App/Imaging/Starry) never ship with a plugin;
    # plugin-private dependencies stay. Other-product trees never stage into the FuFuCode out/ext.
    $stageProj = @'
<Project>
  <Import Project="../../Directory.Build.targets" />
</Project>
'@
    $stageSample = Join-Path $extensions 'fufucode/sample'
    [IO.File]::WriteAllText((Join-Path $stageSample 'manifest.json'), '{"id":"sample.plugin","version":"1.0.0","description":"it''s; (safe)"}')
    [IO.File]::WriteAllText((Join-Path $stageSample 'stage.proj'), $stageProj)
    $fakeOut = Join-Path $stageSample 'fake-out'
    $hostOwned = @('Fumo.dll', 'Fumo.Kernel.dll', 'Fumo.Extensions.dll', 'Fumo.Acp.dll', 'Fumo.Protocols.dll',
        'FuFuCode.BrowserRelay.dll', 'FuFuCode.Updates.dll', 'FuFuCode.Imports.dll', 'FuFuCode.Rendering.dll',
        'FuFuCode.Extensions.Sdk.dll', 'FuFuCode.Core.dll', 'FuFuCode.App.Abstractions.dll', 'FuFuCode.App.ExtensionUi.dll',
        'FuFuCode.Imaging.dll', 'Starry.dll', 'Starry.Store.dll', 'Starry.Client.dll')
    $privateKept = @('FuFuCode.Extensions.Sample.dll', 'Contoso.Private.dll', 'Chrix.Sdk.dll',
        'runtimes/win-x64/native/private.dll', 'nested/private.dat')
    $alwaysDropped = @('FuFuCode.Extensions.Sample.pdb', 'FuFuCode.Extensions.Sample.deps.json',
        'FuFuCode.Extensions.Sample.runtimeconfig.json', 'licenses/Starry-LICENSE.txt', 'skills/guide/SKILL.md')
    foreach ($rel in $hostOwned + $privateKept + $alwaysDropped) {
        $path = Join-Path $fakeOut $rel
        [void][IO.Directory]::CreateDirectory((Split-Path -Path $path -Parent))
        [IO.File]::WriteAllText($path, 'fixture')
    }
    $outArg = ($fakeOut -replace '\\', '/') + '/'
    $r = Invoke-DotnetMSBuild -project (Join-Path $stageSample 'stage.proj') -arguments @('-t:StageExtensionPayload', "-p:OutDir=$outArg") -environment $cliEnv -logPath (Join-Path $tmp 'stage-fufucode.log')
    if ($r.ExitCode -ne 0) { throw "StageExtensionPayload failed for extensions/fufucode: $($r.Output)" }
    $staged = Join-Path $tmp 'out/ext/sample.plugin'
    if (!(Test-Path -LiteralPath $staged -PathType Container)) { throw "Missing staged payload: $staged" }
    $stagedFiles = @(Get-ChildItem -LiteralPath $staged -Recurse -File | ForEach-Object {
        $_.FullName.Substring($staged.Length + 1).Replace('\', '/')
    } | Sort-Object)
    Assert-Set 'fufucode payload' (@($privateKept + 'manifest.json') | Sort-Object) $stagedFiles

    foreach ($tree in 'shared', 'jiii') {
        $dir = Join-Path $extensions "$tree/foreign-sample"
        [void][IO.Directory]::CreateDirectory($dir)
        [IO.File]::WriteAllText((Join-Path $dir 'manifest.json'), '{"id":"fixture.other","version":"1.0.0"}')
        [IO.File]::WriteAllText((Join-Path $dir 'stage.proj'), $stageProj)
        $otherOut = Join-Path $dir 'fake-out'
        [void][IO.Directory]::CreateDirectory($otherOut)
        [IO.File]::WriteAllText((Join-Path $otherOut 'Contoso.Private.dll'), 'fixture')
        $otherOutArg = ($otherOut -replace '\\', '/') + '/'
        $r = Invoke-DotnetMSBuild -project (Join-Path $dir 'stage.proj') -arguments @('-t:StageExtensionPayload', "-p:OutDir=$otherOutArg") -environment $cliEnv -logPath (Join-Path $tmp "stage-$tree.log")
        if ($r.ExitCode -ne 0) { throw "StageExtensionPayload failed in extensions/${tree}: $($r.Output)" }
        $leaked = Join-Path $tmp 'out/ext/foreign-sample'
        if (Test-Path -LiteralPath $leaked) { throw "extensions/$tree must not stage into FuFuCode out/ext: $leaked" }
    }

    # Exercise the release caller without cache inputs. Simulate the CLI locally, without a network restore.
    & {
        . (Join-Path $PSScriptRoot 'build-graph.ps1')
        function Invoke-FixtureRestore {
            if ($args[0] -ne 'restore' -or !(Test-Path -LiteralPath $args[1])) { throw 'Expected restore project' }
            Set-Variable -Name LASTEXITCODE -Scope 1 -Value 0
            [IO.File]::WriteAllText((Join-Path $tmp 'restore-called'), 'ok')
        }
        Set-Alias -Name dotnet -Value Invoke-FixtureRestore -Scope Local
        $params = @{RepoRoot=$tmp; ArtifactsPath=(Join-Path $tmp 'art'); RuntimeIdentifier='win-x64'; Projects=@('../build/Plugins.Build.csproj')}
        $called = Join-Path $tmp 'restore-called'
        if (!(Invoke-UnifiedRestore @params) -or !(Test-Path -LiteralPath $called)) { throw 'Skipped restore on a clean tree' }
        [IO.File]::Delete($called)
        $asset = Join-Path $tmp 'fixture.assets.json'
        [IO.File]::WriteAllText($asset, (@{project=@{restore=@{packagesPath=$tmp}}; libraries=@{}} | ConvertTo-Json -Depth 5))
        if ((Invoke-UnifiedRestore @params -ExpectedAssets @($asset)) -or (Test-Path -LiteralPath $called)) { throw 'Failed to reuse complete assets' }
        [IO.File]::Delete($asset)
        if (!(Invoke-UnifiedRestore @params -ExpectedAssets @($asset)) -or !(Test-Path -LiteralPath $called)) { throw 'Skipped restore on missing assets' }
    }
    $map = Join-Path $tmp 'plugins.txt'
    $native = Join-Path $tmp 'native'
    $dist = Join-Path $tmp 'dist'
    $foreign = @('FuFuCode.AutoDev.dll', 'FuFuCode.Store.dll', 'Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll',
        'FuFuCode.Extensions.InteractiveUI.dll', 'FuFuCode.Extensions.PerformanceMonitor.dll')
    $hostContracts = @('Fumo.dll', 'Fumo.Kernel.dll', 'Fumo.Extensions.dll', 'Fumo.Acp.dll', 'FuFuCode.Extensions.Sdk.dll',
        'FuFuCode.BrowserRelay.dll', 'FuFuCode.Updates.dll', 'FuFuCode.Imports.dll', 'FuFuCode.Rendering.dll')
    foreach ($entry in $public) {
        $src = [IO.Directory]::CreateDirectory((Join-Path $tmp "build/$($entry.Id)")).FullName
        foreach ($dllName in @($entry.Dll) + @($entry.ExtraDlls) | Where-Object { $_ }) {
            $dll = Join-Path $src $dllName
            Add-Content -LiteralPath $map -Value $dll -Encoding utf8
            [IO.File]::WriteAllText($dll, 'fixture')
        }
        foreach ($name in $foreign + $hostContracts) { [IO.File]::WriteAllText((Join-Path $src $name), 'fixture') }
        [IO.File]::WriteAllText((Join-Path $src 'manifest.json'), '{"id":"stale"}')
    }
    & $stage -AppStageDir $native -BundledOnly -NoBuild -PluginOutputMapFile $map
    & $verify -PackageRoot $native
    Assert-Set 'native payload' $bundled @(Get-ChildItem (Join-Path $native 'ext') -Name)
    $leakedHost = @(Get-ChildItem -LiteralPath (Join-Path $native 'ext') -Recurse -File | Where-Object { $_.Name -in $hostContracts })
    if ($leakedHost.Count) { throw "Host-owned assembly in native payload: $($leakedHost.Name -join ', ')" }
    & $stage -DistRoot $dist -DistOnly -NoBuild -PluginOutputMapFile $map -CreateZips
    $ids = foreach ($zip in Get-ChildItem -LiteralPath $dist -File -Filter '*.zip') {
        $archive = [IO.Compression.ZipFile]::OpenRead($zip.FullName)
        try {
            $reader = [IO.StreamReader]::new($archive.GetEntry('manifest.json').Open())
            try { $manifest = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
            $entry = $public | Where-Object Id -eq $manifest.id
            if (!$entry -or ($archive.Entries.Name | Where-Object { $_ -in $foreign -or $_ -in $hostContracts })) {
                throw "Unexpected assembly in $($zip.Name)"
            }
            foreach ($dllName in @($entry.Dll) + @($entry.ExtraDlls) | Where-Object { $_ }) {
                if (!$archive.GetEntry($dllName)) { throw "Missing assembly $dllName in $($zip.Name)" }
            }
            if (($manifest.id -in $bundled) -ne [bool]$manifest.enabledByDefault) { throw "Wrong default: $($manifest.id)" }
            $manifest.id
        } finally { $archive.Dispose() }
    }
    Assert-Set 'zip payload' ($bundled + $optional) $ids

    # Verify the guard also covers nested host paths and archived extensions copied outside ext/.
    $app = [IO.Directory]::CreateDirectory((Join-Path $native 'app/versions/fixture')).FullName
    foreach ($role in @('app/versions/fixture', 'cli', 'host/versions/fixture', 'fui/versions/fixture', 'host', 'fui')) {
        $dir = [IO.Directory]::CreateDirectory((Join-Path $native $role)).FullName
        [IO.File]::WriteAllText((Join-Path $dir 'FuFuCode.Extensions.Sdk.dll'), 'fixture')
    }
    & $verify -PackageRoot $native
    foreach ($name in $hostContracts) {
        $file = Join-Path $native "ext/$($bundled[0])/$name"
        [IO.File]::WriteAllText($file, 'fixture')
        try {
            & $verify -PackageRoot $native
            throw "Accepted duplicate contract $name"
        } catch { if ($_.Exception.Message -notlike 'Unexpected assembly in native package:*') { throw } }
        finally { [IO.File]::Delete($file) }
    }
    foreach ($name in $foreign + @('FuFuCode.Extensions.SideChat.dll', 'FuFuCode.Extensions.SidebarJobs.dll', 'FuFuCode.Extensions.Notifications.dll', 'FuFuCode.Extensions.Memory.dll', 'FuFuCode.Extensions.CronSchedules.dll')) {
        $file = Join-Path $app $name
        [IO.File]::WriteAllText($file, 'fixture')
        try {
            & $verify -PackageRoot $native
            throw "Accepted unexpected assembly $name"
        } catch { if ($_.Exception.Message -notlike 'Unexpected assembly in native package:*') { throw } }
        finally { [IO.File]::Delete($file) }
    }
    Write-Host "PASS plugin staging: $($bundled.Count) bundled, $($ids.Count) public zips; archived and stale host payloads rejected."
} finally { [IO.Directory]::Delete($tmp, $true) }
