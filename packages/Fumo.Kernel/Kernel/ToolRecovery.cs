using Fumo.Kernel.Inference;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace Fumo.Kernel;

/// <summary>工具在可恢复中断点上向模型暴露的一条强类型重启路径（对标 Common Lisp Restart，采用 JSON Schema 约束参数）。</summary>
public sealed record RecoveryOption(
    string Name,
    string Description,
    string? ArgumentsJsonSchema = null);

/// <summary>工具执行中途挂起现场时暴露给模型的可移植快照与可选恢复路径；不泄露活 CLR 对象引用。</summary>
public sealed record ToolRecoveryPoint(
    string RecoveryId,
    string FaultSummary,
    IReadOnlyList<RecoveryOption> Options,
    JsonElement? Snapshot = null)
{
    public string FormatForModel()
    {
        var sb = new StringBuilder(512);
        sb.AppendLine($"[工具在活现场挂起等待恢复 | recovery_id={RecoveryId}]");
        sb.AppendLine($"故障现场：{FaultSummary}");
        if (Snapshot is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } snap)
            sb.AppendLine($"现场快照：{snap.GetRawText()}");
        sb.AppendLine("可选恢复重启路径（可先调用只读工具核查环境，再调用 kernel(action=\"resume_recovery\", id=\"" + RecoveryId + "\", option=\"...\", value=...) 原地续跑，或传 abort=true 中止）：");
        foreach (var opt in Options)
        {
            sb.Append("- `").Append(opt.Name).Append("`：").Append(opt.Description);
            if (!string.IsNullOrWhiteSpace(opt.ArgumentsJsonSchema))
                sb.Append(" | 参数 Schema: ").Append(opt.ArgumentsJsonSchema);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>模型（或取消/回合结束清算）回传给挂起协程的恢复决策。</summary>
public sealed record RecoveryDecision(
    string OptionName,
    string? ArgumentsJson = null,
    bool Abort = false);

/// <summary>工具内部请求原地冻结异步状态机并等待模型选择恢复路径的通道。</summary>
public interface IToolRecoveryChannel
{
    ValueTask<RecoveryDecision> YieldAsync(ToolRecoveryPoint point, CancellationToken cancellationToken = default);
}

/// <summary>当前工具调用的异步局部恢复通道入口（与 <see cref="InvocationDeadline.Active"/> 同构）。</summary>
public static class ToolRecovery
{
    internal static readonly AsyncLocal<IToolRecoveryChannel?> ActiveChannel = new();

    public static IToolRecoveryChannel? Current => ActiveChannel.Value;

    public static ValueTask<RecoveryDecision> YieldAsync(
        ToolRecoveryPoint point,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(point);
        var channel = ActiveChannel.Value
            ?? throw new InvalidOperationException("当前工具未在支持协程恢复（Recoverable）的调度上下文中运行。");
        return channel.YieldAsync(point, cancellationToken);
    }
}

/// <summary>单个工具调用与调度器之间的协程冻结/唤醒桥接器（支持同一工具连续多次原地挂起）。</summary>
internal sealed class ToolRecoveryBridge(int maxYields) : IToolRecoveryChannel
{
    internal sealed record PendingYield(
        ToolRecoveryPoint Point,
        TaskCompletionSource<RecoveryDecision> DecisionTcs);

    private readonly Lock _gate = new();
    private readonly int _maxYields = Math.Max(1, maxYields);
    private int _yieldCount;
    private TaskCompletionSource<PendingYield> _yieldSignal = NewSignal();

    internal Task<PendingYield> CurrentYieldTask { get { lock (_gate) return _yieldSignal.Task; } }

    internal Task<PendingYield> ArmNextYield()
    {
        lock (_gate)
        {
            _yieldSignal = NewSignal();
            return _yieldSignal.Task;
        }
    }

    public async ValueTask<RecoveryDecision> YieldAsync(
        ToolRecoveryPoint point,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(point);
        if (string.IsNullOrWhiteSpace(point.RecoveryId))
            throw new ArgumentException("RecoveryId 不能为空。", nameof(point));
        if (point.Options is null || point.Options.Count == 0)
            throw new ArgumentException("ToolRecoveryPoint 至少必须提供一个 RecoveryOption。", nameof(point));

        TaskCompletionSource<PendingYield> signal;
        var decisionTcs = new TaskCompletionSource<RecoveryDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_yieldCount >= _maxYields)
                return new RecoveryDecision(string.Empty, null, Abort: true);
            _yieldCount++;
            signal = _yieldSignal;
        }

        // 在挂起等待模型诊断期间暂停该工具的超时倒计时，避免模型查资料时把工具自身超时烧干。
        using var pauseDeadline = InvocationDeadline.Active?.Suspend();
        signal.TrySetResult(new PendingYield(point, decisionTcs));

        using var cancelReg = cancellationToken.Register(
            static state => ((TaskCompletionSource<RecoveryDecision>)state!).TrySetCanceled(),
            decisionTcs);
        return await decisionTcs.Task.ConfigureAwait(false);
    }

    private static TaskCompletionSource<PendingYield> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>
/// 回合级活协程恢复管理器：保存原地冻结在托管堆上的工具 <see cref="Task{PureToolResult}"/>，
/// 校验恢复选项与参数 Schema，阻止对挂起资源的并发写冲突（同时放行只读探查），并在回合退出时 100% 清算防泄漏。
/// </summary>
public sealed class ToolRecoveryManager
{
    internal sealed class ParkedRecovery(
        ToolRecoveryPoint point,
        PureToolCall originCall,
        Task<PureToolResult> liveTask,
        ToolRecoveryBridge bridge,
        TaskCompletionSource<RecoveryDecision> decisionTcs,
        IReadOnlyList<ResourceClaim> heldClaims,
        string? batchId,
        Action? cancelInvocation,
        bool originPlanSafe,
        bool externalEffects)
    {
        private int _claimed;
        public ToolRecoveryPoint Point { get; } = point;
        public PureToolCall OriginCall { get; } = originCall;
        public Task<PureToolResult> LiveTask { get; } = liveTask;
        public ToolRecoveryBridge Bridge { get; } = bridge;
        public TaskCompletionSource<RecoveryDecision> DecisionTcs { get; } = decisionTcs;
        public IReadOnlyList<ResourceClaim> HeldClaims { get; } = heldClaims;
        public string? BatchId { get; } = batchId;
        public Action? CancelInvocation { get; } = cancelInvocation;
        public bool OriginPlanSafe { get; } = originPlanSafe;
        public bool ExternalEffects { get; } = externalEffects;

        public bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;
        public void ReleaseClaim() => Interlocked.Exchange(ref _claimed, 0);
    }

    private readonly ConcurrentDictionary<string, ParkedRecovery> _parked = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ParkedRecovery> _resuming = new(StringComparer.Ordinal);

    public int ActiveCount => _parked.Count;

    public IReadOnlyList<ToolRecoveryPoint> ActivePoints() =>
        _parked.Values.Select(p => p.Point).OrderBy(p => p.RecoveryId, StringComparer.Ordinal).ToArray();

    internal ToolRecoveryPoint Park(
        ToolRecoveryPoint point,
        PureToolCall originCall,
        Task<PureToolResult> liveTask,
        ToolRecoveryBridge bridge,
        TaskCompletionSource<RecoveryDecision> decisionTcs,
        IReadOnlyList<ResourceClaim> heldClaims,
        string? batchId,
        Action? cancelInvocation = null,
        bool originPlanSafe = false,
        bool externalEffects = false)
    {
        var effective = point;
        var entry = new ParkedRecovery(effective, originCall, liveTask, bridge, decisionTcs, heldClaims, batchId, cancelInvocation, originPlanSafe, externalEffects);
        if (_parked.TryAdd(effective.RecoveryId, entry))
            return effective;

        // 同批并发调用若产出相同 recovery_id，自动附加 call.Id 消歧而非打爆整批。
        var disambiguatedId = $"{point.RecoveryId}:{originCall.Id}";
        effective = point with { RecoveryId = disambiguatedId };
        entry = new ParkedRecovery(effective, originCall, liveTask, bridge, decisionTcs, heldClaims, batchId, cancelInvocation, originPlanSafe, externalEffects);
        if (_parked.TryAdd(effective.RecoveryId, entry))
            return effective;

        effective = point with { RecoveryId = $"{point.RecoveryId}:{Guid.NewGuid().ToString("N")[..8]}" };
        entry = new ParkedRecovery(effective, originCall, liveTask, bridge, decisionTcs, heldClaims, batchId, cancelInvocation, originPlanSafe, externalEffects);
        if (!_parked.TryAdd(effective.RecoveryId, entry))
            throw new InvalidOperationException($"已存在相同 recovery_id '{effective.RecoveryId}' 的挂起现场。");
        return effective;
    }

    /// <summary>判断 kernel(resume_recovery) 调用在 Plan 模式下是否放行（abort=true 或原工具自身 PlanSafe）。</summary>
    public bool IsPlanSafeResumeCall(PureToolCall call)
    {
        if (!TryParseResumeCall(call, out var recoveryId, out var abort)) return false;
        if (abort) return true;
        return !string.IsNullOrEmpty(recoveryId) && _parked.TryGetValue(recoveryId, out var parked) && parked.OriginPlanSafe;
    }

    /// <summary>判断 kernel(resume_recovery) 是否唤醒当前回合已获准派发的挂起现场（免重复审批弹窗）。</summary>
    public bool IsAuthorizedResumeCall(PureToolCall call)
    {
        if (!TryParseResumeCall(call, out var recoveryId, out var abort)) return false;
        if (abort) return true;
        return !string.IsNullOrEmpty(recoveryId) && _parked.ContainsKey(recoveryId);
    }

    private static bool TryParseResumeCall(PureToolCall call, out string? recoveryId, out bool abort)
    {
        recoveryId = null;
        abort = false;
        if (!string.Equals(call.Name, CapabilityNames.Kernel, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("action", out var act) || act.ValueKind != JsonValueKind.String ||
                !string.Equals(act.GetString()?.Trim(), "resume_recovery", StringComparison.OrdinalIgnoreCase))
                return false;
            abort = root.TryGetProperty("abort", out var abortElem) && abortElem.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String)
                recoveryId = idElem.GetString()?.Trim();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 防死锁冲突检查：挂起恢复期间放行对同一资源的只读探查（便于模型查文件/搜日志后再决策），
    /// 同时拦截会篡改任何挂起工具（含挂起读工具与写工具）所持有资源的写/独占/屏障操作。
    /// </summary>
    public bool HasWriteConflict(IReadOnlyList<ResourceClaim> incoming, IToolScheduler scheduler, out string? conflictRecoveryId)
    {
        conflictRecoveryId = null;
        if (_parked.IsEmpty) return false;
        foreach (var claim in incoming)
        {
            if (claim.Access == ResourceAccess.Read) continue;
            // kernel(action="resume_recovery") 使用 session 独占锁，绝不能被文件写锁反锁死
            if (string.Equals(claim.Key, "session", StringComparison.Ordinal)) continue;
            foreach (var parked in _parked.Values)
            {
                foreach (var held in parked.HeldClaims)
                {
                    if (scheduler.Conflicts(held, claim))
                    {
                        conflictRecoveryId = parked.Point.RecoveryId;
                        return true;
                    }
                }
            }
        }
        return false;
    }

    /// <summary>校验模型提交的恢复选项与参数，唤醒冻结的 C# 异步状态机并等待其跑完或进入下一个恢复点。</summary>
    public async Task<PureToolResult> ResumeAsync(
        string resumeCallId,
        string recoveryId,
        string? optionName,
        string? argumentsJson,
        bool abort,
        Action<KernelEvent>? recordEvent = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(recoveryId))
            return new PureToolResult(resumeCallId, false, "resume_recovery 需要非空参数 'id'（recovery_id）。");
        if (!_parked.TryGetValue(recoveryId, out var parked))
            return new PureToolResult(resumeCallId, false, $"未找到活跃的挂起恢复点 '{recoveryId}'（可能已恢复、中止或回合已结束）。");

        if (!parked.TryClaim())
            return new PureToolResult(resumeCallId, false, $"恢复点 '{recoveryId}' 正在被另一条调用恢复中。");

        string resolvedOption = string.Empty;
        string? normalizedArgs = argumentsJson;
        if (!abort)
        {
            if (string.IsNullOrWhiteSpace(optionName))
            {
                parked.ReleaseClaim();
                return new PureToolResult(resumeCallId, false,
                    $"恢复点 '{recoveryId}' 需要指定 'option'（可选：{string.Join(", ", parked.Point.Options.Select(o => o.Name))}），或传 abort=true 中止。");
            }
            var matched = parked.Point.Options.FirstOrDefault(o =>
                string.Equals(o.Name, optionName.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                parked.ReleaseClaim();
                return new PureToolResult(resumeCallId, false,
                    $"恢复点 '{recoveryId}' 不存在选项 '{optionName}'（可选：{string.Join(", ", parked.Point.Options.Select(o => o.Name))}）。");
            }
            resolvedOption = matched.Name;

            if (!string.IsNullOrWhiteSpace(matched.ArgumentsJsonSchema))
            {
                try
                {
                    using var schemaDoc = JsonDocument.Parse(matched.ArgumentsJsonSchema);
                    var raw = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
                    if (!StatelessInferenceRunner.TryValidateJsonAgainstSchema(raw, schemaDoc.RootElement, out var validJson, out var validationError))
                    {
                        parked.ReleaseClaim();
                        return new PureToolResult(resumeCallId, false,
                            $"恢复选项 '{matched.Name}' 参数未通过 Schema 校验（现场仍保持冻结，请修正后重试）：{validationError}");
                    }
                    normalizedArgs = validJson;
                }
                catch (JsonException ex)
                {
                    parked.ReleaseClaim();
                    return new PureToolResult(resumeCallId, false, $"恢复选项 Schema 非法：{ex.Message}");
                }
            }
        }

        // 参数合法，从挂起表移入在途恢复跟踪表（防取消时孤儿泄漏），武装下一次连续挂起信号后唤醒原堆上 async 状态机。
        _parked.TryRemove(recoveryId, out _);
        var resumeKey = $"{recoveryId}:{Guid.NewGuid().ToString("N")[..8]}";
        _resuming[resumeKey] = parked;
        var nextYieldTask = parked.Bridge.ArmNextYield();
        parked.DecisionTcs.TrySetResult(new RecoveryDecision(resolvedOption, normalizedArgs, abort));

        Task winner;
        try
        {
            winner = await Task.WhenAny(parked.LiveTask, nextYieldTask).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消时立刻触发原工具调用的 CancellationTokenSource，并留在 _resuming 交由回合 finally 的 AbortAllAsync 排空释租。
            parked.CancelInvocation?.Invoke();
            if (parked.LiveTask.IsCompleted) _resuming.TryRemove(resumeKey, out _);
            throw;
        }

        if (ReferenceEquals(winner, nextYieldTask) && !parked.LiveTask.IsCompleted)
        {
            _resuming.TryRemove(resumeKey, out _);
            var next = await nextYieldTask.ConfigureAwait(false);
            var effectiveNext = Park(next.Point, parked.OriginCall, parked.LiveTask, parked.Bridge, next.DecisionTcs,
                parked.HeldClaims, parked.BatchId, parked.CancelInvocation, parked.OriginPlanSafe, parked.ExternalEffects);
            var suspension = new ToolSuspension(effectiveNext.RecoveryId, Blocking: false) { Recovery = effectiveNext };
            recordEvent?.Invoke(new("recovery-yielded", Call: parked.OriginCall, Detail: effectiveNext.RecoveryId,
                ExternalEffects: parked.ExternalEffects) { BatchId = parked.BatchId });
            return new PureToolResult(resumeCallId, true, suspension.Placeholder) { Suspension = suspension };
        }

        PureToolResult finalResult;
        try
        {
            finalResult = await parked.LiveTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            finalResult = new PureToolResult(parked.OriginCall.Id, false, "恢复后的工具执行已取消。") { Cancelled = true };
        }
        catch (Exception ex)
        {
            finalResult = new PureToolResult(parked.OriginCall.Id, false, $"恢复后的工具执行异常：{ex.Message}");
        }
        finally
        {
            _resuming.TryRemove(resumeKey, out _);
        }

        recordEvent?.Invoke(new("recovery-resumed", Call: parked.OriginCall, Result: finalResult,
            Detail: abort ? $"abort:{recoveryId}" : $"{resolvedOption}:{recoveryId}",
            ExternalEffects: parked.ExternalEffects)
        { BatchId = parked.BatchId });
        return finalResult with { Id = resumeCallId };
    }

    /// <summary>回合结束或取消时自动清算全部残留挂起与在途恢复协程；先合作式通知 Abort，超时再联动取消 CTS 确保 100% 释租。</summary>
    public async Task AbortAllAsync(Action<KernelEvent>? recordEvent = null)
    {
        if (_parked.IsEmpty && _resuming.IsEmpty) return;

        var parkedEntries = _parked.Values.ToArray();
        _parked.Clear();
        var resumingEntries = _resuming.Values.ToArray();
        _resuming.Clear();

        var gracefulTargets = new List<ParkedRecovery>(parkedEntries.Length);
        var forcedTargets = new List<ParkedRecovery>(resumingEntries.Length);

        foreach (var entry in parkedEntries)
        {
            entry.DecisionTcs.TrySetResult(new RecoveryDecision(string.Empty, null, Abort: true));
            recordEvent?.Invoke(new("recovery-resumed", Call: entry.OriginCall,
                Detail: $"aborted-on-turn-end:{entry.Point.RecoveryId}",
                ExternalEffects: entry.ExternalEffects)
            { BatchId = entry.BatchId });
            gracefulTargets.Add(entry);
        }

        foreach (var entry in resumingEntries)
        {
            entry.CancelInvocation?.Invoke();
            recordEvent?.Invoke(new("recovery-resumed", Call: entry.OriginCall,
                Detail: $"canceled-during-resume:{entry.Point.RecoveryId}",
                ExternalEffects: entry.ExternalEffects)
            { BatchId = entry.BatchId });
            forcedTargets.Add(entry);
        }

        if (gracefulTargets.Count > 0)
        {
            var gracefulDrain = Task.WhenAll(gracefulTargets.Select(e => DrainSafelyAsync(e.LiveTask)));
            try { await gracefulDrain.WaitAsync(TimeSpan.FromMilliseconds(1500)).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                // 工具无视 Abort=true 或在后续步骤卡死：升级触发原调用 CTS 强制取消释放锁与容量池。
                foreach (var entry in gracefulTargets)
                {
                    if (!entry.LiveTask.IsCompleted)
                    {
                        entry.CancelInvocation?.Invoke();
                        forcedTargets.Add(entry);
                    }
                }
            }
        }

        if (forcedTargets.Count > 0)
        {
            var remaining = forcedTargets.Where(e => !e.LiveTask.IsCompleted).Select(e => DrainSafelyAsync(e.LiveTask)).ToArray();
            if (remaining.Length > 0)
            {
                try { await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromMilliseconds(3500)).ConfigureAwait(false); }
                catch (TimeoutException) { }
            }
        }
    }

    private static async Task DrainSafelyAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { }
    }
}
