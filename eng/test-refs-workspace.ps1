[CmdletBinding(DefaultParameterSetName='Scenarios')]
param(
    [Parameter(Mandatory)][string]$DevDrive,
    [Parameter(ParameterSetName='Scenarios')][switch]$Benchmark,
    [Parameter(ParameterSetName='Scenarios')][switch]$Quick,
    [Parameter(ParameterSetName='Scenarios')][switch]$Quota,
    [Parameter(Mandatory,ParameterSetName='HotPaths')][switch]$HotPaths,
    [Parameter(ParameterSetName='HotPaths')][ValidateRange(1,300000)][int]$Files=10000,
    [Parameter(ParameterSetName='HotPaths')][ValidateRange(1,20)][int]$Samples=7,
    [Parameter(ParameterSetName='HotPaths')][ValidateSet('deep','wide')][string]$Shape='deep',
    [string]$FuFuReFSCheckout=''
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildProps=@()
if($FuFuReFSCheckout){
    if(!(Test-Path -LiteralPath $FuFuReFSCheckout -PathType Container)){throw "FuFuReFSCheckout not found: $FuFuReFSCheckout"}
    $checkout=(Resolve-Path -LiteralPath $FuFuReFSCheckout).Path
    $required=@('src/FuFuReFS/FuFuReFS.csproj','src/FuFuReFS.Store/FuFuReFS.Store.csproj','src/FuFuReFS.Store/BranchMerge.cs','src/FuFuReFS.Store/DeferredFork.cs','LICENSE')
    $missing=@($required|Where-Object{!(Test-Path -LiteralPath (Join-Path $checkout $_) -PathType Leaf)})
    if($missing.Count){throw "FuFuReFS checkout missing required files: $($missing -join ', ')"}
    $commit=(& git -C $checkout rev-parse HEAD 2>$null)
    $dirty=(& git -C $checkout status --porcelain 2>$null)
    Write-Host "FuFuReFSCheckout=$checkout commit=$commit dirty=$([bool]$dirty)" -ForegroundColor Cyan
    $buildProps+="-p:FuFuReFSCheckout=$checkout"
}
$artifacts=Join-Path $repo ('tmp/artifacts-refs-'+[Guid]::NewGuid().ToString('N').Substring(0,10))
$config=if ($HotPaths) {'Release'} else {'Debug'}
dotnet build (Join-Path $repo 'apps/FuFuCode/tests/FuFuCode.Host.Tests') -c $config --artifacts-path $artifacts --nologo -v:q @buildProps
if($LASTEXITCODE){exit $LASTEXITCODE}
$entry=Join-Path $artifacts ("bin/FuFuCode.Host.Tests/"+$config.ToLowerInvariant()+"/FuFuCode.Host.Tests.dll")
$volume=(Resolve-Path -LiteralPath $DevDrive).Path
if($HotPaths){dotnet $entry --workspace-hotpaths $volume $Files $Samples $Shape;exit $LASTEXITCODE}
$arguments=@('--workspace','--dev-drive',$volume)
if($Benchmark){$arguments+='--refs-bench'};if($Quick){$arguments+='--quick'}
dotnet $entry @arguments
if(!$LASTEXITCODE -and $Quota){dotnet $entry --clone-quota (Resolve-Path -LiteralPath $DevDrive).Path}
exit $LASTEXITCODE
