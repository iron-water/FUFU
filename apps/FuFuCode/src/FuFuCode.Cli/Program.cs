using Fumo.Kernel;
using System.Runtime.InteropServices;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Imports;

namespace FuFuCode.Cli;

public static class Program
{
    private const int UsageError = 2;
    private const int RuntimeError = 3;

    /// <summary>测试接缝：进程内 <c>HostRuntime</c> 测试时设为 false，避免额外拉起外部 <c>FumoHost</c> 进程。</summary>
    internal static bool StartHostForTesting { get; set; } = true;

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var dataRoot = ReadAppDataArgument(args);
            var startupLayout = new AppDataLayout(dataRoot);
            FuFuCode.Core.Runtimes.ToolchainEnvironment.ApplyToProcess(startupLayout);
        }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync("工具链 PATH 注入失败：" + error.Message);
        }
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, eventArgs) => { eventArgs.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        using var sigterm = !OperatingSystem.IsWindows()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                cancellation.Cancel();
            })
            : null;
        try
        {
            var options = CliOptions.Parse(args);
            if (options.Help)
            {
                var useAnsi = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
                var topic = string.IsNullOrEmpty(options.Command) ? null : options.Command;
                await Console.Out.WriteLineAsync(options.Json
                    ? CliHelp.RenderJson(topic, options.Language)
                    : CliHelp.RenderTopic(topic, options.Language, useAnsi));
                return 0;
            }
            if (options.Command == "help")
            {
                var helpArgs = CliHelp.ParseHelpArgs(options.Arguments);
                if (options.Json)
                {
                    await Console.Out.WriteLineAsync(CliHelp.RenderJson(helpArgs.Topic, options.Language));
                    return 0;
                }
                var useAnsi = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
                var interactive = helpArgs.Interactive ??
                    (helpArgs.Topic is null && !Console.IsInputRedirected && !Console.IsOutputRedirected);
                if (interactive)
                {
                    using var helpInput = new CliInputReader(Console.In);
                    return await CliHelp.RunInteractiveAsync(
                        helpInput.ReadLineAsync,
                        Console.Out,
                        helpArgs.Topic,
                        options.Language,
                        useAnsi,
                        runSafeExample: (exampleArgs, _, ct) => RunSafeHelpExampleAsync(exampleArgs, options, ct),
                        cancellationToken: cancellation.Token);
                }
                await Console.Out.WriteLineAsync(helpArgs.Topic is null
                    ? CliHelp.RenderOverview(options.Language, useAnsi)
                    : CliHelp.RenderTopic(helpArgs.Topic, options.Language, useAnsi));
                return 0;
            }

            string? pipedInput = null;
            if (Console.IsInputRedirected && options.Command is "" or "chat" &&
                !(options.Detach && options.Arguments.Count > 0))
            {
                var text = await Console.In.ReadToEndAsync(cancellation.Token);
                if (!string.IsNullOrWhiteSpace(text)) pipedInput = text.Trim();
            }

            if (options.Detach && options.Command is not ("" or "chat"))
                throw new ArgumentException("--detach can only be used with a chat prompt.");

            // `fufucode` 与 `fufucode chat` 无参数且无管道输入时统一进入交互式 REPL；有管道或参数则单轮执行。
            if (options.Command is "" or "chat" && options.Arguments.Count == 0)
            {
                if (!string.IsNullOrWhiteSpace(pipedInput))
                    return await ChatAsync(options with { Command = "chat" }, pipedInput, cancellation.Token);
                if (options.Detach)
                    throw new ArgumentException("--detach requires a prompt or piped input.");
                return await RunReplAsync(options, cancellation.Token);
            }
            if (options.Command == "chat" && options.Arguments.Count > 0)
            {
                var prompt = string.Join(' ', options.Arguments);
                if (!string.IsNullOrWhiteSpace(pipedInput))
                    prompt = $"{prompt}\n\n[Piped Input]:\n{pipedInput}";
                return await ChatAsync(options, prompt, cancellation.Token);
            }
            return await ExecuteCommandAsync(options, null, cancellation.Token);
        }
        catch (OperationCanceledException) { return 130; }
        catch (ArgumentException error) { await Console.Error.WriteLineAsync(error.Message); return UsageError; }
        catch (Exception error)
        {
            await Console.Error.WriteLineAsync(Describe(error));
            return RuntimeError;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
        }
    }

    private static string UsageFor(string? topic, string? lang = null, bool useAnsi = false) =>
        CliHelp.RenderTopic(topic, lang, useAnsi);

    private static async Task<int> RunSafeHelpExampleAsync(IReadOnlyList<string> exampleArgs, CliOptions parent,
        CancellationToken cancellationToken)
    {
        var parsed = CliOptions.Parse([.. exampleArgs]);
        var scoped = parsed with
        {
            AppDataRoot = parent.AppDataRoot ?? parsed.AppDataRoot,
            ProjectPath = parent.ProjectSpecified ? parent.ProjectPath : parsed.ProjectPath,
            ProjectSpecified = parent.ProjectSpecified || parsed.ProjectSpecified,
            Language = parent.Language ?? parsed.Language,
        };
        return await ExecuteCommandAsync(scoped, null, cancellationToken);
    }

    private static async Task<int> ExecuteCommandAsync(CliOptions options, RemoteAppSession? active,
        CancellationToken cancellationToken)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        var args = options.Arguments;
        var sub = args.Count > 0 ? args[0].ToLowerInvariant() : "";
        switch (options.Command)
        {
            case "open": return OpenGui(options);
            case "top": return await CliTopCommands.RunAsync(options, Console.Out, cancellationToken);
            case "status": return await CliStatusCommands.RunAsync(options, Console.Out, cancellationToken);
            case "commands": return await CommandsCommandAsync(active, options, cancellationToken);
            case "changes": return await CliReportCommands.ChangesAsync(options, Console.Out, cancellationToken);
            case "usage": return await CliReportCommands.UsageAsync(options, Console.Out);
            case "team": return await CliTeamCommands.RunAsync(options, active?.Session.Id, Console.Out, cancellationToken);
            case "trust": return await CliTrustCommands.RunAsync(options, Console.Out, cancellationToken);
            case "projects" or "project": return await CliProjectCommands.RunAsync(options, Console.Out, cancellationToken);
            case "shells" or "shell": return await CliShellCommands.RunAsync(options, Console.Out, cancellationToken);
            case "browser-relay": return await CliBrowserRelayCommands.RunAsync(options, Console.Out, cancellationToken);
            case "host": return await CliHostCommands.RunAsync(options, Console.Out, cancellationToken);
            case "update": return await CliUpdateCommands.RunAsync(options, Console.Out, cancellationToken);
            case "ui":
                // 无头预览始终使用 mock 会话；REPL 里也可以直接调用。
                return await CliUiCommands.RunAsync(args, Console.Out, Console.Error, cancellationToken);
            case "sessions" when sub == "list" && (args.Count == 1 ||
                (args.Count == 2 && string.Equals(args[1], "--all", StringComparison.OrdinalIgnoreCase))):
                return ListSessions(options, includeAll: args.Count == 2);
            case "sessions" when (args.Count is 2 or 3) && sub == "show":
                var showMode = args.Count == 3 ? args[2].ToLowerInvariant() : null;
                if (showMode is not null and not ("--live" or "--offline"))
                    throw new ArgumentException("Usage: sessions show <id> [--live|--offline].");
                // REPL 查看当前活动会话时默认走实时状态；独立命令默认离线，避免抢租约。
                var liveShow = showMode == "--live" || (showMode is null && active?.Session.Id == args[1]);
                if (!liveShow)
                {
                    await CliSessionCommands.ShowOfflineAsync(layout, options.ProjectPath, args[1],
                        options.Json, Console.Out);
                }
                else if (active?.Session.Id == args[1])
                {
                    await active.RefreshHistoryAsync(cancellationToken);
                    await CliSessionCommands.ShowAsync(active, options.Json, Console.Out);
                }
                else
                {
                    await using var shown = await OpenSessionAsync(options with { SessionId = args[1] },
                        cancellationToken);
                    await CliSessionCommands.ShowAsync(shown, options.Json, Console.Out);
                }
                return 0;
            case "sessions" when args.Count == 3 && sub == "fork":
            {
                var sourceId = args[1];
                var entryId = args[2];
                var metadata = new DesktopMetadataStore(layout);
                CliSessionCommands.RequireProject(metadata, options.ProjectPath, sourceId);
                await using var source = await OpenSessionAsync(options with { SessionId = sourceId }, cancellationToken);
                var forked = await source.Remote.ForkAsync(entryId, cancellationToken);
                await Console.Out.WriteLineAsync(options.Json
                    ? JsonSerializer.Serialize(new
                    {
                        id = forked.Session.Id,
                        parentSessionId = forked.ParentSessionId,
                        forkEntryId = forked.ForkEntryId
                    })
                    : $"Forked {forked.ParentSessionId} at {forked.ForkEntryId} -> {forked.Session.Id}");
                return 0;
            }
            case "sessions" when args.Count >= 2 && sub == "export":
                var exportFormat = "md";
                string? exportPath = null;
                for (var index = 2; index < args.Count; index++)
                {
                    switch (args[index].ToLowerInvariant())
                    {
                        case "--format" when index + 1 < args.Count:
                            exportFormat = args[++index].ToLowerInvariant(); break;
                        case "-o" or "--output" when index + 1 < args.Count:
                            exportPath = args[++index]; break;
                        default:
                            throw new ArgumentException(
                                "Usage: sessions export <id> [--format md|json] [-o <path>].");
                    }
                }
                return await CliSessionCommands.ExportAsync(layout, options.ProjectPath, args[1],
                    exportFormat, exportPath, options.Json, Console.Out, cancellationToken);
            case "sessions" when args.Count == 3 && sub == "rename":
                // 活动会话或宿主中已装载的会话经 FumoHost 改名，让各订阅端实时同步；未装载会话直接更新元数据，不拉起宿主。
                if (active?.Session.Id == args[1])
                {
                    await active.RenameAsync(args[2], cancellationToken);
                    await CliSessionCommands.PrintRenamedAsync(active.Session.Id, args[2], options.Json, Console.Out);
                }
                else
                {
                    var metadata = new DesktopMetadataStore(layout);
                    CliSessionCommands.RequireProject(metadata, options.ProjectPath, args[1]);
                    var renamedInHost = false;
                    if (HostEndpointFile.Read(layout) is not null)
                    {
                        try
                        {
                            var client = new RemoteHostClient(new RemoteSessionOptions(layout, "cli-rename") { StartHost = false });
                            var status = await client.StatusAsync(cancellationToken).ConfigureAwait(false);
                            if (status.Sessions.Any(s => string.Equals(s.Id, args[1], StringComparison.Ordinal)))
                            {
                                await client.RenameSessionAsync(args[1], args[2], userSet: true, cancellationToken).ConfigureAwait(false);
                                await CliSessionCommands.PrintRenamedAsync(args[1], args[2], options.Json, Console.Out);
                                renamedInHost = true;
                            }
                        }
                        catch (HostUnavailableException) { }
                    }
                    if (!renamedInHost)
                        await CliSessionCommands.RenameAsync(layout, options.ProjectPath, args[1], args[2],
                            options.Json, Console.Out);
                }
                return 0;
            case "sessions" when args.Count == 2 && sub == "delete":
                await CliSessionCommands.DeleteAsync(layout, options.ProjectPath, args[1], options.Json, Console.Out);
                return 0;
            case "sessions" when args.Count >= 3 && sub == "handover":
            {
                var sourceId = args[1];
                var targetProject = args[2];
                string? targetSessionId = null;
                string? targetName = null;
                string? goal = null;
                var trust = false;
                for (var index = 3; index < args.Count; index++)
                {
                    switch (args[index].ToLowerInvariant())
                    {
                        case "--target" when index + 1 < args.Count:
                            targetSessionId = args[++index]; break;
                        case "--name" when index + 1 < args.Count:
                            targetName = args[++index]; break;
                        case "--goal" when index + 1 < args.Count:
                            goal = args[++index]; break;
                        case "--trust":
                            trust = true; break;
                        default:
                            throw new ArgumentException(
                                "Usage: sessions handover <sourceId> <targetProjectPath> [--target <sessionId>] [--name <name>] [--goal <text>] [--trust].");
                    }
                }
                await CliSessionCommands.HandoverAsync(layout, sourceId, targetProject, targetSessionId, targetName,
                    goal, trust, options.Json, Console.Out, cancellationToken);
                return 0;
            }
            case "sessions" when args.Count >= 1 && sub == "import-claude":
                return await ImportClaudeAsync(layout, options, args);
            case "dirs":
                return await DirsCommandAsync(active, options, cancellationToken);
            case "settings":
                await CliSettingsCommands.RunAsync(args, new AppSettingsStore(layout), Credentials(layout), options.Json, Console.Out, cancellationToken,
                    projectRoot: options.ProjectSpecified ? options.ProjectPath : null);
                return 0;
            case "models" when (args.Count == 1 && sub is "list" or "thinking") ||
                (args.Count == 2 && sub is "set" or "thinking") ||
                (args.Count == 3 && sub == "set"):
                if (args.Count >= 2 && sub == "set" && string.IsNullOrWhiteSpace(args[1]))
                    throw new ArgumentException("Model name cannot be empty.");
                if (args.Count == 1 && sub == "thinking") return await ThinkingCommandAsync(active, options, cancellationToken);
                if (args.Count == 2 && sub == "thinking")
                    return await SetThinkingCommandAsync(active, options, args[1], cancellationToken);
                if (active is not null) return await ModelCommandAsync(active, options, cancellationToken);
                await using (var session = await OpenSessionAsync(options, cancellationToken, allowNew: true))
                    return await ModelCommandAsync(session, options, cancellationToken);
            case "diag":
                return await CliMaintenanceCommands.RunDiagnosticsAsync(layout, args, options.Json, Console.Out, options.ProjectPath, cancellationToken);
            case "runtime":
                return await CliRuntimeCommands.RunAsync(options, Console.Out, cancellationToken);
            case "extensions" or "ext":
                return await CliExtensionCommands.RunAsync(options, Console.Out, cancellationToken);
            case "approve":
                if (active is not null && (options.SessionId is null || options.SessionId == active.Session.Id))
                    await CliApprovalCommands.ExecuteAsync(active.Chat, args, options.Json, Console.Out, cancellationToken);
                else
                    await CliApprovalCommands.ExecuteRemoteAsync(layout, options.SessionId, args, options.Json, Console.Out, cancellationToken);
                return 0;
            default: throw new ArgumentException("Unsupported or incomplete command. Run 'fufucode --help'.");
        }
    }

    private static ICredentialResolver Credentials(AppDataLayout layout) =>
        new LocalMagpieCredentialResolver(layout);

    private static int ListSessions(CliOptions options, bool includeAll)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        var metadata = new DesktopMetadataStore(layout);
        // sessions list is a read-only query: it reports the canonical project path without
        // registering the project, so an unopened directory stays out of the metadata store.
        var canonical = AppDataLayout.NormalizeProjectPath(options.ProjectPath);
        var project = metadata.TryGetProject(canonical);
        // 注意力模型：默认只列本项目自身「已经交流过的人类对话串」；--all 保留旧的完整列表（含空会话/子工作区/非 FUMO）。
        IReadOnlyList<SessionRecord> sessions;
        if (project is null) sessions = metadata.ListSessionsByAdditionalDirectory(canonical);
        else if (includeAll)
        {
            var own = metadata.ListSessions(project.Id);
            var bound = metadata.ListSessionsByAdditionalDirectory(canonical);
            var seen = new HashSet<string>(own.Select(s => s.Id), StringComparer.Ordinal);
            sessions = own.Concat(bound.Where(s => seen.Add(s.Id)))
                .OrderByDescending(s => s.LastOpened).ToArray();
        }
        else
        {
            var own = SessionAttentionCatalog.OrderForAttention(
                    SessionAttentionCatalog.Load(layout, metadata, project.Id, null, project.Id)
                        .Where(card => card.Resumable && SessionAttention.IsOwnProject(card.Record, project)), null)
                .Select(card => card.Record)
                .ToArray();
            var bound = metadata.ListSessionsByAdditionalDirectory(canonical);
            var seen = new HashSet<string>(own.Select(s => s.Id), StringComparer.Ordinal);
            sessions = own.Concat(bound.Where(s => seen.Add(s.Id))).ToArray();
        }
        var dirMap = metadata.ListSessionDirectoriesMap(sessions.Select(s => s.Id));
        var projCache = new Dictionary<string, string>(StringComparer.Ordinal);
        string ResolveProjPath(string projId)
        {
            if (project is not null && projId == project.Id) return project.Path;
            if (!projCache.TryGetValue(projId, out var p))
            {
                try { p = metadata.GetProject(projId).Path; }
                catch (KeyNotFoundException) { p = canonical; }
                projCache[projId] = p;
            }
            return p;
        }
        if (options.Json)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(sessions.Select(session =>
            {
                var extras = dirMap.GetValueOrDefault(session.Id) ?? [];
                return new
                {
                    id = session.Id, name = session.Name, projectId = session.ProjectId,
                    project = ResolveProjPath(session.ProjectId),
                    additionalDirectories = extras.Select(d => new { path = d.Path, access = d.AccessCode, alias = d.Alias }).ToArray(),
                    backend = BackendCapabilities.StorageId(session.Backend),
                    lastOpenedUtc = session.LastOpened, active = session.WasActive
                };
            })));
        }
        else if (sessions.Count == 0) Console.Out.WriteLine("No sessions for this project.");
        else foreach (var session in sessions)
        {
            var extras = dirMap.GetValueOrDefault(session.Id);
            var extraTag = extras is { Count: > 0 } ? $"  (+{extras.Count} dirs)" : "";
            Console.Out.WriteLine($"{session.Id}  {BackendCapabilities.StorageId(session.Backend),-6}  {(session.Name ?? "(unnamed)")}{extraTag}  {session.LastOpened.ToLocalTime():g}{(session.WasActive ? "  [interrupted]" : "")}");
        }
        return 0;
    }

    /// <summary>
    /// 把 Claude Code 的历史会话导入本机 FuFuCode 会话库。
    /// 默认只扫描 <c>%USERPROFILE%\.claude\projects</c>；原始 jsonl 只读，重复执行幂等。
    /// </summary>
    private static async Task<int> ImportClaudeAsync(AppDataLayout layout, CliOptions options,
        IReadOnlyList<string> args)
    {
        var sources = new List<string>();
        var dryRun = false;
        var includeNested = false;
        var force = false;
        var all = false;
        for (var index = 1; index < args.Count; index++)
        {
            switch (args[index])
            {
                case "--from" when index + 1 < args.Count:
                    sources.Add(args[++index]);
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--include-nested":
                    includeNested = true;
                    break;
                case "--force":
                    force = true;
                    break;
                case "--all":
                    all = true;
                    break;
                default:
                    throw new ArgumentException(
                        "Usage: sessions import-claude [--from <dir>]... [--all] [--dry-run] [--include-nested] [--force] [--project <path>] [--json].");
            }
        }

        // 默认只收当前项目之下的历史；--from/--all 表示用户显式要别处的会话。
        string? scope = null;
        if (options.ProjectSpecified) scope = options.ProjectPath;
        else if (!all && sources.Count == 0) scope = options.ProjectPath;
        var importOptions = new ClaudeImportOptions(
            sources.Count > 0 ? sources : null,
            // 只有显式 --project 才把整批历史挂到同一个项目；默认项目目录不代表用户选择。
            options.ProjectSpecified ? options.ProjectPath : null,
            dryRun, includeNested, Force: force, ScopePath: scope);
        var metadata = new DesktopMetadataStore(layout);
        var report = ClaudeCodeSessionImport.Run(layout, metadata, importOptions);
        if (report.Entries.Count == 0)
        {
            if (options.Json)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    dryRun, imported = 0, skipped = 0, failed = 0, entries = Array.Empty<object>()
                }));
            }
            else await Console.Out.WriteLineAsync("No Claude Code transcripts found.");
            return 0;
        }

        if (options.Json)
        {
            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
            {
                dryRun, imported = report.Imported, skipped = report.Skipped, failed = report.Failed,
                entries = report.Entries.Select(entry => new
                {
                    transcript = entry.TranscriptPath, id = entry.SessionId, project = entry.ProjectPath,
                    originalProject = entry.OriginalProjectPath, messages = entry.MessageCount,
                    bytes = entry.Bytes, status = entry.Status, detail = entry.Detail
                })
            }));
        }
        else
        {
            foreach (var entry in report.Entries)
                await Console.Out.WriteLineAsync(
                    $"{entry.Status,-8} {entry.MessageCount,6} msg  {entry.SessionId ?? "-",-34}  {entry.ProjectPath ?? "-"}" +
                    (entry.Detail is { Length: > 0 } detail ? $"  ({detail})" : ""));
            await Console.Out.WriteLineAsync(
                $"{(dryRun ? "[dry-run] " : "")}imported {report.Imported}, skipped {report.Skipped}, failed {report.Failed}.");
        }
        return report.Failed == 0 ? 0 : RuntimeError;
    }

    private static async Task<int> ThinkingCommandAsync(RemoteAppSession? active, CliOptions options, CancellationToken cancellationToken)
    {
        var session = active;
        var owned = session is null ? await OpenSessionAsync(options, cancellationToken, allowNew: true) : null;
        try
        {
            var target = (session ?? owned)!;
            var availability = await target.Coordinator.QueryThinkingLevelsAsync(cancellationToken);
            var current = target.Remote.State.ThinkingLevel ?? availability.CurrentLevel;
            if (options.Json)
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                { levels = availability.Levels, current, model = target.Chat.CurrentModel }));
            else
            {
                await Console.Out.WriteLineAsync("Available thinking levels: " + string.Join(", ", availability.Levels));
                await Console.Out.WriteLineAsync("Current level: " + (current ?? "unknown"));
            }
            return 0;
        }
        finally { if (owned is not null) await owned.DisposeAsync(); }
    }

    /// <summary>列出当前后端真实可用的命令/工具（内置、扩展、MCP、团队、技能）。</summary>
    private static async Task<int> CommandsCommandAsync(RemoteAppSession? active, CliOptions options,
        CancellationToken cancellationToken)
    {
        if (options.Arguments.Count > 0) throw new ArgumentException("Usage: fufucode commands [--json].");
        var owns = active is null;
        var session = active ?? await OpenSessionAsync(options, cancellationToken, allowNew: true);
        try
        {
            var response = await session.Coordinator.QueryCommandsAsync(cancellationToken);
            if (!response.Success || response.Data is not { } data)
                throw new RpcException($"get_commands failed: {response.Error}");
            var commands = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("commands", out var list)
                ? list : data;
            if (options.Json) { await Console.Out.WriteLineAsync(commands.GetRawText()); return 0; }
            if (commands.ValueKind != JsonValueKind.Array)
            {
                await Console.Out.WriteLineAsync(commands.GetRawText());
                return 0;
            }
            foreach (var item in commands.EnumerateArray())
            {
                var name = ReadString(item, "name") ?? "(unnamed)";
                var source = ReadString(item, "source") ?? "-";
                var description = ReadString(item, "description") ?? "";
                await Console.Out.WriteLineAsync($"{name,-36} {source,-10} {description}");
            }
            return 0;
        }
        finally { if (owns) await session.DisposeAsync(); }
    }

    private static async Task<int> SetThinkingCommandAsync(RemoteAppSession? active, CliOptions options,
        string level, CancellationToken cancellationToken)
    {
        var owns = active is null;
        var session = active ?? await OpenSessionAsync(options, cancellationToken, allowNew: true);
        try
        {
            var normalized = ThinkingLevels.Normalize(level);
            var response = await session.Coordinator.SetThinkingLevelAsync(normalized, cancellationToken);
            if (!response.Success)
                throw new RpcException($"后端 {BackendCapabilities.StorageId(session.Session.Backend)} 拒绝思考等级 '{level}'：{response.Error}");
            var global = await CliSettingsCommands.SaveDefaultsAsync(new AppSettingsStore(new AppDataLayout(options.AppDataRoot)),
                session.Session.Id, null, normalized, cancellationToken);
            if (options.Json) await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                { thinkingLevel = normalized, saved = true, scope = global ? "application" : "session" }));
            else await Console.Out.WriteLineAsync(global ? $"{normalized} (saved as thinking level)" : $"{normalized} (saved for this session)");
            return 0;
        }
        finally { if (owns) await session.DisposeAsync(); }
    }

    private static async Task<int> ModelCommandAsync(RemoteAppSession session, CliOptions options, CancellationToken cancellationToken)
    {
        if (options.Arguments[0].Equals("set", StringComparison.OrdinalIgnoreCase))
        {
            var thinkingArg = options.Arguments.Count >= 3 ? options.Arguments[2] : null;
            await CliSettingsCommands.SetModelAsync(session, new AppSettingsStore(new AppDataLayout(options.AppDataRoot)),
                options.Arguments[1], options.Json, Console.Out, cancellationToken, thinkingArg);
            return 0;
        }
        var response = await session.Coordinator.QueryAvailableModelsAsync(cancellationToken);
        if (!response.Success || response.Data is not { } data)
            throw new RpcException($"get_available_models failed: {response.Error}");
        if (options.Json) Console.Out.WriteLine(data.GetRawText());
        else PrintModels(data);
        return 0;
    }

    private static void PrintModels(JsonElement data)
    {
        var models = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("models", out var list) ? list : data;
        if (models.ValueKind != JsonValueKind.Array) { Console.Out.WriteLine(models.GetRawText()); return; }
        foreach (var model in models.EnumerateArray())
        {
            var provider = ReadString(model, "provider");
            var id = ReadString(model, "id") ?? ReadString(model, "modelId") ?? "(unknown model)";
            Console.Out.WriteLine(provider is null ? id : $"{provider}/{id}");
        }
    }

    private static async Task<int> ChatAsync(CliOptions options, string prompt, CancellationToken cancellationToken)
    {
        using var input = new CliInputReader(Console.In);
        await using var session = await OpenSessionAsync(options, cancellationToken, allowNew: true);
        await ApplySessionOverridesAsync(session, options, cancellationToken);
        if (options.Detach)
        {
            var delivery = session.Remote.State.Busy ? HostDelivery.FollowUp : HostDelivery.Immediate;
            try
            {
                await session.Remote.SendAsync(prompt, delivery, cancellationToken: cancellationToken);
            }
            catch (HostRequestException ex) when (delivery == HostDelivery.Immediate && ex.Error == "busy")
            {
                delivery = HostDelivery.FollowUp;
                await session.Remote.SendAsync(prompt, delivery, cancellationToken: cancellationToken);
            }
            if (options.Json)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    sessionId = session.Session.Id,
                    detached = true,
                    delivery = delivery.ToString().ToLowerInvariant(),
                    model = session.Chat.CurrentModel
                }));
            }
            else
            {
                await Console.Out.WriteLineAsync($"Detached turn on session {session.Session.Id} (FumoHost continues in background).");
            }
            return 0;
        }
        var result = await CliChatRunner.RunAsync(session.Chat, session.Chat, prompt, options.Json,
            Console.Out, input, cancellationToken, autoApprove: options.AutoApprove);
        return ExitCode(result);
    }

    private static async Task<int> RunReplAsync(CliOptions options, CancellationToken cancellationToken)
    {
        using var input = new CliInputReader(Console.In);
        RemoteAppSession? session = null;
        try
        {
            session = await OpenSessionAsync(options, cancellationToken, allowNew: true, conversationHook: true);
            await ApplySessionOverridesAsync(session, options, cancellationToken);
            if (!options.Json)
            {
                var lang = CliHelp.ResolveLanguage(options.Language);
                var banner = lang == CliHelp.En
                    ? $"FuFuCode CLI · {session.Chat.CurrentModel ?? "model unavailable"} · /help for interactive help; /exit to quit"
                    : $"FuFuCode CLI · {session.Chat.CurrentModel ?? "模型未就绪"} · 输入 /help 查看中文交互帮助，/exit 退出";
                await Console.Error.WriteLineAsync(banner);
            }
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!options.Json) { await Console.Error.WriteAsync("> "); await Console.Error.FlushAsync(cancellationToken); }
                var line = await input.ReadLineAsync(cancellationToken);
                if (line is null) break;
                var trimmed = line.Trim();
                if (trimmed.Length == 0) continue;
                if (trimmed.Equals("/exit", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals("/quit", StringComparison.OrdinalIgnoreCase))
                    break;
                try
                {
                    if (trimmed.StartsWith('/'))
                    {
                        var body = trimmed[1..];
                        var tokens = CliCommandLine.Split(body);
                        if (tokens.Length == 0) continue;
                        var first = tokens[0].ToLowerInvariant();
                        if (first == "help")
                        {
                            var helpParsed = CliOptions.Parse(tokens);
                            var helpArgs = CliHelp.ParseHelpArgs(helpParsed.Arguments);
                            var helpLang = helpParsed.Language ?? options.Language;
                            if (helpParsed.Json || options.Json)
                            {
                                await Console.Out.WriteLineAsync(CliHelp.RenderJson(helpArgs.Topic, helpLang));
                                continue;
                            }
                            var useAnsi = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
                            var interactive = helpArgs.Interactive ??
                                (helpArgs.Topic is null && !Console.IsInputRedirected && !Console.IsOutputRedirected);
                            if (interactive)
                            {
                                await CliHelp.RunInteractiveAsync(
                                    input.ReadLineAsync,
                                    Console.Error,
                                    helpArgs.Topic,
                                    helpLang,
                                    useAnsi,
                                    runSafeExample: (exampleArgs, _, ct) => RunSafeHelpExampleAsync(exampleArgs, options, ct),
                                    cancellationToken: cancellationToken);
                            }
                            else
                            {
                                await Console.Error.WriteLineAsync(helpArgs.Topic is null
                                    ? CliHelp.RenderOverview(helpLang, useAnsi)
                                    : CliHelp.RenderTopic(helpArgs.Topic, helpLang, useAnsi));
                            }
                            continue;
                        }
                        if (first == "mode")
                        {
                            if (session is null) throw new ArgumentException("/mode requires an active session.");
                            if (tokens.Length == 1)
                            {
                                var st = session.Remote.State;
                                await Console.Out.WriteLineAsync(options.Json
                                    ? JsonSerializer.Serialize(new { executionMode = st.ExecutionMode, approvalLevel = st.ApprovalLevel, isPlanMode = st.IsPlanMode })
                                    : $"mode={st.ExecutionMode ?? "unknown"} approval={st.ApprovalLevel ?? st.ExecutionMode ?? "unknown"} plan={(st.IsPlanMode ? "on" : "off")}");
                                continue;
                            }
                            var modeArg = tokens[1].Trim().ToLowerInvariant();
                            if (modeArg is not ("manual" or "rules" or "auto" or "full" or "plan"))
                                throw new ArgumentException("Usage: /mode [manual|rules|auto|full|plan]");
                            var updated = await session.Remote.SetModeAsync(modeArg, cancellationToken);
                            await Console.Out.WriteLineAsync(options.Json
                                ? JsonSerializer.Serialize(new { executionMode = updated.ExecutionMode, approvalLevel = updated.ApprovalLevel, isPlanMode = updated.IsPlanMode })
                                : $"Execution mode: {updated.ExecutionMode} (approval={updated.ApprovalLevel ?? updated.ExecutionMode}, plan={(updated.IsPlanMode ? "on" : "off")})");
                            continue;
                        }
                        if (first == "plan")
                        {
                            if (session is null) throw new ArgumentException("/plan requires an active session.");
                            bool targetPlan;
                            if (tokens.Length == 1 || tokens[1].Equals("toggle", StringComparison.OrdinalIgnoreCase))
                                targetPlan = !session.Remote.State.IsPlanMode;
                            else if (tokens[1].Equals("on", StringComparison.OrdinalIgnoreCase) || tokens[1].Equals("true", StringComparison.OrdinalIgnoreCase))
                                targetPlan = true;
                            else if (tokens[1].Equals("off", StringComparison.OrdinalIgnoreCase) || tokens[1].Equals("false", StringComparison.OrdinalIgnoreCase))
                                targetPlan = false;
                            else
                                throw new ArgumentException("Usage: /plan [on|off|toggle]");
                            var updated = await session.Remote.SetPlanAsync(targetPlan, cancellationToken);
                            await Console.Out.WriteLineAsync(options.Json
                                ? JsonSerializer.Serialize(new { isPlanMode = updated.IsPlanMode, approvalLevel = updated.ApprovalLevel, executionMode = updated.ExecutionMode })
                                : $"Plan mode: {(updated.IsPlanMode ? "on" : "off")} (approval={updated.ApprovalLevel ?? updated.ExecutionMode})");
                            continue;
                        }
                        if (first is "perms" or "perm" or "permissions")
                        {
                            if (session is null) throw new ArgumentException("/perms requires an active session.");
                            await HandleReplPermsAsync(session, tokens, options.Json, cancellationToken);
                            continue;
                        }
                        if (first == "chat")
                        {
                            var chatPrompt = body.Length > 4 ? body[4..].TrimStart() : "";
                            if (string.IsNullOrWhiteSpace(chatPrompt))
                                throw new ArgumentException("chat needs a prompt.");
                            line = chatPrompt;
                        }
                        else if (CliOptions.IsKnownCommand(first))
                        {
                            var parsed = CliOptions.Parse(tokens);
                            if (parsed.Help)
                            {
                                var useAnsi = !Console.IsOutputRedirected && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
                                await Console.Error.WriteLineAsync(UsageFor(parsed.Command, parsed.Language ?? options.Language, useAnsi));
                                continue;
                            }
                            var commandJson = parsed.Json || options.Json;
                            if (first == "sessions" && parsed.Arguments.Count == 2 &&
                                parsed.Arguments[0].Equals("fork", StringComparison.OrdinalIgnoreCase))
                            {
                                if (session is null) throw new ArgumentException("sessions fork needs the current session.");
                                var forked = await session.Remote.ForkAsync(parsed.Arguments[1], cancellationToken);
                                var forkedProject = !string.IsNullOrWhiteSpace(forked.Session.ProjectPath)
                                    ? forked.Session.ProjectPath
                                    : options.ProjectPath;
                                var next = await OpenSessionAsync(options with
                                {
                                    ProjectPath = forkedProject,
                                    SessionId = forked.Session.Id,
                                    NewSession = false,
                                    Continue = false
                                }, cancellationToken, conversationHook: true);
                                await session.DisposeAsync();
                                session = next;
                                options = options with
                                {
                                    ProjectPath = forkedProject,
                                    SessionId = forked.Session.Id,
                                    NewSession = false,
                                    Continue = false
                                };
                                await Console.Out.WriteLineAsync(commandJson
                                    ? JsonSerializer.Serialize(new { id = forked.Session.Id,
                                        parentSessionId = forked.ParentSessionId, forkEntryId = forked.ForkEntryId })
                                    : $"Forked {forked.ParentSessionId} at {forked.ForkEntryId} -> {forked.Session.Id}");
                                continue;
                            }
                            var command = options with
                            {
                                Command = parsed.Command,
                                Arguments = parsed.Arguments,
                                Json = commandJson,
                                Help = parsed.Help,
                                LiteralArguments = parsed.LiteralArguments,
                                ProjectPath = parsed.ProjectSpecified ? parsed.ProjectPath : options.ProjectPath,
                                ProjectSpecified = parsed.ProjectSpecified || options.ProjectSpecified,
                                // team 单独接收活动会话，保留显式 --session，防止把成员选择误作整队删除。
                                SessionId = first == "team" ? parsed.SessionId : parsed.SessionId ?? session?.Session.Id ?? options.SessionId,
                                AppDataRoot = parsed.AppDataRoot ?? options.AppDataRoot
                            };
                            var deletingCurrent = first == "sessions" && command.Arguments.Count == 2 &&
                                command.Arguments[0].Equals("delete", StringComparison.OrdinalIgnoreCase) &&
                                command.Arguments[1] == session?.Session.Id;
                            if (deletingCurrent)
                            {
                                await session!.DisposeAsync(); session = null;
                            }
                            await ExecuteCommandAsync(command, session, cancellationToken);
                            if (deletingCurrent)
                            {
                                options = options with { SessionId = null };
                                session = await OpenSessionAsync(options, cancellationToken, allowNew: true, conversationHook: true);
                                await ApplySessionOverridesAsync(session, options, cancellationToken);
                            }
                            continue;
                        }
                        else
                        {
                            throw new ArgumentException($"Unknown REPL command '/{tokens[0]}'. Run '/help' or use '/chat /{tokens[0]}' to send literally.");
                        }
                    }
                    if (session is null)
                    {
                        session = await OpenSessionAsync(options, cancellationToken, allowNew: true, conversationHook: true);
                        await ApplySessionOverridesAsync(session, options, cancellationToken);
                    }
                    var result = await CliChatRunner.RunAsync(session.Chat, session.Chat,
                        line, options.Json, Console.Out, input, cancellationToken, autoApprove: options.AutoApprove);
                    if (ExitCode(result) != 0) return ExitCode(result);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    await Console.Error.WriteLineAsync(Describe(error));
                }
            }
            return 0;
        }
        finally { if (session is not null) await session.DisposeAsync(); }
    }

    /// <summary>
    /// 单次运行参数必须通过 <c>FumoHost</c> 统一协调器落到当前后端；不能只对 FUMO 生效后静默忽略。
    /// 权限模式无法真正应用时直接失败，避免用户以为在只读计划模式下却仍可写文件。
    /// </summary>
    private static async Task ApplySessionOverridesAsync(RemoteAppSession session, CliOptions options,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(options.ModelOverride))
        {
            if (session.Session.Backend == BackendId.NativeCSharp)
            {
                await session.Remote.SetModelAsync(options.ModelOverride, null, cancellationToken);
            }
            else
            {
                var (provider, modelId) = SessionModelPreference.Parse(options.ModelOverride);
                var response = await session.Coordinator.SetModelAsync(provider, modelId, cancellationToken);
                if (!response.Success)
                    throw new RpcException($"后端 {BackendCapabilities.StorageId(session.Session.Backend)} 拒绝模型 '{options.ModelOverride}'：{response.Error}");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.PermissionMode))
        {
            var mode = options.PermissionMode.Trim().ToLowerInvariant();
            string normalized;
            if (mode == "default")
            {
                var configured = new AppSettingsStore(new AppDataLayout(options.AppDataRoot)).Current.Fumo?.EffectiveDefaultApproval
                    ?? ApprovalLevel.Full;
                normalized = configured switch
                {
                    ApprovalLevel.Full => "full",
                    ApprovalLevel.Automatic => "auto",
                    ApprovalLevel.Rules => "rules",
                    _ => "manual"
                };
            }
            else
            {
                normalized = mode;
            }
            var supported = session.Chat.SupportsExecutionModes;
            // default/manual 不改变权限，后端无实现时按现状继续；plan/rules/auto/full 必须真正生效。
            if (!supported && mode is not ("default" or "manual"))
                throw new InvalidOperationException(
                    $"后端 {BackendCapabilities.StorageId(session.Session.Backend)} 不支持执行模式 '{mode}'；" +
                    "为免以可写权限运行，已在发送前终止。");
            if (supported)
                await session.Remote.SetModeAsync(normalized, cancellationToken);
        }

        await session.Remote.SetMaxIterationsAsync(
            options.MaxIterations is { } maxIter && maxIter > 0 ? maxIter : null, cancellationToken);

        if (!string.IsNullOrWhiteSpace(options.ThinkingLevel))
        {
            var response = await session.Coordinator.SetThinkingLevelAsync(options.ThinkingLevel, cancellationToken);
            if (!response.Success)
                throw new RpcException($"后端拒绝思考等级 '{options.ThinkingLevel}'：{response.Error}");
        }
    }

    private static async Task<int> DirsCommandAsync(RemoteAppSession? active, CliOptions options,
        CancellationToken cancellationToken)
    {
        var args = options.Arguments;
        var action = args.Count == 0 ? "list" : args[0].ToLowerInvariant();
        if (action is not ("list" or "add" or "remove" or "rm" or "switch" or "primary"))
            throw new ArgumentException("Usage: fufucode dirs [list | switch [--keep-old] [--trust|--no-trust] <path-or-alias> | add [--ro|--rw] [--alias <name>] <path> | remove <path-or-alias>] [--session <id>] [--json].");

        var owns = active is null || (options.SessionId is not null && !string.Equals(options.SessionId, active.Session.Id, StringComparison.Ordinal));
        var session = owns ? await OpenSessionAsync(options, cancellationToken, allowNew: true) : active!;
        try
        {
            HostSwitchDirectoryResult? switchResult = null;
            if (action is "switch" or "primary")
            {
                var keepOld = false;
                bool? trustFlag = null;
                string? rawTarget = null;
                for (var i = 1; i < args.Count; i++)
                {
                    switch (args[i].ToLowerInvariant())
                    {
                        case "--keep-old" or "--keep": keepOld = true; break;
                        case "--trust": trustFlag = true; break;
                        case "--no-trust": trustFlag = false; break;
                        default:
                            if (rawTarget is null) rawTarget = args[i];
                            else throw new ArgumentException("Usage: fufucode dirs switch [--keep-old] [--trust|--no-trust] <path-or-alias>");
                            break;
                    }
                }
                if (string.IsNullOrWhiteSpace(rawTarget))
                    throw new ArgumentException("Usage: fufucode dirs switch [--keep-old] [--trust|--no-trust] <path-or-alias>");

                if (trustFlag == false)
                {
                    var layout = new AppDataLayout(options.AppDataRoot);
                    var metadata = new DesktopMetadataStore(layout);
                    var resolved = SessionPrimaryWorkspaceSwitch.ResolveTargetPath(metadata, session.Session.Id, session.Project.Path, rawTarget);
                    await RemoteSession.QueryAsync<ProjectTrustStatus>(
                        new RemoteSessionOptions(layout, "cli-dirs") { StartHost = StartHostForTesting },
                        HostProtocol.Ops.ProjectTrust,
                        new HostProjectTrustArgs(resolved, ProjectTrustDecision.DoNotTrust),
                        cancellationToken);
                }

                try
                {
                    switchResult = await session.SwitchDirectoryAsync(rawTarget, keepOld, trust: trustFlag == true, cancellationToken);
                }
                catch (HostRequestException ex) when (ex.Error == "project-trust-required")
                {
                    throw new InvalidOperationException(
                        "目标项目包含受保护配置且尚未确认信任。请附加 --trust（信任项目级配置）或 --no-trust（以不信任模式切换）重试。", ex);
                }
            }
            else if (action == "add")
            {
                SessionDirectoryAccess? explicitAccess = null;
                string? explicitAlias = null;
                string? rawTarget = null;
                for (var i = 1; i < args.Count; i++)
                {
                    switch (args[i].ToLowerInvariant())
                    {
                        case "--ro": explicitAccess = SessionDirectoryAccess.ReadOnly; break;
                        case "--rw": explicitAccess = SessionDirectoryAccess.ReadWrite; break;
                        case "--alias" when i + 1 < args.Count: explicitAlias = args[++i]; break;
                        default:
                            if (args[i].StartsWith("--alias=", StringComparison.OrdinalIgnoreCase))
                                explicitAlias = args[i]["--alias=".Length..];
                            else if (rawTarget is null)
                                rawTarget = args[i];
                            else
                                throw new ArgumentException("Usage: fufucode dirs add [--ro|--rw] [--alias <name>] <path>");
                            break;
                    }
                }
                if (string.IsNullOrWhiteSpace(rawTarget))
                    throw new ArgumentException("Usage: fufucode dirs add [--ro|--rw] [--alias <name>] <path>");
                if (!SessionDirectoryBinding.TryParseSpec(rawTarget, session.Project.Path, out var parsed, out var err))
                    throw new ArgumentException(err);
                var access = explicitAccess ?? parsed!.Access;
                var alias = explicitAlias ?? parsed!.Alias;
                await session.Remote.AddDirectoryAsync(parsed!.Path, access, alias, cancellationToken);
            }
            else if (action is "remove" or "rm")
            {
                if (args.Count < 2 || string.IsNullOrWhiteSpace(args[1]))
                    throw new ArgumentException("Usage: fufucode dirs remove <path-or-alias>");
                await session.Remote.RemoveDirectoryAsync(args[1], cancellationToken);
            }

            var current = session.Remote.AdditionalDirectories;
            if (options.Json)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(new
                {
                    sessionId = session.Session.Id,
                    primaryRoot = session.Project.Path,
                    previousPrimaryRoot = switchResult?.PreviousProjectPath,
                    changed = switchResult?.Changed,
                    checkpointsAvailable = switchResult?.CheckpointsAvailable,
                    checkpointsNote = switchResult?.CheckpointsNote,
                    additionalDirectories = current.Select(d => new
                    {
                        path = d.Path,
                        access = d.AccessCode,
                        alias = d.Alias,
                        displayName = d.DisplayName
                    }).ToArray()
                }));
            }
            else
            {
                if (switchResult is { Changed: true })
                {
                    var cpText = switchResult.CheckpointsAvailable
                        ? $"checkpoints ready ({switchResult.CheckpointsNote ?? "Starry"})"
                        : $"checkpoints unavailable ({switchResult.CheckpointsNote ?? "unsupported"})";
                    await Console.Out.WriteLineAsync($"Switched primary: {switchResult.PreviousProjectPath} -> {switchResult.NewProjectPath} ({cpText})");
                }
                await Console.Out.WriteLineAsync($"Primary: {session.Project.Path}");
                if (current.Count == 0)
                    await Console.Out.WriteLineAsync("Additional directories: (none)");
                else
                {
                    foreach (var d in current)
                        await Console.Out.WriteLineAsync($"  + [{d.DisplayName}] {d.Path} ({d.AccessCode})");
                }
            }
            return 0;
        }
        finally
        {
            if (owns) await session.DisposeAsync();
        }
    }

    private static int OpenGui(CliOptions options)
    {
        if (options.Arguments.Count > 1)
            throw new ArgumentException("Usage: fufucode open [path] [--session ID] [--json].");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException(
                "FuFuCode Linux 3.0 暂不支持桌面 App（Avalonia GUI）；请运行 `fui` 启动终端工作台，或直接使用 `fufucode` / `ffc` CLI。");
        string targetPath;
        if (options.Arguments.Count == 1)
        {
            if (string.IsNullOrWhiteSpace(options.Arguments[0]))
                throw new ArgumentException("Target path cannot be empty.");
            targetPath = Path.GetFullPath(options.Arguments[0]);
        }
        else
        {
            targetPath = options.ProjectPath;
        }
        if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            throw new DirectoryNotFoundException($"Target path does not exist: {targetPath}");

        var app = CliUiCommands.ResolveApp();
        var start = new System.Diagnostics.ProcessStartInfo(app)
        {
            UseShellExecute = true,
        };
        start.ArgumentList.Add("--project");
        start.ArgumentList.Add(targetPath);
        if (options.SessionId is not null)
        {
            start.ArgumentList.Add("--session");
            start.ArgumentList.Add(options.SessionId);
        }
        if (!string.IsNullOrWhiteSpace(options.AppDataRoot))
        {
            start.ArgumentList.Add("--data-root");
            start.ArgumentList.Add(Path.GetFullPath(options.AppDataRoot));
        }
        System.Diagnostics.Process.Start(start);
        Console.Out.WriteLine(options.Json
            ? JsonSerializer.Serialize(new
            {
                opened = true,
                project = targetPath,
                sessionId = options.SessionId,
                appDataRoot = string.IsNullOrWhiteSpace(options.AppDataRoot) ? null : Path.GetFullPath(options.AppDataRoot)
            })
            : $"Opened FuFuCode GUI for: {targetPath}");
        return 0;
    }

    private static int ExitCode(CliChatResult result) => result.FailureExitCode ?? (result.Outcome switch
    {
        FuFuCode.App.Abstractions.SessionOutcome.Completed => 0,
        FuFuCode.App.Abstractions.SessionOutcome.Truncated => 2,
        FuFuCode.App.Abstractions.SessionOutcome.Interrupted => 130,
        _ => RuntimeError
    });

    /// <summary>
    /// 外层消息已经是写给用户的说明（例如宿主拒绝码翻译后的中文）时不再换成内部异常原文；
    /// 只有聚合异常才继续往里走一层。
    /// </summary>
    private static string Describe(Exception error) => error switch
    {
        AggregateException { InnerExceptions.Count: 1 } aggregate => Describe(aggregate.InnerExceptions[0]),
        _ => error.Message,
    };

    /// <summary>
    /// 全部 CLI 对话 / REPL / models / commands / sessions --live 会话统一经 <c>FumoHost</c> 打开与新建，
    /// 共享 H6 全局并发与 Token 池，消除与 FUI/App 并发写 <c>desktop.db</c> / <c>events.jsonl</c> 的隐患。
    /// </summary>
    private static async Task<RemoteAppSession> OpenSessionAsync(CliOptions options,
        CancellationToken cancellationToken, bool allowNew = false, bool conversationHook = false)
    {
        var layout = new AppDataLayout(options.AppDataRoot);
        var metadata = new DesktopMetadataStore(layout);
        var projectPath = AppDataLayout.NormalizeProjectPath(options.ProjectPath);
        var remoteOptions = new RemoteSessionOptions(layout, "cli")
        {
            ConversationHook = conversationHook,
            CheckpointsMode = options.CheckpointsMode,
            StartHost = StartHostForTesting,
        };

        RemoteSession remote;
        try
        {
            remote = await CreateOrOpenRemoteAsync(options, remoteOptions, metadata, projectPath, allowNew, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HostRequestException e) when (e.Error == "project-trust-required")
        {
            // 宿主不替人拍板：这里只把宿主编码换成可执行的动作，不猜用户的决定。
            throw new InvalidOperationException(
                CliTrustCommands.RequiredMessage, e);
        }
        return new RemoteAppSession(remote, metadata);
    }

    private static IReadOnlyList<SessionDirectoryBinding>? ParseCliAdditionalDirectories(CliOptions options, string baseDir)
    {
        if (options.AddDirs is not { Count: > 0 }) return null;
        var list = new List<SessionDirectoryBinding>(options.AddDirs.Count);
        foreach (var raw in options.AddDirs)
        {
            if (!SessionDirectoryBinding.TryParseSpec(raw, baseDir, out var binding, out var error))
                throw new ArgumentException($"Invalid --add-dir '{raw}': {error}");
            list.Add(binding!);
        }
        return list;
    }

    private static async Task<RemoteSession> CreateOrOpenRemoteAsync(CliOptions options, RemoteSessionOptions remoteOptions,
        DesktopMetadataStore metadata, string projectPath, bool allowNew, CancellationToken cancellationToken)
    {
        var extraDirs = ParseCliAdditionalDirectories(options, projectPath);
        RemoteSession remote;
        var appliedOnCreate = false;
        if (allowNew && options.NewSession)
        {
            if (options.SessionId is not null)
                throw new ArgumentException("--new cannot be combined with --session.");
            remote = await RemoteSession.CreateAsync(remoteOptions, new HostCreateArgs(
                projectPath,
                MaxIterations: options.MaxIterations,
                AdditionalDirectories: extraDirs), cancellationToken).ConfigureAwait(false);
            appliedOnCreate = true;
        }
        else if (options.SessionId is { Length: > 0 } id)
        {
            CliSessionCommands.RequireProject(metadata, projectPath, id);
            remote = await RemoteSession.OpenAsync(remoteOptions, id, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var project = metadata.GetOrCreateProject(projectPath);
            var sessions = metadata.ListSessions(project.Id);
            var existing = sessions.FirstOrDefault();
            if (existing is not null)
            {
                remote = await RemoteSession.OpenAsync(remoteOptions, existing.Id, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                remote = await RemoteSession.CreateAsync(remoteOptions, new HostCreateArgs(
                    projectPath,
                    MaxIterations: options.MaxIterations,
                    AdditionalDirectories: extraDirs), cancellationToken).ConfigureAwait(false);
                appliedOnCreate = true;
            }
        }
        if (!appliedOnCreate && extraDirs is { Count: > 0 })
        {
            foreach (var dir in extraDirs)
                await remote.AddDirectoryAsync(dir.Path, dir.Access, dir.Alias, cancellationToken).ConfigureAwait(false);
        }
        return remote;
    }

    /// <summary>启动早期读取 --app-data，用于注入用户安装的工具链目录。</summary>
    private static string? ReadAppDataArgument(string[] args)
    {
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg == "--") break;
            if (arg is "--app-data" or "--data-root" && index + 1 < args.Length) return args[index + 1];
            if (arg.StartsWith("--app-data=", StringComparison.Ordinal)) return arg["--app-data=".Length..];
            if (arg.StartsWith("--data-root=", StringComparison.Ordinal)) return arg["--data-root=".Length..];
        }
        return null;
    }

    private static async Task HandleReplPermsAsync(RemoteAppSession session, string[] tokens, bool json, CancellationToken ct)
    {
        var action = tokens.Length < 2 ? "list" : tokens[1].ToLowerInvariant();
        if (action == "list")
        {
            var snap = await session.Remote.ListPermissionsAsync(ct);
            if (json)
            {
                await Console.Out.WriteLineAsync(JsonSerializer.Serialize(snap));
                return;
            }
            await Console.Out.WriteLineAsync($"Mode: {snap.ExecutionMode} | Approval: {snap.ApprovalLevel} | Plan: {(snap.IsPlanMode ? "on" : "off")}");
            if (snap.IsSubordinate)
                await Console.Out.WriteLineAsync($"Subordinate: workspace={snap.MemberWorkspace ?? "-"} effects={snap.MemberEffects ?? "-"}");
            if (snap.Overrides.Count > 0)
            {
                await Console.Out.WriteLineAsync($"Session overrides ({snap.Overrides.Count}):");
                foreach (var ov in snap.Overrides)
                    await Console.Out.WriteLineAsync($"  * {ov.Key} [{ov.Action ?? ov.Kind}] = {ov.Value?.ToString() ?? "-"} (by {ov.SetBy ?? "human"})");
            }
            var locked = snap.Entries.Where(e => e.Locked || e.Bound is not null).ToArray();
            await Console.Out.WriteLineAsync($"Locked/Bounded entries ({locked.Length}):");
            foreach (var e in locked)
                await Console.Out.WriteLineAsync($"  - {e.Key} ({e.Label}): {(e.Locked ? "locked" : "bounded")} [{e.LockLayer ?? "global"}] = {e.Value}");
            return;
        }
        if (action == "unlock" && tokens.Length >= 3)
        {
            var res = await session.Remote.OverridePermissionAsync(tokens[2], "unlock", null, null, ct);
            await Console.Out.WriteLineAsync(json ? JsonSerializer.Serialize(res) : res.Message);
            return;
        }
        if (action == "set" && tokens.Length >= 4)
        {
            var rawVal = string.Join(' ', tokens.Skip(3));
            var valElem = rawVal.Equals("true", StringComparison.OrdinalIgnoreCase) ? JsonSerializer.SerializeToElement(true)
                : rawVal.Equals("false", StringComparison.OrdinalIgnoreCase) ? JsonSerializer.SerializeToElement(false)
                : long.TryParse(rawVal, out var l) ? JsonSerializer.SerializeToElement(l)
                : JsonSerializer.SerializeToElement(rawVal);
            var res = await session.Remote.OverridePermissionAsync(tokens[2], "set", valElem, null, ct);
            await Console.Out.WriteLineAsync(json ? JsonSerializer.Serialize(res) : res.Message);
            return;
        }
        if (action == "revoke")
        {
            var key = tokens.Length >= 3 && !tokens[2].Equals("all", StringComparison.OrdinalIgnoreCase) ? tokens[2] : "*";
            var res = await session.Remote.OverridePermissionAsync(key, "revoke", null, null, ct);
            await Console.Out.WriteLineAsync(json ? JsonSerializer.Serialize(res) : res.Message);
            return;
        }
        throw new ArgumentException("Usage: /perms [list | unlock <key> | set <key> <value> | revoke [<key>|all]]");
    }

    private static string? ReadString(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}

public sealed record CliOptions(string Command, IReadOnlyList<string> Arguments, bool Json, bool Help,
    string ProjectPath, string? SessionId, string? AppDataRoot,
    bool LiteralArguments = false,
    bool AutoApprove = false,
    string? ModelOverride = null,
    string? PermissionMode = null,
    bool Continue = false,
    int? MaxIterations = null,
    string? ThinkingLevel = null,
    bool NewSession = false,
    /// <summary>用户是否显式给了 --project；默认项目目录不能当成显式指定。</summary>
    bool ProjectSpecified = false,
    /// <summary>本次运行的Starry 检查点覆写（auto / on / off）。</summary>
    string? CheckpointsMode = null,
    /// <summary>提交提示后立即退出，让 <c>FumoHost</c> 在后台继续执行回合。</summary>
    bool Detach = false,
    /// <summary>帮助界面语言（zh / en），未指定时读取 FUFUCODE_LANG 或默认中文。</summary>
    string? Language = null,
    /// <summary>附加绑定到当前会话的额外目录规格列表（可重复传入 --add-dir [ro:|rw:][alias=]path）。</summary>
    IReadOnlyList<string>? AddDirs = null)
{
    private static readonly HashSet<string> KnownCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "chat", "sessions", "projects", "project", "shells", "shell", "dirs", "models", "settings", "extensions", "ext", "diag", "approve",
        "changes", "usage", "ui", "open", "runtime",
        "status", "top", "commands", "team", "trust", "browser-relay", "host", "update", "help"
    };

    private static readonly HashSet<string> ValidPermissionModes = new(StringComparer.OrdinalIgnoreCase)
    {
        "default", "manual", "rules", "plan", "auto", "full"
    };

    internal static bool IsKnownCommand(string command) => KnownCommands.Contains(command);

    public static string Usage => CliHelp.RenderOverview();

    public static CliOptions Parse(string[] args)
    {
        var json = false; var help = false; var literal = false;
        var autoApprove = false; var continueLast = false; var detach = false;
        string? project = null, session = null, data = null;
        string? modelOverride = null, permissionMode = null;
        int? maxIterations = null; string? thinkingLevel = null;
        var newSession = false; var projectSpecified = false;
        string? checkpointsMode = null;
        string? language = null;
        var addDirs = new List<string>();
        var positional = new List<(string Token, bool AfterDash)>();
        void SetCheckpoints(string raw)
        {
            if (checkpointsMode is not null)
                throw new ArgumentException("Duplicate or conflicting --checkpoints / --no-checkpoints option.");
            if (string.IsNullOrWhiteSpace(raw))
                throw new ArgumentException("Missing value for --checkpoints.");
            checkpointsMode = FumoSettings.NormalizeCheckpointsMode(raw);
        }
        void SetPermissionMode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw) || !ValidPermissionModes.Contains(raw.Trim()))
                throw new ArgumentException($"Invalid permission mode '{raw}'; expected one of: default, manual, rules, plan, auto, full.");
            var normalized = raw.Trim().ToLowerInvariant();
            if (permissionMode is not null && !string.Equals(permissionMode, normalized, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Conflicting --plan / --permission-mode options.");
            permissionMode = normalized;
        }
        void SetMaxIterations(string raw)
        {
            if (!int.TryParse(raw, out var mi) || mi <= 0)
                throw new ArgumentException($"Invalid --max-iterations value '{raw}'; must be a positive integer.");
            maxIterations = mi;
        }
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg == "--")
            {
                literal = true;
                positional.AddRange(args.Skip(index + 1).Select(item => (item, true)));
                break;
            }
            var inTeamModel = positional.Count >= 2 &&
                !positional[0].AfterDash && string.Equals(positional[0].Token, "team", StringComparison.OrdinalIgnoreCase) &&
                !positional[1].AfterDash && string.Equals(positional[1].Token, "model", StringComparison.OrdinalIgnoreCase);
            var inShellsCommand = positional.Count >= 1 &&
                !positional[0].AfterDash &&
                (string.Equals(positional[0].Token, "shells", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(positional[0].Token, "shell", StringComparison.OrdinalIgnoreCase));
            if (inShellsCommand && arg is "--arg" or "--command-arg" or "--file-arg" or "--profile-arg" or "--no-profile-arg")
            {
                positional.Add((arg, false));
                if (index + 1 < args.Length)
                    positional.Add((args[++index], true));
                continue;
            }
            if (TryReadInlineOption(arg, out var optName, out var optValue))
            {
                switch (optName)
                {
                    case "--project": project = optValue; projectSpecified = true; continue;
                    case "--session": session = optValue; continue;
                    case "--resume": session = optValue; continue;
                    case "-m" or "--model" when !inTeamModel: modelOverride = optValue; continue;
                    case "--permission-mode": SetPermissionMode(optValue); continue;
                    case "--max-iterations" or "--max-turns": SetMaxIterations(optValue); continue;
                    case "--thinking" or "--thinking-level": thinkingLevel = optValue; continue;
                    case "--checkpoints": SetCheckpoints(optValue); continue;
                    case "--app-data" or "--data-root": data = optValue; continue;
                    case "--add-dir": addDirs.Add(optValue); continue;
                    case "--lang": language = CliHelp.NormalizeLanguage(optValue); continue;
                }
            }
            switch (arg)
            {
                case "--json": json = true; break;
                case "--help" or "-h": help = true; break;
                case "--project": project = RequireValue(args, ref index); projectSpecified = true; break;
                case "--session": session = RequireValue(args, ref index); break;
                case "--resume" or "-r":
                    if (index + 1 < args.Length && !args[index + 1].StartsWith('-'))
                        session = RequireValue(args, ref index);
                    else
                        continueLast = true;
                    break;
                case "--continue" or "-c": continueLast = true; break;
                case "-y" or "--yes" or "--auto-approve" or "--dangerously-skip-permissions":
                    autoApprove = true; break;
                case "-d" or "--detach":
                    detach = true; break;
                case "-m" or "--model" when !inTeamModel:
                    modelOverride = RequireValue(args, ref index); break;
                case "--plan":
                    SetPermissionMode("plan"); break;
                case "--permission-mode":
                    SetPermissionMode(RequireValue(args, ref index)); break;
                case "--max-iterations" or "--max-turns":
                    SetMaxIterations(RequireValue(args, ref index)); break;
                case "--thinking" or "--thinking-level":
                    thinkingLevel = RequireValue(args, ref index);
                    break;
                case "--new":
                    newSession = true; break;
                case "--no-checkpoints":
                    SetCheckpoints(FumoSettings.CheckpointsOff); break;
                case "--checkpoints":
                    SetCheckpoints(RequireValue(args, ref index)); break;
                case "--app-data" or "--data-root": data = RequireValue(args, ref index); break;
                case "--add-dir": addDirs.Add(RequireValue(args, ref index)); break;
                case "--lang": language = CliHelp.NormalizeLanguage(RequireValue(args, ref index)); break;
                default: positional.Add((arg, false)); break;
            }
        }
        string command;
        IReadOnlyList<string> commandArgs;
        if (positional.Count == 0)
        {
            command = "";
            commandArgs = [];
        }
        else if (!positional[0].AfterDash && IsOptionLike(positional[0].Token))
        {
            throw new ArgumentException($"Unknown option '{positional[0].Token}'. Run 'fufucode --help' or use '--' before literal prompts.");
        }
        else if (!positional[0].AfterDash && KnownCommands.Contains(positional[0].Token))
        {
            command = positional[0].Token.ToLowerInvariant();
            commandArgs = positional.Skip(1).Select(item => item.Token).ToArray();
            if (command == "chat")
            {
                var badFlag = positional.Skip(1).FirstOrDefault(item => !item.AfterDash && IsOptionLike(item.Token));
                if (badFlag.Token is { Length: > 0 })
                    throw new ArgumentException($"Unknown chat option '{badFlag.Token}'. Use '--' before literal prompts starting with '-'.");
            }
        }
        else
        {
            var badFlag = positional.FirstOrDefault(item => !item.AfterDash && IsOptionLike(item.Token));
            if (badFlag.Token is { Length: > 0 })
                throw new ArgumentException($"Unknown option '{badFlag.Token}'. Use '--' before literal prompts starting with '-'.");
            command = "chat";
            commandArgs = positional.Select(item => item.Token).ToArray();
        }
        if (session is not null && (string.IsNullOrWhiteSpace(session) ||
            session.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '.' and not '_' and not '-')))
            throw new ArgumentException("Invalid session ID.");
        if (newSession && session is not null)
            throw new ArgumentException("--new cannot be combined with --session/--resume.");
        if (newSession && continueLast)
            throw new ArgumentException("--new cannot be combined with --continue.");
        if (continueLast && session is not null)
            throw new ArgumentException("--continue/--resume cannot be combined with --session/--resume <id>.");
        return new CliOptions(command, commandArgs, json, help,
            Path.GetFullPath(project ?? Environment.CurrentDirectory), session, data, literal,
            autoApprove, modelOverride, permissionMode, continueLast, maxIterations, thinkingLevel,
            newSession, projectSpecified, checkpointsMode, detach, language,
            addDirs.Count > 0 ? addDirs.ToArray() : null);
    }

    private static bool IsOptionLike(string token) =>
        token == "-" || token.StartsWith("--", StringComparison.Ordinal) ||
        (token.Length > 1 && token[0] == '-' && (char.IsLetter(token[1]) || token[1] == '?'));

    private static bool TryReadInlineOption(string arg, out string name, out string value)
    {
        var equals = arg.IndexOf('=');
        if (equals > 1 && arg.StartsWith("--", StringComparison.Ordinal))
        {
            name = arg[..equals];
            value = arg[(equals + 1)..];
            if (value.Length == 0 && name is "--project" or "--session" or "--resume" or "--model" or "--permission-mode"
                or "--max-iterations" or "--max-turns" or "--thinking" or "--thinking-level" or "--checkpoints"
                or "--app-data" or "--data-root" or "--add-dir" or "--lang")
                throw new ArgumentException($"Missing value for {name}.");
            return true;
        }
        name = "";
        value = "";
        return false;
    }

    private static string RequireValue(string[] args, ref int index) =>
        ++index < args.Length ? args[index] : throw new ArgumentException($"Missing value for {args[index - 1]}.");
}
