<#
.SYNOPSIS
    docs 一致性守卫。把「写文档的规则」从散文变成可执行断言。

.DESCRIPTION
    六项检查（error 即失败，warn 只列出并受基线约束）：

      links     相对 Markdown 链接必须解析到真实文件或目录。
                现行面（docs 顶层、design/、operations/、FOR-HUMANS/、
                HUMAN-FEEDBACK/ 与根指令文件）及归档导航入口（archive/README.md、
                archive/records/{README,INDEX}.md）为 error；
                archive/ 内其余已冻结历史快照不改写原文、跳过相对深度链接校验。
      header    现行面文档头部 6 行内必须有日期与状态词（规则：docs/README.md 写作规则第 2 条）。
      orphan    现行面文档必须能从入口文件走到（BFS 沿相对链接）。
      dup-name  非 archive 目录不得出现同名 .md（同一事实源两份副本）。
      banned    现行面不得把已撤销的结构当现行结构描述：
                src/FuFuCode.Web、app/plugins-dist、GraphNativeExecutor、extensions/fufucode-bridge。
                同一行出现「已撤销/不存在/移除/历史」等词视为在描述历史，放行。
      coderef   源码、脚本、构建、测试里出现的 docs/**.md 路径必须存在。

    文档域：总仓 docs/ 为一域；产品文档搬至 docs/products/<产品>/，但源码根仍是
    apps/FuFuCode 与 apps/Jiii。产品文档内的相对链接按旧 apps/<产品>/docs 逻辑布局
    回退到应用根与仓根解析，源码里的 docs/**.md 短引用则落到对应的产品文档域。
    根域扫描排除 docs/products/。基线文件位于各文档域的 .docs-check-baseline.json，
    记录存量违规，只允许缩小：-UpdateBaseline 会整体重写，只应在确实清理过存量后手动执行。

.PARAMETER Root
    默认检查仓根、FuFuCode 与 Jiii。可传入指定源码根单独验证。

.PARAMETER Scope
    针对指定根选择 Repository、FuFuCode 或 Jiii 的文档和源码规则。

.PARAMETER UpdateBaseline
    按当前结果重写指定域的基线。无 -Root 和 -Scope 时沿用 FuFuCode 产品基线。

.PARAMETER Detailed
    打印每条 warn 与放行原因。

.PARAMETER All
    另外检查保留原位的 Amadeus 文档相对链接。

.EXAMPLE
    pwsh eng/check-docs.ps1
    pwsh eng/check-docs.ps1 -Detailed
    pwsh eng/check-docs.ps1 -All -Detailed
#>
[CmdletBinding()]
param(
    [string]$Root,
    [ValidateSet('Repository', 'FuFuCode', 'Jiii')][string]$Scope,
    [switch]$UpdateBaseline,
    [switch]$Detailed,
    [switch]$All
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$repoRootNorm = $repoRoot.TrimEnd('\', '/')
# 同一个检查器逐域执行；应用目录是源码根，产品文档物理位置是 docs/products/<产品>。
$roots = [ordered]@{
    Repository = $repoRoot
    FuFuCode = Join-Path $repoRoot 'apps/FuFuCode'
    Jiii = Join-Path $repoRoot 'apps/Jiii'
}
$domainDocs = [ordered]@{
    Repository = Join-Path $repoRoot 'docs'
    FuFuCode = Join-Path $repoRoot 'docs/products/fufucode'
    Jiii = Join-Path $repoRoot 'docs/products/jiii'
}
if (!$Root -and !$Scope -and !$UpdateBaseline) {
    $failed = $false
    foreach ($area in $roots.Keys) {
        $docDir = $domainDocs[$area]
        if ($area -ne 'Repository' -and !(Test-Path -LiteralPath $docDir -PathType Container)) {
            Write-Host "跳过 $area 的本地文档，未找到 $docDir"
            continue
        }
        & $PSCommandPath -Root $roots[$area] -Scope $area -Detailed:$Detailed -All:$All
        if ($LASTEXITCODE -ne 0) { $failed = $true }
    }
    exit [int]$failed
}
if (!$Scope) {
    $Scope = 'FuFuCode'
    if ($Root) {
        $full = (Resolve-Path -LiteralPath $Root).Path
        foreach ($area in $roots.Keys) {
            if ($full.Equals($roots[$area], [StringComparison]::OrdinalIgnoreCase)) { $Scope = $area }
        }
    }
}
if (!$Root) { $Root = $roots[$Scope] }
$Root = (Resolve-Path -LiteralPath $Root).Path
$sourceRoot = $Root.TrimEnd('\', '/')
$docsRoot = if ($Scope -eq 'Repository') { Join-Path $sourceRoot 'docs' } else { $domainDocs[$Scope] }
$docsRoot = $docsRoot.TrimEnd('\', '/')
$repoPrefix = $repoRootNorm + [IO.Path]::DirectorySeparatorChar
$rootNorm = $sourceRoot
$boundaryRoot = $repoRootNorm
if (-not ($sourceRoot.Equals($repoRootNorm, [StringComparison]::OrdinalIgnoreCase) -or
          $sourceRoot.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase) -or
          $docsRoot.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase))) {
    $boundaryRoot = $sourceRoot
}
$boundaryPrefix = $boundaryRoot + [IO.Path]::DirectorySeparatorChar
$baselinePath = Join-Path $docsRoot '.docs-check-baseline.json'
# 迁移期旧路径别名：旧 apps/<产品>/docs 链接落到新的 docs/products/<产品>。
$legacyDocsAliases = [ordered]@{
    (Join-Path $repoRoot 'apps/FuFuCode/docs') = $domainDocs['FuFuCode']
    (Join-Path $repoRoot 'apps/Jiii/docs') = $domainDocs['Jiii']
    (Join-Path $repoRoot 'apps/FuFuJiii/docs') = $domainDocs['Jiii']
}

# ---------------------------------------------------------------- 分类规则

# 现行面：读者会当作「现在就是这样」的文档
$currentSurface = @(
    'AGENTS.md', 'CLAUDE.md', 'GEMINI.md', 'README.md', 'README.zh-CN.md',
    'docs/*.md', 'docs/design/*.md', 'docs/operations/*.md',
    'docs/FOR-HUMANS/*.md', 'docs/FOR-HUMANS/**/*.md', 'docs/HUMAN-FEEDBACK/*.md'
)
# 证据面：带日期的快照，不改写历史，链接失效只 warn
$archivePrefix = 'docs/archive/'

# 入口文件：orphan 检查的起点（docs/... 相对文档域，其余相对源码根）
$entryFiles = @(
    'AGENTS.md', 'CLAUDE.md', 'GEMINI.md', 'README.md',
    'docs/README.md', 'docs/design/README.md', 'docs/operations/README.md',
    'docs/FOR-HUMANS/README.md', 'docs/HUMAN-FEEDBACK/README.md',
    'docs/archive/README.md', 'docs/archive/records/README.md'
)

# 描述历史时允许出现的已撤销结构名
$bannedPatterns = @(
    'src/FuFuCode\.Web', 'src\\FuFuCode\.Web',
    'app/plugins-dist', 'app\\plugins-dist',
    'GraphNativeExecutor',
    'extensions/fufucode-bridge'
)
$historyWords = '(已撤销|已廢除|已废除|不存在|不得据以|不得據以|历史|歷史|historical|superseded|移除|撤销|撤回|已删|已刪|archived|禁止|不得|不再|重写|重寫|现为|現為|已迁|已遷)'
# 追加式台账本身就是历史记录，不参与禁用词检查
$ledgerExclude = @('docs/decisions.md')

# 目录名分隔符统一成字符类，避免尾随反斜杠
$sep = '[/\\]'
$skipDirs = "(^|$sep)(bin|obj|node_modules|\.git|\.claude|tmp|out)($sep)"
$skipDocs = '^docs/archive/design/ext-remnants/'
$extraLinkDocs = @()
$codeDirs = @('src', 'tests', 'scripts', 'build', 'fufucode', 'tools')
$codePatterns = @('*.cs', '*.ps1', '*.psm1', '*.psd1', '*.csproj', '*.props', '*.targets', '*.axaml')
if ($Scope -eq 'Jiii') {
    # Flutter 已退役：源码根只保留 .NET 的 src/tests、共享资产与脚本，不再扫描旧 app/。
    $bannedPatterns = @('artifacts/releases/FuFuJiii-notification-replies-debug\.apk',
        'artifacts/current-candidate/FuFuJiii-current-debug\.apk', 'docs/tasks/')
    $historyWords += '|不在磁盘|archive|归档|歸檔|原为|原為|旧版|舊版|旧路径|舊路徑|未实现|尚未|提案|0 行业务连线|零连线'
    $ledgerExclude += 'docs/user-directives.md'
    $skipDirs += "|(^|$sep)(build|\.reference|artifacts)($sep)"
    $skipDocs = '^docs/archive/design/prototypes/'
    $codeDirs = @('src', 'tests', 'scripts', 'shared', '.github')
    $codePatterns += @('*.java', '*.go', '*.xml', '*.py', '*.yml', '*.yaml', '*.md')
} elseif ($Scope -eq 'Repository') {
    $currentSurface += 'docs/**.md'
    $codeDirs = @()
}

# ---------------------------------------------------------------- 工具函数

$script:pathCache = @{}

function Test-PathCached {
    param([string]$Path)
    if ($script:pathCache.ContainsKey($Path)) { return $script:pathCache[$Path] }
    $exists = Test-Path -LiteralPath $Path
    $script:pathCache[$Path] = $exists
    return $exists
}

function Test-UnderRoot {
    param([string]$Full, [string]$Base)
    if (!$Full -or !$Base) { return $false }
    $f = $Full.TrimEnd('\', '/')
    $b = $Base.TrimEnd('\', '/')
    return $f.Equals($b, [StringComparison]::OrdinalIgnoreCase) -or
        $f.StartsWith($b + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)
}

function Get-RepoRelative {
    param([string]$Full)
    $norm = [IO.Path]::GetFullPath($Full).TrimEnd('\', '/')
    if ($norm.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
        return ([IO.Path]::GetRelativePath($repoRootNorm, $norm) -replace '\\', '/')
    }
    if ($norm.Equals($repoRootNorm, [StringComparison]::OrdinalIgnoreCase)) { return '' }
    return $norm -replace '\\', '/'
}

function Get-CheckRel {
    param([string]$Full)
    $norm = [IO.Path]::GetFullPath($Full).TrimEnd('\', '/')
    if (Test-UnderRoot $norm $docsRoot) {
        $sub = ([IO.Path]::GetRelativePath($docsRoot, $norm) -replace '\\', '/')
        return "docs/$sub"
    }
    if (Test-UnderRoot $norm $sourceRoot) {
        return ([IO.Path]::GetRelativePath($sourceRoot, $norm) -replace '\\', '/')
    }
    return Get-RepoRelative $norm
}

function Test-InSurface {
    param([string]$Rel, [string[]]$Patterns)
    foreach ($p in $Patterns) {
        $re = '^' + ($p -replace '\.', '\.' -replace '\*\*', '__GLOBSTAR__' -replace '\*', '[^/]*' -replace '__GLOBSTAR__', '.*') + '$'
        if ($Rel -match $re) { return $true }
    }
    return $false
}

function Get-MarkdownLinks {
    param([string]$Text)
    $links = [regex]::Matches($Text, '\]\(\s*<?([^)>\s]+)>?(?:\s+"[^"]*")?\s*\)') |
        ForEach-Object { $_.Groups[1].Value }
    $links += [regex]::Matches($Text, '(?m)^\s{0,3}\[[^\]]+\]:\s*<?([^>\s]+)>?') |
        ForEach-Object { $_.Groups[1].Value }
    return $links
}

function Resolve-DocLink {
    param([string]$BaseFile, [string]$Target)
    if ($Target -match '^(https?:|mailto:|ftp:|#|//)') { return $null }
    $t = ($Target -split '#')[0]
    if (-not $t) { return $null }
    $t = $t -replace ':\d+(-\d+)?$', ''
    $t = [Uri]::UnescapeDataString($t)
    $baseDir = Split-Path -Parent $BaseFile
    $candidates = New-Object 'System.Collections.Generic.List[string]'
    $candidateSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
    $addCandidate = {
        param([string]$Path)
        if ([string]::IsNullOrWhiteSpace($Path)) { return }
        try { $full = [IO.Path]::GetFullPath($Path).TrimEnd('\', '/') } catch { return }
        if ($candidateSet.Add($full)) { [void]$candidates.Add($full) }
    }
    & $addCandidate (Join-Path $baseDir $t)
    $initial = @($candidates)
    foreach ($c in $initial) {
        # 产品文档里的旧相对链接按 apps/<产品>/docs 逻辑布局回退到应用根与仓根。
        if ($Scope -ne 'Repository' -and (Test-UnderRoot $BaseFile $docsRoot)) {
            $docSub = [IO.Path]::GetRelativePath($docsRoot, $BaseFile)
            $legacyDir = Split-Path -Parent (Join-Path (Join-Path $sourceRoot 'docs') $docSub)
            & $addCandidate (Join-Path $legacyDir $t)
        }
        # 应用根入口里仍写 docs/... 的链接指向搬走后的产品文档域。
        if ($Scope -ne 'Repository' -and (Test-UnderRoot $BaseFile $sourceRoot)) {
            $legacyDocsRoot = Join-Path $sourceRoot 'docs'
            if ($c.Equals($legacyDocsRoot, [StringComparison]::OrdinalIgnoreCase) -or
                $c.StartsWith($legacyDocsRoot + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                $rest = [IO.Path]::GetRelativePath($legacyDocsRoot, $c)
                & $addCandidate (Join-Path $docsRoot $rest)
            }
        }
    }
    # 根域或其他入口遗留的旧 apps/<产品>/docs 路径解析到新文档域。
    $snapshot = @($candidates)
    foreach ($c in $snapshot) {
        foreach ($alias in $legacyDocsAliases.Keys) {
            $aliasNorm = $alias.TrimEnd('\', '/')
            if ($c.Equals($aliasNorm, [StringComparison]::OrdinalIgnoreCase)) {
                & $addCandidate $legacyDocsAliases[$alias]
            } elseif ($c.StartsWith($aliasNorm + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) {
                $rest = [IO.Path]::GetRelativePath($aliasNorm, $c)
                & $addCandidate (Join-Path $legacyDocsAliases[$alias] $rest)
            }
        }
    }
    foreach ($c in $candidates) {
        if (Test-PathCached $c) { return $c }
    }
    return $candidates[0]
}

function Resolve-EntryPath {
    param([string]$Entry)
    if ($Entry.StartsWith('docs/', [StringComparison]::OrdinalIgnoreCase)) {
        return Join-Path $docsRoot $Entry.Substring(5)
    }
    return Join-Path $sourceRoot $Entry
}

# ---------------------------------------------------------------- 收集

$docsDir = $docsRoot
$docsMd = @(if (Test-Path -LiteralPath $docsDir -PathType Container) {
    Get-ChildItem -LiteralPath $docsDir -Recurse -File -Filter *.md | Where-Object {
        $checkRel = Get-CheckRel $_.FullName
        if ($Scope -eq 'Repository' -and $checkRel -like 'docs/products/*') { return $false }
        $checkRel -notmatch $skipDirs -and $checkRel -notmatch $skipDocs
    }
})
$rootMd = @(Get-ChildItem -LiteralPath $sourceRoot -File -Filter *.md -ErrorAction SilentlyContinue)
$allMd = $rootMd + $docsMd
foreach ($pattern in $extraLinkDocs) {
    $allMd += @(Get-ChildItem -Path (Join-Path $sourceRoot $pattern) -File -ErrorAction SilentlyContinue)
}
# 冻结产品只复核现有文档的链接，不扩大其编译或测试范围。
$linkOnly = @()
if ($All -and $Scope -eq 'Repository') {
    $amadeusDocs = Join-Path $repoRoot 'apps/Amadeus/docs'
    if (Test-Path -LiteralPath $amadeusDocs -PathType Container) {
        $linkOnly = @(Get-ChildItem -LiteralPath $amadeusDocs -Recurse -File -Filter *.md |
            Where-Object { (Get-CheckRel $_.FullName) -notmatch $skipDirs })
    }
}
$errors = New-Object System.Collections.ArrayList
$warns = New-Object System.Collections.ArrayList

# ---------------------------------------------------------------- 1. links

# 归档导航入口：虽然位于 docs/archive/ 下，仍严格校验链接
$archiveEntryLinks = @('docs/archive/README.md', 'docs/archive/records/README.md')

foreach ($f in ($allMd + $linkOnly)) {
    $checkRel = Get-CheckRel $f.FullName
    $reportRel = Get-RepoRelative $f.FullName
    if ($checkRel.StartsWith($archivePrefix) -and $checkRel -notin $archiveEntryLinks) { continue }
    $lineNo = 0
    $inFence = $false
    $fenceChar = ''
    $fenceLen = 0
    foreach ($line in ([IO.File]::ReadAllText($f.FullName) -split "`r?`n")) {
        $lineNo++
        if ($line -match '^\s*(`{3,}|~{3,})') {
            $token = $Matches[1]
            if (-not $inFence) {
                $inFence = $true; $fenceChar = $token[0]; $fenceLen = $token.Length
            } elseif ($token[0] -eq $fenceChar -and $token.Length -ge $fenceLen -and $line -match '^\s*[`~]+\s*$') {
                $inFence = $false
            }
            continue
        }
        if ($inFence) { continue }
        if ($line -notmatch '\]\(' -and $line -notmatch '^\s{0,3}\[[^\]]+\]:\s*') { continue }
        foreach ($link in (Get-MarkdownLinks $line)) {
            $resolved = Resolve-DocLink -BaseFile $f.FullName -Target $link
            if (-not $resolved) { continue }
            $inBoundary = $resolved.Equals($boundaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
                          $resolved.StartsWith($boundaryPrefix, [StringComparison]::OrdinalIgnoreCase)
            if (-not $inBoundary) {
                [void]$warns.Add([pscustomobject]@{ Check='links'; File=$reportRel; Line=$lineNo; Detail="仓库外目标 $link" })
                continue
            }
            if (Test-PathCached $resolved) { continue }
            [void]$errors.Add([pscustomobject]@{ Check='links'; File=$reportRel; Line=$lineNo; Detail="失效链接 $link" })
        }
    }
}

# ---------------------------------------------------------------- 2. header

$dateRe = '20\d\d[-/年]\d\d'
$statusRe = '(?i)(status|狀態|状态|superseded|historical|evidence|current|paused|reference|草案|意见稿|討論|讨论|参考|历史|歷史|冻結|冻结|派工)'

foreach ($f in $docsMd) {
    $checkRel = Get-CheckRel $f.FullName
    $reportRel = Get-RepoRelative $f.FullName
    if ($checkRel.StartsWith($archivePrefix)) { continue }
    if (-not (Test-InSurface -Rel $checkRel -Patterns $currentSurface)) { continue }
    $head = ([IO.File]::ReadAllLines($f.FullName) | Select-Object -First 6) -join "`n"
    if ($head -notmatch $dateRe) {
        [void]$errors.Add([pscustomobject]@{ Check='header'; File=$reportRel; Line=0; Detail='头部缺日期' })
    }
    if ($head -notmatch $statusRe) {
        [void]$errors.Add([pscustomobject]@{ Check='header'; File=$reportRel; Line=0; Detail='头部缺状态词' })
    }
}

# ---------------------------------------------------------------- 3. orphan

$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$queue = New-Object System.Collections.Queue
foreach ($e in $entryFiles) {
    $full = Resolve-EntryPath $e
    if (Test-Path -LiteralPath $full) { $queue.Enqueue([IO.Path]::GetFullPath($full).TrimEnd('\', '/')) }
}
while ($queue.Count -gt 0) {
    $cur = $queue.Dequeue()
    if (-not $seen.Add($cur)) { continue }
    if (-not ($cur -like '*.md')) { continue }
    if (-not (Test-PathCached $cur)) { continue }
    $text = [IO.File]::ReadAllText($cur)
    foreach ($link in (Get-MarkdownLinks $text)) {
        $resolved = Resolve-DocLink -BaseFile $cur -Target $link
        if (-not $resolved) { continue }
        if (-not ((Test-UnderRoot $resolved $sourceRoot) -or (Test-UnderRoot $resolved $docsRoot))) { continue }
        if ($Scope -eq 'Repository') {
            $resRel = Get-CheckRel $resolved
            if ($resRel -like 'apps/*' -or $resRel -like 'docs/products/*') { continue }
        }
        if ($resolved -like '*.md' -and (Test-PathCached $resolved) -and -not $seen.Contains($resolved)) {
            $queue.Enqueue($resolved)
        }
    }
}
foreach ($f in $docsMd) {
    $checkRel = Get-CheckRel $f.FullName
    $reportRel = Get-RepoRelative $f.FullName
    if ($checkRel.StartsWith($archivePrefix)) { continue }
    if (-not (Test-InSurface -Rel $checkRel -Patterns $currentSurface)) { continue }
    if ($seen.Contains($f.FullName)) { continue }
    [void]$errors.Add([pscustomobject]@{ Check='orphan'; File=$reportRel; Line=0; Detail='无法从入口走到' })
}

# ---------------------------------------------------------------- 4. dup-name

$groups = $docsMd |
    Where-Object { !(Get-CheckRel $_.FullName).StartsWith($archivePrefix) } |
    Where-Object { $_.Name -ne 'README.md' } |
    Group-Object Name | Where-Object Count -gt 1
foreach ($g in $groups) {
    $files = ($g.Group | ForEach-Object { Get-RepoRelative $_.FullName }) -join ' , '
    [void]$errors.Add([pscustomobject]@{ Check='dup-name'; File=$files; Line=0; Detail="同名 $($g.Name) x$($g.Count)" })
}

# ---------------------------------------------------------------- 5. banned

foreach ($f in $allMd) {
    $checkRel = Get-CheckRel $f.FullName
    $reportRel = Get-RepoRelative $f.FullName
    if ($checkRel.StartsWith($archivePrefix)) { continue }
    if (-not (Test-InSurface -Rel $checkRel -Patterns $currentSurface)) { continue }
    if ($ledgerExclude -contains $checkRel) { continue }
    $lineNo = 0
    $heading = ''
    foreach ($line in ([IO.File]::ReadAllText($f.FullName) -split "`r?`n")) {
        $lineNo++
        if ($line -match '^#{1,6}\s') { $heading = $line }
        # 章节标题已声明撤销/历史，整节视为历史描述
        if ($heading -match $historyWords) { continue }
        if ($line -match $historyWords) { continue }
        foreach ($bp in $bannedPatterns) {
            if ($line -match $bp) {
                [void]$errors.Add([pscustomobject]@{ Check='banned'; File=$reportRel; Line=$lineNo; Detail="把已撤销结构写成现行：$bp" })
            }
        }
    }
}

# ---------------------------------------------------------------- 6. coderef

$codeRoots = @($codeDirs | ForEach-Object { Join-Path $sourceRoot $_ })
if ($Scope -eq 'FuFuCode' -and $sourceRoot.Equals($roots.FuFuCode, [StringComparison]::OrdinalIgnoreCase)) {
    # 共享库与工程脚本里的产品文档短路径落到 docs/products/fufucode。
    $codeRoots += @('packages', 'eng', 'build') | ForEach-Object { Join-Path $repoRoot $_ }
    $extensions = Join-Path $repoRoot 'extensions'
    if (Test-Path -LiteralPath $extensions -PathType Container) {
        $codeRoots += @(Get-ChildItem -LiteralPath $extensions -Directory | Where-Object Name -ne 'future' | ForEach-Object FullName)
        $codeRoots += @(Get-ChildItem -LiteralPath $extensions -File -Include $codePatterns | ForEach-Object FullName)
    }
}
$codeRoots = @($codeRoots | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -Unique)

foreach ($dir in $codeRoots) {
    $codeFiles = Get-ChildItem -LiteralPath $dir -Recurse -File -Include $codePatterns -ErrorAction SilentlyContinue
    foreach ($f in $codeFiles) {
        $checkRel = Get-CheckRel $f.FullName
        $reportRel = Get-RepoRelative $f.FullName
        if ($checkRel -match $skipDirs -or $f.FullName.Equals($PSCommandPath, [StringComparison]::OrdinalIgnoreCase) -or $checkRel -eq 'scripts/check-docs.ps1') { continue }
        $lineNo = 0
        foreach ($line in ([IO.File]::ReadAllText($f.FullName) -split "`r?`n")) {
            $lineNo++
            foreach ($m in [regex]::Matches($line, 'docs[/\\][A-Za-z0-9_\-/\\\.]+\.md')) {
                $idx = $line.IndexOf($m.Value)
                if ($idx -gt 0 -and $line[$idx - 1] -match '[A-Za-z0-9_\-/\\.]') { continue }  # 形如 app/docs/... 的跨仓路径不校验
                $docSub = $m.Value -replace '^docs[/\\]', ''
                $targets = @(
                    (Join-Path $docsRoot ($docSub -replace '/', '\')),
                    (Join-Path $repoRoot ($m.Value -replace '/', '\'))
                )
                $found = $false
                foreach ($target in $targets) { if (Test-PathCached $target) { $found = $true; break } }
                if (-not $found) {
                    [void]$errors.Add([pscustomobject]@{ Check='coderef'; File=$reportRel; Line=$lineNo; Detail="引用不存在的文档 $($m.Value)" })
                }
            }
        }
    }
}

# ---------------------------------------------------------------- 基线对比

$baseline = $null
if (Test-Path -LiteralPath $baselinePath) {
    $baseline = Get-Content -Raw -LiteralPath $baselinePath | ConvertFrom-Json
}

function Get-Key { param($Item) return "$($Item.Check)|$($Item.File)|$($Item.Line)|$($Item.Detail)" }

$baselineErrorKeys = New-Object 'System.Collections.Generic.HashSet[string]'
$baselineWarnKeys = New-Object 'System.Collections.Generic.HashSet[string]'
$currentErrorKeys = New-Object 'System.Collections.Generic.HashSet[string]'
if ($baseline) {
    foreach ($e in $baseline.errors) { [void]$baselineErrorKeys.Add((Get-Key $e)) }
    foreach ($w in $baseline.warns) { [void]$baselineWarnKeys.Add((Get-Key $w)) }
}
foreach ($e in $errors) { [void]$currentErrorKeys.Add((Get-Key $e)) }

$newErrors = @($errors | Where-Object { -not $baselineErrorKeys.Contains((Get-Key $_)) })
$newWarns = @($warns | Where-Object { -not $baselineWarnKeys.Contains((Get-Key $_)) })
$fixedCount = 0
foreach ($k in $baselineErrorKeys) { if (-not $currentErrorKeys.Contains($k)) { $fixedCount++ } }

if ($UpdateBaseline) {
    if (!(Test-Path -LiteralPath $docsRoot -PathType Container)) {
        Write-Host "未找到文档域 $docsRoot，跳过基线写入" -ForegroundColor Yellow
        exit 0
    }
    $payload = [ordered]@{
        updated = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        note    = '存量违规基线，只允许缩小；-UpdateBaseline 手动重写'
        errors  = @($errors | ForEach-Object { [ordered]@{ Check=$_.Check; File=$_.File; Line=$_.Line; Detail=$_.Detail } })
        warns   = @($warns  | ForEach-Object { [ordered]@{ Check=$_.Check; File=$_.File; Line=$_.Line; Detail=$_.Detail } })
    }
    ($payload | ConvertTo-Json -Depth 5) | Set-Content -LiteralPath $baselinePath -Encoding utf8
    Write-Host ("{0} 基线已写入 {1}，errors={2} warns={3}" -f $Scope, $baselinePath, $errors.Count, $warns.Count) -ForegroundColor Yellow
    exit 0
}

# ---------------------------------------------------------------- 报告

Write-Host ''
Write-Host "docs 检查  root=$sourceRoot docs=$docsRoot" -ForegroundColor Cyan
Write-Host ("  markdown 文件 {0}（docs 下 {1}，仅校验链接的冻结文档 {2}）" -f ($allMd.Count + $linkOnly.Count), $docsMd.Count, $linkOnly.Count)

foreach ($c in @('links', 'header', 'orphan', 'dup-name', 'banned', 'coderef')) {
    $items = @($errors | Where-Object Check -eq $c)
    $new = @($items | Where-Object { -not $baselineErrorKeys.Contains((Get-Key $_)) })
    $color = if ($new.Count -gt 0) { 'Red' } elseif ($items.Count -gt 0) { 'DarkYellow' } else { 'Green' }
    Write-Host ("  {0,-9} error {1,4}   新增 {2,3}" -f $c, $items.Count, $new.Count) -ForegroundColor $color
}

if ($warns.Count -gt 0) {
    $color = if ($newWarns.Count -gt 0) { 'Yellow' } else { 'DarkGray' }
    Write-Host ("  warn（证据面）{0} 条，新增 {1} 条" -f $warns.Count, $newWarns.Count) -ForegroundColor $color
}
if ($fixedCount -gt 0) {
    Write-Host ("  较基线已修复 {0} 条 —— 可用 -UpdateBaseline 收紧基线" -f $fixedCount) -ForegroundColor Green
}

$toShow = if ($Detailed) { $errors } else { $newErrors }
foreach ($e in ($toShow | Select-Object -First 60)) {
    $isNew = -not $baselineErrorKeys.Contains((Get-Key $e))
    Write-Host ("    [{0}] {1}:{2} {3}" -f $e.Check, $e.File, $e.Line, $e.Detail) -ForegroundColor $(if ($isNew) { 'Red' } else { 'DarkYellow' })
}
$warnToShow = if ($Detailed) { $warns } else { $newWarns }
foreach ($w in ($warnToShow | Select-Object -First 40)) {
    Write-Host ("    (warn) [{0}] {1}:{2} {3}" -f $w.Check, $w.File, $w.Line, $w.Detail) -ForegroundColor DarkGray
}

Write-Host ''
if ($newErrors.Count -gt 0) {
    Write-Host ("失败：{0} 条新增违规（基线存量 {1} 条）" -f $newErrors.Count, ($errors.Count - $newErrors.Count)) -ForegroundColor Red
    exit 1
}
if (-not (Test-Path -LiteralPath $baselinePath)) {
    Write-Host '通过（未使用存量基线）' -ForegroundColor Green
    exit 0
}
Write-Host '通过：无新增违规' -ForegroundColor Green
exit 0
