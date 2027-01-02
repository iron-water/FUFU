<#
Assembles the single-file FuFuCode native Windows SFX installer:
  [sfx-stub.exe] + [FuFuCodeNative.zip] + [SetupOverlay.zip] + [48B FFSFX001 Trailer]

SetupOverlay.zip contains:
  - FuFuCode.Setup core (plain Avalonia fallback + install/uninstall engine)
  - Uninstall.exe (native unlocked uninstaller stub)
  - fancy/ (optional self-destructible Miku stage module + FuFuVrm + optional drop-in VRM avatar)

Completely replaces Inno Setup (zero external ISCC dependency).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$AppVersion,
    [Parameter(Mandatory = $true)][string]$PayloadZip,
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$RuntimeIdentifier = 'win-x64',
    [string]$ArtifactsPath = '',
    [switch]$FrameworkDependent,
    [switch]$NoRestore,
    [switch]$NoBuild,
    [string]$SetupAvatarPath = ''
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$payloadFull = [IO.Path]::GetFullPath($PayloadZip)
if (!(Test-Path -LiteralPath $payloadFull -PathType Leaf)) {
    throw "Payload zip not found: $payloadFull"
}
$destFull = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destFull) | Out-Null

if ([string]::IsNullOrWhiteSpace($ArtifactsPath)) {
    $ArtifactsPath = Join-Path $root "tmp/artifacts-setup-$RuntimeIdentifier"
}
$ArtifactsPath = [IO.Path]::GetFullPath($ArtifactsPath)

function Compute-Crc32([byte[]]$data) {
    [uint64]$crc = 0xFFFFFFFFUL
    foreach ($b in $data) {
        $crc = $crc -bxor [uint64]$b
        for ($bit = 0; $bit -lt 8; $bit++) {
            if (($crc -band 1UL) -ne 0UL) {
                $crc = ($crc -shr 1) -bxor 0xEDB88320UL
            } else {
                $crc = $crc -shr 1
            }
        }
    }
    return [uint32]($crc -bxor 0xFFFFFFFFUL)
}

$stageDir = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-sfx-stage-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

try {
    $sfxStub = Join-Path $stageDir 'sfx-stub.exe'
    $uninstallStub = Join-Path $stageDir 'Uninstall.exe'
    $overlayDir = Join-Path $stageDir 'overlay'
    $fancyRawDir = Join-Path $stageDir 'fancy-raw'
    $fancyDir = Join-Path $overlayDir 'fancy'
    New-Item -ItemType Directory -Force -Path $overlayDir, $fancyRawDir, $fancyDir | Out-Null

    $outBaseName = [IO.Path]::GetFileName($destFull)
    Write-Host "Building native C setup stubs (v$AppVersion)..."
    & (Join-Path $PSScriptRoot 'build-setup-stub.ps1') -Role sfx -Destination $sfxStub `
        -AppVersion $AppVersion -ProductName 'FuFuCode Setup' -InternalName $outBaseName
    if ($LASTEXITCODE -ne 0) { throw 'Failed to build SFX stub.' }

    & (Join-Path $PSScriptRoot 'build-setup-stub.ps1') -Role uninstall -Destination $uninstallStub `
        -AppVersion $AppVersion -ProductName 'FuFuCode Uninstaller' -InternalName 'Uninstall.exe'
    if ($LASTEXITCODE -ne 0) { throw 'Failed to build Uninstall stub.' }

    # Publish FuFuCode.Setup (plain core + engine)
    $setupProj = Join-Path $root 'apps\FuFuCode\src\FuFuCode.Setup\FuFuCode.Setup.csproj'
    $setupArgs = @('publish', $setupProj, '-c', 'Release', '-r', $RuntimeIdentifier,
        '--artifacts-path', $ArtifactsPath, '--self-contained', 'false', "-p:Version=$AppVersion", '-o', $overlayDir)
    if ($NoRestore) { $setupArgs += '--no-restore' }
    if ($NoBuild) { $setupArgs += '--no-build' }
    Write-Host "Publishing FuFuCode.Setup core..."
    & dotnet @setupArgs
    if ($LASTEXITCODE -ne 0) { throw 'Failed to publish FuFuCode.Setup.' }

    # Publish FuFuCode.Setup.Fancy (optional self-destructible stage module)
    $fancyProj = Join-Path $root 'apps\FuFuCode\src\FuFuCode.Setup.Fancy\FuFuCode.Setup.Fancy.csproj'
    $fancyArgs = @('publish', $fancyProj, '-c', 'Release', '-r', $RuntimeIdentifier,
        '--artifacts-path', $ArtifactsPath, '--self-contained', 'false', "-p:Version=$AppVersion", '-o', $fancyRawDir)
    if ($NoRestore) { $fancyArgs += '--no-restore' }
    if ($NoBuild) { $fancyArgs += '--no-build' }
    Write-Host "Publishing FuFuCode.Setup.Fancy optional guide pack..."
    & dotnet @fancyArgs
    if ($LASTEXITCODE -ne 0) { throw 'Failed to publish FuFuCode.Setup.Fancy.' }

    # Strip non-Windows backends, PDBs, and redundant managed apphost from overlayDir
    $unusedPatterns = @(
        '*.pdb', 'FuFuCode.Setup.exe', 'Avalonia.X11.dll', 'Avalonia.FreeDesktop.dll',
        'Avalonia.FreeDesktop.AtSpi.dll', 'Avalonia.Native.dll', 'Tmds.DBus.Protocol.dll',
        'Avalonia.DesignerSupport.dll', 'Microsoft.DiaSymReader.Native.amd64.dll'
    )
    foreach ($pat in $unusedPatterns) {
        Get-ChildItem -LiteralPath $overlayDir -Filter $pat -Recurse -File -ErrorAction SilentlyContinue | Remove-Item -Force
    }

    # Copy only fancy-specific files into overlay/fancy/ (avoid duplicating Avalonia/SkiaSharp already in overlay/)
    $overlayRootFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    Get-ChildItem -LiteralPath $overlayDir -File | ForEach-Object { [void]$overlayRootFiles.Add($_.Name) }

    Get-ChildItem -LiteralPath $fancyRawDir -File | ForEach-Object {
        if ($_.Extension -ieq '.pdb') { return }
        if ($_.Name -in @('Avalonia.X11.dll', 'Avalonia.FreeDesktop.dll', 'Avalonia.FreeDesktop.AtSpi.dll',
                'Avalonia.Native.dll', 'Tmds.DBus.Protocol.dll', 'Avalonia.DesignerSupport.dll')) { return }
        if ($overlayRootFiles.Contains($_.Name)) { return }
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $fancyDir $_.Name) -Force
    }

    # Optional drop-in VRM avatar (for local/personal custom builds only; never committed in public repo)
    $hasBundledAvatar = $false
    if (![string]::IsNullOrWhiteSpace($SetupAvatarPath) -and (Test-Path -LiteralPath $SetupAvatarPath)) {
        $avatarDir = Join-Path $fancyDir 'avatar'
        New-Item -ItemType Directory -Force -Path $avatarDir | Out-Null
        if (Test-Path -LiteralPath $SetupAvatarPath -PathType Container) {
            Copy-Item -Path (Join-Path $SetupAvatarPath '*') -Destination $avatarDir -Recurse -Force
        } else {
            Copy-Item -LiteralPath $SetupAvatarPath -Destination (Join-Path $avatarDir 'guide.vrm') -Force
        }
        $hasBundledAvatar = $true
        Write-Host "Embedded optional drop-in setup avatar from: $SetupAvatarPath"
    }

    # Place Uninstall.exe stub inside overlay root so InstallExecutor deploys it to <InstallDir>\Uninstall.exe
    Copy-Item -LiteralPath $uninstallStub -Destination (Join-Path $overlayDir 'Uninstall.exe') -Force

    # Pack SetupOverlay.zip
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $overlayZip = Join-Path $stageDir 'SetupOverlay.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($overlayDir, $overlayZip, [IO.Compression.CompressionLevel]::Optimal, $false)

    # Concatenate: [sfx-stub.exe] + [PayloadZip] + [SetupOverlay.zip] + [48B FFSFX001 Trailer]
    $tmpOut = "$destFull.tmp-" + [Guid]::NewGuid().ToString('N')
    $fsOut = [IO.File]::Open($tmpOut, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try {
        function Copy-FileToStream([string]$srcPath, [IO.Stream]$dst) {
            $s = [IO.File]::OpenRead($srcPath)
            try { $s.CopyTo($dst) } finally { $s.Dispose() }
        }

        Copy-FileToStream $sfxStub $fsOut
        [uint64]$payloadOffset = [uint64]$fsOut.Position
        Copy-FileToStream $payloadFull $fsOut
        [uint64]$payloadSize = [uint64]$fsOut.Position - $payloadOffset

        [uint64]$bootOffset = [uint64]$fsOut.Position
        Copy-FileToStream $overlayZip $fsOut
        [uint64]$bootSize = [uint64]$fsOut.Position - $bootOffset

        [uint32]$flags = 0
        if (-not $FrameworkDependent) { $flags = $flags -bor 1 }
        if ($hasBundledAvatar) { $flags = $flags -bor 2 }

        $trailer = New-Object byte[] 48
        [Text.Encoding]::ASCII.GetBytes('FFSFX001').CopyTo($trailer, 0)
        [BitConverter]::GetBytes($bootOffset).CopyTo($trailer, 8)
        [BitConverter]::GetBytes($bootSize).CopyTo($trailer, 16)
        [BitConverter]::GetBytes($payloadOffset).CopyTo($trailer, 24)
        [BitConverter]::GetBytes($payloadSize).CopyTo($trailer, 32)
        [BitConverter]::GetBytes($flags).CopyTo($trailer, 40)
        $crc = Compute-Crc32 ($trailer[0..43])
        [BitConverter]::GetBytes($crc).CopyTo($trailer, 44)

        $fsOut.Write($trailer, 0, 48)
        $fsOut.Flush()
    } finally {
        $fsOut.Dispose()
    }

    [IO.File]::Move($tmpOut, $destFull, $true)

    # Verify trailer readback
    $verifyBytes = New-Object byte[] 48
    $vfs = [IO.File]::OpenRead($destFull)
    try {
        [void]$vfs.Seek(-48, [IO.SeekOrigin]::End)
        $read = $vfs.Read($verifyBytes, 0, 48)
        if ($read -ne 48 -or [Text.Encoding]::ASCII.GetString($verifyBytes, 0, 8) -ne 'FFSFX001') {
            throw 'Trailer readback magic check failed.'
        }
        $gotCrc = [BitConverter]::ToUInt32($verifyBytes, 44)
        $wantCrc = Compute-Crc32 ($verifyBytes[0..43])
        if ($gotCrc -ne $wantCrc) {
            throw 'Trailer readback CRC-32 check failed.'
        }
    } finally {
        $vfs.Dispose()
    }

    $finalSize = (Get-Item -LiteralPath $destFull).Length
    $overlaySize = (Get-Item -LiteralPath $overlayZip).Length
    Write-Host ("Native SFX installer built: {0} ({1:N2} MB; overlay={2:N2} MB, selfContained={3})" -f `
        $destFull, ($finalSize / 1MB), ($overlaySize / 1MB), (-not $FrameworkDependent))
} finally {
    Remove-Item -LiteralPath $stageDir -Recurse -Force -ErrorAction SilentlyContinue
}
