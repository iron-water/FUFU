<#
Deterministic public-repository privacy & hygiene guard (zero AI / zero external API calls).

Single repository-level version, run from the FUFU monorepo root. Every path it judges is
repository-root-relative (`git ls-tree -r --name-only HEAD`), so product-local rules carry
their app prefix instead of assuming "this repo IS the product".

Checks
  1. Local-only private paths must never be tracked or pushed:
       · at the repo root and directly under each app root (apps/FuFuCode, apps/Jiii, apps/Amadeus):
           dirs  docs/ fufucode/ labs/ android/ runtime/ reference/ references/ out/ tmp/ logs/ artifacts/
           files AGENTS.md CLAUDE.md GEMINI.md TODO.md local.dev.props adbkey adbkey.pub .maka-workspace.json
           dots  .claude/ .fufucode/ .devin/ .workbuddy/ .playwright-mcp/ .zcodeignore/ .tools/ .reference/ .fumo/
         The rule is anchored at the scope root and is NOT recursive; local-only per-product docs
         (apps/FuFuCode/docs/, apps/Jiii/docs/, apps/Amadeus/docs/) are all violations if tracked.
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

# ------------------------------------------------------- compiled parallel engine
$engineCode = @'
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

public sealed class FuFuPrivacyGuardResult
{
    public int FileCount { get; set; }
    public string[] Findings { get; set; } = Array.Empty<string>();
}

public static class FuFuPrivacyGuardEngineV1
{
    private sealed class PathRule
    {
        public string Name;
        public Regex Regex;
        public PathRule(string name, Regex regex) { Name = name; Regex = regex; }
    }

    private sealed class ScanEntry
    {
        public string Path;
        public string Full;
        public ScanEntry(string path, string full) { Path = path; Full = full; }
    }

    private static readonly RegexOptions RxIgnoreCase = RegexOptions.IgnoreCase | RegexOptions.Compiled;

    private static readonly string[] PrivateDirNames = new[] {
        "docs", "fufucode", "labs", "android", "runtime", "reference", "references",
        "out", "tmp", "logs", "artifacts"
    };
    private static readonly string[] PrivateFileNames = new[] {
        "AGENTS.md", "CLAUDE.md", "GEMINI.md", "TODO.md", "local.dev.props",
        "adbkey", "adbkey.pub", ".maka-workspace.json"
    };
    private static readonly string[] PrivateDotDirs = new[] {
        ".claude", ".fufucode", ".devin", ".workbuddy", ".playwright-mcp", ".zcodeignore",
        ".tools", ".reference", ".fumo"
    };

    private static readonly PathRule[] ProtectedPathRules = BuildPathRules();

    private static readonly Regex SensitiveFileRegex = new Regex(
        @"(?:^|/)\.env(?:\.(?!example$|sample$|template$)[^/]+)?$|\.(?:pem|p12|pfx|key|snk|jks|keystore)$",
        RxIgnoreCase);

    private static readonly Regex SelfPathRegex = new Regex(
        @"(?:^|/)ci/privacy-guard\.ps1$",
        RxIgnoreCase);

    private static readonly HashSet<string> BinaryExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        ".png",".jpg",".jpeg",".gif",".webp",".ico",".bmp",".svg",".woff",".woff2",".ttf",".otf",".eot",
        ".exe",".dll",".pdb",".so",".dylib",".a",".o",".obj",".lib",".bin",".zip",".gz",".tgz",".tar",".7z",
        ".pdf",".mp3",".wav",".ogg",".mp4",".webm",".sqlite",".db"
    };

    private static readonly HashSet<string> AllowedUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "test","user","users","alice","bob","charlie","dev","developer","demo","example","sample",
        "runner","runneradmin","ubuntu","admin","administrator","default","public","guest","username","yourname",
        "your-user","your_user","me","name","foo","bar","local","app","ci","bot","build","nobody","root",
        "myuser","someone","akaMrNagar"
    };

    private static readonly Regex HomePathRegex = new Regex(
        @"(?:(?<![A-Za-z0-9_])(?i:[A-Z]:\\+Users\\+)([A-Za-z0-9._-]+)|(?<![A-Za-z0-9_])/(?:Users|home)/([A-Za-z0-9._-]+)/)",
        RegexOptions.Compiled);

    private static readonly Regex LicenseKeyRegex = new Regex(
        @"<AvaloniaUILicenseKey\b[^>]*>([^<$]+)</AvaloniaUILicenseKey>",
        RxIgnoreCase);

    private static string JoinAlt(IEnumerable<string> names)
    {
        return string.Join("|", names.Select(Regex.Escape));
    }

    private static PathRule[] BuildPathRules()
    {
        var rules = new List<PathRule>();
        var scopes = new Tuple<string, string[]>[] {
            Tuple.Create("", new[] { "fufucode" }),
            Tuple.Create("apps/FuFuCode", Array.Empty<string>()),
            Tuple.Create("apps/Amadeus", Array.Empty<string>()),
            Tuple.Create("apps/Jiii", Array.Empty<string>()),
            Tuple.Create("apps/FuFuJiii", Array.Empty<string>())
        };

        foreach (var scope in scopes)
        {
            var root = scope.Item1;
            var allow = new HashSet<string>(scope.Item2, StringComparer.OrdinalIgnoreCase);
            var label = string.IsNullOrEmpty(root) ? "<repo-root>/" : root + "/";
            var anchor = string.IsNullOrEmpty(root) ? "^" : "^" + Regex.Escape(root + "/");

            var dirs = PrivateDirNames.Where(d => !allow.Contains(d)).ToArray();
            var dots = PrivateDotDirs.Where(d => !allow.Contains(d)).ToArray();

            if (dirs.Length > 0)
            {
                rules.Add(new PathRule(
                    label + "local-only directory",
                    new Regex(anchor + "(?:" + JoinAlt(dirs) + ")(?:/|$)", RxIgnoreCase)));
            }
            if (dots.Length > 0)
            {
                rules.Add(new PathRule(
                    label + "local-only dot directory",
                    new Regex(anchor + "(?:" + JoinAlt(dots) + ")(?:/|$)", RxIgnoreCase)));
            }
        }

        rules.Add(new PathRule(
            "local-only file name",
            new Regex("(?:^|/)(?:" + JoinAlt(PrivateFileNames) + ")$", RxIgnoreCase)));

        rules.Add(new PathRule(
            "anywhere:*.local*",
            new Regex(@"\.local(?:\.|/|$)", RxIgnoreCase)));

        return rules.ToArray();
    }

    private static string CheckForbiddenPath(string relativePath, string source)
    {
        if (string.IsNullOrWhiteSpace(relativePath)) return null;
        var norm = relativePath.Replace('\\', '/');
        if (norm.StartsWith("./", StringComparison.Ordinal)) norm = norm.Substring(2);
        if (string.IsNullOrWhiteSpace(norm)) return null;

        for (int i = 0; i < ProtectedPathRules.Length; i++)
        {
            var rule = ProtectedPathRules[i];
            if (rule.Regex.IsMatch(norm))
            {
                return "[" + source + "] Protected local-only path must not enter the public repo: " + norm + " (rule: " + rule.Name + ")";
            }
        }
        if (SensitiveFileRegex.IsMatch(norm))
        {
            return "[" + source + "] Sensitive env/key/certificate file must not enter the public repo: " + norm;
        }
        return null;
    }

    public static FuFuPrivacyGuardResult ScanGitTree(string repoRoot, string[] treePaths, string commitRange, string[] historyPaths)
    {
        var entries = new List<ScanEntry>(treePaths != null ? treePaths.Length : 0);
        var pathFindings = new List<string>();

        if (treePaths != null)
        {
            for (int i = 0; i < treePaths.Length; i++)
            {
                var p = treePaths[i];
                if (string.IsNullOrWhiteSpace(p)) continue;
                var norm = p.Trim();
                entries.Add(new ScanEntry(norm, Path.Combine(repoRoot, norm)));
                var f = CheckForbiddenPath(norm, "tree");
                if (f != null) pathFindings.Add(f);
            }
        }

        if (!string.IsNullOrWhiteSpace(commitRange) && historyPaths != null && historyPaths.Length > 0)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var src = "history:" + commitRange;
            for (int i = 0; i < historyPaths.Length; i++)
            {
                var trimmed = historyPaths[i] != null ? historyPaths[i].Trim() : string.Empty;
                if (string.IsNullOrWhiteSpace(trimmed) || !seen.Add(trimmed)) continue;
                var f = CheckForbiddenPath(trimmed, src);
                if (f != null) pathFindings.Add(f);
            }
        }

        return FinishScan(entries, pathFindings);
    }

    public static FuFuPrivacyGuardResult ScanDirectory(string scanRoot, string scanPrefix)
    {
        var entries = new List<ScanEntry>();
        var pathFindings = new List<string>();
        var stack = new Stack<string>();
        stack.Push(scanRoot);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (string.Equals(name, ".git", StringComparison.OrdinalIgnoreCase)) continue;
                stack.Push(sub);
            }
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                var rel = Path.GetRelativePath(scanRoot, file).Replace('\\', '/');
                if (rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)) continue;
                var rulePath = scanPrefix + rel;
                entries.Add(new ScanEntry(rulePath, file));
                var f = CheckForbiddenPath(rulePath, "dir");
                if (f != null) pathFindings.Add(f);
            }
        }

        return FinishScan(entries, pathFindings);
    }

    private static FuFuPrivacyGuardResult FinishScan(List<ScanEntry> entries, List<string> pathFindings)
    {
        var contentFindings = new ConcurrentBag<Tuple<int, int, int, string>>();
        const long MaxSize = 2L * 1024L * 1024L;

        Parallel.For(0, entries.Count, idx =>
        {
            var entry = entries[idx];
            var norm = entry.Path;
            if (SelfPathRegex.IsMatch(norm)) return;
            var ext = Path.GetExtension(norm);
            if (BinaryExts.Contains(ext)) return;

            var info = new FileInfo(entry.Full);
            if (!info.Exists || info.Length > MaxSize) return;

            string text;
            try
            {
                text = File.ReadAllText(entry.Full);
            }
            catch
            {
                return;
            }

            bool maybeHome = text.IndexOf("users", StringComparison.OrdinalIgnoreCase) >= 0
                          || text.IndexOf("/home/", StringComparison.Ordinal) >= 0;
            bool maybeLicense = text.IndexOf("AvaloniaUILicenseKey", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!maybeHome && !maybeLicense) return;

            using (var reader = new StringReader(text))
            {
                string line;
                int lineNo = 0;
                while ((line = reader.ReadLine()) != null)
                {
                    lineNo++;
                    int subOrder = 0;
                    if (maybeHome)
                    {
                        var matches = HomePathRegex.Matches(line);
                        for (int mIdx = 0; mIdx < matches.Count; mIdx++)
                        {
                            var m = matches[mIdx];
                            var user = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
                            if (string.IsNullOrWhiteSpace(user) || user.StartsWith(".", StringComparison.Ordinal) || AllowedUsers.Contains(user))
                                continue;
                            contentFindings.Add(Tuple.Create(
                                idx, lineNo, subOrder++,
                                "[home-path] " + norm + ":" + lineNo + " contains hardcoded user home path ('" + m.Value + "')"));
                        }
                    }
                    if (maybeLicense)
                    {
                        var matches = LicenseKeyRegex.Matches(line);
                        for (int mIdx = 0; mIdx < matches.Count; mIdx++)
                        {
                            var val = matches[mIdx].Groups[1].Value.Trim();
                            if (!string.IsNullOrWhiteSpace(val))
                            {
                                contentFindings.Add(Tuple.Create(
                                    idx, lineNo, subOrder++,
                                    "[license-key] " + norm + ":" + lineNo + " embeds a literal AvaloniaUILicenseKey value"));
                            }
                        }
                    }
                }
            }
        });

        var allFindings = new List<string>(pathFindings.Count + contentFindings.Count);
        allFindings.AddRange(pathFindings);
        foreach (var item in contentFindings.OrderBy(t => t.Item1).ThenBy(t => t.Item2).ThenBy(t => t.Item3))
        {
            allFindings.Add(item.Item4);
        }

        return new FuFuPrivacyGuardResult
        {
            FileCount = entries.Count,
            Findings = allFindings.ToArray()
        };
    }
}
'@

if (-not ('FuFuPrivacyGuardEngineV1' -as [type])) {
    $loaded = $false
    try {
        $sha = [System.Security.Cryptography.SHA256]::HashData([System.Text.Encoding]::UTF8.GetBytes($engineCode + '|' + [Environment]::Version.ToString()))
        $key = [Convert]::ToHexString($sha).Substring(0, 16).ToLowerInvariant()
        $cacheDir = Join-Path ([IO.Path]::GetTempPath()) 'fufu-ps-cache'
        $dllPath = Join-Path $cacheDir "privacy-guard-$key.dll"
        if (-not (Test-Path -LiteralPath $dllPath -PathType Leaf)) {
            [void][IO.Directory]::CreateDirectory($cacheDir)
            $tmpDll = Join-Path $cacheDir ("privacy-guard-$key." + [guid]::NewGuid().ToString('N').Substring(0, 8) + '.dll')
            Add-Type -TypeDefinition $engineCode -OutputAssembly $tmpDll -ErrorAction Stop
            try {
                [IO.File]::Move($tmpDll, $dllPath)
            } catch {
                Remove-Item -LiteralPath $tmpDll -Force -ErrorAction SilentlyContinue
            }
        }
        if (Test-Path -LiteralPath $dllPath -PathType Leaf) {
            [void][Reflection.Assembly]::LoadFrom($dllPath)
            if ('FuFuPrivacyGuardEngineV1' -as [type]) { $loaded = $true }
        }
    } catch {
        $loaded = $false
    }
    if (-not $loaded) {
        Add-Type -TypeDefinition $engineCode -ErrorAction Stop
    }
}

# --------------------------------------------------------------- scan execution
if ([string]::IsNullOrWhiteSpace($ScanDirectory)) {
    $treeOut = @(& git -c core.quotepath=false -C $RepoRoot ls-tree -r --name-only HEAD)
    if ($LASTEXITCODE -ne 0) { throw "git ls-tree failed (exit $LASTEXITCODE)." }

    $histOut = [string[]]@()
    if (-not [string]::IsNullOrWhiteSpace($CommitRange)) {
        $histOut = @(& git -c core.quotepath=false -C $RepoRoot log --full-history --diff-merges=separate --no-renames --format= --name-only $CommitRange)
        if ($LASTEXITCODE -ne 0) { throw "git log failed for range '$CommitRange' (exit $LASTEXITCODE)." }
    }

    $result = [FuFuPrivacyGuardEngineV1]::ScanGitTree($RepoRoot, [string[]]$treeOut, $CommitRange, [string[]]$histOut)
} else {
    $scanRoot = (Resolve-Path -LiteralPath $ScanDirectory).Path
    # 目录模式下把路径还原成仓根相对，规则才和 git 模式一致
    $scanPrefix = ''
    $relToRepo = [IO.Path]::GetRelativePath($RepoRoot, $scanRoot).Replace('\', '/')
    if ($relToRepo -ne '.' -and -not $relToRepo.StartsWith('..')) { $scanPrefix = $relToRepo.TrimEnd('/') + '/' }
    $result = [FuFuPrivacyGuardEngineV1]::ScanDirectory($scanRoot, $scanPrefix)
}

if ($result.Findings.Length -gt 0) {
    Write-Host "Privacy guard FAILED with $($result.Findings.Length) finding(s):" -ForegroundColor Red
    foreach ($f in $result.Findings) { Write-Host "  - $f" -ForegroundColor Red }
    exit 1
}

Write-Host "Privacy guard PASSED ($($result.FileCount) tracked files checked, 0 findings)."
exit 0
