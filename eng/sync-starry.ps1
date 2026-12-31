# Import only the pinned library and its license/attributes. Normal builds never fetch GitHub.
# -Revision <full SHA> advances a clean, verified mirror and its lock from the local checkout.
param([string]$Checkout, [switch]$VerifyOnly, [string]$Revision)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$pin = Get-Content -Raw -LiteralPath (Join-Path $root 'third_party/Starry.lock.json') | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($Checkout)) {
    # 总仓布局（C:\Projects\Fufu）：Starry 仍是独立仓，位于总仓外一层（C:\Projects\Starry）；
    # 也给 reference/ 本地克隆候选。
    $candidates = @((Join-Path $root '../Starry'), (Join-Path $root 'reference/Starry')) |
        Where-Object { Test-Path -LiteralPath $_ }
    foreach ($candidate in $candidates) {
        git -C $candidate cat-file -e "$($pin.commit)^{commit}" 2>$null
        if ($LASTEXITCODE -eq 0) { $Checkout = $candidate; break }
    }
    if ([string]::IsNullOrWhiteSpace($Checkout)) {
        $Checkout = if ($candidates.Count -gt 0) { $candidates[0] } else { Join-Path $root '../Starry' }
    }
}
$checkout = (Resolve-Path -LiteralPath $Checkout).Path
$required = @(
    '.gitattributes', 'build/Version.props', 'src/Starry/Trees.cs',
    'src/Starry/Starry.csproj',
    'src/Starry/BatchRead.cs',
    'src/Starry/SecurityAudit.cs',
    'src/Starry.Store/Starry.Store.csproj',
    'src/Starry.Store/BranchMerge.cs',
    'src/Starry.Store/DeferredFork.cs',
    'src/Starry.Store/BatchReads.cs',
    'src/Starry.Client/Starry.Client.csproj',
    'src/Starry.Client/DaemonClient.cs',
    'src/Starry.Daemon/Starry.Daemon.csproj',
    'src/Starry.Daemon/Program.cs',
    'LICENSE'
)
if ($pin.commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Pin a full commit in third_party/Starry.lock.json.' }
$origin = git -C $checkout remote get-url origin
if ($LASTEXITCODE -or (($origin -replace '^git@github.com:', 'https://github.com/') -replace '(\.git)?/$|\.git$','') -ne ($pin.repository -replace '\.git$','')) { throw 'Wrong upstream checkout.' }
$base = Join-Path $root 'third_party/Starry'
$previous = @{}
if ($Revision) {
    if ($VerifyOnly -or $Revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Supply a full local commit for an update without -VerifyOnly.' }
    $dirty = git -C $root status --porcelain -- third_party/Starry third_party/Starry.lock.json
    if ($LASTEXITCODE -or $dirty) { throw 'Commit or resolve local mirror changes before updating.' }
    $old = @(git -C $checkout ls-tree -r $pin.commit -- .gitattributes LICENSE build/Version.props src/Starry src/Starry.Store src/Starry.Client src/Starry.Daemon)
    if ($LASTEXITCODE -or !$old.Count) { throw 'Previous pinned revision unavailable.' }
    $current = @(git -C $root ls-tree -r HEAD:third_party/Starry)
    if ($LASTEXITCODE -or (Compare-Object $old $current -CaseSensitive)) { throw 'Committed mirror differs from its previous pin.' }
    foreach ($entry in $old) {
        if ($entry -cnotmatch '^100644 blob ([0-9a-f]{40})\t(.+)$') { throw 'Invalid previous mirror entry.' }
        $previous[$Matches[2]] = $Matches[1]
    }
    $pin.commit = $Revision
}
$entries = @(git -C $checkout ls-tree -r $pin.commit -- .gitattributes LICENSE build/Version.props src/Starry src/Starry.Store src/Starry.Client src/Starry.Daemon)
if ($LASTEXITCODE -or !$entries.Count) { throw 'Pinned source revision unavailable.' }
$files = @{}
foreach ($e in $entries) {
    if ($e -cnotmatch '^100644 blob ([0-9a-f]{40})\t(\.gitattributes|LICENSE|build/Version\.props|src/Starry(\.Store|\.Client|\.Daemon)?/[A-Za-z0-9.]+\.(cs|csproj))$') { throw "Unexpected upstream entry: $e" }
    $files[$Matches[2]] = $Matches[1]
}
# Reject incomplete source trees before changing the mirror.
$missing = @($required | Where-Object { !$files.ContainsKey($_) })
if ($missing.Count) { throw "Incomplete upstream tree, missing required Starry files: $($missing -join ', ')" }
# Never delete local changes or silently keep files removed upstream.
if (Test-Path -LiteralPath $base) {
    foreach ($f in Get-ChildItem -LiteralPath $base -File -Recurse -Force | Where-Object { $_.FullName -notmatch '[/\\](bin|obj)[/\\]' }) {
        $relative = [IO.Path]::GetRelativePath($base,$f.FullName).Replace('\','/')
        if (!$files.ContainsKey($relative) -and !$previous.ContainsKey($relative)) { throw "Unrecognized vendored file: $($f.FullName)" }
    }
    if (!$VerifyOnly -and (git -C $root status --porcelain -- third_party/Starry)) { throw 'Vendored sources have local changes.' }
}
if (!$VerifyOnly) {
    $paths = @($files.Keys) + @($previous.Keys | Where-Object { !$files.ContainsKey($_) })
    foreach ($path in $paths) {
        $local = "third_party/Starry/$path"
        if (Test-Path -LiteralPath (Join-Path $root $local)) {
            $expected = if ($Revision) { $previous[$path] } else { $files[$path] }
            $hash = git -C $root hash-object --no-filters -- $local
            if ($LASTEXITCODE -or $hash -cne $expected) { throw "Preserve differing mirror: $local" }
        }
    }
    $tmp = [IO.Directory]::CreateDirectory((Join-Path $root 'tmp')).FullName
    $zip = Join-Path $tmp ('starry-import-' + [guid]::NewGuid().ToString('N') + '.zip')
    try {
        $archivePaths = @('.gitattributes', 'LICENSE', 'build/Version.props', 'src/Starry', 'src/Starry.Store', 'src/Starry.Client', 'src/Starry.Daemon')
        git -C $checkout archive --format=zip "--output=$zip" $pin.commit -- $archivePaths
        if ($LASTEXITCODE) { throw 'Could not archive pinned sources.' }
        $archive = [IO.Compression.ZipFile]::OpenRead($zip)
        try {
            foreach ($path in $files.Keys) {
                $dest = Join-Path $base $path
                if ((Test-Path -LiteralPath $dest) -and (!$Revision -or $files[$path] -ceq $previous[$path])) { continue }
                [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest))
                [IO.Compression.ZipFileExtensions]::ExtractToFile($archive.GetEntry($path), $dest, $previous.ContainsKey($path))
            }
            foreach ($path in $previous.Keys) {
                if (!$files.ContainsKey($path)) { [IO.File]::Delete((Join-Path $base $path)) }
            }
        } finally { $archive.Dispose() }
    } finally { [IO.File]::Delete($zip) }
}
foreach ($path in $files.Keys) {
    $local = "third_party/Starry/$path"
    if (!(Test-Path -LiteralPath (Join-Path $root $local)) -or (git -C $root hash-object --path=$local -- $local) -cne $files[$path]) { throw "Upstream mismatch: $path" }
}
if ($Revision -and $Revision -cne (Get-Content -Raw -LiteralPath (Join-Path $root 'third_party/Starry.lock.json') | ConvertFrom-Json).commit) {
    $pin | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'third_party/Starry.lock.json') -Encoding utf8NoBOM
}
Write-Output "Verified $($files.Count) upstream blobs at $($pin.commit)"
