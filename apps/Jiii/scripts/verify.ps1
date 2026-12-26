# Build on an Android-equipped host. Nothing is installed or uploaded.
[CmdletBinding()]
param(
    [switch]$Bundle,
    [switch]$CoreOnly,
    [string]$OutputDirectory,
    [string]$AndroidSdk,
    [string]$JavaRoot,
    [string]$AndroidNdkDir,
    [string]$ShizukuGradleCache,
    [string]$NativeGitPath,
    [string]$TailscaleNativeDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$state = $env:FUFU_JIII_HOME
if (!$state) { $state = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'Fufu/Jiii' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $state 'artifacts/packages' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if ($CoreOnly -and $Bundle) { throw 'Use -CoreOnly or -Bundle independently.' }
$work = Join-Path $state ('build/' + [guid]::NewGuid().ToString('N').Substring(0, 10))
[void][IO.Directory]::CreateDirectory($work)
function Invoke-JiiiDotNet {
    & dotnet @args
    if ($LASTEXITCODE) { throw "dotnet $($args[0]) failed ($LASTEXITCODE)" }
}
try {
    Invoke-JiiiDotNet test (Join-Path $root 'tests/Jiii.Core.Tests/Jiii.Core.Tests.csproj') -c Release --artifacts-path $work --nologo --verbosity quiet
    if ($CoreOnly) { return }
    if (!$AndroidSdk) {
        $candidates = @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT)
        if ($IsWindows) { $candidates += Join-Path $env:LOCALAPPDATA 'Android/Sdk' }
        $aapt = if ($IsWindows) { 'aapt2.exe' } else { 'aapt2' }
        foreach ($candidate in ($candidates | Where-Object { $_ } | Select-Object -Unique)) {
            if ((Test-Path -Path (Join-Path $candidate "build-tools/*/$aapt")) -and
                (Test-Path -LiteralPath (Join-Path $candidate 'platforms/android-37.2/android.jar'))) {
                $AndroidSdk = $candidate
                break
            }
        }
    }
    if (!$JavaRoot) {
        $JavaRoot = $env:JAVA_HOME
        if ($IsWindows -and (Test-Path 'C:/Program Files/Android/Android Studio/jbr/bin/java.exe')) { $JavaRoot = 'C:/Program Files/Android/Android Studio/jbr' }
    }
    if (!$ShizukuGradleCache) {
        $cache = Join-Path ($env:GRADLE_USER_HOME ?? (Join-Path $HOME '.gradle')) 'caches/modules-2/files-2.1'
        if (Test-Path -LiteralPath (Join-Path $cache 'dev.rikka.shizuku/api/13.1.5')) { $ShizukuGradleCache = $cache }
    }
    $props = @{AndroidSdkDirectory=$AndroidSdk; JavaSdkDirectory=$JavaRoot; AndroidNdkDir=$AndroidNdkDir;
        ShizukuGradleCache=$ShizukuGradleCache; NativeGitPath=$NativeGitPath; TailscaleNativeDir=$TailscaleNativeDir}
    $options = @('-p:AndroidKeyStore=false', '-p:AndroidBuildApplicationPackage=true')
    foreach ($key in $props.Keys) {
        if (!$props[$key]) { continue }
        $path = (Resolve-Path -LiteralPath $props[$key]).Path
        $options += "-p:$key=$path"
    }
    $formats = @('apk')
    if ($Bundle) { $formats += 'aab' }
    foreach ($format in $formats) {
        $configuration = if ($format -eq 'aab') { 'Release' } else { 'Debug' }
        Invoke-JiiiDotNet build (Join-Path $root 'src/Jiii.Android/Jiii.Android.csproj') -c $configuration --artifacts-path $work --nologo --verbosity quiet "-p:AndroidPackageFormats=$format" @options
        $files = @(Get-ChildItem -LiteralPath (Join-Path $work 'bin/Jiii.Android') -Recurse -File -Filter "*-Signed.$format")
        if ($files.Count -ne 1) { throw "Expected one signed $format, got $($files.Count)." }
        $verifyArgs = @($files[0].FullName, '--track', 'debian')
        if ($NativeGitPath) { $verifyArgs += @('--native-git', $NativeGitPath) }
        if ($TailscaleNativeDir) { $verifyArgs += @('--tailscale-dir', $TailscaleNativeDir) }
        & python -B (Join-Path $PSScriptRoot 'sandbox/verify_apk.py') @verifyArgs
        if ($LASTEXITCODE) { throw "Sandbox check failed for $format" }
        Copy-Item -LiteralPath $files[0].FullName -Destination (Join-Path $work "Jiii.$format")
    }
    [void][IO.Directory]::CreateDirectory($OutputDirectory)
    foreach ($format in $formats) {
        $out = Join-Path $OutputDirectory "Jiii.$format"
        Copy-Item -LiteralPath (Join-Path $work "Jiii.$format") -Destination $out -Force
        Write-Host "Verified preview $out  SHA256 $((Get-FileHash -LiteralPath $out).Hash)"
    }
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
