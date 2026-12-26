#requires -Version 7.0
<#
.SYNOPSIS
Run the optional Chrix manifest, loopback and Windows headless App tests.
.EXAMPLE
pwsh eng/test-chrix.ps1
.EXAMPLE
pwsh eng/test-chrix.ps1 -Repository D:\src\Chrix -ManifestOnly
.EXAMPLE
pwsh eng/test-chrix.ps1 -ChrixRoot ../Chrix
#>
[CmdletBinding(DefaultParameterSetName = 'Pinned')]
param(
    # Local Git object source only. Never build its working tree in pinned mode.
    [Parameter(ParameterSetName = 'Pinned')]
    [string]$Repository = (Join-Path $PSScriptRoot '../../Chrix'),
    # Explicit opt-in to the developer's live checkout, including uncommitted changes.
    [Parameter(Mandatory, ParameterSetName = 'Development')]
    [ValidateNotNullOrEmpty()][string]$ChrixRoot,
    [switch]$ManifestOnly
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-ChrixCommand([string]$Executable, [string[]]$Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable failed with exit code $LASTEXITCODE" }
}

$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$extension = Join-Path $repo 'extensions/fufucode/chrix'
$work = Join-Path ([IO.Path]::GetTempPath()) ('fufu-chrix-' + [guid]::NewGuid().ToString('N'))
# Resolve explicit relative paths against the caller's location, before entering the repo.
if ($PSCmdlet.ParameterSetName -eq 'Development') {
    $source = (Resolve-Path -LiteralPath $ChrixRoot).ProviderPath
} else {
    $Repository = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Repository)
}
$previousData = $env:FUFUCODE_DATA_ROOT
New-Item -ItemType Directory -Path $work | Out-Null
Push-Location -LiteralPath $repo
try {
    $env:FUFUCODE_DATA_ROOT = Join-Path $work 'data'
    if ($PSCmdlet.ParameterSetName -eq 'Pinned') {
        $lock = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'chrix.lock.json') | ConvertFrom-Json
        if ($lock.commit -cnotmatch '^[0-9a-f]{40}$' -or !$lock.paths.Count) { throw 'Invalid eng/chrix.lock.json' }
        if (!(Test-Path -LiteralPath $Repository -PathType Container)) {
            throw "Missing Chrix Git repository '$Repository'. Pass -Repository <local repo> for the pin or -ChrixRoot <checkout> for development."
        }
        $gitArgs = @('--no-optional-locks', '--no-replace-objects', '--no-lazy-fetch', '-C', $Repository)
        $commit = & git @gitArgs rev-parse --verify "$($lock.commit)^{commit}"
        if ($LASTEXITCODE -ne 0 -or $commit -cne $lock.commit) { throw "Chrix commit $($lock.commit) is required in $Repository" }
        Write-Host "Chrix pinned commit $commit"
        $archive = Join-Path $work 'source.zip'
        $source = Join-Path $work 'source'
        Invoke-ChrixCommand git ($gitArgs + @('archive', '--format=zip', "--output=$archive", $commit, '--') + $lock.paths)
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, $source)
        # Even when TEMP lives inside Fufu, stop all three upward MSBuild searches.
        foreach ($file in 'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props') {
            Set-Content -LiteralPath (Join-Path $work $file) -Value '<Project />'
        }
    } else {
        Write-Host "Chrix development checkout $source (live working tree)"
    }

    $ui = 'ui/Chrix.Ui/Chrix.Ui.csproj'
    foreach ($file in 'sdk/dotnet/Chrix.Sdk.csproj', $ui, 'ui/Chrix.Wayland/Avalonia/Chrix.Wayland.Avalonia.csproj',
        'ui/Chrix.Wayland/Protocol/Chrix.Wayland.Protocol.csproj', 'api/provider-v1/contract.json', 'api/machine-v1/openrpc.json',
        'tests/machine-v1/fake_server.py', 'tests/machine-v1/machinespec.py', 'tests/machine-v1/pipewin.py', 'tests/machine-v1/schema.py') {
        if (!(Test-Path -LiteralPath (Join-Path $source $file) -PathType Leaf)) { throw "Missing $file in Chrix source $source" }
    }
    Invoke-ChrixCommand python @('-E', '-s', '-B', (Join-Path $extension 'check_manifest.py'), $source)
    if ($ManifestOnly) { return }
    if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
        throw 'Chrix integration requires Windows x64. Use -ManifestOnly for the portable contract check.'
    }

    $artifacts = Join-Path $work 'artifacts'
    $build = @('-c', 'Release', '--artifacts-path', $artifacts, '--nologo', '-v:q',
        "-p:ChrixRoot=$source", "-p:ChrixUiRoot=$source", "-p:ChrixUiProject=$(Join-Path $source $ui)")
    $core = 'FuFuCode.Extensions.Chrix.Tests'
    $app = 'FuFuCode.Extensions.Chrix.App.Tests'
    Invoke-ChrixCommand dotnet (@('build', (Join-Path $extension "tests/$core.csproj")) + $build)
    Invoke-ChrixCommand dotnet @((Join-Path $artifacts "bin/$core/release/$core.dll"))
    Invoke-ChrixCommand dotnet (@('build', (Join-Path $extension "App/tests/$app.csproj")) + $build)
    $appOutput = Join-Path $artifacts 'bin/FuFuCode.Extensions.Chrix.App/release'
    Invoke-ChrixCommand dotnet @((Join-Path $artifacts "bin/$app/release/$app.dll"), $source, $appOutput, $artifacts)
} finally {
    Pop-Location
    $env:FUFUCODE_DATA_ROOT = $previousData
    Remove-Item -LiteralPath $work -Recurse -Force
}
