using System.Text;
using System.Text.Json;
using Fumo;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static class CliProjectCommands
{
    internal static string Usage => CliHelp.RenderTopic("projects");

    internal static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken ct)
    {
        var args = options.Arguments;
        if (args.Count > 0 && args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return 0;
        }

        var layout = new AppDataLayout(options.AppDataRoot);
        var first = args.Count > 0 ? args[0].ToLowerInvariant() : "list";

        if (first is "list" or "missing" or "--missing")
        {
            var onlyMissing = first is "missing" or "--missing";
            var startIdx = first == "--missing" ? 1 : (args.Count > 0 ? 1 : 0);
            for (var i = startIdx; i < args.Count; i++)
            {
                if (args[i].Equals("--missing", StringComparison.OrdinalIgnoreCase))
                    onlyMissing = true;
                else
                    throw new ArgumentException($"未知选项或参数：{args[i]}\n\n{Usage}");
            }

            var entries = await ListAsync(layout, ct).ConfigureAwait(false);
            if (onlyMissing)
                entries = entries.Where(e => !e.ExistsOnDisk).ToArray();

            if (options.Json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(entries, HostProtocol.Json)).ConfigureAwait(false);
            }
            else
            {
                await output.WriteLineAsync(FormatList(entries, onlyMissing)).ConfigureAwait(false);
            }
            return 0;
        }

        if (first is "relocate" or "move" or "mv")
        {
            var merge = false;
            var dryRun = false;
            var positionals = new List<string>(2);
            for (var i = 1; i < args.Count; i++)
            {
                var token = args[i];
                if (token.Equals("--merge", StringComparison.OrdinalIgnoreCase))
                    merge = true;
                else if (token.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                    dryRun = true;
                else if (token.StartsWith('-'))
                    throw new ArgumentException($"未知选项：{token}\n\n{Usage}");
                else
                    positionals.Add(token);
            }

            if (positionals.Count != 2)
                throw new ArgumentException("用法：fufucode projects relocate <旧路径或项目ID> <新路径> [--merge] [--dry-run] [--json]");

            var result = await RelocateAsync(layout, positionals[0], positionals[1], merge, dryRun, ct).ConfigureAwait(false);
            if (options.Json)
            {
                await output.WriteLineAsync(JsonSerializer.Serialize(result, HostProtocol.Json)).ConfigureAwait(false);
            }
            else
            {
                await output.WriteLineAsync(FormatRelocation(result)).ConfigureAwait(false);
            }
            return 0;
        }

        throw new ArgumentException($"未知 projects 子命令：{args[0]}\n\n{Usage}");
    }

    internal static async Task<IReadOnlyList<ProjectInventoryEntry>> ListAsync(AppDataLayout layout, CancellationToken ct)
    {
        if (HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-projects") { StartHost = false });
                return await client.ListProjectsAsync(ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return ProjectRelocation.ListProjects(layout);
    }

    internal static async Task<ProjectRelocationResult> RelocateAsync(
        AppDataLayout layout,
        string oldPathOrId,
        string newPath,
        bool merge,
        bool dryRun,
        CancellationToken ct)
    {
        if (HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-projects") { StartHost = false });
                return await client.RelocateProjectAsync(
                    new HostProjectRelocateArgs(oldPathOrId, newPath, merge, dryRun), ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return ProjectRelocation.Relocate(layout, oldPathOrId, newPath, new ProjectRelocationOptions(merge, dryRun));
    }

    internal static string FormatList(IReadOnlyList<ProjectInventoryEntry> entries, bool onlyMissing)
    {
        if (entries.Count == 0)
            return onlyMissing ? "没有发现磁盘目录已缺失的项目。" : "当前尚未登记任何项目。";

        var missingCount = entries.Count(e => !e.ExistsOnDisk);
        var sb = new StringBuilder();
        sb.AppendLine(onlyMissing
            ? $"磁盘目录已缺失的项目（共 {entries.Count} 个）："
            : $"已登记项目（共 {entries.Count} 个，磁盘缺失 {missingCount} 个）：");
        foreach (var entry in entries)
        {
            var status = entry.ExistsOnDisk ? "[正常]" : "[缺失]";
            var cp = (entry.HasRefsCheckpoints, entry.HasShadowGitCheckpoints) switch
            {
                (true, true) => "refs+git",
                (true, false) => "refs",
                (false, true) => "git",
                _ => "无"
            };
            var trust = entry.TrustDecision switch
            {
                ProjectTrustDecision.Trust => "已信任",
                ProjectTrustDecision.DoNotTrust => "不信任",
                _ => "未决"
            };
            sb.AppendLine($"  {status} {entry.Path}");
            sb.AppendLine($"         ID: {entry.Id}  会话: {entry.SessionCount}  附加目录引用: {entry.AdditionalDirectoryRefCount}  检查点: {cp}  信任: {trust}");
        }
        return sb.ToString().TrimEnd();
    }

    internal static string FormatRelocation(ProjectRelocationResult r)
    {
        var sb = new StringBuilder();
        var prefix = r.DryRun ? "[预演 Dry-Run]" : "[迁移完成]";
        var modeText = r.Mode switch
        {
            ProjectRelocationMode.InPlace => "原地重定位（保留原项目 ID）",
            ProjectRelocationMode.AbsorbEmptyTarget => "吸收目标空占位后原地重定位（保留原项目 ID）",
            ProjectRelocationMode.MergeIntoTarget => "合并至已有目标项目（搬移会话文件与分叉归属）",
            _ => r.Mode.ToString()
        };
        sb.AppendLine($"{prefix} {modeText}");
        sb.AppendLine($"  原路径：{r.OldPath}");
        sb.AppendLine($"  新路径：{r.NewPath}");
        sb.AppendLine(string.Equals(r.OldProjectId, r.EffectiveProjectId, StringComparison.Ordinal)
            ? $"  项目 ID：{r.EffectiveProjectId}（不变）"
            : $"  项目 ID：{r.OldProjectId} -> {r.EffectiveProjectId}");
        sb.AppendLine($"  会话数：{r.SessionsCount}" +
            (r.SessionFilesMoved > 0 ? $"（搬移文件/目录 {r.SessionFilesMoved} 项）" : "") +
            (r.ForkProjectsUpdated > 0 ? $"（更新子分叉归属 {r.ForkProjectsUpdated} 个）" : ""));
        sb.AppendLine($"  附加目录引用更新：{r.AdditionalDirectoryBindingsUpdated} 条 · 最近项目列表：{(r.RecentProjectsUpdated ? "已更新" : "无需变更")} · 信任状态：{(r.TrustPreserved ? "已保留" : "无")} · 安全策略：{(r.SecurityPolicyUpdated ? "已更新" : "无需变更")}");
        sb.AppendLine($"  工作区检查点：FuFuReFS={FormatCp(r.Workspace.RefsV3Status)} · 旧refs={FormatCp(r.Workspace.LegacyRefsStatus)} · ShadowGit={FormatCp(r.Workspace.ShadowGitStatus)} · 分叉元数据={r.Workspace.ForkViewsUpdated}");
        if (r.Warnings.Count > 0)
        {
            sb.AppendLine("  提示/警告：");
            foreach (var w in r.Warnings)
                sb.AppendLine($"    ⚠ {w}");
        }
        if (r.DryRun)
            sb.AppendLine("  确认无误后去掉 --dry-run 即可正式执行。");
        return sb.ToString().TrimEnd();
    }

    private static string FormatCp(CheckpointStoreMoveStatus status) => status switch
    {
        CheckpointStoreMoveStatus.None => "无",
        CheckpointStoreMoveStatus.WouldMove => "待迁移",
        CheckpointStoreMoveStatus.Moved => "已迁移",
        CheckpointStoreMoveStatus.SkippedConflict => "目标已存在(跳过)",
        CheckpointStoreMoveStatus.Failed => "失败",
        _ => status.ToString()
    };
}
