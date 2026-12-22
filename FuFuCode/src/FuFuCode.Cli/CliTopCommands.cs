using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

/// <summary>
/// FuFuCode 超级总控视图（只读、绝不自动拉起宿主）：
/// 单次或实时汇总 FumoHost 上各端（FUI / App / CLI / 浏览器 / 无头团队）的活会话进度、
/// Labmen 团队成员状态、跨会话待批/问答与全局资源水位。
/// </summary>
internal static class CliTopCommands
{
    private const string ClientName = "cli-top";
    private const double MinIntervalSeconds = 0.2;
    private const int DefaultRecentIdleTeams = 5;

    private static readonly JsonSerializerOptions PrettyJson = new(HostProtocol.Json) { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJson = new(HostProtocol.Json) { WriteIndented = false };

    public const string Usage = """
        FuFuCode live FumoHost overview (super-commander dashboard)

        Usage:
          fufucode top [options]

        Options:
          -w, --watch [SEC]      Continuously refresh every SEC seconds (default: 1s)
          --interval SEC         Refresh interval in seconds (min 0.2, implies --watch)
          --count N              Stop after N rendered snapshots (useful for scripts)
          --client NAME          Filter sessions by client (fui, app, cli, browser, headless, ...)
          --project PATH         Filter sessions to a specific project directory (default: all projects)
          --session ID           Zoom into one session (plan, bg commands, timeline & run summary)
          --team ID              Filter to one team (exact or prefix ID)
          --active               Show only busy/blocked/pending/interrupted sessions and active teams
          --all                  Include ended/idle teams in full list
          --json                 Output JSON (NDJSON stream when combined with --watch, emitting on changes)
          -h, --help             Show this help message

        Examples:
          fufucode top                          One-shot overview across all FumoHost projects
          fufucode top -w                       Real-time dashboard refreshing every 1s (Ctrl+C to quit)
          fufucode top -w 0.5 --client fui      Watch only FUI-attached sessions at 2 Hz
          fufucode top --session <id>           Inspect one session's live plan, bg commands & checkpoints
          fufucode top -w --json                Stream compact NDJSON snapshots whenever state changes
        """;

    internal sealed record TopArgs(
        bool Help,
        bool Watch,
        TimeSpan Interval,
        int? Count,
        string? ClientFilter,
        string? TeamFilter,
        bool ActiveOnly,
        bool IncludeAllTeams,
        string? ExplicitProject,
        string? ExplicitSession);

    private sealed record SessionZoomDetails(
        HostRunSummary? RunSummary,
        HostKernelTimeline? KernelTimeline,
        string? Error);

    private sealed record TopReport(
        bool Running,
        bool LegacyFallback,
        bool ClientElevated,
        string DataRoot,
        int? Port,
        DateTimeOffset CapturedAtUtc,
        HostOverview? Overview,
        SessionZoomDetails? Zoom,
        string? Error);

    internal static TopArgs ParseArgs(IReadOnlyList<string> args)
    {
        var help = false;
        var watch = false;
        var intervalSeconds = 1.0;
        int? count = null;
        string? clientFilter = null;
        string? teamFilter = null;
        var activeOnly = false;
        var includeAll = false;
        string? explicitProject = null;
        string? explicitSession = null;

        static double ParseInterval(string raw, string flag)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec) ||
                double.IsNaN(sec) || double.IsInfinity(sec) || sec < MinIntervalSeconds)
                throw new ArgumentException($"Invalid {flag} value '{raw}'; expected a number >= {MinIntervalSeconds:0.#} seconds.");
            return sec;
        }

        static int ParseCount(string raw)
        {
            if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
                throw new ArgumentException($"Invalid --count value '{raw}'; expected a positive integer.");
            return n;
        }

        static string RequireText(IReadOnlyList<string> list, ref int index, string flag)
        {
            if (index + 1 >= list.Count || string.IsNullOrWhiteSpace(list[index + 1]))
                throw new ArgumentException($"Missing value for {flag}.");
            return list[++index].Trim();
        }

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            if (TrySplitInline(token, out var flag, out var inlineValue))
            {
                switch (flag)
                {
                    case "--watch":
                        watch = true;
                        intervalSeconds = ParseInterval(inlineValue, "--watch");
                        continue;
                    case "--interval":
                        watch = true;
                        intervalSeconds = ParseInterval(inlineValue, "--interval");
                        continue;
                    case "--count":
                        count = ParseCount(inlineValue);
                        continue;
                    case "--client":
                        clientFilter = inlineValue.Trim();
                        if (clientFilter.Length == 0) throw new ArgumentException("Missing value for --client.");
                        continue;
                    case "--team":
                        teamFilter = inlineValue.Trim();
                        if (teamFilter.Length == 0) throw new ArgumentException("Missing value for --team.");
                        continue;
                    case "--project":
                        explicitProject = inlineValue.Trim();
                        if (explicitProject.Length == 0) throw new ArgumentException("Missing value for --project.");
                        continue;
                    case "--session":
                        explicitSession = inlineValue.Trim();
                        if (explicitSession.Length == 0) throw new ArgumentException("Missing value for --session.");
                        continue;
                }
            }

            switch (token.ToLowerInvariant())
            {
                case "help" or "--help" or "-h":
                    help = true;
                    break;
                case "-w" or "--watch":
                    watch = true;
                    if (i + 1 < args.Count && !args[i + 1].StartsWith('-') &&
                        double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedSec))
                    {
                        intervalSeconds = ParseInterval(args[++i], token);
                    }
                    break;
                case "--interval":
                    watch = true;
                    intervalSeconds = ParseInterval(RequireText(args, ref i, "--interval"), "--interval");
                    break;
                case "--count":
                    count = ParseCount(RequireText(args, ref i, "--count"));
                    break;
                case "--client":
                    clientFilter = RequireText(args, ref i, "--client");
                    break;
                case "--team":
                    teamFilter = RequireText(args, ref i, "--team");
                    break;
                case "--active":
                    activeOnly = true;
                    break;
                case "--all":
                    includeAll = true;
                    break;
                case "--project":
                    explicitProject = RequireText(args, ref i, "--project");
                    break;
                case "--session":
                    explicitSession = RequireText(args, ref i, "--session");
                    break;
                default:
                    throw new ArgumentException($"Unknown top option '{token}'. Run 'fufucode help top'.");
            }
        }

        return new TopArgs(help, watch, TimeSpan.FromSeconds(intervalSeconds), count,
            clientFilter, teamFilter, activeOnly, includeAll, explicitProject, explicitSession);
    }

    private static bool TrySplitInline(string token, out string name, out string value)
    {
        var eq = token.IndexOf('=');
        if (eq > 1 && token.StartsWith("--", StringComparison.Ordinal))
        {
            name = token[..eq].ToLowerInvariant();
            value = token[(eq + 1)..];
            return true;
        }
        name = "";
        value = "";
        return false;
    }

    public static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken ct)
    {
        var parsed = ParseArgs(options.Arguments);
        if (parsed.Help)
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }

        var layout = new AppDataLayout(options.AppDataRoot);
        var projectFilter = parsed.ExplicitProject is not null
            ? AppDataLayout.NormalizeProjectPath(parsed.ExplicitProject)
            : options.ProjectSpecified
                ? AppDataLayout.NormalizeProjectPath(options.ProjectPath)
                : null;
        var sessionFilter = parsed.ExplicitSession ?? options.SessionId;
        var interactive = !options.Json && !Console.IsOutputRedirected;

        FumoHostClient? client = null;
        string? lastJsonSignature = null;
        var emitted = 0;
        var firstFrame = true;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var report = await CaptureAsync(layout, client, sessionFilter, ct)
                    .ConfigureAwait(false);
                client = report.Client;

                var filtered = ApplyFilters(report.Data, projectFilter, sessionFilter, parsed);
                if (options.Json)
                {
                    var signature = parsed.Watch ? BuildChangeSignature(filtered) : null;
                    if (!parsed.Watch || !string.Equals(signature, lastJsonSignature, StringComparison.Ordinal))
                    {
                        lastJsonSignature = signature;
                        await WriteJsonAsync(output, filtered, compact: parsed.Watch).ConfigureAwait(false);
                    }
                }
                else
                {
                    var text = RenderText(filtered, parsed, projectFilter, sessionFilter, parsed.Watch, firstFrame, interactive);
                    await output.WriteAsync(text).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }

                firstFrame = false;
                emitted++;
                if (!parsed.Watch || (parsed.Count is { } maxCount && emitted >= maxCount))
                    return 0;

                await Task.Delay(parsed.Interval, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (client is not null)
                await client.DisposeAsync().ConfigureAwait(false);
        }
    }

    private readonly record struct CaptureResult(FumoHostClient? Client, TopReport Data);

    private static async Task<CaptureResult> CaptureAsync(
        AppDataLayout layout,
        FumoHostClient? existing,
        string? sessionFilter,
        CancellationToken ct)
    {
        var elevated = HostElevation.IsCurrentProcessElevated();
        var client = existing;
        try
        {
            if (client is null || client.Completion.IsCompleted)
            {
                if (client is not null)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                    client = null;
                }
                if (HostEndpointFile.Read(layout) is null)
                    return new(null, Offline(layout, elevated, null));
                client = await FumoHostClient.ConnectAsync(layout, ClientName, ct).ConfigureAwait(false);
            }

            HostOverview overview;
            bool legacy = false;
            if (client.Welcome.Overview)
            {
                overview = await client.RequestAsync<HostOverview>(HostProtocol.Ops.Overview, null, ct)
                    .ConfigureAwait(false);
            }
            else
            {
                legacy = true;
                overview = await CaptureLegacyOverviewAsync(client, ct).ConfigureAwait(false);
            }

            SessionZoomDetails? zoom = null;
            if (!string.IsNullOrWhiteSpace(sessionFilter))
            {
                var liveMatch = FindSession(overview.Sessions, sessionFilter);
                if (liveMatch is not null)
                    zoom = await CaptureZoomAsync(client, liveMatch.Id, ct).ConfigureAwait(false);
            }

            return new(client, new TopReport(
                Running: true,
                LegacyFallback: legacy,
                ClientElevated: elevated,
                DataRoot: layout.Root,
                Port: client.Endpoint.Port,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Overview: overview,
                Zoom: zoom,
                Error: null));
        }
        catch (HostUnavailableException)
        {
            if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
            return new(null, Offline(layout, elevated, null));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            if (client is { Completion.IsCompleted: true })
            {
                await client.DisposeAsync().ConfigureAwait(false);
                client = null;
            }
            var running = HostEndpointFile.Read(layout) is not null;
            return new(client, new TopReport(
                Running: running,
                LegacyFallback: false,
                ClientElevated: elevated,
                DataRoot: layout.Root,
                Port: client?.Endpoint.Port ?? HostEndpointFile.Read(layout)?.Port,
                CapturedAtUtc: DateTimeOffset.UtcNow,
                Overview: null,
                Zoom: null,
                Error: ex.GetBaseException().Message));
        }
    }

    private static TopReport Offline(AppDataLayout layout, bool elevated, string? error) => new(
        Running: false,
        LegacyFallback: false,
        ClientElevated: elevated,
        DataRoot: layout.Root,
        Port: null,
        CapturedAtUtc: DateTimeOffset.UtcNow,
        Overview: null,
        Zoom: null,
        Error: error);

    private static async Task<HostOverview> CaptureLegacyOverviewAsync(FumoHostClient client, CancellationToken ct)
    {
        var status = await client.RequestAsync<HostStatus>(HostProtocol.Ops.Status, null, ct).ConfigureAwait(false);
        var resources = await client.RequestAsync<HostResourceSnapshot>(HostProtocol.Ops.Resources, null, ct).ConfigureAwait(false);
        HostBrowserRelayStatus relay;
        try
        {
            relay = await client.RequestAsync<HostBrowserRelayStatus>(HostProtocol.Ops.BrowserRelayStatus, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            relay = new(false, 0, "127.0.0.1", false, false, false, ex.GetBaseException().Message, null, []);
        }

        HostPendingApprovalsSnapshot pending;
        try
        {
            pending = await client.RequestAsync<HostPendingApprovalsSnapshot>(
                HostProtocol.Ops.ApprovalsList, new HostApprovalsListArgs(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            pending = new([], []);
        }

        IReadOnlyList<HostSessionInfo> knownSessions;
        try
        {
            knownSessions = await client.RequestAsync<IReadOnlyList<HostSessionInfo>>(
                HostProtocol.Ops.List, new HostListArgs(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            knownSessions = [];
        }
        var sessionMap = knownSessions.ToDictionary(s => s.Id, StringComparer.Ordinal);

        TeamSnapshot[] rawTeams = [];
        try
        {
            var teamResult = await client.TeamAsync(new TeamCommand("list"), ct).ConfigureAwait(false);
            rawTeams = teamResult.Teams;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { }

        var teamIndex = new Dictionary<string, List<HostSessionTeamRef>>(StringComparer.Ordinal);
        var teams = new List<HostTeamOverview>(rawTeams.Length);
        foreach (var snap in rawTeams)
        {
            var members = snap.Members.Select(m =>
            {
                var isRoot = m.OperatorId == null;
                if (!indexContains(teamIndex, m.Id, out var refs))
                    teamIndex[m.Id] = refs = [];
                refs.Add(new HostSessionTeamRef(snap.Id, m.Id, m.Name, m.State, isRoot));
                return new HostTeamMemberOverview(
                    m.Id, m.Name, m.State, TeamPresentation.Activity(m), m.Activity,
                    m.Model, m.Effort, m.Workspace, m.Tokens, m.UnknownTokenMessages,
                    m.WaitingFor, m.WaitCall, m.ActiveTurnOrigin, m.HumanIntervened, isRoot);
            }).ToArray();
            teams.Add(new HostTeamOverview(
                snap.Id, snap.Goal, TeamPresentation.State(snap), snap.DoneWhen, snap.KeepAlive,
                snap.Headless, snap.Updated, snap.ActiveSlots, snap.Members.Length,
                snap.Inbox.Count(TeamPresentation.NeedsAction),
                snap.Members.Count(m => m.State is "failed" or "error"),
                snap.Bill.Conflicts, snap.Bill.Tokens, snap.Bill.UnknownTokenMessages,
                snap.TokenBudget, snap.Bill.WallSeconds, members));
        }

        static bool indexContains(Dictionary<string, List<HostSessionTeamRef>> map, string key, out List<HostSessionTeamRef> list) =>
            map.TryGetValue(key, out list!);

        var approvalCounts = pending.Approvals.GroupBy(a => a.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var dialogCounts = pending.Dialogs.GroupBy(d => d.SessionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var sessions = status.Sessions.Select(s =>
        {
            sessionMap.TryGetValue(s.Id, out var info);
            return new HostLiveSessionOverview(
                s.Id,
                string.Empty,
                info?.ProjectId ?? string.Empty,
                info?.ProjectPath ?? string.Empty,
                info?.Name,
                info?.Name,
                info?.Backend ?? "fumo",
                info?.ParentSessionId,
                s.Activity,
                Phase: null,
                LastOutcome: null,
                Busy: s.Busy,
                PreviousRunInterrupted: false,
                Clients: [],
                Subscribers: s.Subscribers,
                BrowserSubscribers: 0,
                Model: null,
                ThinkingLevel: null,
                ExecutionMode: null,
                PlanSnippet: null,
                BlockedWaitingFor: null,
                QueueCount: 0,
                BackgroundCommands: [],
                PendingApprovals: approvalCounts.GetValueOrDefault(s.Id),
                PendingDialogs: dialogCounts.GetValueOrDefault(s.Id),
                ContextTokens: null,
                ContextWindow: null,
                CompactionThreshold: null,
                Usage: null,
                Teams: teamIndex.TryGetValue(s.Id, out var refs) ? refs : []);
        }).ToArray();

        return new HostOverview(
            status.Epoch,
            status.Pid,
            status.StartedAtUtc,
            DateTimeOffset.UtcNow,
            status.IsElevated,
            relay.FocusedSessionId,
            ActiveProject: null,
            ConnectedClients: [],
            Sessions: sessions,
            Teams: teams.OrderByDescending(t => t.ActiveSlots > 0 || t.PendingActions > 0).ThenByDescending(t => t.Updated).ToArray(),
            Pending: pending,
            Resources: resources,
            BrowserRelay: relay);
    }

    private static async Task<SessionZoomDetails> CaptureZoomAsync(FumoHostClient client, string sessionId, CancellationToken ct)
    {
        HostRunSummary? summary = null;
        HostKernelTimeline? timeline = null;
        string? err = null;
        try
        {
            summary = await client.RequestAsync<HostRunSummary>(
                HostProtocol.Ops.RunSummary, new HostSessionArgs(sessionId), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            err = ex.GetBaseException().Message;
        }
        try
        {
            timeline = await client.RequestAsync<HostKernelTimeline>(
                HostProtocol.Ops.KernelTimeline, new HostSessionArgs(sessionId), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            err ??= ex.GetBaseException().Message;
        }
        return new SessionZoomDetails(summary, timeline, err);
    }

    private static HostLiveSessionOverview? FindSession(IReadOnlyList<HostLiveSessionOverview> sessions, string idOrPrefix) =>
        sessions.FirstOrDefault(s => string.Equals(s.Id, idOrPrefix, StringComparison.OrdinalIgnoreCase)) ??
        sessions.FirstOrDefault(s => s.Id.StartsWith(idOrPrefix, StringComparison.OrdinalIgnoreCase));

    private static TopReport ApplyFilters(TopReport report, string? projectFilter, string? sessionFilter, TopArgs args)
    {
        if (report.Overview is not { } ov) return report;

        var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        bool MatchesProject(string path) =>
            projectFilter is null ||
            (!string.IsNullOrWhiteSpace(path) &&
             pathComparer.Equals(AppDataLayout.NormalizeProjectPath(path), projectFilter));

        bool MatchesClient(HostLiveSessionOverview s)
        {
            if (args.ClientFilter is null) return true;
            if (args.ClientFilter.Equals("headless", StringComparison.OrdinalIgnoreCase))
                return s.Subscribers == 0 && s.BrowserSubscribers == 0;
            return s.Clients.Any(c =>
            {
                var kind = NormalizeClientLabel(c);
                return string.Equals(kind, args.ClientFilter, StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(c, args.ClientFilter, StringComparison.OrdinalIgnoreCase) ||
                       c.StartsWith(args.ClientFilter + ":", StringComparison.OrdinalIgnoreCase) ||
                       c.StartsWith(args.ClientFilter + "-", StringComparison.OrdinalIgnoreCase);
            });
        }

        bool MatchesTeam(HostTeamOverview t) =>
            args.TeamFilter is null ||
            string.Equals(t.Id, args.TeamFilter, StringComparison.OrdinalIgnoreCase) ||
            t.Id.StartsWith(args.TeamFilter, StringComparison.OrdinalIgnoreCase);

        bool IsSessionActive(HostLiveSessionOverview s) =>
            s.Busy || s.Activity != SessionActivity.Idle || s.PendingApprovals > 0 || s.PendingDialogs > 0 ||
            s.BackgroundCommands.Count > 0 || s.QueueCount > 0 || !string.IsNullOrWhiteSpace(s.BlockedWaitingFor) ||
            s.PreviousRunInterrupted;

        bool IsTeamActive(HostTeamOverview t) =>
            t.ActiveSlots > 0 || t.PendingActions > 0 || t.Failures > 0 || t.Conflicts > 0 ||
            t.Members.Any(m => m.State is "running" or "waiting" or "suspended" or "failed" or "error");

        var filteredSessions = ov.Sessions
            .Where(s => sessionFilter is null || s.Id.StartsWith(sessionFilter, StringComparison.OrdinalIgnoreCase))
            .Where(s => MatchesProject(s.ProjectPath))
            .Where(MatchesClient)
            .Where(s => args.TeamFilter is null || s.Teams.Any(tr =>
                string.Equals(tr.TeamId, args.TeamFilter, StringComparison.OrdinalIgnoreCase) ||
                tr.TeamId.StartsWith(args.TeamFilter, StringComparison.OrdinalIgnoreCase)))
            .Where(s => !args.ActiveOnly || IsSessionActive(s))
            .ToArray();

        var filteredTeams = ov.Teams
            .Where(MatchesTeam)
            .Where(t => !args.ActiveOnly || IsTeamActive(t))
            .ToArray();

        var visibleSessionIds = filteredSessions.Select(s => s.Id).ToHashSet(StringComparer.Ordinal);
        var hasSessionFilter = sessionFilter is not null || projectFilter is not null || args.ClientFilter is not null || args.TeamFilter is not null;
        var filteredPending = hasSessionFilter
            ? new HostPendingApprovalsSnapshot(
                ov.Pending.Approvals.Where(a => visibleSessionIds.Contains(a.SessionId)).ToArray(),
                ov.Pending.Dialogs.Where(d => visibleSessionIds.Contains(d.SessionId)).ToArray())
            : ov.Pending;

        var filteredClients = ov.ConnectedClients
            .Where(c => !string.Equals(c.Client, ClientName, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        return report with
        {
            Overview = ov with
            {
                ConnectedClients = filteredClients,
                Sessions = filteredSessions,
                Teams = filteredTeams,
                Pending = filteredPending,
            }
        };
    }

    private static string BuildChangeSignature(TopReport report)
    {
        // 忽略随时间抖动的 capturedAtUtc 与 wallSeconds，只在状态语义变化时向 NDJSON 推新帧。
        var normalized = report with
        {
            CapturedAtUtc = DateTimeOffset.UnixEpoch,
            Overview = report.Overview is null ? null : report.Overview with
            {
                CapturedAtUtc = DateTimeOffset.UnixEpoch,
                Teams = report.Overview.Teams.Select(t => t with { WallSeconds = 0 }).ToArray(),
            }
        };
        return JsonSerializer.Serialize(normalized, CompactJson);
    }

    private static Task WriteJsonAsync(TextWriter output, TopReport report, bool compact) =>
        output.WriteLineAsync(JsonSerializer.Serialize(report, compact ? CompactJson : PrettyJson));

    private static string RenderText(
        TopReport report,
        TopArgs args,
        string? projectFilter,
        string? sessionFilter,
        bool watch,
        bool firstFrame,
        bool interactive)
    {
        var sb = new StringBuilder();
        if (watch)
        {
            if (interactive) sb.Append("\x1b[H\x1b[0J");
            else if (!firstFrame) sb.AppendLine("---");
        }

        var stamp = report.CapturedAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        if (!report.Running)
        {
            sb.AppendLine($"FumoHost ({report.DataRoot}): 未运行  [{stamp}]");
            if (watch) sb.AppendLine($"等待 FumoHost 启动... 每 {args.Interval.TotalSeconds:0.#}s 自动检测（Ctrl+C 退出）");
            else sb.AppendLine("提示：可用 `fufucode host start` 启动，或先在 FUI/App 中打开会话。");
            return sb.ToString();
        }

        if (report.Overview is not { } ov)
        {
            sb.AppendLine($"FumoHost ({report.DataRoot}): 连接异常  [{stamp}]");
            if (!string.IsNullOrWhiteSpace(report.Error)) sb.AppendLine($"  错误：{report.Error}");
            if (watch) sb.AppendLine($"将在 {args.Interval.TotalSeconds:0.#}s 后重试（Ctrl+C 退出）");
            return sb.ToString();
        }

        // 1. 宿主抬头与在线端
        var uptime = FormatDuration(report.CapturedAtUtc - ov.StartedAtUtc);
        var modeTag = watch ? $"  [实时 {args.Interval.TotalSeconds:0.#}s · {stamp} · Ctrl+C 退出]" : $"  [{stamp}]";
        sb.AppendLine($"FumoHost ● 运行中  PID={ov.Pid}  Port={report.Port?.ToString() ?? "?"}  Epoch={Short(ov.Epoch)}  Uptime={uptime}{modeTag}");
        if (report.LegacyFallback)
            sb.AppendLine("  [兼容模式] 运行中的 FumoHost 尚不支持 host.overview，端归属/模型/计划详情需重启至新版 FumoHost。");
        if (ov.IsElevated != report.ClientElevated)
            sb.AppendLine($"  ! 权限差异：宿主为「{HostElevation.Label(ov.IsElevated)}」，当前终端为「{HostElevation.Label(report.ClientElevated)}」。");

        var clientSummary = FormatClientSummary(ov.ConnectedClients);
        var relaySummary = ov.BrowserRelay.Running
            ? $"浏览器网关 {ov.BrowserRelay.BindAddress}:{ov.BrowserRelay.Port} ({ov.BrowserRelay.Browsers.Count})"
            : "浏览器网关 未启动";
        var focus = string.IsNullOrWhiteSpace(ov.FocusedSessionId) ? "-" : Short(ov.FocusedSessionId);
        sb.AppendLine($"  在线端：{clientSummary}  |  聚焦：{focus}  |  {relaySummary}");

        // 2. 全局资源池
        var r = ov.Resources;
        var cap = r.MaxConcurrentTurns is { } max ? $"{r.ActiveTurns}/{max}" : $"{r.ActiveTurns}/不限";
        var totalTokens = r.TotalInputTokens + r.TotalOutputTokens + r.TotalCacheReadTokens + r.TotalCacheWriteTokens;
        var tokenText = r.TokenBudget is { } budget
            ? $"{FormatTokens(totalTokens)}/{FormatTokens(budget)}"
            : FormatTokens(totalTokens);
        sb.AppendLine($"  资源：回合 {cap} (排队 {r.WaitingTurns}, 峰值 {r.PeakConcurrentTurns})  |  " +
                      $"工作区 {r.ActiveWorkspaces} 活 / {r.PooledWorkspaces} 池 (复用 {r.WorkspaceReuses}/{r.WorkspaceCreates + r.WorkspaceReuses})  |  " +
                      $"Token {tokenText}");

        var filterParts = new List<string>();
        if (projectFilter is not null) filterParts.Add($"project={projectFilter}");
        if (args.ClientFilter is not null) filterParts.Add($"client={args.ClientFilter}");
        if (args.TeamFilter is not null) filterParts.Add($"team={args.TeamFilter}");
        if (sessionFilter is not null) filterParts.Add($"session={sessionFilter}");
        if (args.ActiveOnly) filterParts.Add("active");
        if (filterParts.Count > 0) sb.AppendLine($"  筛选：{string.Join("  ", filterParts)}");

        // 3. 活会话
        sb.AppendLine();
        sb.AppendLine($"活会话 ({ov.Sessions.Count}):");
        if (ov.Sessions.Count == 0)
        {
            sb.AppendLine("  (无匹配活会话)");
        }
        else
        {
            foreach (var s in ov.Sessions)
            {
                var clientKinds = s.Clients
                    .Select(NormalizeClientLabel)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var clientsLabel = clientKinds.Length > 0
                    ? string.Join(",", clientKinds)
                    : (s.Teams.Count > 0 ? "team" : "headless");
                var stateLabel = FormatSessionState(s);
                var modelLabel = string.IsNullOrWhiteSpace(s.Model) ? "-" : s.Model + (string.IsNullOrWhiteSpace(s.ThinkingLevel) ? "" : $"({s.ThinkingLevel})");
                var ctxLabel = FormatContext(s.ContextTokens, s.ContextWindow);
                var badgeParts = new List<string>();
                if (s.QueueCount > 0) badgeParts.Add($"队列:{s.QueueCount}");
                if (s.BackgroundCommands.Count > 0) badgeParts.Add($"后台:{s.BackgroundCommands.Count}");
                if (s.PendingApprovals > 0) badgeParts.Add($"待批:{s.PendingApprovals}");
                if (s.PendingDialogs > 0) badgeParts.Add($"待答:{s.PendingDialogs}");
                if (s.PreviousRunInterrupted) badgeParts.Add("上次中断");
                var badges = badgeParts.Count == 0 ? "" : "  [" + string.Join(" ", badgeParts) + "]";
                var projName = FolderName(s.ProjectPath);
                var title = SingleLine(s.Title ?? s.Name ?? "(未命名)", 36);
                var focusMark = string.Equals(s.Id, ov.FocusedSessionId, StringComparison.Ordinal) ? "*" : " ";
                sb.AppendLine($" {focusMark}{Pad(Short(s.Id), 8)}  {Pad(Truncate(clientsLabel, 12), 12)}  {Pad(stateLabel, 10)}  {Pad(Truncate(modelLabel, 24), 24)}  {Pad(ctxLabel, 11)}  {Pad(Truncate(projName, 14), 14)}  {title}{badges}");

                if (!string.IsNullOrWhiteSpace(s.BlockedWaitingFor))
                    sb.AppendLine($"    ↳ 阻塞等待：{SingleLine(s.BlockedWaitingFor, 88)}");
                if (!string.IsNullOrWhiteSpace(s.PlanSnippet))
                    sb.AppendLine($"    ↳ 计划：{SingleLine(s.PlanSnippet, 88)}");
                if (s.Teams.Count > 0)
                    sb.AppendLine($"    ↳ 团队：{string.Join(", ", s.Teams.Select(t => $"{Short(t.TeamId)}/{t.MemberName}({(t.IsRoot ? "root" : t.State)})"))}");
                if (s.BackgroundCommands.Count > 0)
                    sb.AppendLine($"    ↳ 后台命令：{string.Join(" | ", s.BackgroundCommands.Take(3).Select(c => SingleLine(c.Command, 32)))}");
            }
        }

        // 4. 单会话放大视图
        if (sessionFilter is not null && report.Zoom is { } zoom)
        {
            sb.AppendLine();
            sb.AppendLine("会话详情:");
            if (zoom.KernelTimeline is { } tl)
            {
                var status = tl.CheckpointsAvailable ? $"{tl.Checkpoints.Count} 个检查点" : $"不可用（{tl.UnavailableReason ?? "未启用"}）";
                sb.AppendLine($"  内核代数：G{tl.CurrentGeneration}（共 {tl.Generations.Count} 代）  |  检查点：{status}");
            }
            if (zoom.RunSummary is { } rs)
            {
                sb.AppendLine($"  最近回合：model={rs.Model ?? "-"}  in={FormatTokens(rs.InputTokens)}  out={FormatTokens(rs.OutputTokens)}  noSideEffects={rs.NoSideEffectsDispatched}");
                if (!string.IsNullOrWhiteSpace(rs.LastAssistantText))
                    sb.AppendLine($"  最近回复：{SingleLine(rs.LastAssistantText, 100)}");
            }
            if (!string.IsNullOrWhiteSpace(zoom.Error))
                sb.AppendLine($"  详情提示：{zoom.Error}");
        }

        // 5. Labmen 团队进度
        var teamsToShow = args.IncludeAllTeams || args.TeamFilter is not null
            ? ov.Teams
            : SelectVisibleTeams(ov.Teams);
        var omittedCount = args.IncludeAllTeams || args.TeamFilter is not null ? 0 : Math.Max(0, ov.Teams.Count - teamsToShow.Count);
        sb.AppendLine();
        sb.AppendLine($"团队 (Labmen {teamsToShow.Count}{(omittedCount > 0 ? $"/{ov.Teams.Count}，其余 {omittedCount} 个已结束可用 --all 查看" : "")}):");
        if (teamsToShow.Count == 0)
        {
            sb.AppendLine("  (无匹配团队)");
        }
        else
        {
            foreach (var team in teamsToShow)
            {
                var tok = FormatTeamTokens(team.Tokens, team.UnknownTokenMessages);
                var teamBudget = team.TokenBudget is { } tb ? $"/{FormatTokens(tb)}" : "";
                var flags = new List<string>();
                if (team.PendingActions > 0) flags.Add($"待人工:{team.PendingActions}");
                if (team.Failures > 0) flags.Add($"失败:{team.Failures}");
                if (team.Conflicts > 0) flags.Add($"冲突:{team.Conflicts}");
                var flagText = flags.Count == 0 ? "" : "  [" + string.Join(" ", flags) + "]";
                sb.AppendLine($"  {Pad(Short(team.Id), 8)}  {Pad(team.StateLabel, 10)}  {Pad($"{team.ActiveSlots}/{team.TotalMembers} 活跃", 10)}  {Pad(tok + teamBudget, 10)}  {Pad(FormatDuration(TimeSpan.FromSeconds(team.WallSeconds)), 7)}  {SingleLine(team.Goal, 40)}{flagText}");

                var showMembers = args.TeamFilter is not null || team.ActiveSlots > 0 || team.PendingActions > 0 || team.Failures > 0 || team.Conflicts > 0;
                if (showMembers)
                {
                    var orderedMembers = team.Members
                        .OrderByDescending(m => m.State is "running" or "failed" or "error" or "waiting")
                        .ThenBy(m => m.IsRoot ? 0 : 1)
                        .Take(args.TeamFilter is not null ? team.Members.Count : 8)
                        .ToArray();
                    foreach (var m in orderedMembers)
                    {
                        var origin = m.ActiveTurnOrigin == "human" ? " [人聊]" : m.HumanIntervened ? " [人介入]" : "";
                        var model = string.IsNullOrWhiteSpace(m.Model) ? "-" : m.Model + (string.IsNullOrWhiteSpace(m.Effort) ? "" : $"/{m.Effort}");
                        var waitNote = string.IsNullOrWhiteSpace(m.WaitingFor) ? "" : $" wait:{Short(m.WaitingFor)}";
                        sb.AppendLine($"    ├─ {Pad(Truncate(m.Name, 16), 16)} ({Short(m.Id)})  {Pad(m.ActivityLabel, 12)}  {Pad(Truncate(model, 24), 24)}  {FormatTeamTokens(m.Tokens, m.UnknownTokenMessages),6}{waitNote}{origin}");
                    }
                    if (args.TeamFilter is null && team.Members.Count > orderedMembers.Length)
                        sb.AppendLine($"    └─ … 还有 {team.Members.Count - orderedMembers.Length} 名成员（用 `fufucode top --team {Short(team.Id)}` 展开）");
                }
            }
        }

        // 6. 跨会话待批与问答
        var totalPending = ov.Pending.Approvals.Count + ov.Pending.Dialogs.Count;
        if (totalPending > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"待人工处理 ({totalPending}):");
            foreach (var a in ov.Pending.Approvals)
                sb.AppendLine($"  [审批] {Short(a.SessionId)}  {a.Approval.ApprovalId}  {a.Approval.ToolName}  {SingleLine(a.Approval.Summary ?? a.Approval.ArgsJson, 56)}");
            foreach (var d in ov.Pending.Dialogs)
                sb.AppendLine($"  [问答] {Short(d.SessionId)}  {d.Dialog.DialogId}  {d.Dialog.Method}  {SingleLine(d.Dialog.Payload.GetRawText(), 56)}");
        }

        // 7. 总控快捷动作提示
        var hints = new List<string>();
        if (totalPending > 0) hints.Add("fufucode approve list");
        var failedTeam = ov.Teams.FirstOrDefault(t => t.Failures > 0 || t.PendingActions > 0);
        if (failedTeam is not null) hints.Add($"fufucode team status {failedTeam.Id}");
        if (!watch && ov.Sessions.Count > 0 && sessionFilter is null) hints.Add($"fufucode top -w");
        if (hints.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("快捷命令：" + string.Join("  |  ", hints));
        }

        return sb.ToString();
    }

    private static IReadOnlyList<HostTeamOverview> SelectVisibleTeams(IReadOnlyList<HostTeamOverview> teams)
    {
        var active = teams.Where(t => t.ActiveSlots > 0 || t.PendingActions > 0 || t.Failures > 0 || t.Conflicts > 0 ||
            t.Members.Any(m => m.State is "waiting" or "suspended")).ToList();
        var rest = teams.Except(active).Take(Math.Max(0, DefaultRecentIdleTeams - active.Count)).ToList();
        return active.Concat(rest).ToList();
    }

    private static string FormatClientSummary(IReadOnlyList<HostClientPresence> clients)
    {
        if (clients.Count == 0) return "无其他直连端";
        return string.Join(" ", clients
            .GroupBy(c => NormalizeClientLabel(c.Client), StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Count() == 1 ? g.Key : $"{g.Key}×{g.Count()}"));
    }

    private static string NormalizeClientLabel(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "unknown";
        var trimmed = raw.Trim();
        // RemoteSessionOptions.ClientName 形态为 "<kind>:<pid>" 或 "<kind>:<pid>:<clientId>"；汇总与过滤按 kind 聚合。
        var colon = trimmed.IndexOf(':');
        return colon > 0 ? trimmed[..colon] : trimmed;
    }

    private static string FormatSessionState(HostLiveSessionOverview s)
    {
        if (s.PendingApprovals > 0 || s.PendingDialogs > 0) return "待人工";
        if (!string.IsNullOrWhiteSpace(s.Phase)) return s.Phase;
        return s.Activity switch
        {
            SessionActivity.Running => "运行中",
            SessionActivity.Retrying => "重试中",
            SessionActivity.Compacting => "压缩中",
            SessionActivity.Cancelling => "停止中",
            _ when s.Busy => "忙",
            _ => s.LastOutcome switch
            {
                SessionOutcome.Failed => "上次失败",
                SessionOutcome.Truncated => "已截断",
                SessionOutcome.Interrupted => "已中断",
                _ => "空闲",
            },
        };
    }

    private static string FormatContext(long? tokens, long? window)
    {
        if (tokens is null && window is null) return "-";
        if (tokens is { } t && window is { } w && w > 0)
            return $"{FormatTokens(t)}/{Math.Round(t * 100.0 / w):0}%";
        return tokens is { } only ? FormatTokens(only) : $"-/{FormatTokens(window!.Value)}";
    }

    private static string FormatTeamTokens(long known, int missing) =>
        missing == 0 ? FormatTokens(known) : known == 0 ? "?" : $"≥{FormatTokens(known)}";

    private static string FormatTokens(long value) => value switch
    {
        >= 1_000_000_000 => $"{value / 1_000_000_000.0:0.##}B",
        >= 1_000_000 => $"{value / 1_000_000.0:0.##}M",
        >= 1_000 => $"{value / 1_000.0:0.#}K",
        _ => value.ToString(CultureInfo.InvariantCulture),
    };

    private static string FormatDuration(TimeSpan span)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d{span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h{span.Minutes:00}m";
        if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes}m{span.Seconds:00}s";
        return $"{span.TotalSeconds:0}s";
    }

    private static string Short(string id) => id.Length <= 8 ? id : id[..8];

    private static string FolderName(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "-";
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }

    private static string SingleLine(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
        return Truncate(flat, maxLen);
    }

    private static string Truncate(string text, int maxLen) =>
        text.Length <= maxLen ? text : maxLen <= 1 ? "…" : text[..(maxLen - 1)] + "…";

    private static string Pad(string text, int displayWidth)
    {
        var width = 0;
        foreach (var ch in text)
        {
            var c = (int)ch;
            width += c >= 0x1100 && (
                (c <= 0x115F) || (c is >= 0x2E80 and <= 0xA4CF) ||
                (c is >= 0xAC00 and <= 0xD7A3) || (c is >= 0xF900 and <= 0xFAFF) ||
                (c is >= 0xFE10 and <= 0xFE6F) || (c is >= 0xFF00 and <= 0xFF60) ||
                (c is >= 0xFFE0 and <= 0xFFE6)) ? 2 : 1;
        }
        return width >= displayWidth ? text : text + new string(' ', displayWidth - width);
    }
}
