using System.Text.Json;
using Fumo.Kernel;
using Starry.Store;

namespace Fumo;

public sealed partial class WorkspaceTimeline
{
    private PureCSharpAgentEngine? _engine;
    private WorkspaceService? _workspaces;
    private string? _sessionId;

    // A normal chat continues to operate on the user's directory until it explicitly branches.
    // The lock name lives next to the store. The declared root remains a stable logical coordinate.
    private static string SessionRoot(ProjectStore project, string id) =>
        Path.Combine(project.Store.Root, "session-" + WorkspaceFiles.Hash(id));

    public static Func<WorkspaceBranch.Lease> CreateSessionRef(ProjectStore project, string sessionId,
        string generation, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var root = SessionRoot(project, sessionId);
        using var lease = WorkspaceBranch.LogicalLease.Open(project, root, "session", new(generation), ct, project.ProjectRoot);
        return () => WorkspaceBranch.LogicalLease.Open(project, root, "session", null, default, project.ProjectRoot);
    }

    public static Func<WorkspaceBranch.Lease>? ResolveSessionRef(ProjectStore project, string sessionId)
    {
        var root = SessionRoot(project, sessionId);
        if (!project.Store.TryHead(WorkspaceBranch.LogicalLease.Name(root, "session"), out _)) return null;
        return () => WorkspaceBranch.LogicalLease.Open(project, root, "session", null, default, project.ProjectRoot);
    }

    public void BindTrajectory(PureCSharpAgentEngine engine, WorkspaceService workspaces, string sessionId)
    {
        if (!ReferenceEquals(engine.Events, _log) || !ReferenceEquals(engine.Workspace, this))
            throw new InvalidOperationException("轨迹必须绑定当前工作区和事件日志。");
        _engine = engine;
        _workspaces = workspaces;
        _sessionId = sessionId;
    }

    private Func<WorkspaceBranch.Lease> LogicalSession(string current, CancellationToken ct)
    {
        if (History.LogicalLeaseFactory is { } bound) return bound;
        if (_workspaces is null || _sessionId is null || !WorkspaceFiles.Comparer.Equals(History.Root, History.Project.ProjectRoot))
            throw new InvalidOperationException("没有可切换的本地项目状态。");
        var factory = CreateSessionRef(History.Project, _sessionId, current, ct);
        _history = new RefsCheckpointHistory(factory, _workspaces);
        return factory;
    }

    private async Task<PureToolResult> SwitchWorkspaceAsync(PureToolCall call, JsonElement args, CancellationToken ct)
    {
        if (_engine?.Host?.SwitchPrimaryWorkspace is not { } switcher)
            return new(call.Id, false, "当前宿主未启用主工作区热切换能力。");
        string? path;
        try { path = OptionalText(args, "path"); }
        catch (ArgumentException ex) { return new(call.Id, false, ex.Message); }
        if (string.IsNullOrWhiteSpace(path))
            return new(call.Id, false, "switch 需要非空字符串参数 path（目标目录路径或已绑定的附加目录别名）。");
        var keepOld = false;
        if (args.TryGetProperty("keep_old", out var keepElem) && keepElem.ValueKind != JsonValueKind.Null)
        {
            if (keepElem.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return new(call.Id, false, "keep_old 必须是布尔值。");
            keepOld = keepElem.GetBoolean();
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_history?.ForegroundActive == true)
                return new(call.Id, false, "前台命令仍在执行，暂时不能切换主工作区。");
            var outcome = await switcher(new WorkspaceSwitchRequest(path, keepOld, HumanApproved: false), ct).ConfigureAwait(false);
            if (!outcome.Success)
                return new(call.Id, false, outcome.Message);
            if (outcome.PendingHandoff && !string.IsNullOrWhiteSpace(outcome.NewWorkspace))
                _engine.RequestWorkspaceSwitchHandoff(new WorkspaceSwitchHandoff(outcome.NewWorkspace, keepOld, outcome.PreviousWorkspace));
            return new(call.Id, true, outcome.Message);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or InvalidDataException
            or UnauthorizedAccessException or NotSupportedException or KeyNotFoundException or DirectoryNotFoundException)
        {
            return new(call.Id, false, ex.Message);
        }
        finally { _writes.Release(); }
    }

    private async Task<PureToolResult> ExploreAsync(PureToolCall call, string action, JsonElement args, CancellationToken ct)
    {
        if (!IsAvailable || _engine is null) return new(call.Id, false, UnavailableReason ?? "工作区未绑定原生轨迹。");
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (History.ForegroundActive)
                return new(call.Id, false, "前台命令仍在执行，暂时不能切换状态。");
            return action == "rewind" ? await RewindAsync(call, args, ct).ConfigureAwait(false)
                : await TryAsync(call, args, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or InvalidDataException
            or UnauthorizedAccessException or NotSupportedException or KeyNotFoundException or JsonException)
        {
            return new(call.Id, false, ex.Message);
        }
        finally { _writes.Release(); }
    }

    private static string? OptionalText(JsonElement args, string key)
    {
        if (!args.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"{key} 必须是字符串。");
        return value.GetString()?.Trim() is { Length: > 0 } text ? text : null;
    }

    private async Task<PureToolResult> RewindAsync(PureToolCall call, JsonElement args, CancellationToken ct)
    {
        if (!args.TryGetProperty("sequence", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out var sequence) || sequence < 1 || OptionalText(args, "reason") is not { } reason)
            return new(call.Id, false, "rewind 需要正整数 sequence 和非空 reason。");
        var events = _log.Read();
        var activeEvents = KernelEventLog.ActiveTrajectory(events);
        var target = CurrentWorkspaceEvents(activeEvents).FirstOrDefault(e => e.Sequence == sequence);
        if (target?.Checkpoint is not { } checkpoint)
        {
            var inOtherWorkspace = activeEvents.Any(e => e.Sequence == sequence && !string.IsNullOrWhiteSpace(e.Checkpoint));
            return new(call.Id, false, inOtherWorkspace
                ? $"事件 #{sequence} 的检查点属于其他工作区，请先切回该工作区后再 rewind。"
                : "该序号没有有效的本会话检查点或已放弃。");
        }
        var state = History.Project.Store.GetStateId(new(checkpoint), ct);
        var effects = KernelEventLog.ExternalEffectsAfter(events, sequence);
        var cut = new WorkspaceRewind(sequence, state.Value, reason, effects);
        var current = await History.CheckpointAsync(ct).ConfigureAwait(false);
        var open = LogicalSession(current, ct);
        using var lease = open();
        if (lease.Current != current) return new(call.Id, false, "回退期间工作区发生变化，请重新核对。");
        History.PinReference("rewind-" + (_log.Count + 1), current);
        lease.SetCurrent(checkpoint, ct);
        try { _engine!.RollbackGeneration(cut, checkpoint, call); }
        catch { lease.SetCurrent(current, CancellationToken.None); throw; }
        return new(call.Id, true, $"已回退至事件 #{sequence}，StateId {state.Value}。放弃原因：{reason}。" +
            "原始日志与计费保留。不可撤销的外部副作用（ExternalEffects）：" +
            (effects.Length == 0 ? "无。" : "\n" + string.Join('\n', effects))) { StateAfter = checkpoint };
    }

    private async Task<PureToolResult> TryAsync(PureToolCall call, JsonElement args, CancellationToken ct)
    {
        var host = _engine!.Host;
        if (host?.TryWorkspace is not { } run) return new(call.Id, false, "宿主未提供受管的探索调度器。");
        var id = OptionalText(args, "id");
        var winner = OptionalText(args, "winner");
        string[] tasks = [];
        if (args.TryGetProperty("tasks", out var paths) && paths.ValueKind != JsonValueKind.Null)
        {
            if (paths.ValueKind != JsonValueKind.Array) return new(call.Id, false, "tasks 必须是任务说明数组。");
            tasks = paths.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String &&
                item.GetString()?.Trim() is { Length: > 0 } prompt ? prompt : throw new ArgumentException("每条任务说明均须为非空字符串。"))
                .ToArray();
        }
        long? tokens = null;
        if (args.TryGetProperty("tokens", out var cap) && cap.ValueKind != JsonValueKind.Null)
        {
            if (cap.ValueKind != JsonValueKind.Number || !cap.TryGetInt64(out var limit) || limit < 1)
                return new(call.Id, false, "tokens 必须是正整数。");
            tokens = limit;
        }
        if (id is null ? tasks.Length == 0 || winner != null : tasks.Length != 0 || tokens != null)
            return new(call.Id, false, "请传 tasks 开始探索，或传已有批次 id 查看结果、加 winner 选定一个候选。");
        if (id == null && host.Budget.Tokens is { } ceiling) tokens = Math.Min(tokens ?? ceiling, ceiling);
        var generation = await History.CheckpointAsync(ct).ConfigureAwait(false);
        var state = History.Project.Store.GetStateId(new(generation), ct);
        var point = _log.Append(new("try-point", Detail: id) { Checkpoint = generation });
        var result = await run(new(point.Sequence, generation, state.Value, tasks, tokens, id, winner), ct).ConfigureAwait(false);
        if (result.Candidate is not { } candidate)
        {
            _log.Append(new(id == null ? "try" : "try-status", Detail: result.BatchId) { Refs = [point.Sequence] });
            return new(call.Id, true, result.Summary) { StateAfter = generation };
        }
        if (id != result.BatchId || winner is null) throw new InvalidDataException("宿主返回了未选定的候选。");
        // The owner may have continued working while the trials ran. Never overwrite concurrent edits.
        var latest = await History.CheckpointAsync(ct).ConfigureAwait(false);
        using var lease = LogicalSession(latest, ct)();
        var prior = lease.Current;
        var merged = lease.Project.Store.Compose(new(prior), [new(candidate)], ct);
        if (merged.Head is not { } head || merged.Status != ComposeStatus.Composed)
            return new(call.Id, false, $"候选 {candidate} 合成失败（{merged.Status}）：" + string.Join(", ", merged.Conflicts.Select(c => c.Path)));
        var adopted = new PureToolResult(call.Id, true, result.Summary + $"\n已保留候选 {candidate}，当前检查点 {head.Value}。")
            { StateAfter = head.Value, Observed = result.Observed };
        lease.SetCurrent(head.Value, ct);
        try { _log.Append(new("try-selected", Result: adopted, Detail: result.BatchId) { Checkpoint = head.Value, Refs = [point.Sequence] }); }
        catch { lease.SetCurrent(prior, CancellationToken.None); throw; }
        return adopted;
    }
}
