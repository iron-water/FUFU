using System.Globalization;
using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>FUI 外部会话导入服务抽象（默认经 FumoHost RPC 执行，测试可注入替身）。</summary>
internal interface IFuiImportService
{
    Task<IReadOnlyList<HostImportSourceInfo>> ListSourcesAsync(CancellationToken ct = default);
    Task<HostImportScanResult> ScanAsync(HostImportScanArgs args, CancellationToken ct = default);
    Task<HostImportPreviewResult> PreviewAsync(HostImportPreviewArgs args, CancellationToken ct = default);
    Task<HostImportRunResult> RunAsync(HostImportRunArgs args, CancellationToken ct = default);
}

/// <summary>测试或自定义会话可实现的导入服务接缝。</summary>
internal interface IFuiImportSession
{
    IFuiImportService ImportService { get; }
}

internal sealed class RemoteHostFuiImportService(RemoteHostClient client) : IFuiImportService
{
    private readonly RemoteHostClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public Task<IReadOnlyList<HostImportSourceInfo>> ListSourcesAsync(CancellationToken ct = default) =>
        _client.ImportSourcesAsync(ct);

    public Task<HostImportScanResult> ScanAsync(HostImportScanArgs args, CancellationToken ct = default) =>
        _client.ImportScanAsync(args, ct);

    public Task<HostImportPreviewResult> PreviewAsync(HostImportPreviewArgs args, CancellationToken ct = default) =>
        _client.ImportPreviewAsync(args, ct);

    public Task<HostImportRunResult> RunAsync(HostImportRunArgs args, CancellationToken ct = default) =>
        _client.ImportRunAsync(args, ct);
}

internal sealed record ParsedImportCommand(
    string Action,
    string SourceFilter = "auto",
    string? FromPath = null,
    bool AllProjects = false,
    string Mode = "standard",
    string OnConflict = "skip",
    bool IncludeSubagents = false,
    bool ForceCurrentProject = false);

internal sealed class FuiImportPanelState
{
    public string SourceFilter { get; set; } = "auto";
    public bool AllProjects { get; set; }
    public string? FromPath { get; set; }
    public string Mode { get; set; } = "standard";
    public string OnConflict { get; set; } = "skip";
    public bool IncludeSubagents { get; set; }
    public bool ForceCurrentProject { get; set; }
    public string? ProjectPath { get; set; }
    public IReadOnlyList<HostImportSourceInfo> Sources { get; set; } = [];
    public IReadOnlyList<HostImportCandidate> Candidates { get; set; } = [];
    public IReadOnlyList<string> Warnings { get; set; } = [];
    public HashSet<string> SelectedKeys { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HostImportPreviewResult> Previews { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PreviewErrors { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string? LoadingPreviewKey { get; set; }
    public HostImportRunResult? LastResult { get; set; }
}

internal static class FuiImportWorkbench
{
    internal const string OpenSessionPrefix = "import-open:";
    internal const string ReturnToListValue = "import-back";
    internal const string CloseResultValue = "import-close";

    internal const string EmptyUnavailable = "当前会话未连接本地 FumoHost 服务，无法扫描或导入外部会话。";
    internal const string CandidateFooter =
        "Space 选/消 · Tab 切源 · F2 范围 · F3 模式 · F4 冲突 · F5 刷新 · Alt+A/F6 全选 · Enter 导入 · Esc 关闭";
    internal const string ResultFooter = "↑↓ 查看 · Enter 打开会话 / 返回 · Esc 关闭";

    internal static ParsedImportCommand ParseArgs(string argument)
    {
        var tokens = SplitTokens(argument.Trim());
        if (tokens.Count == 0)
            return new("panel");

        var action = "panel";
        var sourceFilter = "auto";
        string? fromPath = null;
        var allProjects = false;
        var mode = "standard";
        var onConflict = "skip";
        var includeSubagents = false;
        var forceCurrentProject = false;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            var lower = token.ToLowerInvariant();
            if (i == 0 && lower is "sources" or "list-sources")
            {
                action = "sources";
                continue;
            }
            if (i == 0 && lower is "scan" or "panel")
            {
                action = "panel";
                continue;
            }
            if (lower is "--all" or "all")
            {
                allProjects = true;
                continue;
            }
            if (lower is "--include-subagents" or "--subagents")
            {
                includeSubagents = true;
                continue;
            }
            if (lower is "--current-project" or "--into-current")
            {
                forceCurrentProject = true;
                continue;
            }
            if (lower is "--from" or "-f")
            {
                if (i + 1 >= tokens.Count)
                    throw new ArgumentException("用法：/import --from <文件或目录路径>");
                fromPath = tokens[++i];
                continue;
            }
            if (lower is "--mode" or "-m")
            {
                if (i + 1 >= tokens.Count)
                    throw new ArgumentException("用法：/import --mode <standard|transcript-only>");
                var raw = tokens[++i].Trim().ToLowerInvariant();
                mode = raw is "transcript-only" or "transcript" or "light" ? "transcript-only" : "standard";
                continue;
            }
            if (lower is "--on-conflict" or "--conflict")
            {
                if (i + 1 >= tokens.Count)
                    throw new ArgumentException("用法：/import --on-conflict <skip|update|duplicate>");
                var raw = tokens[++i].Trim().ToLowerInvariant();
                onConflict = raw is "update" or "duplicate" ? raw : "skip";
                continue;
            }
            if (lower is "claude" or "cc" or "claude-code" or "claudecode")
            {
                sourceFilter = "claude";
                continue;
            }
            if (lower is "codex" or "openai-codex")
            {
                sourceFilter = "codex";
                continue;
            }
            if (lower is "kimicode" or "kimi" or "kimi-code")
            {
                sourceFilter = "kimicode";
                continue;
            }
            if (lower is "fufucode" or "fufu" or "fumo" or "legacy")
            {
                sourceFilter = "fufucode";
                continue;
            }
            if (lower == "auto")
            {
                sourceFilter = "auto";
                continue;
            }
            if (token.StartsWith('-'))
                throw new ArgumentException($"未知 /import 参数：{token}");
            if (fromPath is null)
                fromPath = token;
            else
                throw new ArgumentException($"多余参数：{token}");
        }

        return new ParsedImportCommand(action, sourceFilter, fromPath, allProjects, mode, onConflict,
            includeSubagents, forceCurrentProject);
    }

    internal static string CandidateKey(HostImportCandidate candidate) =>
        string.IsNullOrWhiteSpace(candidate.BranchId)
            ? $"{candidate.SourceId}:{candidate.ExternalId}"
            : $"{candidate.SourceId}:{candidate.ExternalId}:{candidate.BranchId}";

    internal static string FormatSyncStatus(string status) => status.ToLowerInvariant() switch
    {
        "new" => "新",
        "updatable" => "可更新",
        "unchanged" => "已导入",
        "diverged" => "已分叉",
        _ => status,
    };

    internal static string FormatEntryStatus(string status) => status.ToLowerInvariant() switch
    {
        "imported" => "已导入",
        "updated" => "已更新",
        "skipped" => "已跳过",
        "failed" => "失败",
        _ => status,
    };

    internal static string FormatSourceTabLabel(FuiImportPanelState state)
    {
        if (string.Equals(state.SourceFilter, "auto", StringComparison.OrdinalIgnoreCase))
            return "全部来源";
        var hit = state.Sources.FirstOrDefault(s => string.Equals(s.Id, state.SourceFilter, StringComparison.OrdinalIgnoreCase));
        return hit?.Badge ?? state.SourceFilter;
    }

    internal static string BuildTitle(FuiImportPanelState state)
    {
        var sourceLabel = FormatSourceTabLabel(state);
        var scopeLabel = state.FromPath is { Length: > 0 }
            ? "自定义路径"
            : state.AllProjects || string.IsNullOrWhiteSpace(state.ProjectPath)
                ? "全部项目"
                : "当前项目";
        var modeLabel = state.Mode == "transcript-only" ? "仅纪要" : "标准";
        var conflictLabel = state.OnConflict switch
        {
            "update" => "更新",
            "duplicate" => "副本",
            _ => "跳过",
        };
        var extra = state.ForceCurrentProject ? "·归入本项目" : "";
        var sel = state.SelectedKeys.Count > 0 ? $" · 已选 {state.SelectedKeys.Count}" : "";
        return $"会话导入 · {sourceLabel} · {scopeLabel} · {modeLabel}/{conflictLabel}{extra}{sel}";
    }

    internal static IReadOnlyList<HostImportCandidate> FilterCandidates(FuiImportPanelState state)
    {
        if (string.Equals(state.SourceFilter, "auto", StringComparison.OrdinalIgnoreCase))
            return state.Candidates;
        return state.Candidates
            .Where(c => string.Equals(c.SourceId, state.SourceFilter, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    internal static string NextSourceFilter(FuiImportPanelState state, int delta)
    {
        var ordered = new List<string> { "auto" };
        foreach (var s in state.Sources)
        {
            if (!ordered.Contains(s.Id, StringComparer.OrdinalIgnoreCase))
                ordered.Add(s.Id);
        }
        foreach (var c in state.Candidates)
        {
            if (!ordered.Contains(c.SourceId, StringComparer.OrdinalIgnoreCase))
                ordered.Add(c.SourceId);
        }
        if (ordered.Count <= 1) return "auto";
        var current = ordered.FindIndex(id => string.Equals(id, state.SourceFilter, StringComparison.OrdinalIgnoreCase));
        if (current < 0) current = 0;
        var next = (current + delta) % ordered.Count;
        if (next < 0) next += ordered.Count;
        return ordered[next];
    }

    internal static IReadOnlyList<FuiChoice> BuildCandidateChoices(FuiImportPanelState state)
    {
        var visible = FilterCandidates(state);
        if (visible.Count == 0) return [];

        var choices = new List<FuiChoice>(visible.Count);
        foreach (var candidate in visible)
        {
            var key = CandidateKey(candidate);
            var checkedMark = state.SelectedKeys.Contains(key) ? "[✓]" : "[ ]";
            var title = TerminalText.SingleLine(string.IsNullOrWhiteSpace(candidate.Title) ? candidate.ExternalId : candidate.Title).Trim();
            var status = FormatSyncStatus(candidate.SyncStatus);
            var age = (candidate.UpdatedUtc ?? candidate.StartedUtc) is { } ts ? FormatRelativeTime(ts) : "";
            var label = age.Length > 0
                ? $"{checkedMark} [{candidate.SourceBadge}] {title} · {status} · {age}"
                : $"{checkedMark} [{candidate.SourceBadge}] {title} · {status}";

            var detail = BuildCandidateDetail(state, candidate, key);
            var searchText = string.Join('\n', new[]
            {
                candidate.SourceId,
                candidate.SourceBadge,
                candidate.SourceDisplayName,
                candidate.ExternalId,
                title,
                status,
                candidate.OriginalWorkspace ?? "",
                candidate.ResolvedWorkspace ?? "",
                candidate.SourceModel ?? "",
            }.Where(s => !string.IsNullOrWhiteSpace(s)));

            choices.Add(new FuiChoice(key, label, detail, SearchText: searchText));
        }

        return choices;
    }

    internal static string BuildCandidateDetail(FuiImportPanelState state, HostImportCandidate candidate, string key)
    {
        var sb = new StringBuilder();
        var title = string.IsNullOrWhiteSpace(candidate.Title) ? candidate.ExternalId : candidate.Title.Trim();
        sb.AppendLine(title);
        sb.AppendLine($"来源  [{candidate.SourceBadge}] {candidate.SourceDisplayName} · {FormatSyncStatus(candidate.SyncStatus)}");
        sb.AppendLine($"标识  {candidate.ExternalId}" + (string.IsNullOrWhiteSpace(candidate.BranchId) ? "" : $" ({candidate.BranchId})"));

        if (!string.IsNullOrWhiteSpace(candidate.OriginalWorkspace))
        {
            if (candidate.ResolvedWorkspace is not null)
            {
                sb.AppendLine(candidate.FoldedFrom is not null
                    ? $"目录  {candidate.OriginalWorkspace} → {candidate.ResolvedWorkspace}"
                    : $"目录  {candidate.ResolvedWorkspace}");
            }
            else
            {
                sb.AppendLine($"目录  {candidate.OriginalWorkspace}（磁盘缺失 · 按 F7 可统一归入当前项目）");
            }
        }
        else
        {
            sb.AppendLine("目录  未记录工作区（按 F7 可统一归入当前项目）");
        }

        if (!string.IsNullOrWhiteSpace(candidate.ExistingSessionId))
        {
            var existingLabel = string.IsNullOrWhiteSpace(candidate.ExistingSessionName)
                ? candidate.ExistingSessionId
                : $"{candidate.ExistingSessionName} ({candidate.ExistingSessionId})";
            sb.AppendLine($"既有  {existingLabel}");
        }

        if (state.Previews.TryGetValue(key, out var preview))
        {
            var stats = new List<string>
            {
                $"{preview.TotalMessages} 轮（用户 {preview.UserMessages} / 助手 {preview.AssistantMessages}）",
            };
            if (preview.ToolCalls > 0) stats.Add($"工具 {preview.ToolCalls}");
            if (preview.Images > 0) stats.Add($"图片 {preview.Images}");
            if (preview.ThinkingBlocks > 0) stats.Add($"思考 {preview.ThinkingBlocks}");
            if (!string.IsNullOrWhiteSpace(preview.SourceModel)) stats.Add(preview.SourceModel);
            stats.Add(FormatBytes(preview.Candidate.SizeBytes));
            sb.AppendLine("统计  " + string.Join(" · ", stats));

            if (preview.Warnings.Count > 0)
            {
                sb.AppendLine();
                foreach (var w in preview.Warnings)
                    sb.AppendLine("⚠ " + w);
            }

            if (preview.HeadMessages.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("对话摘录");
                AppendMessages(sb, preview.HeadMessages);
                if (preview.TailMessages.Count > 0)
                {
                    sb.AppendLine("  …");
                    AppendMessages(sb, preview.TailMessages);
                }
            }
        }
        else if (state.PreviewErrors.TryGetValue(key, out var previewErr))
        {
            sb.AppendLine();
            sb.AppendLine("⚠ 预览读取失败：" + previewErr);
        }
        else
        {
            var est = candidate.MessageCountEstimate > 0 ? $"约 {candidate.MessageCountEstimate} 条 · " : "";
            sb.AppendLine($"大小  {est}{FormatBytes(candidate.SizeBytes)}");
            sb.AppendLine();
            sb.AppendLine(string.Equals(state.LoadingPreviewKey, key, StringComparison.OrdinalIgnoreCase)
                ? "正在加载对话预览…"
                : "等待加载预览…");
        }

        sb.AppendLine();
        var modeText = state.Mode == "transcript-only" ? "仅文本纪要" : "标准双层保真";
        var conflictText = state.OnConflict switch
        {
            "update" => "增量更新未续聊副本",
            "duplicate" => "另存新副本",
            _ => "跳过已有",
        };
        var targetText = state.ForceCurrentProject && !string.IsNullOrWhiteSpace(state.ProjectPath)
            ? $"统一归入 {state.ProjectPath}"
            : "保留各自原工作区";
        sb.AppendLine($"选项  {modeText} · 冲突：{conflictText} · {targetText}");
        if (state.Warnings.Count > 0)
        {
            foreach (var w in state.Warnings)
                sb.AppendLine("⚠ " + w);
        }
        return sb.ToString().TrimEnd();
    }

    internal static IReadOnlyList<FuiChoice> BuildResultChoices(HostImportRunResult result)
    {
        var choices = new List<FuiChoice>(result.Entries.Count + 4)
        {
            FuiChoiceGroups.Header($"导入完成 · 新增 {result.Imported} · 更新 {result.Updated} · 跳过 {result.Skipped} · 失败 {result.Failed}"),
        };

        foreach (var entry in result.Entries)
        {
            var name = TerminalText.SingleLine(string.IsNullOrWhiteSpace(entry.SessionName) ? entry.ExternalId : entry.SessionName).Trim();
            var status = FormatEntryStatus(entry.Status);
            var glyph = entry.Status switch
            {
                "imported" or "updated" => "✓",
                "failed" => "×",
                _ => "·",
            };
            var canOpen = entry.Status is "imported" or "updated" && !string.IsNullOrWhiteSpace(entry.SessionId);
            var value = canOpen ? OpenSessionPrefix + entry.SessionId : $"entry:{entry.SourceId}:{entry.ExternalId}";
            var detail = new StringBuilder();
            detail.AppendLine(name);
            detail.AppendLine($"状态  [{entry.SourceBadge}] {status}");
            if (!string.IsNullOrWhiteSpace(entry.SessionId)) detail.AppendLine($"会话  {entry.SessionId}");
            if (!string.IsNullOrWhiteSpace(entry.ProjectPath)) detail.AppendLine($"项目  {entry.ProjectPath}");
            if (entry.MessageCount > 0)
                detail.AppendLine($"统计  {entry.MessageCount} 轮 · 工具 {entry.ToolCallCount} · 图片 {entry.ImageCount} · {FormatBytes(entry.Bytes)}");
            if (!string.IsNullOrWhiteSpace(entry.Detail)) detail.AppendLine($"说明  {entry.Detail}");
            if (entry.Warnings is { Count: > 0 })
            {
                foreach (var w in entry.Warnings) detail.AppendLine("⚠ " + w);
            }
            if (canOpen)
            {
                detail.AppendLine();
                detail.AppendLine("按 Enter 立即打开此导入会话");
            }

            choices.Add(new FuiChoice(
                value,
                $"{glyph} [{entry.SourceBadge}] {name} · {status}",
                detail.ToString().TrimEnd(),
                SearchText: $"{name}\n{entry.SourceBadge}\n{entry.ExternalId}\n{entry.SessionId ?? ""}\n{status}"));
        }

        choices.Add(FuiChoiceGroups.Header("操作"));
        choices.Add(new FuiChoice(ReturnToListValue, "← 返回导入列表（重新扫描）", "返回 /import 面板并刷新同步状态"));
        choices.Add(new FuiChoice(CloseResultValue, "× 关闭面板", "关闭导入结果并返回对话"));
        return choices;
    }

    internal static string FormatSourcesSummary(IReadOnlyList<HostImportSourceInfo> sources)
    {
        if (sources.Count == 0) return "未注册任何外部会话导入源。";
        var sb = new StringBuilder();
        sb.AppendLine($"本机外部会话源探测（共 {sources.Count} 个）：");
        foreach (var s in sources)
        {
            var tag = s.Available ? $"可用 · 约 {s.EstimatedSessions} 条" : "未检测到";
            sb.AppendLine($"  [{s.Badge}] {s.DisplayName} ({s.Id}) — {tag}");
            if (s.DetectedRoots.Count > 0)
                sb.AppendLine("    目录：" + string.Join("; ", s.DetectedRoots));
        }
        sb.AppendLine("输入 /import 打开交互式导入面板。");
        return sb.ToString().TrimEnd();
    }

    internal static string FormatSourceBadge(string? sourceAgent) => sourceAgent?.Trim().ToLowerInvariant() switch
    {
        "claude" or "cc" => "CC",
        "codex" => "Codex",
        "kimicode" or "kimi" => "Kimi",
        "fufucode" or "fufu" => "FuFu",
        { Length: > 0 } other => other,
        _ => "",
    };

    private static void AppendMessages(StringBuilder sb, IReadOnlyList<HostImportPreviewMessage> messages)
    {
        foreach (var msg in messages)
        {
            var role = msg.Role switch
            {
                "user" => "用户",
                "assistant" => "助手",
                _ => msg.Role,
            };
            var extras = new List<string>(3);
            if (msg.ToolCallCount > 0) extras.Add($"{msg.ToolCallCount}工具");
            if (msg.ImageCount > 0) extras.Add($"{msg.ImageCount}图");
            if (msg.HasThinking) extras.Add("思考");
            var tag = extras.Count > 0 ? $"[{role}·{string.Join('/', extras)}]" : $"[{role}]";
            sb.AppendLine($"  {tag} {TerminalText.SingleLine(msg.Preview)}");
        }
    }

    private static string FormatRelativeTime(DateTimeOffset timestamp)
    {
        var delta = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
        if (delta.TotalMinutes < 1) return "刚刚";
        if (delta.TotalHours < 1) return $"{(int)delta.TotalMinutes}分钟前";
        if (delta.TotalDays < 1) return $"{(int)delta.TotalHours}小时前";
        if (delta.TotalDays < 30) return $"{(int)delta.TotalDays}天前";
        return timestamp.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:0.#} KB";
        return $"{bytes / (1024.0 * 1024.0):0.#} MB";
    }

    private static List<string> SplitTokens(string text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        var sb = new StringBuilder();
        var inQuotes = false;
        var quoteChar = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == quoteChar) inQuotes = false;
                else sb.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                inQuotes = true;
                quoteChar = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (sb.Length > 0) { result.Add(sb.ToString()); sb.Clear(); }
            }
            else
            {
                sb.Append(ch);
            }
        }
        if (sb.Length > 0) result.Add(sb.ToString());
        return result;
    }
}
