<#
Deterministic public-repository privacy & hygiene guard (zero AI / zero external API calls).

Single repository-level version, run from the FUFU monorepo root. Every path it judges is
repository-root-relative (`git ls-tree -r --name-only HEAD`), so product-local rules carry
their app prefix instead of assuming "this repo IS the product".

Checks
  1. Local-only private paths must never be tracked or pushed:
       · at the repo root and directly under each app root (apps/FuFuCode, apps/FuFuJiii, apps/FuFuBot):
           dirs  docs/ fufucode/ labs/ android/ runtime/ reference/ references/ out/ tmp/ logs/ artifacts/
           files AGENTS.md CLAUDE.md GEMINI.md TODO.md local.dev.props adbkey adbkey.pub .maka-workspace.json
           dots  .claude/ .fufucode/ .devin/ .workbuddy/ .playwright-mcp/ .zcodeignore/ .tools/ .reference/ .fumo/
         The rule is anchored at the scope root and is NOT recursive, so public docs stay legal:
           apps/FuFuBot/docs/**            -> public documentation (docs is exempt for FuFuBot)
           apps/FuFuJiii/app/docs/**       -> public documentation
           apps/FuFuJiii/app/android/**    -> Flutter/Kotlin sources
         while the local-only per-product docs (apps/FuFuCode/docs/, apps/FuFuJiii/docs/) are violations.
         fufucode/ is checked under apps/FuFuCode only: at the repo root the name (case-insensitive)
         would collide with the pre-monorepo top-level FuFuCode/ prefix in pushed history.
       · anywhere in the tree: `*.local*` segments (x.local, x.local/…, x.local.cs, x.local.md).
  2. No sensitive credential / certificate files: .env*, *.pem *.p12 *.pfx *.key *.snk *.jks *.keystore.
  3. No hardcoded personal home paths (C:\Users\<real-user>\..., /home/<user>/...) in tracked text files.
  4. No literal <AvaloniaUILicenseKey> value (licensed Avalonia build: the key stays on the builder machine).

Usage
  pwsh -NoProfile -File eng/ci/privacy-guard.ps1
  pwsh -NoProfile -File eng/ci/privacy-guard.ps1 -CommitRange origin/main..HEAD
  pwsh -NoProfile -File eng/ci/privacy-guard.ps1 -ScanDirectory <dir>   # untracked working tree under <dir>

Exit code 0 = clean, 1 = findings (printed one per line).
#>
[CmdletBinding()]
param(
    [string]$RepoRoot = '',
    [string]$CommitRange = '',
    [string]$ScanDirectory = ''
)
$ErrorActionPreference = 'Stop'

# --------------------------------------------------------------------- repo root
function Resolve-RepoRoot {
    param([string]$Requested)
    if (-not [string]::IsNullOrWhiteSpace($Requested)) {
        return (Resolve-Path -LiteralPath $Requested).Path
    }
    # This file lives at <repo>/eng/ci/privacy-guard.ps1 -> default repo root is two levels up.
    $candidate = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
    if (Test-Path -LiteralPath (Join-Path $candidate '.git')) { return $candidate }
    $top = & git -C $PSScriptRoot rev-parse --show-toplevel 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($top)) { return $top.Trim() }
    return $candidate
}

$RepoRoot = Resolve-RepoRoot -Requested $RepoRoot

$findings = [System.Collections.Generic.List[string]]::new()
$rxOptions = [System.Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [System.Text.RegularExpressions.RegexOptions]::Compiled

function Join-RegexAlternation {
    param([string[]]$Names)
    if (-not $Names -or $Names.Count -eq 0) { return '' }
    return (($Names | ForEach-Object { [regex]::Escape($_) }) -join '|')
}

# --------------------------------------------------------------- 1. path rules
# 本地-only 名称表：只在「仓根」和「各产品根」这一层生效（锚定 + 不递归）。
$privateDirNames = @('docs', 'fufucode', 'labs', 'android', 'runtime', 'reference', 'references',
    'out', 'tmp', 'logs', 'artifacts')
$privateFileNames = @('AGENTS.md', 'CLAUDE.md', 'GEMINI.md', 'TODO.md', 'local.dev.props',
    'adbkey', 'adbkey.pub', '.maka-workspace.json')
$privateDotDirs = @('.claude', '.fufucode', '.devin', '.workbuddy', '.playwright-mcp', '.zcodeignore',
    '.tools', '.reference', '.fumo')

# 作用域 = 仓根相对前缀 + 该作用域里不算违规的例外名。
# 例外：
#   · apps/FuFuBot: docs 是公开文档（apps/FuFuBot/docs/**），不能一刀切禁 docs/
#   · <repo-root>: fufucode 是旧单仓时代的本地-only 目录，重组后它在 apps/FuFuCode/fufucode/
#     （已由 apps/FuFuCode 作用域覆盖）；仓根保留该名字会让大小写不敏感的规则撞上迁移前
#     历史路径的顶层前缀 FuFuCode/…（1942 条假阳性），故仓根不再列它。
$privateScopes = @(
    @{ Root = ''; Allow = @('fufucode') }
    @{ Root = 'apps/FuFuCode'; Allow = @() }
    @{ Root = 'apps/FuFuJiii'; Allow = @() }
    @{ Root = 'apps/FuFuBot'; Allow = @('docs') }
)

$protectedPathRules = [System.Collections.Generic.List[pscustomobject]]::new()

foreach ($scope in $privateScopes) {
    $root = [string]$scope.Root
    $allow = [string[]]@($scope.Allow)
    $label = if ($root) { "$root/" } else { '<repo-root>/' }
    $anchor = if ($root) { '^' + [regex]::Escape("$root/") } else { '^' }

    $dirs = @($privateDirNames | Where-Object { $allow -notcontains $_ })
    $dots = @($privateDotDirs | Where-Object { $allow -notcontains $_ })

    if ($dirs.Count -gt 0) {
        $protectedPathRules.Add([pscustomobject]@{
                Name  = "${label}local-only directory"
                Regex = [regex]::new(('{0}(?:{1})(?:/|$)' -f $anchor, (Join-RegexAlternation $dirs)), $rxOptions)
            })
    }
    if ($dots.Count -gt 0) {
        $protectedPathRules.Add([pscustomobject]@{
                Name  = "${label}local-only dot directory"
                Regex = [regex]::new(('{0}(?:{1})(?:/|$)' -f $anchor, (Join-RegexAlternation $dots)), $rxOptions)
            })
    }
}

# 本地-only 文件名：按整段名匹配，任意深度都算（AGENTS.md / CLAUDE.md / TODO.md / adbkey / local.dev.props …）
$protectedPathRules.Add([pscustomobject]@{
        Name  = 'local-only file name'
        Regex = [regex]::new(('(?:^|/)(?:{0})$' -f (Join-RegexAlternation $privateFileNames)), $rxOptions)
    })

# 任意深度：*.local* 段（x.local / x.local.cs / x.local/...）
$protectedPathRules.Add([pscustomobject]@{
        Name  = 'anywhere:*.local*'
        Regex = [regex]::new('\.local(?:\.|/|$)', $rxOptions)
    })

$sensitiveFileRegex = '(?i:(?:^|/)\.env(?:\.(?!example$|sample$|template$)[^/]+)?$|\.(?:pem|p12|pfx|key|snk|jks|keystore)$)'

function Test-ForbiddenPath {
    param([string]$RelativePath, [string]$Source)
    $norm = $RelativePath.Replace('\', '/') -replace '^\./', ''
    if ([string]::IsNullOrWhiteSpace($norm)) { return }
    foreach ($rule in $protectedPathRules) {
        if ($rule.Regex.IsMatch($norm)) {
            $findings.Add("[$Source] Protected local-only path must not enter the public repo: $norm (rule: $($rule.Name))")
            return
        }
    }
    if ($norm -cmatch $sensitiveFileRegex) {
        $findings.Add("[$Source] Sensitive env/key/certificate file must not enter the public repo: $norm")
    }
}

# --------------------------------------------------------------- file collection
$entries = [System.Collections.Generic.List[pscustomobject]]::new()

if ([string]::IsNullOrWhiteSpace($ScanDirectory)) {
    $treeOut = & git -c core.quotepath=false -C $RepoRoot ls-tree -r --name-only HEAD
    if ($LASTEXITCODE -ne 0) { throw "git ls-tree failed (exit $LASTEXITCODE)." }
    foreach ($p in $treeOut) {
        if ([string]::IsNullOrWhiteSpace($p)) { continue }
        $norm = $p.Trim()
        $entries.Add([pscustomobject]@{ Path = $norm; Full = (Join-Path $RepoRoot $norm) })
        Test-ForbiddenPath -RelativePath $norm -Source 'tree'
    }

    if (-not [string]::IsNullOrWhiteSpace($CommitRange)) {
        $histOut = & git -c core.quotepath=false -C $RepoRoot log --full-history --diff-merges=separate --no-renames --format= --name-only $CommitRange
        if ($LASTEXITCODE -ne 0) { throw "git log failed for range '$CommitRange' (exit $LASTEXITCODE)." }
        $seen = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($p in $histOut) {
            $trimmed = $p.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed) -or -not $seen.Add($trimmed)) { continue }
            Test-ForbiddenPath -RelativePath $trimmed -Source "history:$CommitRange"
        }
    }
} else {
    $scanRoot = (Resolve-Path -LiteralPath $ScanDirectory).Path
    # 目录模式下把路径还原成仓根相对，规则才和 git 模式一致
    $scanPrefix = ''
    $relToRepo = [IO.Path]::GetRelativePath($RepoRoot, $scanRoot).Replace('\', '/')
    if ($relToRepo -ne '.' -and -not $relToRepo.StartsWith('..')) { $scanPrefix = $relToRepo.TrimEnd('/') + '/' }

    foreach ($file in Get-ChildItem -LiteralPath $scanRoot -Recurse -File -Force) {
        $rel = [IO.Path]::GetRelativePath($scanRoot, $file.FullName).Replace('\', '/')
        if ($rel -like '.git/*') { continue }
        $rulePath = $scanPrefix + $rel
        $entries.Add([pscustomobject]@{ Path = $rulePath; Full = $file.FullName })
        Test-ForbiddenPath -RelativePath $rulePath -Source 'dir'
    }
}

# ------------------------------------------------------------ 2. content checks
$binaryExts = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($ext in @('.png','.jpg','.jpeg','.gif','.webp','.ico','.bmp','.svg','.woff','.woff2','.ttf','.otf','.eot',
    '.exe','.dll','.pdb','.so','.dylib','.a','.o','.obj','.lib','.bin','.zip','.gz','.tgz','.tar','.7z','.pdf','.mp3','.wav','.ogg','.mp4','.webm','.sqlite','.db')) {
    [void]$binaryExts.Add($ext)
}

$allowedUsers = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($u in @('test','user','users','alice','bob','charlie','dev','developer','demo','example','sample',
    'runner','runneradmin','ubuntu','admin','administrator','default','public','guest','username','yourname',
    'your-user','your_user','me','name','foo','bar','local','app','ci','bot','build','nobody','root','myuser','someone','akaMrNagar')) {
    [void]$allowedUsers.Add($u)
}

$homePathRegex = [regex]::new('(?:(?<![A-Za-z0-9_])(?i:[A-Z]:\\+Users\\+)([A-Za-z0-9._-]+)|(?<![A-Za-z0-9_])/(?:Users|home)/([A-Za-z0-9._-]+)/)', [System.Text.RegularExpressions.RegexOptions]::Compiled)
$licenseKeyRegex = [regex]::new('<AvaloniaUILicenseKey\b[^>]*>([^<$]+)</AvaloniaUILicenseKey>', [System.Text.RegularExpressions.RegexOptions]::IgnoreCase -bor [System.Text.RegularExpressions.RegexOptions]::Compiled)

# 守卫脚本自身含规则字面量（路径/正则/示例），不参与内容检查。
# 两个入口：eng/ci/privacy-guard.ps1 与 apps/FuFuJiii/scripts/ci/privacy-guard.ps1（转调本文件）。
$selfPathRegex = '(?i)(?:^|/)ci/privacy-guard\.ps1$'

foreach ($entry in $entries) {
    $norm = $entry.Path
    if ($norm -cmatch $selfPathRegex) { continue }
    $ext = [IO.Path]::GetExtension($norm)
    if ($binaryExts.Contains($ext)) { continue }

    $info = [IO.FileInfo]::new($entry.Full)
    if (-not $info.Exists -or $info.Length -gt 2MB) { continue }

    $lines = [IO.File]::ReadAllLines($entry.Full)
    for ($i = 0; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        foreach ($m in $homePathRegex.Matches($line)) {
            $user = if ($m.Groups[1].Success) { $m.Groups[1].Value } else { $m.Groups[2].Value }
            if ([string]::IsNullOrWhiteSpace($user) -or $user.StartsWith('.') -or $allowedUsers.Contains($user)) { continue }
            $findings.Add("[home-path] ${norm}:$($i + 1) contains hardcoded user home path ('$($m.Value)')")
        }
        foreach ($m in $licenseKeyRegex.Matches($line)) {
            $val = $m.Groups[1].Value.Trim()
            if (-not [string]::IsNullOrWhiteSpace($val)) {
                $findings.Add("[license-key] ${norm}:$($i + 1) embeds a literal AvaloniaUILicenseKey value")
            }
        }
    }
}

if ($findings.Count -gt 0) {
    Write-Host "Privacy guard FAILED with $($findings.Count) finding(s):" -ForegroundColor Red
    foreach ($f in $findings) { Write-Host "  - $f" -ForegroundColor Red }
    exit 1
}

Write-Host "Privacy guard PASSED ($($entries.Count) tracked files checked, 0 findings)."
exit 0
