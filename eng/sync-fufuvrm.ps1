# Import only the pinned FuFuVrm libraries (FuFuVrm / FuFuVrm.Avalonia / FuFuVrm.Stage) and build props.
# Normal builds never fetch GitHub. Excludes *.md, samples, tests, tools, and local model assets.
# -Revision <full SHA> advances a clean, verified mirror and its lock from the local checkout.
param([string]$Checkout, [switch]$VerifyOnly, [string]$Revision)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$pin = Get-Content -Raw -LiteralPath (Join-Path $root 'third_party/FuFuVrm.lock.json') | ConvertFrom-Json
if ([string]::IsNullOrWhiteSpace($Checkout)) {
    $candidates = @((Join-Path $root '../FuFuVrm'), (Join-Path $root 'reference/FuFuVrm')) |
        Where-Object { Test-Path -LiteralPath $_ }
    foreach ($candidate in $candidates) {
        git -C $candidate cat-file -e "$($pin.commit)^{commit}" 2>$null
        if ($LASTEXITCODE -eq 0) { $Checkout = $candidate; break }
    }
    if ([string]::IsNullOrWhiteSpace($Checkout)) {
        $Checkout = if ($candidates.Count -gt 0) { $candidates[0] } else { Join-Path $root '../FuFuVrm' }
    }
}
$checkout = (Resolve-Path -LiteralPath $Checkout).Path
$required = @(
    '.gitattributes',
    'Directory.Build.props',
    'src/FuFuVrm/FuFuVrm.csproj',
    'src/FuFuVrm/Character/CharacterController.cs',
    'src/FuFuVrm/Character/CharacterActionPlayer.cs',
    'src/FuFuVrm.Avalonia/FuFuVrm.Avalonia.csproj',
    'src/FuFuVrm.Avalonia/Rendering/VrmCharacterView.cs',
    'src/FuFuVrm.Stage/FuFuVrm.Stage.csproj',
    'src/FuFuVrm.Stage/Stage/PixelNeonStageCanvas.cs'
)
$archivePaths = @('.gitattributes', 'Directory.Build.props', 'src/FuFuVrm', 'src/FuFuVrm.Avalonia', 'src/FuFuVrm.Stage')

if ($pin.commit -cnotmatch '^[0-9a-f]{40}$') { throw 'Pin a full commit in third_party/FuFuVrm.lock.json.' }
$origin = git -C $checkout remote get-url origin
if ($LASTEXITCODE -or (($origin -replace '^git@github.com:', 'https://github.com/') -replace '(\.git)?/$|\.git$','') -ne ($pin.repository -replace '\.git$','')) { throw 'Wrong upstream checkout.' }
$base = Join-Path $root 'third_party/FuFuVrm'
$oldPin = $pin.commit
$previous = @{}
if ($Revision) {
    if ($VerifyOnly -or $Revision -cnotmatch '^[0-9a-f]{40}$') { throw 'Supply a full local commit for an update without -VerifyOnly.' }
    $dirty = git -C $root status --porcelain -- third_party/FuFuVrm third_party/FuFuVrm.lock.json
    if ($LASTEXITCODE -or $dirty) { throw 'Commit or resolve local mirror changes before updating.' }
    $old = @(git -C $checkout ls-tree -r $pin.commit -- @archivePaths)
    if ($LASTEXITCODE -or !$old.Count) { throw 'Previous pinned revision unavailable.' }
    $current = @(git -C $root ls-tree -r HEAD:third_party/FuFuVrm)
    if ($LASTEXITCODE -or (Compare-Object $old $current -CaseSensitive)) { throw 'Committed mirror differs from its previous pin.' }
    foreach ($entry in $old) {
        if ($entry -cnotmatch '^100644 blob ([0-9a-f]{40})\t(.+)$') { throw 'Invalid previous mirror entry.' }
        $previous[$Matches[2]] = $Matches[1]
    }
    $pin.commit = $Revision
}
$entries = @(git -C $checkout ls-tree -r $pin.commit -- @archivePaths)
if ($LASTEXITCODE -or !$entries.Count) { throw 'Pinned source revision unavailable.' }
$files = @{}
foreach ($e in $entries) {
    if ($e -cnotmatch '^100644 blob ([0-9a-f]{40})\t(\.gitattributes|Directory\.Build\.props|src/FuFuVrm(\.Avalonia|\.Stage)?/[A-Za-z0-9._/-]+\.(cs|csproj))$') {
        throw "Unexpected upstream entry: $e"
    }
    $files[$Matches[2]] = $Matches[1]
}
$missing = @($required | Where-Object { !$files.ContainsKey($_) })
if ($missing.Count) { throw "Incomplete upstream tree, missing required FuFuVrm files: $($missing -join ', ')" }
if (Test-Path -LiteralPath $base) {
    foreach ($f in Get-ChildItem -LiteralPath $base -File -Recurse -Force | Where-Object { $_.FullName -notmatch '[/\\](bin|obj)[/\\]' }) {
        $relative = [IO.Path]::GetRelativePath($base,$f.FullName).Replace('\','/')
        if (!$files.ContainsKey($relative) -and !$previous.ContainsKey($relative)) { throw "Unrecognized vendored file: $($f.FullName)" }
    }
    if (!$VerifyOnly -and (git -C $root status --porcelain -- third_party/FuFuVrm)) { throw 'Vendored sources have local changes.' }
}
if (!$VerifyOnly) {
    $paths = @($files.Keys) + @($previous.Keys | Where-Object { !$files.ContainsKey($_) })
    foreach ($path in $paths) {
        $local = "third_party/FuFuVrm/$path"
        if (Test-Path -LiteralPath (Join-Path $root $local)) {
            $expected = if ($Revision) { $previous[$path] } else { $files[$path] }
            $hash = git -C $root hash-object --no-filters -- $local
            if ($LASTEXITCODE -or $hash -cne $expected) { throw "Preserve differing mirror: $local" }
        }
    }
    $tmp = [IO.Directory]::CreateDirectory((Join-Path $root 'tmp')).FullName
    $zip = Join-Path $tmp ('fufuvrm-import-' + [guid]::NewGuid().ToString('N') + '.zip')
    try {
        git -C $checkout archive --format=zip "--output=$zip" $pin.commit -- @archivePaths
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
    $local = "third_party/FuFuVrm/$path"
    if (!(Test-Path -LiteralPath (Join-Path $root $local)) -or (git -C $root hash-object --path=$local -- $local) -cne $files[$path]) { throw "Upstream mismatch: $path" }
}
if ($Revision -and $Revision -cne $oldPin) {
    $pin | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'third_party/FuFuVrm.lock.json') -Encoding utf8NoBOM
}
Write-Output "Verified $($files.Count) upstream FuFuVrm blobs at $($pin.commit)"
