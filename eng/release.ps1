<#
Unified release CLI for FuFuCode:
  - Runs local preflight checks (privacy guard + docs check)
  - Detects version / release kind from build/Version.props
  - Pushes main (and optional annotated tag fufucode/vX.Y.Z) using proxy-safe OpenSSL + HTTP/1.1 settings
  - Dispatches .github/workflows/release-fufucode.yml with optional custom title / notes file / draft-only mode

Examples:
  pwsh eng/release.ps1 -DryRun
  pwsh eng/release.ps1 -Kind minor -Title "FuFuCode v3.1.0"
  pwsh eng/release.ps1 -Kind major -Tag -Title "Next Major" -Watch
#>
param(
    [ValidateSet('auto', 'minor', 'major')][string]$Kind = 'auto',
    [string]$Title = '',
    [string]$NotesFile = '',
    [switch]$Tag,
    [switch]$DraftOnly,
    [switch]$Watch,
    [switch]$SkipPreflight,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

function Set-GitProxySafeEnv {
    $env:GIT_CONFIG_COUNT = '2'
    $env:GIT_CONFIG_KEY_0 = 'http.sslBackend'
    $env:GIT_CONFIG_VALUE_0 = 'openssl'
    $env:GIT_CONFIG_KEY_1 = 'http.version'
    $env:GIT_CONFIG_VALUE_1 = 'HTTP/1.1'
}

if (!$SkipPreflight) {
    Write-Host '==> Preflight: privacy-guard.ps1' -ForegroundColor Cyan
    & pwsh -NoProfile -File (Join-Path $root 'eng/ci/privacy-guard.ps1')
    if ($LASTEXITCODE -ne 0) { throw 'Privacy guard failed.' }

    $checkDocs = Join-Path $root 'eng/check-docs.ps1'
    if (Test-Path -LiteralPath $checkDocs -PathType Leaf) {
        Write-Host '==> Preflight: check-docs.ps1' -ForegroundColor Cyan
        & pwsh -NoProfile -File $checkDocs
        if ($LASTEXITCODE -ne 0) { throw 'Documentation check failed.' }
    }
}

$decision = & (Join-Path $root 'eng/ci/detect-release.ps1') -RepoRoot $root -ForceKind $Kind
if ($null -eq $decision) { throw 'Release detection returned no result.' }
Write-Host '==> Release decision:' -ForegroundColor Cyan
$decision | Format-List

if (!$decision.should_release) {
    Write-Host "No release triggered: $($decision.reason)" -ForegroundColor Yellow
    exit 0
}

$branch = (& git -C $root rev-parse --abbrev-ref HEAD).Trim()
if ($branch -ne 'main') { throw "Releases must run from 'main' (current: '$branch')." }
$head = (& git -C $root rev-parse HEAD).Trim()
$short = $head.Substring(0, 8)
$tagName = [string]$decision.tag
$version = [string]$decision.version
$resolvedTitle = if ($Title) { $Title } else { "FuFuCode v$version" }

if ($DryRun) {
    Write-Host "[DryRun] branch=$branch head=$short tag=$tagName kind=$($decision.release_kind) title='$resolvedTitle' draftOnly=$DraftOnly pushTag=$Tag" -ForegroundColor Yellow
    exit 0
}

Set-GitProxySafeEnv
Write-Host "==> Pushing $branch ($short) to origin..." -ForegroundColor Cyan
& git -C $root push origin $branch
if ($LASTEXITCODE -ne 0) { throw "git push origin $branch failed." }

if ($Tag) {
    Write-Host "==> Creating & pushing annotated tag $tagName..." -ForegroundColor Cyan
    & git -C $root tag -a $tagName $head -m $resolvedTitle
    if ($LASTEXITCODE -ne 0) { throw "git tag $tagName failed." }
    & git -C $root push origin $tagName
    if ($LASTEXITCODE -ne 0) { throw "git push origin $tagName failed." }
} else {
    $argsList = @('workflow', 'run', 'release-fufucode.yml', '--ref', $branch, '-f', "release_kind=$Kind")
    if ($DraftOnly) { $argsList += @('-f', 'draft_only=true') }
    if ($Title) { $argsList += @('-f', "release_title=$Title") }
    if ($NotesFile) { $argsList += @('-f', "release_notes_path=$NotesFile") }
    Write-Host "==> Dispatching release-fufucode.yml ($($argsList -join ' '))..." -ForegroundColor Cyan
    & gh @argsList
    if ($LASTEXITCODE -ne 0) { throw 'gh workflow run release-fufucode.yml failed.' }
}

if ($Watch) {
    Start-Sleep -Seconds 6
    $runJson = & gh run list --workflow=release-fufucode.yml --limit 1 --json databaseId,url | ConvertFrom-Json
    if ($runJson -and $runJson.Count -gt 0) {
        $rid = $runJson[0].databaseId
        Write-Host "==> Watching run $rid ($($runJson[0].url))..." -ForegroundColor Cyan
        & gh run watch $rid --exit-status --interval 30
        if ($LASTEXITCODE -ne 0) { throw "Release workflow run $rid failed." }
    }
}
