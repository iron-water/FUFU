param(
    [Parameter(Mandatory = $true)][string]$AppVersion,
    [Parameter(Mandatory = $true)][string]$OutName,
    [string]$IssName = 'FuFuCode-Native.iss',
    [string]$PackageRoot,
    # 原生渠道的载荷目录名（相对 out/）；框架依赖瘦身版用 build-native-slim。
    [string]$PayloadRoot,
    # 清单文件由 package-native.ps1 提前写好时跳过默认写清单步骤。
    [switch]$NoManifest
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if ([string]::IsNullOrWhiteSpace($PackageRoot)) { $PackageRoot = Join-Path $root 'out/build-native' }
. (Join-Path $PSScriptRoot 'resolve-iscc.ps1')
$iscc = Resolve-InnoCompiler
$iss = Join-Path $PSScriptRoot $IssName
$integrity = Join-Path $PSScriptRoot 'integrity.ps1'

# Integrity manifest is part of the shipped payload and is installed by the installer.
if (-not $NoManifest) {
    & $integrity -Mode Write -PackageRoot $PackageRoot
    if ($LASTEXITCODE -ne 0) { throw 'integrity manifest generation failed' }
}

$lzmaThreads = if ($env:FUFUCODE_LZMA_THREADS -match '^\d+$') {
    [Math]::Clamp([int]$env:FUFUCODE_LZMA_THREADS, 1, 16)
} else {
    [Math]::Clamp([Environment]::ProcessorCount, 2, 8)
}
$defines = @("/DAppVersion=$AppVersion", "/DOutName=$OutName", "/DLzmaThreads=$lzmaThreads")
if (-not [string]::IsNullOrWhiteSpace($PayloadRoot)) { $defines += "/DPayloadRoot=$PayloadRoot" }
& $iscc $iss @defines
if ($LASTEXITCODE -ne 0) { throw "installer compilation failed for $AppVersion" }

Write-Host "built $OutName.exe"
