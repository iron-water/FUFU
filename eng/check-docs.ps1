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

    基线文件 docs/.docs-check-baseline.json 记录存量违规，只允许缩小：
    -UpdateBaseline 会整体重写，只应在确实清理过存量后手动执行。

.PARAMETER Root
    默认同时检查仓根 docs/ 和 FuFuCode 产品文档，产品源码的相对引用以应用根解析。
    可传入指定产品根单独验证。

.PARAMETER UpdateBaseline
    按当前结果重写基线（含存量 error 与 warn）。

.PARAMETER Detailed
    打印每条 warn 与放行原因。

.PARAMETER All
    同时检查总仓根级指令文档、FuFuBot 文档相对链接，并联动运行 apps/FuFuJiii/scripts/check-docs.ps1。

.EXAMPLE
    pwsh eng/check-docs.ps1
    pwsh eng/check-docs.ps1 -Detailed
    pwsh eng/check-docs.ps1 -All -Detailed
#>
[CmdletBinding()]
param(
    [string]$Root,
    [switch]$UpdateBaseline,
    [switch]$Detailed,
    [switch]$All
)

$ErrorActionPreference = 'Stop'
# 仓根导航与产品文档可共存。产品的源码引用和存量基线始终相对产品目录解析。
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$explicitRoot = -not [string]::IsNullOrWhiteSpace($Root)
if (-not $Root) {
    $appDocs = Join-Path $repoRoot 'apps/FuFuCode/docs'
    $Root = if (Test-Path -LiteralPath $appDocs -PathType Container) { Split-Path -Parent $appDocs }
            else { $repoRoot }
}
$Root = (Resolve-Path $Root).Path
$repoRootNorm = $repoRoot.TrimEnd('\', '/')
$rootNorm = $Root.TrimEnd('\', '/')
$repoPrefix = $repoRootNorm + [IO.Path]::DirectorySeparatorChar
$boundaryRoot = if ($rootNorm.Equals($repoRootNorm, [StringComparison]::OrdinalIgnoreCase) -or
                    $rootNorm.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)) {
    $repoRootNorm
} else {
    $rootNorm
}
$boundaryPrefix = $boundaryRoot + [IO.Path]::DirectorySeparatorChar
$baselinePath = Join-Path $Root 'docs/.docs-check-baseline.json'

# ---------------------------------------------------------------- 分类规则

# 现行面：读者会当作「现在就是这样」的文档
$currentSurface = @(
    'AGENTS.md', 'CLAUDE.md', 'GEMINI.md', 'README.md', 'README.zh-CN.md',
    'docs/*.md', 'docs/design/*.md', 'docs/operations/*.md',
    'docs/FOR-HUMANS/*.md', 'docs/FOR-HUMANS/**/*.md', 'docs/HUMAN-FEEDBACK/*.md'
)
# 证据面：带日期的快照，不改写历史，链接失效只 warn
$evidenceSurface = @('docs/archive')

# 入口文件：orphan 检查的起点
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
$skipDirs = "($sep)(bin|obj|node_modules|\.git|\.claude|tmp|out)($sep)"

# ---------------------------------------------------------------- 工具函数

$script:pathCache = @{}

function Test-PathCached {
    param([string]$Path)
    if ($script:pathCache.ContainsKey($Path)) { return $script:pathCache[$Path] }
    $exists = Test-Path -LiteralPath $Path
    $script:pathCache[$Path] = $exists
    return $exists
}

function Get-RelRelative {
    param([string]$Full)
    return ([IO.Path]::GetRelativePath($Root, $Full)) -replace '\\', '/'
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
    param([string]$BaseDir, [string]$Target)
    if ($Target -match '^(https?:|mailto:|ftp:|#|//)') { return $null }
    $t = ($Target -split '#')[0]
    if (-not $t) { return $null }
    $t = $t -replace ':\d+(-\d+)?$', ''
    $t = [Uri]::UnescapeDataString($t)
    return ([IO.Path]::GetFullPath((Join-Path $BaseDir $t))).TrimEnd('\', '/')
}

# ---------------------------------------------------------------- 收集

$docsRoots = @(Join-Path $Root 'docs')
$sharedDocs = Join-Path $repoRoot 'docs'
if (!$explicitRoot -and $rootNorm -ne $repoRootNorm -and (Test-Path -LiteralPath $sharedDocs -PathType Container)) {
    $docsRoots += $sharedDocs
    $shared = Get-RelRelative $sharedDocs
    $entryFiles += "$shared/README.md"
    $currentSurface += @("$shared/*.md", "$shared/design/**.md", "$shared/operations/**.md")
    $evidenceSurface += "$shared/archive"
}
$docsMd = @(foreach ($dir in $docsRoots) {
    if (Test-Path -LiteralPath $dir -PathType Container) {
        Get-ChildItem -LiteralPath $dir -Recurse -File -Filter *.md |
            Where-Object { $_.FullName -notmatch $skipDirs -and $_.FullName -notmatch "($sep)docs($sep)archive($sep)design($sep)ext-remnants($sep)" }
    }
})
$allMd = @(Get-ChildItem -LiteralPath $Root -File -Filter *.md) + $docsMd
$errors = New-Object System.Collections.ArrayList
$warns = New-Object System.Collections.ArrayList

# ---------------------------------------------------------------- 1. links

# 归档导航入口：虽然位于 docs/archive/ 下，仍严格校验链接
$archiveEntryLinks = @(foreach ($archive in $evidenceSurface) { "$archive/README.md"; "$archive/records/README.md" })

foreach ($f in $allMd) {
    $rel = Get-RelRelative $f.FullName
    $isEvidence = @($evidenceSurface | Where-Object { $rel.StartsWith($_ + '/') }).Count -gt 0
    if ($isEvidence -and ($archiveEntryLinks -notcontains $rel)) { continue }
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
            $resolved = Resolve-DocLink -BaseDir $f.DirectoryName -Target $link
            if (-not $resolved) { continue }
            $inBoundary = $resolved.Equals($boundaryRoot, [StringComparison]::OrdinalIgnoreCase) -or
                          $resolved.StartsWith($boundaryPrefix, [StringComparison]::OrdinalIgnoreCase)
            if (-not $inBoundary) {
                [void]$warns.Add([pscustomobject]@{ Check='links'; File=$rel; Line=$lineNo; Detail="仓库外目标 $link" })
                continue
            }
            if (Test-PathCached $resolved) { continue }
            [void]$errors.Add([pscustomobject]@{ Check='links'; File=$rel; Line=$lineNo; Detail="失效链接 $link" })
        }
    }
}

# ---------------------------------------------------------------- 2. header

$dateRe = '20\d\d[-/年]\d\d'
$statusRe = '(?i)(status|狀態|状态|superseded|historical|evidence|current|paused|草案|意见稿|討論|讨论|参考|历史|歷史|冻結|冻结|派工)'

foreach ($f in $docsMd) {
    $rel = Get-RelRelative $f.FullName
    if (-not (Test-InSurface -Rel $rel -Patterns $currentSurface)) { continue }
    $head = ([IO.File]::ReadAllLines($f.FullName) | Select-Object -First 6) -join "`n"
    if ($head -notmatch $dateRe) {
        [void]$errors.Add([pscustomobject]@{ Check='header'; File=$rel; Line=0; Detail='头部缺日期' })
    }
    if ($head -notmatch $statusRe) {
        [void]$errors.Add([pscustomobject]@{ Check='header'; File=$rel; Line=0; Detail='头部缺状态词' })
    }
}

# ---------------------------------------------------------------- 3. orphan

$seen = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::OrdinalIgnoreCase)
$queue = New-Object System.Collections.Queue
foreach ($e in $entryFiles) {
    $full = Join-Path $Root $e
    if (Test-Path -LiteralPath $full) { $queue.Enqueue((Resolve-Path -LiteralPath $full).Path) }
}
while ($queue.Count -gt 0) {
    $cur = $queue.Dequeue()
    if (-not $seen.Add($cur)) { continue }
    if (-not ($cur -like '*.md')) { continue }
    if (-not (Test-PathCached $cur)) { continue }
    $text = [IO.File]::ReadAllText($cur)
    foreach ($link in (Get-MarkdownLinks $text)) {
        $resolved = Resolve-DocLink -BaseDir (Split-Path $cur -Parent) -Target $link
        if (-not $resolved) { continue }
        if ($resolved -like '*.md' -and (Test-PathCached $resolved) -and -not $seen.Contains($resolved)) {
            $queue.Enqueue($resolved)
        }
    }
}
foreach ($f in $docsMd) {
    $rel = Get-RelRelative $f.FullName
    if (-not (Test-InSurface -Rel $rel -Patterns $currentSurface)) { continue }
    if ($seen.Contains($f.FullName)) { continue }
    [void]$errors.Add([pscustomobject]@{ Check='orphan'; File=$rel; Line=0; Detail='无法从入口走到' })
}

# ---------------------------------------------------------------- 4. dup-name

$groups = $docsMd |
    Where-Object { (Get-RelRelative $_.FullName) -notmatch '(^|/)docs/archive/' } |
    Where-Object { $_.Name -ne 'README.md' } |
    Group-Object Name | Where-Object Count -gt 1
foreach ($g in $groups) {
    $files = ($g.Group | ForEach-Object { Get-RelRelative $_.FullName }) -join ' , '
    [void]$errors.Add([pscustomobject]@{ Check='dup-name'; File=$files; Line=0; Detail="同名 $($g.Name) x$($g.Count)" })
}

# ---------------------------------------------------------------- 5. banned

foreach ($f in $allMd) {
    $rel = Get-RelRelative $f.FullName
    if (-not (Test-InSurface -Rel $rel -Patterns $currentSurface)) { continue }
    if ($ledgerExclude -contains $rel) { continue }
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
                [void]$errors.Add([pscustomobject]@{ Check='banned'; File=$rel; Line=$lineNo; Detail="把已撤销结构写成现行：$bp" })
            }
        }
    }
}

# ---------------------------------------------------------------- 6. coderef

$codeRoots = @('src', 'ext', 'tests', 'scripts', 'build', 'fufucode', 'tools') |
    ForEach-Object { Join-Path $Root $_ }
# 总仓布局把共享库/扩展/脚本放到了仓根下，这些代码里的 docs/**.md 引用同样要校验。
$codeRoots += @('packages', 'extensions', 'eng', 'build') |
    ForEach-Object { Join-Path $repoRoot $_ }
$codeRoots = @($codeRoots | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -Unique)

foreach ($dir in $codeRoots) {
    $codeFiles = Get-ChildItem -LiteralPath $dir -Recurse -File -Include *.cs, *.ps1, *.psm1, *.psd1, *.csproj, *.props, *.targets, *.axaml -ErrorAction SilentlyContinue
    foreach ($f in $codeFiles) {
        if ($f.FullName -match $skipDirs) { continue }
        if ([IO.Path]::GetRelativePath($repoRoot, $f.FullName) -match '^extensions[/\\]future[/\\]') { continue }
        $rel = Get-RelRelative $f.FullName
        $lineNo = 0
        foreach ($line in ([IO.File]::ReadAllText($f.FullName) -split "`r?`n")) {
            $lineNo++
            foreach ($m in [regex]::Matches($line, 'docs[/\\][A-Za-z0-9_\-/\\\.]+\.md')) {
                $idx = $line.IndexOf($m.Value)
                if ($idx -gt 0 -and $line[$idx - 1] -match '[A-Za-z0-9_\-/\\.]') { continue }  # 形如 app/docs/... 的跨仓路径不校验
                $target = Join-Path $Root ($m.Value -replace '/', '\')
                if (-not (Test-PathCached $target)) {
                    [void]$errors.Add([pscustomobject]@{ Check='coderef'; File=$rel; Line=$lineNo; Detail="引用不存在的文档 $($m.Value)" })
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
    $payload = [ordered]@{
        updated = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
        note    = '存量违规基线，只允许缩小；-UpdateBaseline 手动重写'
        errors  = @($errors | ForEach-Object { [ordered]@{ Check=$_.Check; File=$_.File; Line=$_.Line; Detail=$_.Detail } })
        warns   = @($warns  | ForEach-Object { [ordered]@{ Check=$_.Check; File=$_.File; Line=$_.Line; Detail=$_.Detail } })
    }
    ($payload | ConvertTo-Json -Depth 5) | Set-Content -LiteralPath $baselinePath -Encoding utf8
    Write-Host ("基线已写入 docs/.docs-check-baseline.json ：errors={0} warns={1}" -f $errors.Count, $warns.Count) -ForegroundColor Yellow
    exit 0
}

# ---------------------------------------------------------------- 报告

Write-Host ''
Write-Host "docs 检查  root=$Root" -ForegroundColor Cyan
Write-Host ("  markdown 文件 {0}（docs 下 {1}）" -f $allMd.Count, $docsMd.Count)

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

$extraFailed = $false
if ($All -and -not $explicitRoot) {
    $extraFiles = [System.Collections.Generic.List[IO.FileInfo]]::new()
    foreach ($rootMd in @('AGENTS.md', 'CLAUDE.md', 'GEMINI.md', 'README.md')) {
        $p = Join-Path $repoRoot $rootMd
        if (Test-Path -LiteralPath $p -PathType Leaf) { $extraFiles.Add([IO.FileInfo]::new($p)) }
    }
    $botDocs = Join-Path $repoRoot 'apps/FuFuBot/docs'
    if (Test-Path -LiteralPath $botDocs -PathType Container) {
        foreach ($bf in Get-ChildItem -LiteralPath $botDocs -Recurse -File -Filter '*.md' -ErrorAction SilentlyContinue) {
            if ($bf.FullName -notmatch $skipDirs) { $extraFiles.Add($bf) }
        }
    }
    $extraErrors = [System.Collections.Generic.List[object]]::new()
    foreach ($ef in $extraFiles) {
        $erel = ([IO.Path]::GetRelativePath($repoRoot, $ef.FullName)) -replace '\\', '/'
        $ln = 0; $inFence = $false; $fenceChar = ''; $fenceLen = 0
        foreach ($line in ([IO.File]::ReadAllText($ef.FullName) -split "`r?`n")) {
            $ln++
            if ($line -match '^\s*(`{3,}|~{3,})') {
                $tok = $Matches[1]
                if (-not $inFence) { $inFence = $true; $fenceChar = $tok[0]; $fenceLen = $tok.Length }
                elseif ($tok[0] -eq $fenceChar -and $tok.Length -ge $fenceLen -and $line -match '^\s*[`~]+\s*$') { $inFence = $false }
                continue
            }
            if ($inFence) { continue }
            if ($line -notmatch '\]\(' -and $line -notmatch '^\s{0,3}\[[^\]]+\]:\s*') { continue }
            foreach ($link in (Get-MarkdownLinks $line)) {
                $resolved = Resolve-DocLink -BaseDir $ef.DirectoryName -Target $link
                if (-not $resolved) { continue }
                $inRepo = $resolved.Equals($repoRootNorm, [StringComparison]::OrdinalIgnoreCase) -or
                          $resolved.StartsWith($repoPrefix, [StringComparison]::OrdinalIgnoreCase)
                if (-not $inRepo) { continue }
                if (-not (Test-PathCached $resolved)) {
                    $extraErrors.Add([pscustomobject]@{ File=$erel; Line=$ln; Detail="失效链接 $link" })
                }
            }
        }
    }
    Write-Host ("总仓补充链接检查（根指令 + FuFuBot）：{0} 个文件，error {1}" -f $extraFiles.Count, $extraErrors.Count) -ForegroundColor $(if ($extraErrors.Count -gt 0) { 'Red' } else { 'Green' })
    foreach ($ee in $extraErrors) {
        Write-Host ("    [links] {0}:{1} {2}" -f $ee.File, $ee.Line, $ee.Detail) -ForegroundColor Red
    }
    if ($extraErrors.Count -gt 0) { $extraFailed = $true }

    $jiiiCheck = Join-Path $repoRoot 'apps/FuFuJiii/scripts/check-docs.ps1'
    if (Test-Path -LiteralPath $jiiiCheck -PathType Leaf) {
        Write-Host ''
        Write-Host '==> 联动检查：apps/FuFuJiii/scripts/check-docs.ps1' -ForegroundColor Cyan
        & pwsh -NoProfile -File $jiiiCheck
        if ($LASTEXITCODE -ne 0) { $extraFailed = $true }
    }
}

Write-Host ''
if ($newErrors.Count -gt 0) {
    Write-Host ("失败：{0} 条新增违规（基线存量 {1} 条）" -f $newErrors.Count, ($errors.Count - $newErrors.Count)) -ForegroundColor Red
    exit 1
}
if ($extraFailed) {
    Write-Host '失败：总仓补充文档检查或 FuFuJiii 文档检查存在违规' -ForegroundColor Red
    exit 1
}
if (-not (Test-Path -LiteralPath $baselinePath)) {
    Write-Host '通过（尚无基线，建议先执行一次 -UpdateBaseline 记录存量）' -ForegroundColor Yellow
    exit 0
}
Write-Host '通过：无新增违规' -ForegroundColor Green
exit 0
