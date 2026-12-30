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
    [string]$StarryCheckout=''
)
$ErrorActionPreference='Stop'
$repo=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildProps=@()
if($StarryCheckout){
    if(!(Test-Path -LiteralPath $StarryCheckout -PathType Container)){throw "StarryCheckout not found: $StarryCheckout"}
    $checkout=(Resolve-Path -LiteralPath $StarryCheckout).Path
    $required=@('build/Version.props','src/Starry/Starry.csproj','src/Starry/BatchRead.cs','src/Starry/SecurityAudit.cs','src/Starry.Store/Starry.Store.csproj','src/Starry.Store/BranchMerge.cs','src/Starry.Store/DeferredFork.cs','src/Starry.Store/BatchReads.cs','src/Starry.Client/Starry.Client.csproj','src/Starry.Client/DaemonClient.cs','src/Starry.Daemon/Starry.Daemon.csproj','LICENSE')
    $missing=@($required|Where-Object{!(Test-Path -LiteralPath (Join-Path $checkout $_) -PathType Leaf)})
    if($missing.Count){throw "Starry checkout missing required files: $($missing -join ', ')"}
    $commit=(& git -C $checkout rev-parse HEAD 2>$null)
    $dirty=(& git -C $checkout status --porcelain 2>$null)
    Write-Host "StarryCheckout=$checkout commit=$commit dirty=$([bool]$dirty)" -ForegroundColor Cyan
    $buildProps+="-p:StarryCheckout=$checkout"
}
$artifacts=Join-Path $repo ('tmp/artifacts-refs-'+[Guid]::NewGuid().ToString('N').Substring(0,10))
$config=if ($HotPaths) {'Release'} else {'Debug'}
$daemonCheckout = if ($StarryCheckout) { $checkout } else { Join-Path $repo 'third_party/Starry' }
$daemonProj = Join-Path $daemonCheckout 'src/Starry.Daemon/Starry.Daemon.csproj'
$prevDaemonBin = $env:FUFUCODE_REFS_DAEMON_BIN
try {
    dotnet build (Join-Path $repo 'apps/FuFuCode/tests/FuFuCode.Host.Tests') -c $config --artifacts-path $artifacts --nologo -v:q @buildProps
    if($LASTEXITCODE){exit $LASTEXITCODE}
    if (Test-Path -LiteralPath $daemonProj -PathType Leaf) {
        dotnet build $daemonProj -c $config --artifacts-path $artifacts --nologo -v:q
        if($LASTEXITCODE){exit $LASTEXITCODE}
        $env:FUFUCODE_REFS_DAEMON_BIN = Join-Path $artifacts ("bin/Starry.Daemon/"+$config.ToLowerInvariant()+"/Starry.Daemon.dll")
    }
    $entry=Join-Path $artifacts ("bin/FuFuCode.Host.Tests/"+$config.ToLowerInvariant()+"/FuFuCode.Host.Tests.dll")
    $volume=(Resolve-Path -LiteralPath $DevDrive).Path
    if($HotPaths){dotnet $entry --workspace-hotpaths $volume $Files $Samples $Shape;exit $LASTEXITCODE}
    $arguments=@('--workspace','--dev-drive',$volume)
    if($Benchmark){$arguments+='--refs-bench'};if($Quick){$arguments+='--quick'}
    dotnet $entry @arguments
    if(!$LASTEXITCODE -and $Quota){dotnet $entry --clone-quota (Resolve-Path -LiteralPath $DevDrive).Path}
    exit $LASTEXITCODE
} finally {
    $env:FUFUCODE_REFS_DAEMON_BIN = $prevDaemonBin
    if (Test-Path -LiteralPath $artifacts) { Remove-Item -LiteralPath $artifacts -Recurse -Force -ErrorAction SilentlyContinue }
}
