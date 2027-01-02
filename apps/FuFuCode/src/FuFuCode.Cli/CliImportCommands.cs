using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;
using FuFuCode.Imports;

namespace FuFuCode.Cli;

/// <summary>
/// <c>fufucode sessions import</c> 统一外部 Agent 会话历史导入命令群：
/// <list type="bullet">
///   <item><c>sessions import sources</c>：探测本机可用外部 Agent 导入源；</item>
///   <item><c>sessions import scan</c>：只读扫描候选与增量状态（new/unchanged/updatable/diverged）；</item>
///   <item><c>sessions import preview &lt;id或路径&gt;</c>：预览单条外部会话的首末轮与统计；</item>
///   <item><c>sessions import [选项]</c>：执行导入（在线走 FumoHost 单写者 RPC，离线持 HostInstanceLock 直连）。</item>
/// </list>
/// </summary>
public static class CliImportCommands
{
    public const int RuntimeError = 1;

    public static async Task<int> RunAsync(
        AppDataLayout layout,
        string projectPath,
        bool projectSpecified,
        bool json,
        IReadOnlyList<string> args,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        // args[0] == "import"
        var sub = args.Count >= 2 ? args[1].ToLowerInvariant() : "";
        return sub switch
        {
            "sources" => await SourcesAsync(layout, args.Skip(2).ToArray(), json, output, cancellationToken).ConfigureAwait(false),
            "scan" => await ScanAsync(layout, projectPath, projectSpecified, args.Skip(2).ToArray(), json, output, cancellationToken).ConfigureAwait(false),
            "preview" => await PreviewAsync(layout, args.Skip(2).ToArray(), json, output, cancellationToken).ConfigureAwait(false),
            _ => await ExecuteImportAsync(layout, projectPath, projectSpecified, args.Skip(1).ToArray(), json, output, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async Task<int> SourcesAsync(
        AppDataLayout layout,
        IReadOnlyList<string> rest,
        bool json,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        if (rest.Count > 0)
            throw new ArgumentException("Usage: sessions import sources [--json].");

        var sources = await QuerySourcesAsync(layout, cancellationToken).ConfigureAwait(false);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new { sources }, HostProtocol.Json)).ConfigureAwait(false);
            return 0;
        }

        foreach (var src in sources)
        {
            var status = src.Available ? $"available (~{src.EstimatedSessions})" : "not-found";
            await output.WriteLineAsync($"{src.Id,-10} [{src.Badge,-5}] {status,-18} {src.DisplayName} — {src.Description}").ConfigureAwait(false);
            foreach (var root in src.DetectedRoots)
                await output.WriteLineAsync($"           root: {root}").ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> ScanAsync(
        AppDataLayout layout,
        string projectPath,
        bool projectSpecified,
        IReadOnlyList<string> rest,
        bool json,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var sources = new List<string>();
        var fromPaths = new List<string>();
        var all = false;
        var includeSubagents = false;
        var onlyChanged = false;
        string? query = null;

        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--source" or "-s" when i + 1 < rest.Count:
                    sources.Add(rest[++i]);
                    break;
                case "--from" when i + 1 < rest.Count:
                    fromPaths.Add(rest[++i]);
                    break;
                case "--query" or "-q" when i + 1 < rest.Count:
                    query = rest[++i];
                    break;
                case "--all":
                    all = true;
                    break;
                case "--include-subagents" or "--include-nested":
                    includeSubagents = true;
                    break;
                case "--only-changed":
                    onlyChanged = true;
                    break;
                default:
                    throw new ArgumentException(
                        "Usage: sessions import scan [--source <auto|claude|codex|kimicode|fufucode>]... [--from <path>]... [--all] [--query <text>] [--include-subagents] [--only-changed] [--project <path>] [--json].");
            }
        }

        string? scope = null;
        if (projectSpecified) scope = projectPath;
        else if (!all && fromPaths.Count == 0) scope = projectPath;

        var scanArgs = new HostImportScanArgs(
            Sources: sources.Count > 0 ? sources : null,
            FromPaths: fromPaths.Count > 0 ? fromPaths : null,
            ScopePath: scope,
            AllProjects: all,
            Query: query,
            IncludeSubagents: includeSubagents,
            IncludeUnchanged: !onlyChanged);

        var result = await QueryScanAsync(layout, scanArgs, cancellationToken).ConfigureAwait(false);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(result, HostProtocol.Json)).ConfigureAwait(false);
            return 0;
        }

        if (result.Candidates.Count == 0)
        {
            await output.WriteLineAsync("No matching external sessions found.").ConfigureAwait(false);
            return 0;
        }

        foreach (var c in result.Candidates)
        {
            var time = (c.UpdatedUtc ?? c.StartedUtc)?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "-";
            var ws = c.ResolvedWorkspace ?? c.OriginalWorkspace ?? "-";
            var title = string.IsNullOrWhiteSpace(c.Title) ? "(untitled)" : c.Title;
            await output.WriteLineAsync(
                $"[{c.SourceBadge,-5}] {c.SyncStatus,-9} {time,-16} {c.ExternalId,-36} {title}").ConfigureAwait(false);
            await output.WriteLineAsync($"        cwd: {ws}" + (c.FoldedFrom is not null ? $" (folded from {c.FoldedFrom})" : "")).ConfigureAwait(false);
        }
        await output.WriteLineAsync($"Total: {result.Candidates.Count} candidate(s).").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> PreviewAsync(
        AppDataLayout layout,
        IReadOnlyList<string> rest,
        bool json,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        if (rest.Count == 0)
            throw new ArgumentException("Usage: sessions import preview <sourcePathOrExternalId> [--source <id>] [--branch <id>] [--json].");

        string? target = null;
        var sourceId = "auto";
        string? branchId = null;
        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--source" or "-s" when i + 1 < rest.Count:
                    sourceId = rest[++i];
                    break;
                case "--branch" when i + 1 < rest.Count:
                    branchId = rest[++i];
                    break;
                default:
                    if (target is null && !rest[i].StartsWith('-')) target = rest[i];
                    else throw new ArgumentException("Usage: sessions import preview <sourcePathOrExternalId> [--source <id>] [--branch <id>] [--json].");
                    break;
            }
        }
        if (string.IsNullOrWhiteSpace(target))
            throw new ArgumentException("Usage: sessions import preview <sourcePathOrExternalId> [--source <id>] [--branch <id>] [--json].");

        var isPath = File.Exists(target) || Directory.Exists(target);
        var previewArgs = new HostImportPreviewArgs(
            SourceId: sourceId,
            SourcePath: isPath ? Path.GetFullPath(target) : "",
            ExternalId: isPath ? null : target,
            BranchId: branchId);

        var result = await QueryPreviewAsync(layout, previewArgs, cancellationToken).ConfigureAwait(false);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(result, HostProtocol.Json)).ConfigureAwait(false);
            return 0;
        }

        var c = result.Candidate;
        await output.WriteLineAsync($"[{c.SourceBadge}] {c.Title ?? "(untitled)"} ({c.SyncStatus})").ConfigureAwait(false);
        await output.WriteLineAsync($"  source: {c.SourceId}  externalId: {c.ExternalId}").ConfigureAwait(false);
        await output.WriteLineAsync($"  cwd:    {c.OriginalWorkspace ?? "-"}").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(result.SourceModel))
            await output.WriteLineAsync($"  model:  {result.SourceModel}").ConfigureAwait(false);
        await output.WriteLineAsync($"  stats:  {result.TotalMessages} turns ({result.UserMessages} user / {result.AssistantMessages} assistant), {result.ToolCalls} tools, {result.Images} images, {result.ThinkingBlocks} thinking").ConfigureAwait(false);
        foreach (var msg in result.HeadMessages)
            await output.WriteLineAsync($"  [{msg.Role}] {msg.Preview}").ConfigureAwait(false);
        if (result.TailMessages.Count > 0)
        {
            await output.WriteLineAsync("  ...").ConfigureAwait(false);
            foreach (var msg in result.TailMessages)
                await output.WriteLineAsync($"  [{msg.Role}] {msg.Preview}").ConfigureAwait(false);
        }
        foreach (var w in result.Warnings)
            await output.WriteLineAsync($"  warning: {w}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ExecuteImportAsync(
        AppDataLayout layout,
        string projectPath,
        bool projectSpecified,
        IReadOnlyList<string> rest,
        bool json,
        TextWriter output,
        CancellationToken cancellationToken)
    {
        var sources = new List<string>();
        var fromPaths = new List<string>();
        var selectedIds = new List<string>();
        var dryRun = false;
        var includeSubagents = false;
        var all = false;
        var mode = "standard";
        var onConflict = "skip";

        for (var i = 0; i < rest.Count; i++)
        {
            switch (rest[i])
            {
                case "--source" or "-s" when i + 1 < rest.Count:
                    sources.Add(rest[++i]);
                    break;
                case "--from" when i + 1 < rest.Count:
                    fromPaths.Add(rest[++i]);
                    break;
                case "--id" when i + 1 < rest.Count:
                    selectedIds.Add(rest[++i]);
                    break;
                case "--mode" when i + 1 < rest.Count:
                    mode = rest[++i];
                    break;
                case "--on-conflict" when i + 1 < rest.Count:
                    onConflict = rest[++i];
                    break;
                case "--update":
                    onConflict = "update";
                    break;
                case "--duplicate":
                    onConflict = "duplicate";
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--include-subagents" or "--include-nested":
                    includeSubagents = true;
                    break;
                case "--all":
                    all = true;
                    break;
                default:
                    throw new ArgumentException(
                        "Usage: sessions import [sources|scan|preview] [--source <auto|claude|codex|kimicode|fufucode>]... [--from <path>]... [--id <externalId>]... [--all] [--project <path>] [--mode standard|transcript-only] [--on-conflict skip|update|duplicate] [--include-subagents] [--dry-run] [--json].");
            }
        }

        // 默认按项目范围过滤；传入 --all / --from / --id 时放开范围，让 --project 可显式指定落户目标项目。
        var hasExplicitSelection = fromPaths.Count > 0 || selectedIds.Count > 0;
        string? scope = null;
        if (!all && !hasExplicitSelection)
            scope = projectPath;

        var runArgs = new HostImportRunArgs(
            Sources: sources.Count > 0 ? sources : null,
            FromPaths: fromPaths.Count > 0 ? fromPaths : null,
            SelectedIds: selectedIds.Count > 0 ? selectedIds : null,
            ScopePath: scope,
            ProjectPath: projectSpecified && hasExplicitSelection ? projectPath : null,
            AllProjects: all,
            Mode: mode,
            OnConflict: onConflict,
            IncludeSubagents: includeSubagents,
            DryRun: dryRun);

        var report = await ExecuteRunAsync(layout, runArgs, cancellationToken).ConfigureAwait(false);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(report, HostProtocol.Json)).ConfigureAwait(false);
            return report.Failed == 0 ? 0 : RuntimeError;
        }

        if (report.Entries.Count == 0)
        {
            await output.WriteLineAsync("No external sessions found to import.").ConfigureAwait(false);
            return 0;
        }

        foreach (var entry in report.Entries)
        {
            await output.WriteLineAsync(
                $"{entry.Status,-8} [{entry.SourceBadge,-5}] {entry.MessageCount,5} msg  {entry.SessionId ?? "-",-32}  {entry.ProjectPath ?? "-"}" +
                (entry.Detail is { Length: > 0 } detail ? $"  ({detail})" : "")).ConfigureAwait(false);
        }
        await output.WriteLineAsync(
            $"{(dryRun ? "[dry-run] " : "")}imported {report.Imported}, updated {report.Updated}, skipped {report.Skipped}, failed {report.Failed} (mode={report.Mode}, onConflict={report.OnConflict}).")
            .ConfigureAwait(false);
        return report.Failed == 0 ? 0 : RuntimeError;
    }

    private static async Task<IReadOnlyList<HostImportSourceInfo>> QuerySourcesAsync(AppDataLayout layout, CancellationToken ct)
    {
        if (HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                return await new RemoteHostClient(new RemoteSessionOptions(layout, "cli-import") { StartHost = false })
                    .ImportSourcesAsync(ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return new SessionImportService().ListSources(layout, ct);
    }

    private static async Task<HostImportScanResult> QueryScanAsync(AppDataLayout layout, HostImportScanArgs args, CancellationToken ct)
    {
        if (HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                return await new RemoteHostClient(new RemoteSessionOptions(layout, "cli-import") { StartHost = false })
                    .ImportScanAsync(args, ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return new SessionImportService().Scan(layout, new DesktopMetadataStore(layout), args, ct);
    }

    private static async Task<HostImportPreviewResult> QueryPreviewAsync(AppDataLayout layout, HostImportPreviewArgs args, CancellationToken ct)
    {
        if (HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                return await new RemoteHostClient(new RemoteSessionOptions(layout, "cli-import") { StartHost = false })
                    .ImportPreviewAsync(args, ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }
        return new SessionImportService().Preview(layout, new DesktopMetadataStore(layout), args, ct);
    }

    private static async Task<HostImportRunResult> ExecuteRunAsync(AppDataLayout layout, HostImportRunArgs args, CancellationToken ct)
    {
        if (HostEndpointFile.Read(layout) is not null)
        {
            try
            {
                return await new RemoteHostClient(new RemoteSessionOptions(layout, "cli-import") { StartHost = false })
                    .ImportRunAsync(args, ct).ConfigureAwait(false);
            }
            catch (HostUnavailableException) { }
        }

        if (args.DryRun)
            return new SessionImportService().Run(layout, new DesktopMetadataStore(layout), args, cancellationToken: ct);

        using var hostLock = HostInstanceLock.TryAcquire(layout)
            ?? throw new InvalidOperationException("FumoHost is starting or holding the data root lock; retry session import once FumoHost is reachable.");
        return new SessionImportService().Run(layout, new DesktopMetadataStore(layout), args, cancellationToken: ct);
    }
}
