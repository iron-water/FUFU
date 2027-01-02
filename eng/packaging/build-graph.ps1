<#
Shared unified restore + parallel MSBuild graph kernel for both:
  - fufucode/deploy-install.ps1 (local incremental win-x64 deployment)
  - eng/packaging/package-native.ps1 (clean cross-platform release packaging)

Fixes the deploy-restore.stamp false-hit bug by validating that every package referenced in
project.assets.json actually exists inside the active NuGet global packages folder.
#>

function Test-NuGetAssetsComplete {
    param(
        [Parameter(Mandatory = $true)][string[]]$AssetsFiles
    )
    foreach ($assetPath in $AssetsFiles) {
        if (!(Test-Path -LiteralPath $assetPath -PathType Leaf)) {
            return $false
        }
        try {
            $doc = Get-Content -LiteralPath $assetPath -Raw | ConvertFrom-Json -Depth 16
            $packagesPath = [string]$doc.project.restore.packagesPath
            if ([string]::IsNullOrWhiteSpace($packagesPath)) { continue }
            if (!(Test-Path -LiteralPath $packagesPath -PathType Container)) { return $false }
            if ($null -ne $doc.libraries) {
                foreach ($prop in $doc.libraries.PSObject.Properties) {
                    $lib = $prop.Value
                    if ($lib.type -ne 'package') { continue }
                    $relPath = [string]$lib.path
                    if ([string]::IsNullOrWhiteSpace($relPath)) { continue }
                    $pkgDir = Join-Path $packagesPath ($relPath -replace '/', [IO.Path]::DirectorySeparatorChar)
                    if (!(Test-Path -LiteralPath $pkgDir -PathType Container)) {
                        return $false
                    }
                }
            }
        } catch {
            return $false
        }
    }
    return $true
}

function Invoke-UnifiedRestore {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$ArtifactsPath,
        [Parameter(Mandatory = $true)][string]$RuntimeIdentifier,
        [Parameter(Mandatory = $true)][string[]]$Projects,
        [string[]]$ExpectedAssets = @(),
        [string]$StampPath = '',
        [string]$CommitSha = '',
        [string]$OverlaySignature = '',
        [string]$NuGetConfigPath = '',
        [switch]$ReadyToRun,
        [switch]$Force
    )
    if ($Projects.Count -eq 0) { return $false }
    $normProjects = @($Projects | ForEach-Object { $_.Replace('\', '/') })

    $tmpDir = Join-Path $RepoRoot 'tmp'
    New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null

    # Release callers provide no cache evidence. Only reuse explicitly checked assets.
    $assetsReady = ($ExpectedAssets.Count -gt 0) -and (Test-NuGetAssetsComplete -AssetsFiles $ExpectedAssets)
    $needRestore = [bool]$Force -or !$assetsReady

    if (!$needRestore -and ![string]::IsNullOrWhiteSpace($StampPath) -and (Test-Path -LiteralPath $StampPath -PathType Leaf)) {
        try {
            $stamp = Get-Content -LiteralPath $StampPath -Raw | ConvertFrom-Json
            $stampedSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($p in ($stamp.projects -split ';')) {
                if (![string]::IsNullOrWhiteSpace($p)) { [void]$stampedSet.Add($p.Replace('\', '/')) }
            }
            $allRequestedStamped = $true
            foreach ($req in $normProjects) {
                if (!$stampedSet.Contains($req)) { $allRequestedStamped = $false; break }
            }
            $ridMatch = ([string]$stamp.rid -eq $RuntimeIdentifier) -or ([string]::IsNullOrWhiteSpace([string]$stamp.rid) -and $RuntimeIdentifier -eq 'win-x64')
            $r2rMatch = ([bool]$stamp.r2r -eq [bool]$ReadyToRun)
            if ($ridMatch -and $r2rMatch -and $stamp.overlaySig -eq $OverlaySignature -and $allRequestedStamped) {
                if ($stamp.sha -eq $CommitSha -and ![string]::IsNullOrWhiteSpace($CommitSha)) {
                    $needRestore = $false
                } elseif (![string]::IsNullOrWhiteSpace([string]$stamp.sha) -and ![string]::IsNullOrWhiteSpace($CommitSha)) {
                    $changedGraph = @(& git -C $RepoRoot diff --name-only "$($stamp.sha)..$CommitSha" 2>$null | Where-Object {
                        $_ -ne 'build/Version.props' -and
                        $_ -match '(^global\.json$|^Directory\.Build\.(props|targets)$|^Directory\.Packages\.props$|nuget\.config$|\.(csproj|props|targets)$)'
                    })
                    if ($LASTEXITCODE -eq 0 -and $changedGraph.Count -eq 0) {
                        $needRestore = $false
                    } else {
                        $needRestore = $true
                    }
                } else {
                    $needRestore = $true
                }
            } else {
                $needRestore = $true
            }
        } catch {
            $needRestore = $true
        }
    } elseif (!$needRestore -and ![string]::IsNullOrWhiteSpace($StampPath)) {
        $needRestore = $true
    }

    if (!$needRestore) { return $false }

    $ridSlug = ($RuntimeIdentifier -replace '[^A-Za-z0-9._-]', '_')
    $restoreProj = Join-Path $tmpDir "UnifiedRestore-$ridSlug.csproj"
    $refs = ($normProjects | ForEach-Object { "    <ProjectReference Include=`"$_`" />" }) -join "`r`n"
    $restoreXml = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>`$(FuFuCodeTargetFramework)</TargetFramework>
    <EnableDefaultItems>false</EnableDefaultItems>
    <RuntimeIdentifiers>$RuntimeIdentifier</RuntimeIdentifiers>
  </PropertyGroup>
  <ItemGroup>
$refs
  </ItemGroup>
</Project>
"@
    Set-Content -LiteralPath $restoreProj -Value $restoreXml -Encoding UTF8
    $restoreArgs = @('restore', $restoreProj, '--artifacts-path', $ArtifactsPath, '-p:RuntimeIdentifier=', '-r', $RuntimeIdentifier, '--nologo', '-v', 'q')
    if ($ReadyToRun) {
        $restoreArgs += @('-p:Configuration=Release', '-p:PublishReadyToRun=true')
    }
    if (![string]::IsNullOrWhiteSpace($NuGetConfigPath) -and (Test-Path -LiteralPath $NuGetConfigPath -PathType Leaf)) {
        $restoreArgs += @('--configfile', $NuGetConfigPath)
    }
    & dotnet @restoreArgs
    if ($LASTEXITCODE -ne 0) { throw "Unified NuGet restore failed ($RuntimeIdentifier)." }

    if (![string]::IsNullOrWhiteSpace($StampPath)) {
        [pscustomobject]@{
            sha        = $CommitSha
            rid        = $RuntimeIdentifier
            r2r        = [bool]$ReadyToRun
            overlaySig = $OverlaySignature
            projects   = ($normProjects -join ';')
        } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $StampPath -Encoding UTF8
    }
    return $true
}

function Invoke-UnifiedBuild {
    param(
        [Parameter(Mandatory = $true)][string]$RepoRoot,
        [Parameter(Mandatory = $true)][string]$ArtifactsPath,
        [Parameter(Mandatory = $true)][string]$RuntimeIdentifier,
        [Parameter(Mandatory = $true)][string[]]$Projects,
        [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
        [string]$AppVersion = '',
        [string]$PluginOutputMapFile = '',
        [switch]$IncrementalLibraries,
        [switch]$ReadyToRun,
        [bool]$DisableSourceLink = $true,
        [switch]$TreatWarningsAsErrors
    )
    if ($Projects.Count -eq 0) { return }
    $normProjects = @($Projects | ForEach-Object { $_.Replace('\', '/') })

    $tmpDir = Join-Path $RepoRoot 'tmp'
    New-Item -ItemType Directory -Force -Path $tmpDir | Out-Null
    $ridSlug = ($RuntimeIdentifier -replace '[^A-Za-z0-9._-]', '_')
    $buildAllProj = Join-Path $tmpDir "UnifiedBuildAll-$ridSlug.proj"

    $ridProjItems = ($normProjects | Where-Object { $_ -notmatch 'Plugins\.Build\.csproj$' } | ForEach-Object { "    <RidProj Include=`"$_`" />" }) -join "`r`n"
    $pluginsProj = $normProjects | Where-Object { $_ -match 'Plugins\.Build\.csproj$' } | Select-Object -First 1
    $pluginsStepXml = if ($pluginsProj) {
        "    <MSBuild Projects=`"$pluginsProj`" Targets=`"Build`" RemoveProperties=`"RuntimeIdentifier;SelfContained;PublishSingleFile;PublishReadyToRun;PublishTrimmed;Version`" />`r`n"
    } else { '' }
    $buildAllXml = @"
<Project>
  <ItemGroup>
$ridProjItems
  </ItemGroup>
  <Target Name="BuildAll">
    <MSBuild Projects="@(RidProj)" Targets="Build" BuildInParallel="true" />
$pluginsStepXml  </Target>
</Project>
"@
    Set-Content -LiteralPath $buildAllProj -Value $buildAllXml -Encoding UTF8
    $r2rValue = if ($ReadyToRun) { 'true' } else { 'false' }
    $buildArgs = @(
        'msbuild', $buildAllProj, '/t:BuildAll', '-m', '--nologo', '-v:q',
        "-p:Configuration=$Configuration",
        "-p:RuntimeIdentifier=$RuntimeIdentifier",
        '-p:SelfContained=false',
        '-p:PublishSingleFile=false',
        '-p:PublishTrimmed=false',
        "-p:PublishReadyToRun=$r2rValue",
        '-p:UseArtifactsOutput=true',
        "-p:ArtifactsPath=$ArtifactsPath"
    )
    if ($TreatWarningsAsErrors) { $buildArgs += '-warnaserror' }
    if ($IncrementalLibraries) {
        $buildArgs += '-p:FuFuCodeIncrementalLibraries=true'
    } elseif (![string]::IsNullOrWhiteSpace($AppVersion)) {
        $buildArgs += @('-p:FuFuCodeIncrementalLibraries=false', "-p:FuFuCodeAppVersion=$AppVersion")
    }
    if ($DisableSourceLink) {
        $buildArgs += @('-p:EnableSourceLink=false', '-p:EmbedUntrackedSources=false')
    }
    if (![string]::IsNullOrWhiteSpace($PluginOutputMapFile)) {
        if (Test-Path -LiteralPath $PluginOutputMapFile) {
            Remove-Item -LiteralPath $PluginOutputMapFile -Force -ErrorAction SilentlyContinue
        }
        $buildArgs += "-p:PluginOutputMapFile=$PluginOutputMapFile"
    }
    & dotnet @buildArgs
    if ($LASTEXITCODE -ne 0) { throw "Unified parallel MSBuild failed ($Configuration, $RuntimeIdentifier)." }
}
