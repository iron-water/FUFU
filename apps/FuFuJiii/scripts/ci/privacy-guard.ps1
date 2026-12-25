<#
FuFuJiii entry point for the repository privacy & hygiene guard.

The rules live in exactly one place now: `eng/ci/privacy-guard.ps1` at the FUFU monorepo root
(paths there are repository-root-relative, e.g. `apps/FuFuJiii/docs/...`). This file only
resolves the monorepo root and forwards the call, so the documented FuFuJiii command keeps
working from `apps/FuFuJiii`:

  pwsh -NoProfile -File scripts/ci/privacy-guard.ps1
  pwsh -NoProfile -File scripts/ci/privacy-guard.ps1 -CommitRange origin/main..HEAD

Arguments (-RepoRoot / -CommitRange / -ScanDirectory) are passed straight through.
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$CommitRange = '',
    [string]$ScanDirectory = ''
)
$ErrorActionPreference = 'Stop'

function Find-MonorepoRoot {
    param([string]$Start)
    $dir = [IO.DirectoryInfo]::new($Start)
    while ($null -ne $dir) {
        if (Test-Path -LiteralPath (Join-Path $dir.FullName 'eng/ci/privacy-guard.ps1') -PathType Leaf) {
            return $dir.FullName
        }
        $dir = $dir.Parent
    }
    return ''
}

$root = if (-not [string]::IsNullOrWhiteSpace($RepoRoot)) {
    (Resolve-Path -LiteralPath $RepoRoot).Path
} else {
    Find-MonorepoRoot -Start $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($root)) {
    throw 'Cannot locate the monorepo root: no eng/ci/privacy-guard.ps1 above this script.'
}

$guard = Join-Path $root 'eng/ci/privacy-guard.ps1'

$guardArgs = @('-NoProfile', '-File', $guard, '-RepoRoot', $root)
if (-not [string]::IsNullOrWhiteSpace($CommitRange)) { $guardArgs += @('-CommitRange', $CommitRange) }
if (-not [string]::IsNullOrWhiteSpace($ScanDirectory)) {
    $scanAbs = if ([IO.Path]::IsPathRooted($ScanDirectory)) { $ScanDirectory } else { Join-Path (Get-Location).Path $ScanDirectory }
    $guardArgs += @('-ScanDirectory', $scanAbs)
}

$exeName = 'pwsh.exe'
if ($PSVersionTable.PSEdition -eq 'Core' -and -not $IsWindows) { $exeName = 'pwsh' }
$pwshExe = Join-Path $PSHOME $exeName
if (-not (Test-Path -LiteralPath $pwshExe -PathType Leaf)) {
    $cmd = Get-Command pwsh -ErrorAction SilentlyContinue
    if ($null -eq $cmd) { throw 'PowerShell 7 (pwsh) not found; cannot run eng/ci/privacy-guard.ps1.' }
    $pwshExe = $cmd.Source
}

& $pwshExe @guardArgs
exit $LASTEXITCODE
