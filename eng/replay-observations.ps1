# Offline only. Supply a copied kernel JSONL. The optional snapshot store must contain the
# candidate and target generations from the same project. Missing evidence is never guessed.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Events,
    [string] $Store,
    [string] $Candidate,
    [string] $Target,
    [string] $ArtifactsPath = (Join-Path $PSScriptRoot '../tmp/artifacts-p2-observe'),
    [switch] $NoBuild
)
$ErrorActionPreference = 'Stop'
$inputs = @('--replay-observations', (Resolve-Path -LiteralPath $Events).ProviderPath)
if ($Store -or $Candidate -or $Target) {
    if (!$Store -or $Candidate -cnotmatch '^[0-9a-f]{32}$' -or $Target -cnotmatch '^[0-9a-f]{32}$') {
        throw 'Provide -Store, -Candidate and -Target together, using generation identifiers.'
    }
    $inputs += @((Resolve-Path -LiteralPath $Store).ProviderPath, $Candidate, $Target)
}
$ArtifactsPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ArtifactsPath)
if (!$NoBuild) {
    $project = Join-Path $PSScriptRoot '../apps/FuFuCode/tests/FuFuCode.Fumo.Tests/FuFuCode.Fumo.Tests.csproj'
    dotnet build $project --artifacts-path $ArtifactsPath -warnaserror --nologo -v:q | Out-Host
    if ($LASTEXITCODE) { throw 'Could not build observation replay.' }
}
$runner = Join-Path $ArtifactsPath 'bin/FuFuCode.Fumo.Tests/debug/FuFuCode.Fumo.Tests.dll'
if (!(Test-Path -LiteralPath $runner -PathType Leaf)) { throw 'Replay executable missing. Omit -NoBuild to build it.' }
dotnet $runner @inputs
if ($LASTEXITCODE) { throw "Observation replay unavailable (exit $LASTEXITCODE)." }
