<#
Compiles the FuFuCode native Windows Setup SFX stub or Uninstall stub
(apps/FuFuCode/tools/fufucode-setup-stub/setup_stub.c).
Supports both MinGW (gcc + windres) and MSVC BuildTools (cl.exe + rc.exe),
with content-addressed caching under <MainRepoRoot>/tmp/native-host-cache.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidateSet('sfx', 'uninstall')][string]$Role,
    [Parameter(Mandatory = $true)][string]$Destination,
    [string]$AppVersion = '',
    [string]$ProductName = '',
    [string]$InternalName = ''
)
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $PSScriptRoot 'native-build-cache.ps1')

$stubDir = Join-Path $root 'apps\FuFuCode\tools\fufucode-setup-stub'
$destFull = [IO.Path]::GetFullPath($Destination)
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $destFull) | Out-Null

if ([string]::IsNullOrWhiteSpace($ProductName)) {
    $ProductName = if ($Role -eq 'sfx') { 'FuFuCode Setup' } else { 'FuFuCode Uninstaller' }
}
if ([string]::IsNullOrWhiteSpace($InternalName)) {
    $InternalName = [IO.Path]::GetFileName($destFull)
}
if ([string]::IsNullOrWhiteSpace($AppVersion)) {
    $AppVersion = Resolve-RepoDefaultVersion -RepoRoot $root
}
$ver = ConvertTo-VersionParts -AppVersion $AppVersion
$numeric = $ver.Csv
$numericString = $ver.Text

$toolchain = Resolve-NativeToolchain
if (!$toolchain) {
    throw 'Neither MinGW (gcc + windres) nor Visual Studio C++ Build Tools (vcvars64.bat) was found.'
}

$inputFiles = @(
    (Join-Path $stubDir 'setup_stub.c'),
    (Join-Path $stubDir 'zip_inflate.h'),
    (Join-Path $stubDir 'setup_stub.rc'),
    (Join-Path $PSScriptRoot 'build-setup-stub.ps1'),
    (Join-Path $root 'apps\FuFuCode\assets\icon\fufucode.ico'),
    (Join-Path $root 'apps\FuFuCode\src\FuFuCode.App\app.manifest')
)
$cacheKey = Get-NativeBinaryCacheKey -TargetKind 'setup-stub' -Role $Role -NumericVersion $numericString `
    -ProductName $ProductName -InternalName $InternalName -ToolchainIdentity $toolchain.Identity -InputFiles $inputFiles
$cacheDir = Get-NativeBinaryCacheDirectory -RepoRoot $root
$cacheFile = Join-Path $cacheDir "$cacheKey.exe"

if (Test-Path -LiteralPath $cacheFile -PathType Leaf) {
    Copy-Item -LiteralPath $cacheFile -Destination $destFull -Force
    Write-Host "Setup stub ($Role): $destFull (v$numericString, cached)"
    return
}

$roleDefine = if ($Role -eq 'sfx') { 'FUFUCODE_SETUP_SFX' } else { 'FUFUCODE_UNINSTALL_STUB' }
$tempDir = Join-Path ([IO.Path]::GetTempPath()) ('fufucode-setup-stub-' + $Role + '-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $tempDir | Out-Null
try {
    $header = @(
        "#define VER_FILEVERSION_CSV $numeric"
        "#define VER_FILEVERSION_STR `"$numericString\0`""
        "#define VER_PRODUCTVERSION_CSV $numeric"
        "#define VER_PRODUCTVERSION_STR `"$numericString\0`""
        "#define VER_PRODUCT_NAME `"$ProductName\0`""
        "#define VER_INTERNAL_NAME `"$InternalName\0`""
    )
    Set-Content -LiteralPath (Join-Path $tempDir 'version-overrides.h') -Value $header -Encoding Ascii

    if ($toolchain.Kind -eq 'gcc') {
        $resObj = Join-Path $tempDir 'setup_res.o'
        $rcArgs = @('-I', $tempDir, '-DFUFUCODE_USE_VERSION_OVERRIDES', 'setup_stub.rc', '-o', $resObj)
        $ccArgs = @('-O2', '-s', '-Wall', '-Wextra', '-municode', '-mwindows',
            '-DUNICODE', '-D_UNICODE', "-D$roleDefine",
            'setup_stub.c', $resObj, '-o', $destFull, '-ladvapi32', '-luser32', '-lshell32')

        Push-Location $stubDir
        try {
            & $toolchain.WindresPath @rcArgs
            if ($LASTEXITCODE -ne 0) { throw "windres failed for $Role setup stub." }
            & $toolchain.GccPath @ccArgs
            if ($LASTEXITCODE -ne 0) { throw "gcc failed for $Role setup stub." }
        } finally {
            Pop-Location
        }
    } else {
        $resFile = Join-Path $tempDir 'setup.res'
        $objFile = Join-Path $tempDir 'setup.obj'
        $bat = @"
@echo off
set "PATH=%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\Wbem;%SystemRoot%\System32\WindowsPowerShell\v1.0"
call "$($toolchain.VcvarsPath)" >nul
if errorlevel 1 exit /b 1
cd /d "$stubDir" || exit /b 1
rc /nologo /I "$tempDir" /DFUFUCODE_USE_VERSION_OVERRIDES /fo "$resFile" setup_stub.rc || exit /b 1
cl /nologo /O2 /W3 /WX /DUNICODE /D_UNICODE /D$roleDefine setup_stub.c /Fo"$objFile" /Fe"$destFull" /link /SUBSYSTEM:WINDOWS "$resFile" advapi32.lib user32.lib shell32.lib || exit /b 1
"@
        $batPath = Join-Path $tempDir 'build.cmd'
        Set-Content -LiteralPath $batPath -Value $bat -Encoding Ascii
        & cmd.exe /d /c "`"$batPath`""
        if ($LASTEXITCODE -ne 0) { throw "MSVC compile failed for $Role setup stub." }
    }

    if (!(Test-Path -LiteralPath $destFull -PathType Leaf)) {
        throw "Setup stub binary was not produced: $destFull"
    }
    Save-NativeBinaryCache -BinaryPath $destFull -CacheFile $cacheFile
} finally {
    Remove-Item -LiteralPath $tempDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Setup stub ($Role): $destFull (v$numericString)"
