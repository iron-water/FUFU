using System.Text;
using Fumo;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    internal sealed record ParsedProjectsCommand(
        string Action,
        bool OnlyMissing = false,
        string? OldPathOrId = null,
        string? NewPath = null,
        bool Merge = false,
        bool DryRun = false);

    internal static ParsedProjectsCommand ParseProjectsCommandArgs(string argument)
    {
        var tokens = SplitDirTokens(argument.Trim());
        if (tokens.Count == 0)
            return new("list");

        var first = tokens[0].ToLowerInvariant();
        if (first is "list" or "missing" or "--missing")
        {
            var onlyMissing = first is "missing" or "--missing";
            for (var i = 1; i < tokens.Count; i++)
            {
                if (tokens[i].Equals("--missing", StringComparison.OrdinalIgnoreCase))
                    onlyMissing = true;
                else
                    throw new ArgumentException($"未知 /projects 参数：{tokens[i]}。用法：/projects [list|missing|relocate <旧路径或ID> <新路径> [--merge] [--dry-run]]");
            }
            return new("list", OnlyMissing: onlyMissing);
        }

        if (first is "relocate" or "move" or "mv")
        {
            var merge = false;
            var dryRun = false;
            var positionals = new List<string>(2);
            for (var i = 1; i < tokens.Count; i++)
            {
                var token = tokens[i];
                if (token.Equals("--merge", StringComparison.OrdinalIgnoreCase))
                    merge = true;
                else if (token.Equals("--dry-run", StringComparison.OrdinalIgnoreCase))
                    dryRun = true;
                else if (token.StartsWith('-'))
                    throw new ArgumentException($"未知选项：{token}。支持 --merge 与 --dry-run。");
                else
                    positionals.Add(token);
            }
            if (positionals.Count != 2)
                throw new ArgumentException("用法：/projects relocate <旧路径或项目ID> <新路径> [--merge] [--dry-run]");
            return new("relocate", OldPathOrId: positionals[0], NewPath: positionals[1], Merge: merge, DryRun: dryRun);
        }

        throw new ArgumentException($"未知 /projects 子命令：{tokens[0]}。支持 list、missing、relocate。");
    }

    private void RunProjectsCommand(string argument)
    {
        ParsedProjectsCommand parsed;
        try { parsed = ParseProjectsCommandArgs(argument); }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return;
        }

        var dataRoot = EffectiveDataRoot();
        var hostClient = (_active as IFuiExtensionSession)?.HostClient;
        if (hostClient is null && string.IsNullOrWhiteSpace(dataRoot))
        {
            Error("当前会话未连接本地数据根，无法管理项目索引。");
            return;
        }

        var layout = string.IsNullOrWhiteSpace(dataRoot) ? null : new AppDataLayout(dataRoot);

        if (parsed.Action == "list")
        {
            Begin("projects", async ct =>
            {
                var entries = await ListProjectsForFuiAsync(hostClient, layout, ct).ConfigureAwait(false);
                if (parsed.OnlyMissing)
                    entries = entries.Where(e => !e.ExistsOnDisk).ToArray();
                return new Result(Action: new(FormatProjectsListForFui(entries, parsed.OnlyMissing)));
            }, cancellable: true);
            return;
        }

        Begin("projects", async ct =>
        {
            var result = await RelocateProjectForFuiAsync(
                hostClient, layout, parsed.OldPathOrId!, parsed.NewPath!, parsed.Merge, parsed.DryRun, ct).ConfigureAwait(false);
            return new Result(Action: new(FormatProjectRelocationForFui(result)));
        }, cancellable: true);
    }

    private static async Task<IReadOnlyList<ProjectInventoryEntry>> ListProjectsForFuiAsync(
        RemoteHostClient? hostClient, AppDataLayout? layout, CancellationToken ct)
    {
        if (hostClient is not null)
        {
            try { return await hostClient.ListProjectsAsync(ct).ConfigureAwait(false); }
            catch (HostUnavailableException) when (layout is not null) { }
        }
        if (layout is not null && HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                var client = new RemoteHostClient(new RemoteSessionOptions(layout, "fui-projects") { StartHost = false });
                return await client.ListProjectsAsync(ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return ProjectRelocation.ListProjects(layout ?? throw new InvalidOperationException("缺少本地数据根。"));
    }

    private static async Task<ProjectRelocationResult> RelocateProjectForFuiAsync(
        RemoteHostClient? hostClient,
        AppDataLayout? layout,
        string oldPathOrId,
        string newPath,
        bool merge,
        bool dryRun,
        CancellationToken ct)
    {
        var req = new HostProjectRelocateArgs(oldPathOrId, newPath, merge, dryRun);
        if (hostClient is not null)
        {
            try { return await hostClient.RelocateProjectAsync(req, ct).ConfigureAwait(false); }
            catch (HostUnavailableException) when (layout is not null) { }
        }
        if (layout is not null && HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                var client = new RemoteHostClient(new RemoteSessionOptions(layout, "fui-projects") { StartHost = false });
                return await client.RelocateProjectAsync(req, ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return ProjectRelocation.Relocate(
            layout ?? throw new InvalidOperationException("缺少本地数据根。"),
            oldPathOrId,
            newPath,
            new ProjectRelocationOptions(merge, dryRun));
    }

    private static string FormatProjectsListForFui(IReadOnlyList<ProjectInventoryEntry> entries, bool onlyMissing)
    {
        if (entries.Count == 0)
            return onlyMissing ? "没有发现磁盘目录已缺失的项目。" : "当前尚未登记任何项目。";

        var missingCount = entries.Count(e => !e.ExistsOnDisk);
        var sb = new StringBuilder();
        sb.AppendLine(onlyMissing
            ? $"磁盘目录已缺失的项目（共 {entries.Count} 个）："
            : $"已登记项目（共 {entries.Count} 个，磁盘缺失 {missingCount} 个）：");
        foreach (var e in entries)
        {
            var status = e.ExistsOnDisk ? "[正常]" : "[缺失]";
            var cp = (e.HasRefsCheckpoints, e.HasShadowGitCheckpoints) switch
            {
                (true, true) => "refs+git",
                (true, false) => "refs",
                (false, true) => "git",
                _ => "无"
            };
            sb.AppendLine($"  {status} {e.Path}");
            sb.AppendLine($"    ID: {e.Id} · 会话 {e.SessionCount} · 附加引用 {e.AdditionalDirectoryRefCount} · 检查点 {cp}");
        }
        return sb.ToString().TrimEnd();
    }

    private static string FormatProjectRelocationForFui(ProjectRelocationResult r)
    {
        var sb = new StringBuilder();
        var prefix = r.DryRun ? "[预演 Dry-Run]" : "[迁移完成]";
        var modeText = r.Mode switch
        {
            ProjectRelocationMode.InPlace => "原地重定位（保留原项目 ID）",
            ProjectRelocationMode.AbsorbEmptyTarget => "吸收空占位后原地重定位",
            ProjectRelocationMode.MergeIntoTarget => "合并至已有目标项目",
            _ => r.Mode.ToString()
        };
        sb.AppendLine($"{prefix} {modeText}");
        sb.AppendLine($"  {r.OldPath} → {r.NewPath}");
        sb.AppendLine($"  会话 {r.SessionsCount} 条" +
            (r.SessionFilesMoved > 0 ? $"（搬移 {r.SessionFilesMoved} 项）" : "") +
            $" · 附加引用更新 {r.AdditionalDirectoryBindingsUpdated} · 检查点 refs={r.Workspace.RefsV3Status}/git={r.Workspace.ShadowGitStatus} · 安全策略 {(r.SecurityPolicyUpdated ? "已更新" : "无需变更")}");
        foreach (var w in r.Warnings)
            sb.AppendLine($"  ⚠ {w}");
        if (r.DryRun)
            sb.AppendLine("  确认无误后去掉 --dry-run 执行正式迁移。");
        return sb.ToString().TrimEnd();
    }
}
