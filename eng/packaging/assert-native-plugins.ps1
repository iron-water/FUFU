<# Verify the staged tree, not just the project list: no private, optional or archived plugins in native hosts. #>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$PackageRoot)
$ErrorActionPreference = 'Stop'
$PackageRoot = (Resolve-Path -LiteralPath $PackageRoot).Path
$catalog = Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'plugins-catalog.psd1')
$bundled = @($catalog.Plugins | Where-Object { $_.BundledInNativeSetup -and !$_.LocalOnly })
$payloads = @(Get-ChildItem -LiteralPath (Join-Path $PackageRoot 'ext') -Force)
if (!$bundled.Count -or $payloads.Count -ne $bundled.Count) {
    throw "Unexpected bundled plugins: $($payloads.Name -join ', ')"
}

$allowed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($entry in $bundled) {
    $dir = Join-Path $PackageRoot $entry.StageSubdir
    $manifest = Get-Content -LiteralPath (Join-Path $dir 'manifest.json') -Raw -Encoding utf8 | ConvertFrom-Json
    if ($entry.StageSubdir -cne "ext/$($entry.Id)" -or $manifest.id -cne $entry.Id -or
        ![object]::Equals($manifest.enabledByDefault, $true)) {
        throw "Expected a default-enabled plugin at ext/$($entry.Id)."
    }
    foreach ($dll in @($entry.Dll) + @($entry.ExtraDlls)) {
        if (!$dll) { continue }
        $path = Join-Path $dir $dll
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing plugin assembly: $path" }
        [void]$allowed.Add([IO.Path]::GetFullPath($path))
    }
}

$stripFileName = if ($catalog.HostStripPatternsFile) { [string]$catalog.HostStripPatternsFile } else { 'host-strip-patterns.txt' }
$stripFilePath = Join-Path $PSScriptRoot $stripFileName
if (!(Test-Path -LiteralPath $stripFilePath -PathType Leaf)) {
    throw "Missing host strip pattern file: $stripFilePath"
}
$hostStripRules = @(Get-Content -LiteralPath $stripFilePath |
    ForEach-Object { $_.Trim() } |
    Where-Object { $_ -and -not $_.StartsWith('#') } |
    ForEach-Object {
        if ($_.EndsWith('*')) {
            [pscustomobject]@{ Token = $_.TrimEnd('*'); IsPrefix = $true }
        } else {
            [pscustomobject]@{ Token = $_; IsPrefix = $false }
        }
    })
if ($hostStripRules.Count -eq 0) {
    throw "Empty host strip pattern file: $stripFilePath"
}

function Test-MatchesHostStripRule([string]$FileName) {
    foreach ($rule in $hostStripRules) {
        if ($rule.IsPrefix) {
            if ($FileName.StartsWith($rule.Token, [StringComparison]::OrdinalIgnoreCase)) { return $true }
        } elseif ($FileName.Equals($rule.Token, [StringComparison]::OrdinalIgnoreCase)) {
            return $true
        }
    }
    return $false
}

# A bundled extension must still be a standalone payload, never a static App/CLI/FUI/daemon dependency.
foreach ($file in Get-ChildItem -LiteralPath $PackageRoot -Recurse -File -Filter '*.dll') {
    # The SDK is a shared host contract. A second copy inside ext/ would split type identity.
    $relative = [IO.Path]::GetRelativePath($PackageRoot, $file.FullName).Replace('\', '/')
    if ($relative -match '^(?:cli|(?:app|fui|host)(?:/versions/[^/]+)?)/FuFuCode\.Extensions\.Sdk\.dll$') { continue }
    if ($relative -match '^ext/' -and !$allowed.Contains($file.FullName) -and (Test-MatchesHostStripRule $file.Name)) {
        throw "Unexpected assembly in native package: $($file.FullName)"
    }
    if ($file.Name -match '^FuFuCode\.(AutoDev|Store)\.' -or $file.Name -like 'Microsoft.Web.WebView2.*' -or $file.Name -eq 'WebView2Loader.dll' -or
        (($file.Name -like 'FuFuCode.Extensions.*' -or $file.Name -eq 'FuFuCode.HeadlessUi.dll') -and !$allowed.Contains($file.FullName))) {
        throw "Unexpected assembly in native package: $($file.FullName)"
    }
}
