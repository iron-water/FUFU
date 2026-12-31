using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Fumo.Kernel.Diagnostics;
namespace Fumo.Coding;

public abstract partial class CodingToolSet
{
    private static readonly CodingPrimitive GlobFiles = new(new(new("glob_files",
            "按通配符递归查找文件，遵守 .gitignore，返回相对路径。",
            """
            {
                "type": "object",
                "properties": {
                    "pattern": { "type": ["string", "array"], "items": { "type": "string" }, "description": "通配符或数组（如 **/*.cs、[\"**/*.ts\",\"**/*.tsx\"]），默认 **/*" },
                    "path": { "type": "string", "description": "起始目录（支持 file_path 别名），默认工作区根" },
                    "offset": { "type": "integer", "description": "起始偏移（0 起），用于分页" },
                    "max_results": { "type": "integer", "description": "最大条数（支持 limit 别名），默认 200，上限 5000" },
                    "include_ignored": { "type": "boolean", "description": "true 含 .gitignore 与 bin/obj/node_modules，默认 false" }
                }
            }
            """), ToolEffect.Read, PathArgument: "path")
    {
        CancelOnSteer = true,
        DefaultTimeout = static _ => TimeSpan.FromSeconds(45),
        Prompt = new CapabilityPromptMetadata(
            Group: "files",
            GroupTitle: "文件与检索",
            GuideKey: "file_read",
            GuideTitle: "文件读取与检索（read_file / grep_search / glob_files / list_dir）"),
    },
        static (d, c, t) => Task.Run(() => d.ExecuteGlobFiles(c, t), t));

    private PureToolResult ExecuteGlobFiles(PureToolCall call, CancellationToken ct)
    {
        using var span = PerfTracer.Step("tool.glob", "tool", "glob_files");
        var relPath = ".";
        IReadOnlyList<string> patterns = ["**/*"];
        var maxResults = 200;
        var offset = 0;
        var includeIgnored = false;

        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
            if (!ToolJsonArgs.TryGetStringOrArray(root, out var parsedPatterns, out var patErr, emptyAsOmitted: true, "pattern"))
                return new PureToolResult(call.Id, false, patErr!);
            if (parsedPatterns is { Count: > 0 })
                patterns = parsedPatterns;

            if (!ToolJsonArgs.TryGetOptionalString(root, out var parsedPath, out var pathErr, trim: true, "path", "file_path", "filePath"))
                return new PureToolResult(call.Id, false, pathErr!);
            if (parsedPath is not null)
                relPath = parsedPath;

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var mrRaw, out var mrErr, "max_results", "limit"))
                return new PureToolResult(call.Id, false, mrErr!);
            if (mrRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'max_results' 必须是正整数。");
            if (mrRaw is > 0)
                maxResults = Math.Min(mrRaw.Value, 5000);

            if (!ToolJsonArgs.TryGetOptionalInt(root, out var offsetRaw, out var offErr, "offset"))
                return new PureToolResult(call.Id, false, offErr!);
            if (offsetRaw is < 0)
                return new PureToolResult(call.Id, false, "参数 'offset' 必须是非负整数。");
            offset = offsetRaw ?? 0;

            if (!ToolJsonArgs.TryGetOptionalBool(root, out var iiRaw, out var iiErr, "include_ignored"))
                return new PureToolResult(call.Id, false, iiErr!);
            includeIgnored = iiRaw ?? false;
        }
        catch (JsonException ex)
        {
            span.Fail("invalid_arguments");
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        span.Tag("path", relPath);
        span.Tag("pattern", string.Join(" | ", patterns));
        var targetDir = ResolveReadablePath(relPath, _workspaceRoot, out var wasTransformed, out var error);
        if (targetDir is null) { span.Fail("path_rejected"); return new PureToolResult(call.Id, false, error); }

        if (!SecurityReadable(targetDir))
        {
            span.Fail("security_denied");
            return new PureToolResult(call.Id, false, $"访问被拒绝：安全策略禁止读取 '{relPath}'。");
        }

        if (!Directory.Exists(targetDir))
        {
            if (File.Exists(targetDir))
                return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'（该路径是文件而非目录）。");
            var wildcardHint = relPath.IndexOfAny(['*', '?']) >= 0
                ? "（通配符模式请传在 pattern 参数，path 传起始目录）"
                : string.Empty;
            var resolvedNote = wasTransformed ? $"（解析为 '{targetDir}'）" : string.Empty;
            return new PureToolResult(call.Id, false, $"目录不存在：'{relPath}'{resolvedNote}。{wildcardHint}");
        }

        if (!TryBuildGlobCandidateFilter(patterns, out var filter, out var filterErr))
            return new PureToolResult(call.Id, false, filterErr!);

        // 与 grep_search 共用同一套检索上下文：起点自己的 .gitignore 与仓库祖先规则都要生效。
        var scope = CreateSearchScope(targetDir, includeIgnored);
        var notes = new TraversalNotes();

        var matched = new List<string>();
        var skipped = 0;
        var truncated = false;
        {
            using var scanSpan = PerfTracer.Step("tool.glob.scan");
            foreach (var (_, display) in EnumerateDirectoryCandidates(scope, filter, includeIgnored, notes, ct))
            {
                if (skipped < offset) { skipped++; continue; }
                // 多看一条再截断：恰好 max_results 条时不误报"已截断"。
                if (matched.Count == maxResults) { truncated = true; break; }
                matched.Add(display);
            }
            // 未分页的完整结果按全局字典序呈现；分页结果保持与游标一致的确定性遍历序，避免跨页倒序/错位。
            if (offset == 0 && !truncated)
                matched.Sort(StringComparer.Ordinal);
            scanSpan.Tag("matched", matched.Count);
            scanSpan.Tag("truncated", truncated);
        }

        if (matched.Count == 0)
        {
            var miss = new StringBuilder(skipped > 0 && offset > 0
                ? $"offset {offset} 已超出总匹配文件数（共 {skipped} 个）。"
                : "未找到匹配文件。");
            AppendTraversalNotes(miss, notes);
            return ObserveGlob(new(call.Id, true, miss.ToString()), targetDir, matched, patterns, includeIgnored);
        }

        var output = new StringBuilder(string.Join("\n", matched));
        if (truncated)
        {
            var nextOffset = offset + matched.Count;
            output.Append(
                $"\n[已达到最大数量（{maxResults} 条{(offset > 0 ? $"，offset={offset}" : "")}），列表被截断（next offset: {nextOffset}）。" +
                $"继续翻页可传 offset: {nextOffset}，或收窄 pattern/path、提高 max_results]");
        }
        AppendTraversalNotes(output, notes);

        return ObserveGlob(new(call.Id, true, output.ToString()), targetDir, matched, patterns, includeIgnored);
    }

    /// <summary>物理与逻辑工作区共用的 glob_files 过滤器构建：仅对含路径分隔符的模式启用目录前缀剪枝。</summary>
    internal static bool TryBuildGlobCandidateFilter(IReadOnlyList<string> patterns, out CandidateFilter filter, out string? error)
    {
        error = null;
        if (patterns.Count == 1)
        {
            var p = patterns[0];
            var globMatcher = BuildWildcardMatcher(p);
            if (ReferenceEquals(globMatcher, NeverMatch))
            {
                filter = CandidateFilter.All;
                error = $"无效的通配符模式：'{p}'。";
                return false;
            }
            filter = globMatcher is null
                ? CandidateFilter.All
                : new WildcardCandidateFilter(globMatcher, GlobPrefix.ForWildcard(p));
            return true;
        }

        var filters = new List<CandidateFilter>(patterns.Count);
        var matchAll = false;
        foreach (var p in patterns)
        {
            var globMatcher = BuildWildcardMatcher(p);
            if (ReferenceEquals(globMatcher, NeverMatch))
            {
                filter = CandidateFilter.All;
                error = $"无效的通配符模式：'{p}'。";
                return false;
            }
            if (globMatcher is null) { matchAll = true; break; }
            filters.Add(new WildcardCandidateFilter(globMatcher, GlobPrefix.ForWildcard(p)));
        }
        filter = matchAll ? CandidateFilter.All : new AnyCandidateFilter(filters.ToArray());
        return true;
    }

    /// <summary>默认排除目录与目录符号链接不再静默跳过：跳过数量写进结果，避免"未找到"被误读成"不存在"。</summary>
    internal static void AppendTraversalNotes(StringBuilder output, TraversalNotes notes)
    {
        if (notes.ExcludedDirectories > 0)
            output.Append($"\n[已跳过 {notes.ExcludedDirectories} 个默认排除目录（bin、obj、node_modules、target 等）；" +
                          "需要检索它们请加 include_ignored: true]");
        if (notes.LinkedDirectories > 0)
            output.Append($"\n[已跳过 {notes.LinkedDirectories} 个目录符号链接/联接（不跟随，避免越出检索范围或成环）]");
    }
}
