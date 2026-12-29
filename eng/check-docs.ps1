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
$roots = [ordered]@{
    Repository = $repoRoot
    FuFuCode   = Join-Path $repoRoot 'apps/FuFuCode'
    Jiii       = Join-Path $repoRoot 'apps/Jiii'
}
$domainDocs = [ordered]@{
    Repository = Join-Path $repoRoot 'docs'
    FuFuCode   = Join-Path $repoRoot 'docs/products/fufucode'
    Jiii       = Join-Path $repoRoot 'docs/products/jiii'
}

# ------------------------------------------------------- compiled parallel engine
$engineCode = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

public sealed class FuFuDocIssue
{
    public string Check { get; set; }
    public string File { get; set; }
    public int Line { get; set; }
    public string Detail { get; set; }
}

public sealed class FuFuDocDomainResult
{
    public string Scope { get; set; }
    public string SourceRoot { get; set; }
    public string DocsRoot { get; set; }
    public string BaselinePath { get; set; }
    public int TotalMdCount { get; set; }
    public int DocsMdCount { get; set; }
    public int LinkOnlyCount { get; set; }
    public FuFuDocIssue[] Errors { get; set; } = Array.Empty<FuFuDocIssue>();
    public FuFuDocIssue[] Warns { get; set; } = Array.Empty<FuFuDocIssue>();
}

public static class FuFuDocsCheckerEngineV1
{
    private static readonly bool IsWin = Path.DirectorySeparatorChar == '\\';
    private static readonly StringComparer PathComparer = IsWin ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly StringComparison PathComparison = IsWin ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly Regex InlineLinkRx = new Regex(
        @"\]\(\s*<?([^)>\s]+)>?(?:\s+""[^""]*"")?\s*\)",
        RegexOptions.Compiled);

    private static readonly Regex RefLinkRx = new Regex(
        @"^\s{0,3}\[[^\]]+\]:\s*<?([^>\s]+)>?",
        RegexOptions.Multiline | RegexOptions.Compiled);

    private static readonly Regex RefLineHintRx = new Regex(
        @"^\s{0,3}\[[^\]]+\]:\s*",
        RegexOptions.Compiled);

    private static readonly Regex FenceStartRx = new Regex(
        @"^\s*(`{3,}|~{3,})",
        RegexOptions.Compiled);

    private static readonly Regex FenceCloseRx = new Regex(
        @"^\s*[`~]+\s*$",
        RegexOptions.Compiled);

    private static readonly Regex ExternalTargetRx = new Regex(
        @"^(?:https?:|mailto:|ftp:|#|//)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LineSuffixRx = new Regex(
        @":\d+(?:-\d+)?$",
        RegexOptions.Compiled);

    private static readonly Regex DateRx = new Regex(
        @"20\d\d[-/年]\d\d",
        RegexOptions.Compiled);

    private static readonly Regex StatusRx = new Regex(
        @"(status|狀態|状态|superseded|historical|evidence|current|paused|reference|草案|意见稿|討論|讨论|参考|历史|歷史|冻結|冻结|派工)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex HeadingRx = new Regex(
        @"^#{1,6}\s",
        RegexOptions.Compiled);

    private static readonly Regex CodeRefRx = new Regex(
        @"docs[/\\][A-Za-z0-9_\-/\\\.]+\.md",
        RegexOptions.Compiled);

    private static readonly string[] BaseSurface = new[] {
        "AGENTS.md", "CLAUDE.md", "GEMINI.md", "README.md", "README.zh-CN.md",
        "docs/*.md", "docs/design/*.md", "docs/operations/*.md",
        "docs/FOR-HUMANS/*.md", "docs/FOR-HUMANS/**/*.md", "docs/HUMAN-FEEDBACK/*.md"
    };

    private static readonly string[] EntryFiles = new[] {
        "AGENTS.md", "CLAUDE.md", "GEMINI.md", "README.md",
        "docs/README.md", "docs/design/README.md", "docs/operations/README.md",
        "docs/FOR-HUMANS/README.md", "docs/HUMAN-FEEDBACK/README.md",
        "docs/archive/README.md", "docs/archive/records/README.md"
    };

    private static readonly HashSet<string> ArchiveEntryLinks = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "docs/archive/README.md", "docs/archive/records/README.md"
    };

    private const string ArchivePrefix = "docs/archive/";

    private static string NormalizePath(string path)
    {
        return Path.GetFullPath(path).TrimEnd('\\', '/');
    }

    private static bool IsUnderRoot(string full, string baseDir)
    {
        if (string.IsNullOrEmpty(full) || string.IsNullOrEmpty(baseDir)) return false;
        var f = full.TrimEnd('\\', '/');
        var b = baseDir.TrimEnd('\\', '/');
        return string.Equals(f, b, StringComparison.OrdinalIgnoreCase)
            || f.StartsWith(b + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static Regex[] CompileSurfacePatterns(string[] patterns)
    {
        var arr = new Regex[patterns.Length];
        for (int i = 0; i < patterns.Length; i++)
        {
            var re = "^" + patterns[i]
                .Replace(".", @"\.")
                .Replace("**", "__GLOBSTAR__")
                .Replace("*", "[^/]*")
                .Replace("__GLOBSTAR__", ".*") + "$";
            arr[i] = new Regex(re, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }
        return arr;
    }

    private static bool InSurface(string rel, Regex[] surfacePatterns)
    {
        for (int i = 0; i < surfacePatterns.Length; i++)
        {
            if (surfacePatterns[i].IsMatch(rel)) return true;
        }
        return false;
    }

    private static bool IsPrevCodeRefChar(char c)
    {
        return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
            || c == '_' || c == '-' || c == '/' || c == '\\' || c == '.';
    }

    private static string NormalizeSeparators(string p)
    {
        if (Path.DirectorySeparatorChar == '/')
            return p.Replace('\\', '/');
        return p.Replace('/', '\\');
    }

    private static List<string> ExtractMarkdownLinks(string text)
    {
        var list = new List<string>();
        var inlineMatches = InlineLinkRx.Matches(text);
        for (int i = 0; i < inlineMatches.Count; i++)
            list.Add(inlineMatches[i].Groups[1].Value);
        var refMatches = RefLinkRx.Matches(text);
        for (int i = 0; i < refMatches.Count; i++)
            list.Add(refMatches[i].Groups[1].Value);
        return list;
    }

    private static List<string> EnumerateFilesPruned(string rootDir, HashSet<string> skipDirNames, HashSet<string> allowedExts)
    {
        var files = new List<string>();
        if (!Directory.Exists(rootDir)) return files;

        var stack = new Stack<string>();
        stack.Push(rootDir);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            IEnumerable<string> subDirs;
            try { subDirs = Directory.EnumerateDirectories(dir); } catch { continue; }
            foreach (var sub in subDirs)
            {
                var name = Path.GetFileName(sub);
                if (skipDirNames.Contains(name)) continue;
                stack.Push(sub);
            }
            IEnumerable<string> dirFiles;
            try { dirFiles = Directory.EnumerateFiles(dir); } catch { continue; }
            foreach (var file in dirFiles)
            {
                var ext = Path.GetExtension(file);
                if (allowedExts.Contains(ext))
                    files.Add(file);
            }
        }
        return files;
    }

    public static FuFuDocDomainResult[] CheckDomains(
        string repoRoot,
        string scriptPath,
        string[] scopes,
        string[] sourceRoots,
        string[] docsRoots,
        bool includeAll)
    {
        var sharedPathCache = new ConcurrentDictionary<string, bool>(PathComparer);
        var results = new FuFuDocDomainResult[scopes.Length];
        if (scopes.Length == 1)
        {
            results[0] = CheckSingleDomain(repoRoot, scriptPath, scopes[0], sourceRoots[0], docsRoots[0], includeAll, sharedPathCache);
        }
        else
        {
            Parallel.For(0, scopes.Length, i =>
            {
                results[i] = CheckSingleDomain(repoRoot, scriptPath, scopes[i], sourceRoots[i], docsRoots[i], includeAll, sharedPathCache);
            });
        }
        return results;
    }

    private static FuFuDocDomainResult CheckSingleDomain(
        string repoRoot,
        string scriptPath,
        string scope,
        string sourceRootRaw,
        string docsRootRaw,
        bool includeAll,
        ConcurrentDictionary<string, bool> pathCache)
    {
        var repoRootNorm = NormalizePath(repoRoot);
        var sourceRoot = NormalizePath(sourceRootRaw);
        var docsRoot = NormalizePath(docsRootRaw);
        var repoPrefix = repoRootNorm + Path.DirectorySeparatorChar;
        var scriptPathNorm = string.IsNullOrEmpty(scriptPath) ? string.Empty : NormalizePath(scriptPath);

        var boundaryRoot = repoRootNorm;
        if (!(string.Equals(sourceRoot, repoRootNorm, StringComparison.OrdinalIgnoreCase)
            || sourceRoot.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase)
            || docsRoot.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase)))
        {
            boundaryRoot = sourceRoot;
        }
        var boundaryPrefix = boundaryRoot + Path.DirectorySeparatorChar;
        var baselinePath = Path.Combine(docsRoot, ".docs-check-baseline.json");

        var legacyAliases = new Tuple<string, string>[] {
            Tuple.Create(NormalizePath(Path.Combine(repoRootNorm, "apps", "FuFuCode", "docs")), NormalizePath(Path.Combine(repoRootNorm, "docs", "products", "fufucode"))),
            Tuple.Create(NormalizePath(Path.Combine(repoRootNorm, "apps", "Jiii", "docs")), NormalizePath(Path.Combine(repoRootNorm, "docs", "products", "jiii"))),
            Tuple.Create(NormalizePath(Path.Combine(repoRootNorm, "apps", "FuFuJiii", "docs")), NormalizePath(Path.Combine(repoRootNorm, "docs", "products", "jiii")))
        };

        bool PathExists(string p)
        {
            return pathCache.GetOrAdd(p, static k => File.Exists(k) || Directory.Exists(k));
        }

        string GetRepoRelative(string full)
        {
            var norm = NormalizePath(full);
            if (norm.StartsWith(repoPrefix, StringComparison.OrdinalIgnoreCase))
                return Path.GetRelativePath(repoRootNorm, norm).Replace('\\', '/');
            if (string.Equals(norm, repoRootNorm, StringComparison.OrdinalIgnoreCase))
                return string.Empty;
            return norm.Replace('\\', '/');
        }

        string GetCheckRel(string full)
        {
            var norm = NormalizePath(full);
            if (IsUnderRoot(norm, docsRoot))
                return "docs/" + Path.GetRelativePath(docsRoot, norm).Replace('\\', '/');
            if (IsUnderRoot(norm, sourceRoot))
                return Path.GetRelativePath(sourceRoot, norm).Replace('\\', '/');
            return GetRepoRelative(norm);
        }

        // Scope-specific configuration
        var surfaceList = new List<string>(BaseSurface);
        string[] bannedPatternStrs = new[] {
            @"src/FuFuCode\.Web", @"src\\FuFuCode\.Web",
            @"app/plugins-dist", @"app\\plugins-dist",
            @"GraphNativeExecutor",
            @"extensions/fufucode-bridge"
        };
        string historyWordsStr = @"(已撤销|已廢除|已废除|不存在|不得据以|不得據以|历史|歷史|historical|superseded|移除|撤销|撤回|已删|已刪|archived|禁止|不得|不再|重写|重寫|现为|現為|已迁|已遷)";
        var ledgerExclude = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "docs/decisions.md" };
        var skipDirNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "bin", "obj", "node_modules", ".git", ".claude", "tmp", "out"
        };
        string skipDirsRegexStr = @"(^|[/\\])(bin|obj|node_modules|\.git|\.claude|tmp|out)([/\\])";
        string skipDocsRegexStr = @"^docs/archive/design/ext-remnants/";
        string[] codeDirs = new[] { "src", "tests", "scripts", "build", "fufucode", "tools" };
        var codeExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            ".cs", ".ps1", ".psm1", ".psd1", ".csproj", ".props", ".targets", ".axaml"
        };

        if (string.Equals(scope, "Jiii", StringComparison.OrdinalIgnoreCase))
        {
            bannedPatternStrs = new[] {
                @"artifacts/releases/FuFuJiii-notification-replies-debug\.apk",
                @"artifacts/current-candidate/FuFuJiii-current-debug\.apk",
                @"docs/tasks/"
            };
            historyWordsStr += @"|不在磁盘|archive|归档|歸檔|原为|原為|旧版|舊版|旧路径|舊路徑|未实现|尚未|提案|0 行业务连线|零连线";
            ledgerExclude.Add("docs/user-directives.md");
            skipDirNames.Add("build");
            skipDirNames.Add(".reference");
            skipDirNames.Add("artifacts");
            skipDirsRegexStr += @"|(^|[/\\])(build|\.reference|artifacts)([/\\])";
            skipDocsRegexStr = @"^docs/archive/design/prototypes/";
            codeDirs = new[] { "src", "tests", "scripts", "shared", ".github" };
            foreach (var extraExt in new[] { ".java", ".go", ".xml", ".py", ".yml", ".yaml", ".md" })
                codeExts.Add(extraExt);
        }
        else if (string.Equals(scope, "Repository", StringComparison.OrdinalIgnoreCase))
        {
            surfaceList.Add("docs/**.md");
            codeDirs = Array.Empty<string>();
        }

        var surfacePatterns = CompileSurfacePatterns(surfaceList.ToArray());
        var skipDirsRx = new Regex(skipDirsRegexStr, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var skipDocsRx = new Regex(skipDocsRegexStr, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var historyRx = new Regex(historyWordsStr, RegexOptions.IgnoreCase | RegexOptions.Compiled);
        var bannedPatterns = bannedPatternStrs
            .Select(p => Tuple.Create(p, new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled)))
            .ToArray();

        string ResolveDocLink(string baseFile, string target)
        {
            if (ExternalTargetRx.IsMatch(target)) return null;
            var hashIdx = target.IndexOf('#');
            var t = hashIdx >= 0 ? target.Substring(0, hashIdx) : target;
            if (string.IsNullOrEmpty(t)) return null;
            t = LineSuffixRx.Replace(t, string.Empty);
            try { t = Uri.UnescapeDataString(t); } catch { }
            t = NormalizeSeparators(t);

            var baseDir = Path.GetDirectoryName(baseFile) ?? string.Empty;
            var candidates = new List<string>(4);
            var candidateSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string path)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                string full;
                try { full = NormalizePath(path); } catch { return; }
                if (candidateSet.Add(full)) candidates.Add(full);
            }

            AddCandidate(Path.Combine(baseDir, t));
            int initialCount = candidates.Count;
            bool isNonRepo = !string.Equals(scope, "Repository", StringComparison.OrdinalIgnoreCase);
            if (isNonRepo)
            {
                bool baseUnderDocs = IsUnderRoot(baseFile, docsRoot);
                bool baseUnderSource = IsUnderRoot(baseFile, sourceRoot);
                var legacyDocsRoot = Path.Combine(sourceRoot, "docs");
                for (int i = 0; i < initialCount; i++)
                {
                    var c = candidates[i];
                    if (baseUnderDocs)
                    {
                        var docSub = Path.GetRelativePath(docsRoot, baseFile);
                        var legacyDir = Path.GetDirectoryName(Path.Combine(legacyDocsRoot, docSub)) ?? string.Empty;
                        AddCandidate(Path.Combine(legacyDir, t));
                    }
                    if (baseUnderSource)
                    {
                        if (string.Equals(c, legacyDocsRoot, StringComparison.OrdinalIgnoreCase)
                            || c.StartsWith(legacyDocsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        {
                            var rest = Path.GetRelativePath(legacyDocsRoot, c);
                            AddCandidate(Path.Combine(docsRoot, rest));
                        }
                    }
                }
            }

            int snapCount = candidates.Count;
            for (int i = 0; i < snapCount; i++)
            {
                var c = candidates[i];
                for (int a = 0; a < legacyAliases.Length; a++)
                {
                    var aliasNorm = legacyAliases[a].Item1;
                    var aliasTarget = legacyAliases[a].Item2;
                    if (string.Equals(c, aliasNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        AddCandidate(aliasTarget);
                    }
                    else if (c.StartsWith(aliasNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        var rest = Path.GetRelativePath(aliasNorm, c);
                        AddCandidate(Path.Combine(aliasTarget, rest));
                    }
                }
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (PathExists(candidates[i])) return candidates[i];
            }
            return candidates.Count > 0 ? candidates[0] : null;
        }

        // Collect Markdown files
        var mdExtSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".md" };
        var docsMd = new List<string>();
        if (Directory.Exists(docsRoot))
        {
            bool isRepoScope = string.Equals(scope, "Repository", StringComparison.OrdinalIgnoreCase);
            var stack = new Stack<string>();
            stack.Push(docsRoot);
            while (stack.Count > 0)
            {
                var dir = stack.Pop();
                IEnumerable<string> subDirs;
                try { subDirs = Directory.EnumerateDirectories(dir); } catch { continue; }
                foreach (var sub in subDirs)
                {
                    var name = Path.GetFileName(sub);
                    if (skipDirNames.Contains(name)) continue;
                    if (isRepoScope && string.Equals(dir, docsRoot, PathComparison) && string.Equals(name, "products", StringComparison.OrdinalIgnoreCase))
                        continue;
                    stack.Push(sub);
                }
                IEnumerable<string> dirFiles;
                try { dirFiles = Directory.EnumerateFiles(dir, "*.md"); } catch { continue; }
                foreach (var file in dirFiles)
                {
                    var checkRel = GetCheckRel(file);
                    if (isRepoScope && checkRel.StartsWith("docs/products/", StringComparison.OrdinalIgnoreCase)) continue;
                    if (skipDirsRx.IsMatch(checkRel) || skipDocsRx.IsMatch(checkRel)) continue;
                    docsMd.Add(NormalizePath(file));
                }
            }
            docsMd.Sort(StringComparer.OrdinalIgnoreCase);
        }

        var rootMd = new List<string>();
        if (Directory.Exists(sourceRoot))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(sourceRoot, "*.md"))
                    rootMd.Add(NormalizePath(file));
                rootMd.Sort(StringComparer.OrdinalIgnoreCase);
            }
            catch { }
        }

        var allMd = new List<string>(rootMd.Count + docsMd.Count);
        allMd.AddRange(rootMd);
        allMd.AddRange(docsMd);

        var linkOnly = new List<string>();
        if (includeAll && string.Equals(scope, "Repository", StringComparison.OrdinalIgnoreCase))
        {
            var amadeusDocs = Path.Combine(repoRootNorm, "apps", "Amadeus", "docs");
            if (Directory.Exists(amadeusDocs))
            {
                foreach (var file in EnumerateFilesPruned(amadeusDocs, skipDirNames, mdExtSet))
                {
                    var norm = NormalizePath(file);
                    if (!skipDirsRx.IsMatch(GetCheckRel(norm))) linkOnly.Add(norm);
                }
                linkOnly.Sort(StringComparer.OrdinalIgnoreCase);
            }
        }

        // Pre-read all markdown contents once in parallel
        var linkScanList = new List<string>(allMd.Count + linkOnly.Count);
        linkScanList.AddRange(allMd);
        linkScanList.AddRange(linkOnly);

        var mdContents = new ConcurrentDictionary<string, string>(PathComparer);
        Parallel.ForEach(linkScanList.Distinct(PathComparer), file =>
        {
            try { mdContents[file] = File.ReadAllText(file); } catch { mdContents[file] = string.Empty; }
        });

        string ReadMdText(string file)
        {
            return mdContents.GetOrAdd(file, static f => { try { return File.ReadAllText(f); } catch { return string.Empty; } });
        }

        var errors = new ConcurrentBag<Tuple<int, string, int, int, FuFuDocIssue>>();
        var warns = new ConcurrentBag<Tuple<int, string, int, int, FuFuDocIssue>>();

        // 1. links (parallel)
        Parallel.For(0, linkScanList.Count, idx =>
        {
            var full = linkScanList[idx];
            var checkRel = GetCheckRel(full);
            if (checkRel.StartsWith(ArchivePrefix, StringComparison.Ordinal) && !ArchiveEntryLinks.Contains(checkRel))
                return;
            var reportRel = GetRepoRelative(full);
            var text = ReadMdText(full);
            bool inFence = false;
            char fenceChar = '\0';
            int fenceLen = 0;
            int lineNo = 0;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNo++;
                    var fm = FenceStartRx.Match(line);
                    if (fm.Success)
                    {
                        var token = fm.Groups[1].Value;
                        if (!inFence)
                        {
                            inFence = true;
                            fenceChar = token[0];
                            fenceLen = token.Length;
                        }
                        else if (token[0] == fenceChar && token.Length >= fenceLen && FenceCloseRx.IsMatch(line))
                        {
                            inFence = false;
                        }
                        continue;
                    }
                    if (inFence) continue;
                    if (line.IndexOf("](", StringComparison.Ordinal) < 0 && !RefLineHintRx.IsMatch(line)) continue;

                    var links = ExtractMarkdownLinks(line);
                    for (int li = 0; li < links.Count; li++)
                    {
                        var link = links[li];
                        var resolved = ResolveDocLink(full, link);
                        if (string.IsNullOrEmpty(resolved)) continue;
                        bool inBoundary = string.Equals(resolved, boundaryRoot, StringComparison.OrdinalIgnoreCase)
                                       || resolved.StartsWith(boundaryPrefix, StringComparison.OrdinalIgnoreCase);
                        if (!inBoundary)
                        {
                            warns.Add(Tuple.Create(1, reportRel, lineNo, li, new FuFuDocIssue {
                                Check = "links", File = reportRel, Line = lineNo, Detail = "仓库外目标 " + link
                            }));
                            continue;
                        }
                        if (PathExists(resolved)) continue;
                        errors.Add(Tuple.Create(1, reportRel, lineNo, li, new FuFuDocIssue {
                            Check = "links", File = reportRel, Line = lineNo, Detail = "失效链接 " + link
                        }));
                    }
                }
            }
        });

        // 2. header (parallel)
        Parallel.For(0, docsMd.Count, idx =>
        {
            var full = docsMd[idx];
            var checkRel = GetCheckRel(full);
            if (checkRel.StartsWith(ArchivePrefix, StringComparison.Ordinal)) return;
            if (!InSurface(checkRel, surfacePatterns)) return;
            var reportRel = GetRepoRelative(full);
            var text = ReadMdText(full);
            var sb = new StringBuilder();
            using (var reader = new StringReader(text))
            {
                for (int i = 0; i < 6; i++)
                {
                    var l = reader.ReadLine();
                    if (l == null) break;
                    if (i > 0) sb.Append('\n');
                    sb.Append(l);
                }
            }
            var head = sb.ToString();
            if (!DateRx.IsMatch(head))
            {
                errors.Add(Tuple.Create(2, reportRel, 0, 0, new FuFuDocIssue {
                    Check = "header", File = reportRel, Line = 0, Detail = "头部缺日期"
                }));
            }
            if (!StatusRx.IsMatch(head))
            {
                errors.Add(Tuple.Create(2, reportRel, 0, 1, new FuFuDocIssue {
                    Check = "header", File = reportRel, Line = 0, Detail = "头部缺状态词"
                }));
            }
        });

        // 3. orphan (BFS over cached markdown contents)
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        for (int i = 0; i < EntryFiles.Length; i++)
        {
            var e = EntryFiles[i];
            var full = e.StartsWith("docs/", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(docsRoot, NormalizeSeparators(e.Substring(5)))
                : Path.Combine(sourceRoot, NormalizeSeparators(e));
            if (PathExists(full)) queue.Enqueue(NormalizePath(full));
        }
        bool isRepo = string.Equals(scope, "Repository", StringComparison.OrdinalIgnoreCase);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!seen.Add(cur)) continue;
            if (!cur.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) continue;
            if (!PathExists(cur)) continue;
            var text = ReadMdText(cur);
            var links = ExtractMarkdownLinks(text);
            for (int i = 0; i < links.Count; i++)
            {
                var resolved = ResolveDocLink(cur, links[i]);
                if (string.IsNullOrEmpty(resolved)) continue;
                if (!(IsUnderRoot(resolved, sourceRoot) || IsUnderRoot(resolved, docsRoot))) continue;
                if (isRepo)
                {
                    var resRel = GetCheckRel(resolved);
                    if (resRel.StartsWith("apps/", StringComparison.OrdinalIgnoreCase)
                        || resRel.StartsWith("docs/products/", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                if (resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
                    && PathExists(resolved) && !seen.Contains(resolved))
                {
                    queue.Enqueue(resolved);
                }
            }
        }
        for (int i = 0; i < docsMd.Count; i++)
        {
            var full = docsMd[i];
            var checkRel = GetCheckRel(full);
            if (checkRel.StartsWith(ArchivePrefix, StringComparison.Ordinal)) continue;
            if (!InSurface(checkRel, surfacePatterns)) continue;
            if (seen.Contains(full)) continue;
            var reportRel = GetRepoRelative(full);
            errors.Add(Tuple.Create(3, reportRel, 0, 0, new FuFuDocIssue {
                Check = "orphan", File = reportRel, Line = 0, Detail = "无法从入口走到"
            }));
        }

        // 4. dup-name
        var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < docsMd.Count; i++)
        {
            var full = docsMd[i];
            if (GetCheckRel(full).StartsWith(ArchivePrefix, StringComparison.Ordinal)) continue;
            var name = Path.GetFileName(full);
            if (string.Equals(name, "README.md", StringComparison.OrdinalIgnoreCase)) continue;
            List<string> bucket;
            if (!byName.TryGetValue(name, out bucket))
            {
                bucket = new List<string>();
                byName[name] = bucket;
            }
            bucket.Add(full);
        }
        foreach (var kv in byName)
        {
            if (kv.Value.Count > 1)
            {
                var files = string.Join(" , ", kv.Value.Select(GetRepoRelative));
                errors.Add(Tuple.Create(4, files, 0, 0, new FuFuDocIssue {
                    Check = "dup-name", File = files, Line = 0, Detail = "同名 " + kv.Key + " x" + kv.Value.Count
                }));
            }
        }

        // 5. banned (parallel)
        Parallel.For(0, allMd.Count, idx =>
        {
            var full = allMd[idx];
            var checkRel = GetCheckRel(full);
            if (checkRel.StartsWith(ArchivePrefix, StringComparison.Ordinal)) return;
            if (!InSurface(checkRel, surfacePatterns)) return;
            if (ledgerExclude.Contains(checkRel)) return;
            var reportRel = GetRepoRelative(full);
            var text = ReadMdText(full);
            string heading = string.Empty;
            int lineNo = 0;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNo++;
                    if (HeadingRx.IsMatch(line)) heading = line;
                    if (!string.IsNullOrEmpty(heading) && historyRx.IsMatch(heading)) continue;
                    if (historyRx.IsMatch(line)) continue;
                    for (int bi = 0; bi < bannedPatterns.Length; bi++)
                    {
                        if (bannedPatterns[bi].Item2.IsMatch(line))
                        {
                            errors.Add(Tuple.Create(5, reportRel, lineNo, bi, new FuFuDocIssue {
                                Check = "banned", File = reportRel, Line = lineNo,
                                Detail = "把已撤销结构写成现行：" + bannedPatterns[bi].Item1
                            }));
                        }
                    }
                }
            }
        });

        // 6. coderef (parallel)
        var codeFileList = new List<string>();
        var seenCodeFiles = new HashSet<string>(PathComparer);
        void AddCodeFilesFromDir(string dir)
        {
            if (!Directory.Exists(dir)) return;
            foreach (var file in EnumerateFilesPruned(dir, skipDirNames, codeExts))
            {
                var norm = NormalizePath(file);
                if (seenCodeFiles.Add(norm)) codeFileList.Add(norm);
            }
        }

        for (int i = 0; i < codeDirs.Length; i++)
            AddCodeFilesFromDir(Path.Combine(sourceRoot, codeDirs[i]));

        var fuFuCodeSourceRoot = NormalizePath(Path.Combine(repoRootNorm, "apps", "FuFuCode"));
        if (string.Equals(scope, "FuFuCode", StringComparison.OrdinalIgnoreCase)
            && string.Equals(sourceRoot, fuFuCodeSourceRoot, StringComparison.OrdinalIgnoreCase))
        {
            AddCodeFilesFromDir(Path.Combine(repoRootNorm, "packages"));
            AddCodeFilesFromDir(Path.Combine(repoRootNorm, "eng"));
            AddCodeFilesFromDir(Path.Combine(repoRootNorm, "build"));
            var extensionsDir = Path.Combine(repoRootNorm, "extensions");
            if (Directory.Exists(extensionsDir))
            {
                foreach (var sub in Directory.EnumerateDirectories(extensionsDir))
                {
                    if (string.Equals(Path.GetFileName(sub), "future", StringComparison.OrdinalIgnoreCase)) continue;
                    AddCodeFilesFromDir(sub);
                }
                foreach (var file in Directory.EnumerateFiles(extensionsDir))
                {
                    if (codeExts.Contains(Path.GetExtension(file)))
                    {
                        var norm = NormalizePath(file);
                        if (seenCodeFiles.Add(norm)) codeFileList.Add(norm);
                    }
                }
            }
        }

        Parallel.For(0, codeFileList.Count, idx =>
        {
            var full = codeFileList[idx];
            if (!string.IsNullOrEmpty(scriptPathNorm) && string.Equals(full, scriptPathNorm, StringComparison.OrdinalIgnoreCase))
                return;
            var checkRel = GetCheckRel(full);
            if (skipDirsRx.IsMatch(checkRel) || string.Equals(checkRel, "scripts/check-docs.ps1", StringComparison.OrdinalIgnoreCase))
                return;

            string text;
            try { text = File.ReadAllText(full); } catch { return; }
            if (text.IndexOf("docs", StringComparison.Ordinal) < 0) return;

            var reportRel = GetRepoRelative(full);
            int lineNo = 0;
            using (var reader = new StringReader(text))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNo++;
                    if (line.IndexOf("docs", StringComparison.Ordinal) < 0) continue;
                    var matches = CodeRefRx.Matches(line);
                    for (int mi = 0; mi < matches.Count; mi++)
                    {
                        var val = matches[mi].Value;
                        int mIdx = matches[mi].Index;
                        if (mIdx > 0 && IsPrevCodeRefChar(line[mIdx - 1])) continue;
                        var docSub = NormalizeSeparators(val.Substring(5)); // strip "docs/" or "docs\"
                        var target1 = Path.Combine(docsRoot, docSub);
                        var target2 = Path.Combine(repoRootNorm, NormalizeSeparators(val));
                        if (!PathExists(target1) && !PathExists(target2))
                        {
                            errors.Add(Tuple.Create(6, reportRel, lineNo, mi, new FuFuDocIssue {
                                Check = "coderef", File = reportRel, Line = lineNo,
                                Detail = "引用不存在的文档 " + val
                            }));
                        }
                    }
                }
            }
        });

        var sortedErrors = errors
            .OrderBy(t => t.Item1).ThenBy(t => t.Item2, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Item3).ThenBy(t => t.Item4)
            .Select(t => t.Item5).ToArray();
        var sortedWarns = warns
            .OrderBy(t => t.Item1).ThenBy(t => t.Item2, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Item3).ThenBy(t => t.Item4)
            .Select(t => t.Item5).ToArray();

        return new FuFuDocDomainResult
        {
            Scope = scope,
            SourceRoot = sourceRoot,
            DocsRoot = docsRoot,
            BaselinePath = baselinePath,
            TotalMdCount = allMd.Count + linkOnly.Count,
            DocsMdCount = docsMd.Count,
            LinkOnlyCount = linkOnly.Count,
            Errors = sortedErrors,
            Warns = sortedWarns
        };
    }
}
'@

if (-not ('FuFuDocsCheckerEngineV1' -as [type])) {
    $loaded = $false
    try {
        $sha = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($engineCode + '|' + [Environment]::Version.ToString()))
        $key = [Convert]::ToHexString($sha).Substring(0, 16).ToLowerInvariant()
        $cacheDir = Join-Path ([IO.Path]::GetTempPath()) 'fufu-ps-cache'
        $dllPath = Join-Path $cacheDir "check-docs-$key.dll"
        if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
            [void][IO.Directory]::CreateDirectory($cacheDir)
            $tmpDll = Join-Path $cacheDir ("check-docs-$key." + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.dll')
            Add-Type -TypeDefinition $engineCode -OutputAssembly $tmpDll -ErrorAction Stop
            try {
                [IO.File]::Move($tmpDll, $dllPath)
            } catch {
                Remove-Item -LiteralPath $tmpDll -Force -ErrorAction SilentlyContinue
            }
        }
        if (Test-Path -LiteralPath $dllPath -PathType Leaf) {
            [void][Reflection.Assembly]::LoadFrom($dllPath)
            if ('FuFuDocsCheckerEngineV1' -as [type]) { $loaded = $true }
        }
    } catch {
        $loaded = $false
    }
    if (-not $loaded) {
        Add-Type -TypeDefinition $engineCode -ErrorAction Stop
    }
}

function Get-IssueKey { param($Item) return "$($Item.Check)|$($Item.File)|$($Item.Line)|$($Item.Detail)" }

function Write-DomainReport {
    param(
        [FuFuDocDomainResult]$Result,
        [switch]$DoUpdateBaseline,
        [switch]$ShowDetailed
    )
    $baselinePath = $Result.BaselinePath
    $baseline = $null
    if (Test-Path -LiteralPath $baselinePath) {
        $baseline = Get-Content -Raw -LiteralPath $baselinePath | ConvertFrom-Json
    }

    $baselineErrorKeys = New-Object 'System.Collections.Generic.HashSet[string]'
    $baselineWarnKeys = New-Object 'System.Collections.Generic.HashSet[string]'
    $currentErrorKeys = New-Object 'System.Collections.Generic.HashSet[string]'
    if ($baseline) {
        foreach ($e in $baseline.errors) { [void]$baselineErrorKeys.Add((Get-IssueKey $e)) }
        foreach ($w in $baseline.warns) { [void]$baselineWarnKeys.Add((Get-IssueKey $w)) }
    }
    $errors = @($Result.Errors)
    $warns = @($Result.Warns)
    foreach ($e in $errors) { [void]$currentErrorKeys.Add((Get-IssueKey $e)) }

    $newErrors = @($errors | Where-Object { -not $baselineErrorKeys.Contains((Get-IssueKey $_)) })
    $newWarns = @($warns | Where-Object { -not $baselineWarnKeys.Contains((Get-IssueKey $_)) })
    $fixedCount = 0
    foreach ($k in $baselineErrorKeys) { if (-not $currentErrorKeys.Contains($k)) { $fixedCount++ } }

    if ($DoUpdateBaseline) {
        if (!(Test-Path -LiteralPath $Result.DocsRoot -PathType Container)) {
            Write-Host "未找到文档域 $($Result.DocsRoot)，跳过基线写入" -ForegroundColor Yellow
            return 0
        }
        $payload = [ordered]@{
            updated = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
            note    = '存量违规基线，只允许缩小；-UpdateBaseline 手动重写'
            errors  = @($errors | ForEach-Object { [ordered]@{ Check=$_.Check; File=$_.File; Line=$_.Line; Detail=$_.Detail } })
            warns   = @($warns  | ForEach-Object { [ordered]@{ Check=$_.Check; File=$_.File; Line=$_.Line; Detail=$_.Detail } })
        }
        ($payload | ConvertTo-Json -Depth 5) | Set-Content -LiteralPath $baselinePath -Encoding utf8
        Write-Host ("{0} 基线已写入 {1}，errors={2} warns={3}" -f $Result.Scope, $baselinePath, $errors.Count, $warns.Count) -ForegroundColor Yellow
        return 0
    }

    Write-Host ''
    Write-Host "docs 检查  root=$($Result.SourceRoot) docs=$($Result.DocsRoot)" -ForegroundColor Cyan
    Write-Host ("  markdown 文件 {0}（docs 下 {1}，仅校验链接的冻结文档 {2}）" -f $Result.TotalMdCount, $Result.DocsMdCount, $Result.LinkOnlyCount)

    foreach ($c in @('links', 'header', 'orphan', 'dup-name', 'banned', 'coderef')) {
        $items = @($errors | Where-Object Check -eq $c)
        $new = @($items | Where-Object { -not $baselineErrorKeys.Contains((Get-IssueKey $_)) })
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

    $toShow = if ($ShowDetailed) { $errors } else { $newErrors }
    foreach ($e in ($toShow | Select-Object -First 60)) {
        $isNew = -not $baselineErrorKeys.Contains((Get-IssueKey $e))
        Write-Host ("    [{0}] {1}:{2} {3}" -f $e.Check, $e.File, $e.Line, $e.Detail) -ForegroundColor $(if ($isNew) { 'Red' } else { 'DarkYellow' })
    }
    $warnToShow = if ($ShowDetailed) { $warns } else { $newWarns }
    foreach ($w in ($warnToShow | Select-Object -First 40)) {
        Write-Host ("    (warn) [{0}] {1}:{2} {3}" -f $w.Check, $w.File, $w.Line, $w.Detail) -ForegroundColor DarkGray
    }

    Write-Host ''
    if ($newErrors.Count -gt 0) {
        Write-Host ("失败：{0} 条新增违规（基线存量 {1} 条）" -f $newErrors.Count, ($errors.Count - $newErrors.Count)) -ForegroundColor Red
        return 1
    }
    if (-not (Test-Path -LiteralPath $baselinePath)) {
        Write-Host '通过（未使用存量基线）' -ForegroundColor Green
        return 0
    }
    Write-Host '通过：无新增违规' -ForegroundColor Green
    return 0
}

# --------------------------------------------------------------- domain dispatch
if (!$Root -and !$Scope -and !$UpdateBaseline) {
    $runScopes = [System.Collections.Generic.List[string]]::new()
    $runSources = [System.Collections.Generic.List[string]]::new()
    $runDocs = [System.Collections.Generic.List[string]]::new()
    $orderedPlan = [System.Collections.Generic.List[object]]::new()

    foreach ($area in $roots.Keys) {
        $docDir = $domainDocs[$area]
        if ($area -ne 'Repository' -and !(Test-Path -LiteralPath $docDir -PathType Container)) {
            $orderedPlan.Add([pscustomobject]@{ Skipped = $true; Message = "跳过 $area 的本地文档，未找到 $docDir" })
            continue
        }
        $idx = $runScopes.Count
        $runScopes.Add($area)
        $runSources.Add($roots[$area])
        $runDocs.Add($docDir)
        $orderedPlan.Add([pscustomobject]@{ Skipped = $false; ResultIndex = $idx })
    }

    $domainResults = if ($runScopes.Count -gt 0) {
        [FuFuDocsCheckerEngineV1]::CheckDomains(
            $repoRootNorm, $PSCommandPath,
            [string[]]$runScopes.ToArray(),
            [string[]]$runSources.ToArray(),
            [string[]]$runDocs.ToArray(),
            $All.IsPresent)
    } else { @() }

    $failed = $false
    foreach ($item in $orderedPlan) {
        if ($item.Skipped) {
            Write-Host $item.Message
            continue
        }
        $rc = Write-DomainReport -Result $domainResults[$item.ResultIndex] -ShowDetailed:$Detailed
        if ($rc -ne 0) { $failed = $true }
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
$resolvedRoot = (Resolve-Path -LiteralPath $Root).Path
$targetDocs = if ($Scope -eq 'Repository') { Join-Path $resolvedRoot 'docs' } else { $domainDocs[$Scope] }

$singleResult = [FuFuDocsCheckerEngineV1]::CheckDomains(
    $repoRootNorm, $PSCommandPath,
    [string[]]@($Scope),
    [string[]]@($resolvedRoot),
    [string[]]@($targetDocs),
    $All.IsPresent)[0]

$exitCode = Write-DomainReport -Result $singleResult -DoUpdateBaseline:$UpdateBaseline -ShowDetailed:$Detailed
exit $exitCode
