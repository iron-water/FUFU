<#
Launches FuFuCode.Setup in pure MOCK preview mode (--preview, zero disk/registry writes).
Allows instant live inspection of:
  - All 6 install acts (click top step pills to jump freely, mock E6 compatibility alert, mock install show)
  - Live top-bar toggle between local 3D VRM avatar and GitHub default Hi-Bit Pixel Miku
  - Twilight Farewell Uninstall preview and Plain Fluent fallback preview

Usage:
  pwsh eng/packaging/preview-setup.ps1                # Auto-loads local VRM if present (can toggle to Pixel in UI)
  pwsh eng/packaging/preview-setup.ps1 -PixelOnly     # Pure GitHub default Pixel Miku mode
  pwsh eng/packaging/preview-setup.ps1 -Uninstall     # Open directly in Twilight Farewell Uninstall preview
  pwsh eng/packaging/preview-setup.ps1 -Plain         # Open Plain Fluent fallback preview
#>
[CmdletBinding()]
param(
    [string]$AvatarPath = '',
    [switch]$PixelOnly,
    [switch]$Uninstall,
    [switch]$Plain,
    [switch]$NoBuild,
    [switch]$Wait
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$stageDir = Join-Path $root 'tmp/setup-preview'
$artifacts = Join-Path $root 'tmp/artifacts-setup-preview'

if (-not $NoBuild -or !(Test-Path -LiteralPath (Join-Path $stageDir 'FuFuCode.Setup.dll') -PathType Leaf)) {
    Write-Host 'Staging FuFuCode.Setup mock preview...'
    $fancyRaw = Join-Path $root 'tmp/setup-preview-fancy-raw'
    if (Test-Path -LiteralPath $stageDir) { Remove-Item -LiteralPath $stageDir -Recurse -Force }
    if (Test-Path -LiteralPath $fancyRaw) { Remove-Item -LiteralPath $fancyRaw -Recurse -Force }

    & dotnet publish (Join-Path $root 'apps/FuFuCode/src/FuFuCode.Setup/FuFuCode.Setup.csproj') `
        -c Release -r win-x64 --artifacts-path $artifacts --self-contained false -o $stageDir --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Failed to publish FuFuCode.Setup.' }

    & dotnet publish (Join-Path $root 'apps/FuFuCode/src/FuFuCode.Setup.Fancy/FuFuCode.Setup.Fancy.csproj') `
        -c Release -r win-x64 --artifacts-path $artifacts --self-contained false -o $fancyRaw --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw 'Failed to publish FuFuCode.Setup.Fancy.' }

    $fancyDir = Join-Path $stageDir 'fancy'
    New-Item -ItemType Directory -Force -Path $fancyDir | Out-Null
    $rootFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    Get-ChildItem -LiteralPath $stageDir -File | ForEach-Object { [void]$rootFiles.Add($_.Name) }
    Get-ChildItem -LiteralPath $fancyRaw -File | Where-Object { $_.Extension -ine '.pdb' -and -not $rootFiles.Contains($_.Name) } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $fancyDir $_.Name) -Force
    }
    Remove-Item -LiteralPath $fancyRaw -Recurse -Force -ErrorAction SilentlyContinue
}

$setupExe = Join-Path $stageDir 'FuFuCode.Setup.exe'
$setupDll = Join-Path $stageDir 'FuFuCode.Setup.dll'
$launchArgs = [Collections.Generic.List[string]]::new()
if (!(Test-Path -LiteralPath $setupExe -PathType Leaf)) {
    $launchArgs.Add($setupDll)
}
$launchArgs.Add('--preview')
if ($Uninstall) { $launchArgs.Add('--uninstall') }
if ($Plain) { $launchArgs.Add('--plain') }

if (-not $PixelOnly) {
    $resolvedAvatar = $AvatarPath
    if ([string]::IsNullOrWhiteSpace($resolvedAvatar)) {
        $localAvatars = Join-Path $env:LOCALAPPDATA 'FuFuVrm\Preview\avatars'
        if (Test-Path -LiteralPath $localAvatars -PathType Container) {
            $firstVrm = Get-ChildItem -LiteralPath $localAvatars -Filter '*.vrm' -File -ErrorAction SilentlyContinue | Select-Object -First 1
            if ($firstVrm) { $resolvedAvatar = $firstVrm.FullName }
        }
    }
    if (![string]::IsNullOrWhiteSpace($resolvedAvatar) -and (Test-Path -LiteralPath $resolvedAvatar -PathType Leaf)) {
        $launchArgs.Add('--avatar')
        $launchArgs.Add($resolvedAvatar)
        Write-Host "Local 3D VRM attached (toggleable to Pixel Miku in top bar): $([IO.Path]::GetFileName($resolvedAvatar))"
    }
}

$quotedArgs = @($launchArgs | ForEach-Object {
    if ($_ -match '[\s"]') { '"' + ($_ -replace '"', '\"') + '"' } else { $_ }
})

$targetExe = if (Test-Path -LiteralPath $setupExe -PathType Leaf) { $setupExe } else { (Get-Command dotnet -ErrorAction Stop).Source }
if ($Wait) {
    Write-Host 'Running FuFuCode.Setup in MOCK preview mode (zero disk/registry modifications; close window to exit)...'
    Start-Process -FilePath $targetExe -ArgumentList $quotedArgs -WorkingDirectory $stageDir -Wait
} else {
    Start-Process -FilePath $targetExe -ArgumentList $quotedArgs -WorkingDirectory $stageDir
    Write-Host 'Launched FuFuCode.Setup in MOCK preview mode (zero disk/registry modifications).'
}
