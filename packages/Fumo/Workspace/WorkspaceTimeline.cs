using Fumo.Coding;
using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Text.Json;

namespace Fumo;

/// <summary>在真正派发与返回之间拍照，包括命令写盘后失败或被取消的情况；工作区不支持检查点时诚实降级。</summary>
public sealed class WorkspaceTimeline : IWorkspaceTimeline
{
    private static readonly TimeSpan UnavailableCacheTtl = TimeSpan.FromMinutes(3);
    private static readonly ConcurrentDictionary<string, (string Reason, DateTimeOffset ExpiresUtc, long RootWriteTicksUtc)> UnavailableCache = new(PlatformFs.PathComparer);
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> BaselineProbeGates = new(PlatformFs.PathComparer);

    private readonly IWorkspaceHistory? _history;
    private readonly ShadowGitHistory? _shadow;
    private readonly KernelEventLog _log;
    private readonly bool _perRound;
    private readonly Action<string>? _onRound;
    private readonly SemaphoreSlim _writes = new(1);
    private readonly string? _workspaceRoot;
    private readonly string? _unavailableCacheKey;
    private string? _unavailableReason;
    private int _unavailableLogged;

    internal static void ClearUnavailableCache() => UnavailableCache.Clear();

    public WorkspaceTimeline(ShadowGitHistory history, KernelEventLog log, bool perRound = false, Action<string>? onRound = null)
        : this(history ?? throw new ArgumentNullException(nameof(history)), history, log, perRound, onRound,
            ShadowGitHistory.BackendName, unavailableReason: null) { }

    /// <summary>
    /// 任意检查点后端的时间线。<paramref name="shadow"/> 只在影子 Git 可用时非空，供分叉等 Git 专属能力使用；
    /// refs / dual 模式通过 <see cref="CheckpointHistory"/> 拍照、还原与 diff。
    /// 用工厂而不是重载构造函数，避免 <c>new WorkspaceTimeline(new(root, data), log)</c> 的 target-typed new 产生歧义。
    /// </summary>
    public static WorkspaceTimeline ForBackend(IWorkspaceHistory history, ShadowGitHistory? shadow, KernelEventLog log,
        bool perRound = false, Action<string>? onRound = null, string backend = ShadowGitHistory.BackendName) =>
        new(history ?? throw new ArgumentNullException(nameof(history)), shadow, log, perRound, onRound, backend,
            unavailableReason: null);

    private WorkspaceTimeline(IWorkspaceHistory? history, ShadowGitHistory? shadow, KernelEventLog log,
        bool perRound, Action<string>? onRound, string backend, string? unavailableReason)
    {
        _history = history;
        _shadow = shadow;
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _perRound = perRound;
        _onRound = onRound;
        Backend = backend;
        _unavailableReason = unavailableReason;
        _workspaceRoot = ResolveHistoryRoot(history, shadow);
        _unavailableCacheKey = _workspaceRoot is null ? null : $"{backend}|{_workspaceRoot}";
    }

    private static string? ResolveHistoryRoot(IWorkspaceHistory? history, ShadowGitHistory? shadow)
    {
        var raw = history switch
        {
            RefsCheckpointHistory r => r.Root,
            ShadowGitHistory s => s.Root,
            DualCheckpointHistory d => d.PrimaryRoot,
            _ => shadow?.Root
        };
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try { return Path.GetFullPath(raw); }
        catch { return null; }
    }

    private static long TryGetRootWriteTicks(string? root)
    {
        if (string.IsNullOrWhiteSpace(root)) return 0;
        try { return Directory.Exists(root) ? Directory.GetLastWriteTimeUtc(root).Ticks : 0; }
        catch { return 0; }
    }

    private bool TryGetCachedUnavailable(out string reason)
    {
        reason = string.Empty;
        if (_unavailableCacheKey is null || !UnavailableCache.TryGetValue(_unavailableCacheKey, out var cached))
            return false;
        if (DateTimeOffset.UtcNow >= cached.ExpiresUtc)
        {
            UnavailableCache.TryRemove(_unavailableCacheKey, out _);
            return false;
        }
        var currentTicks = TryGetRootWriteTicks(_workspaceRoot);
        if (cached.RootWriteTicksUtc != 0 && currentTicks != 0 && currentTicks != cached.RootWriteTicksUtc)
        {
            UnavailableCache.TryRemove(_unavailableCacheKey, out _);
            return false;
        }
        reason = cached.Reason;
        return true;
    }

    public static WorkspaceTimeline Unavailable(KernelEventLog log, string reason, bool perRound = false,
        Action<string>? onRound = null, string backend = ShadowGitHistory.BackendName) =>
        new(null, null, log, perRound, onRound, backend,
            string.IsNullOrWhiteSpace(reason) ? "当前工作区未启用检查点。" : reason);

    public const string ToolName = CapabilityNames.Workspace;
    public const string RecallToolName = CapabilityNames.Recall;

    public static PureToolDefinition WorkspaceDefinition { get; } = new(
        ToolName,
        "查看、对比或还原工作区检查点（默认 list）：list | diff | restore。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","diff","restore"],"description":"操作（默认 list）：list | diff | restore"},"from":{"type":"string","description":"[diff] 起始检查点 ID（省略取最早）"},"to":{"type":"string","description":"[diff] 结束检查点 ID（省略取最新）"},"id":{"type":"string","description":"[restore] 目标检查点 ID"}}}""");

    public static PureToolDefinition RecallDefinition { get; } = new(
        RecallToolName,
        "按事件序号区间（from..to）或最近条数（last）分页取回历史事件原始输出。",
        """{"type":"object","properties":{"from":{"type":"integer","description":"起始事件序号（1 起）"},"to":{"type":"integer","description":"结束事件序号（含）"},"last":{"type":"integer","description":"最近事件条数（省略 from/to 时使用，默认 20）"},"kind":{"type":["string","array"],"items":{"type":"string"},"description":"按事件类型筛选（如 result/message/checkpoint）"},"offset":{"type":"integer","description":"起始字符偏移，默认 0"},"limit":{"type":"integer","description":"单页字符数（1–32000，默认 16000）"}}}""");

    /// <summary><c>workspace(action="list"|"diff")</c>（含省略/空 action）只读；<c>restore</c> 或无效参数均视为变更。</summary>
    public static bool IsReadOnlyWorkspaceCall(PureToolCall call) =>
        TryParseWorkspaceAction(call, out var action) && action is "list" or "diff";

    /// <summary>是否为工作区还原动作（供观察守卫清空已读摘要）。</summary>
    public static bool IsRestoreCall(PureToolCall call) =>
        TryParseWorkspaceAction(call, out var action) && action == "restore";

    private static bool TryParseWorkspaceAction(PureToolCall call, out string action)
    {
        action = string.Empty;
        if (!string.Equals(call.Name, ToolName, StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            return ToolJsonArgs.TryGetNormalizedAction(doc.RootElement, "list", out action, out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public bool IsAvailable => _history is not null && Volatile.Read(ref _unavailableReason) is null;
    public string? UnavailableReason => Volatile.Read(ref _unavailableReason);
    /// <summary>本次会话生效的检查点后端（shadow-git / refs / dual），仅供诊断与事件记录。</summary>
    public string Backend { get; }
    /// <summary>当前检查点后端；影子 Git 专属能力请用 <see cref="TryGetHistory"/>。</summary>
    public IWorkspaceHistory? CheckpointHistory => _history;
    public ShadowGitHistory History => _shadow ?? throw new NotSupportedException(UnavailableReason ?? "当前工作区未启用影子检查点。");
    public ShadowGitHistory? TryGetHistory() => _shadow;

    private void MarkUnavailable(string reason)
    {
        var normalized = string.IsNullOrWhiteSpace(reason) ? "当前工作区未启用影子检查点。" : reason;
        Interlocked.CompareExchange(ref _unavailableReason, normalized, null);
        if (Interlocked.Exchange(ref _unavailableLogged, 1) == 0)
        {
            var finalReason = Volatile.Read(ref _unavailableReason);
            var alreadyRecorded = _log.CurrentCheckpoint is null &&
                _log.ReadWindow().Any(e => e.Kind == "history-unavailable" &&
                    string.Equals(e.Detail, finalReason, StringComparison.Ordinal));
            if (!alreadyRecorded)
                _log.Append(new("history-unavailable", Detail: finalReason));
        }
    }

    public async Task EnsureBaseline(CancellationToken ct)
    {
        if (_log.CurrentCheckpoint is not null) return;
        if (!IsAvailable)
        {
            MarkUnavailable(UnavailableReason ?? "当前工作区未启用影子检查点。");
            return;
        }
        if (TryGetCachedUnavailable(out var cachedReason))
        {
            MarkUnavailable(cachedReason);
            return;
        }
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_log.CurrentCheckpoint is not null || !IsAvailable) return;
            if (TryGetCachedUnavailable(out cachedReason))
            {
                MarkUnavailable(cachedReason);
                return;
            }
            var probeGate = _unavailableCacheKey is null
                ? null
                : BaselineProbeGates.GetOrAdd(_unavailableCacheKey, static _ => new SemaphoreSlim(1, 1));
            if (probeGate is not null) await probeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_log.CurrentCheckpoint is not null || !IsAvailable) return;
                if (TryGetCachedUnavailable(out cachedReason))
                {
                    MarkUnavailable(cachedReason);
                    return;
                }
                try
                {
                    var id = await _history!.CheckpointAsync(ct).ConfigureAwait(false);
                    if (_unavailableCacheKey is not null) UnavailableCache.TryRemove(_unavailableCacheKey, out _);
                    _log.Append(new("baseline") { Checkpoint = id });
                }
                catch (NotSupportedException ex)
                {
                    if (_unavailableCacheKey is not null)
                    {
                        UnavailableCache[_unavailableCacheKey] = (
                            ex.Message,
                            DateTimeOffset.UtcNow + UnavailableCacheTtl,
                            TryGetRootWriteTicks(_workspaceRoot));
                    }
                    MarkUnavailable(ex.Message);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log.Append(new("checkpoint-skipped", Detail: ex.Message));
                }
            }
            finally
            {
                probeGate?.Release();
            }
        }
        finally { _writes.Release(); }
    }

    public async Task EndRound(CancellationToken ct)
    {
        if (!_perRound || !IsAvailable) return;
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!IsAvailable) return;
            try
            {
                var id = await _history!.CheckpointAsync(ct).ConfigureAwait(false);
                _log.Append(new("round-checkpoint") { Checkpoint = id });
                _onRound?.Invoke(id);
            }
            catch (NotSupportedException ex)
            {
                MarkUnavailable(ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Append(new("checkpoint-skipped", Detail: ex.Message));
            }
        }
        finally { _writes.Release(); }
    }

    public Capability Track(Capability tool)
    {
        var trusted = tool.Descriptor.Source != ToolSource.Extension;
        if (_perRound || !tool.Descriptor.ChangesWorkspace || (trusted && tool.Descriptor.TracksOwnCheckpoints))
            return tool;
        return tool with
        {
            Execute = (call, ct) => trusted && tool.Descriptor.IsReadOnlyCall?.Invoke(call) == true
                ? tool.Execute(call, ct)
                : RunTrackedAsync(call, token => tool.Execute(call, token), tool.Descriptor.ExternalEffects, ct)
        };
    }

    /// <summary>围绕一次父工作区写入动作前后各拍一次影子 Git 检查点；仅在拍照/还原与事件落盘时持 _writes 串行保护，绝不在 action 执行期间持锁以免后台命令或并行写入造成饥饿与自死锁；不可用时降级放行。</summary>
    public async Task<PureToolResult> RunTrackedAsync(PureToolCall call, Func<CancellationToken, Task<PureToolResult>> action,
        bool externalEffects = false, CancellationToken ct = default)
    {
        if (_perRound || !IsAvailable) return await action(ct).ConfigureAwait(false);
        var tracked = false;
        var markerCall = string.IsNullOrEmpty(call.ArgumentsJson) ? call : new PureToolCall(call.Id, call.Name, "");
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (IsAvailable)
            {
                try
                {
                    var before = await _history!.CheckpointAsync(ct).ConfigureAwait(false);
                    _log.Append(new("before", Call: markerCall) { Checkpoint = before });
                    tracked = true;
                }
                catch (NotSupportedException ex)
                {
                    MarkUnavailable(ex.Message);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 检查点是安全辅助层，锁文件/暂态 I/O 错误绝不能阻断主编辑或命令执行。
                    _log.Append(new("checkpoint-skipped", Call: markerCall, Detail: ex.Message));
                }
            }
        }
        finally { _writes.Release(); }

        if (!tracked) return await action(ct).ConfigureAwait(false);

        try { return await action(ct).ConfigureAwait(false); }
        finally
        {
            if (IsAvailable)
            {
                await _writes.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    if (IsAvailable)
                    {
                        try
                        {
                            var after = await _history!.CheckpointAsync(CancellationToken.None).ConfigureAwait(false);
                            _log.Append(new("checkpoint", Call: markerCall, ExternalEffects: externalEffects) { Checkpoint = after });
                        }
                        catch (NotSupportedException ex)
                        {
                            MarkUnavailable(ex.Message);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            _log.Append(new("checkpoint-skipped", Call: markerCall, Detail: ex.Message));
                        }
                    }
                }
                finally { _writes.Release(); }
            }
        }
    }

    /// <summary>
    /// 把工作区还原到本会话的某个检查点。先给当前现场拍一个检查点（<c>restore-point</c>）作为撤销点，
    /// 还原后记 <c>restored</c>；与工具写入共用串行锁。返回撤销点。
    /// </summary>
    public async Task<string> RestoreToAsync(string checkpointId, CancellationToken ct)
    {
        if (_history is null) throw new NotSupportedException(UnavailableReason ?? "当前工作区未启用影子检查点。");
        var id = OwnedCheckpoint(checkpointId);
        await _writes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var undo = await _history.CheckpointAsync(ct).ConfigureAwait(false);
            _log.Append(new("restore-point", Detail: id) { Checkpoint = undo });
            await _history.RestoreAsync(id, ct).ConfigureAwait(false);
            _log.Append(new("restored", Detail: undo) { Checkpoint = id });
            return undo;
        }
        finally { _writes.Release(); }
    }

    private string OwnedCheckpoint(string raw)
    {
        string id;
        if (_shadow is not null)
        {
            try { id = WorkspaceGit.Oid(raw); }
            catch (ArgumentException ex) { throw new ArgumentException($"检查点 ID '{raw}' 无效：{ex.Message}", ex); }
        }
        // 分代存储的检查点标识不属于 Git 对象 ID；这里只做非空规范化，真正合法性由后端在还原时校验。
        else if (!string.IsNullOrWhiteSpace(raw)) id = raw.Trim();
        else throw new ArgumentException("检查点 ID 不能为空。");
        if (!_log.Read().Any(e => e.Checkpoint == id)) throw new ArgumentException($"此检查点不属于本会话：'{raw}'。");
        return id;
    }

    public IEnumerable<Capability> Tools()
    {
        var timelineGuide = new CapabilityPromptMetadata(
            Group: "meta",
            GroupTitle: "内核与时间线",
            Snippet: "检查点回溯与原文召回",
            GuideKey: "timeline",
            GuideTitle: "工作区检查点与事件召回（workspace / recall）",
            BuildGuide: _ =>
                $"workspace（当前后端：{Backend}，{(IsAvailable ? "可用" : "不可用：" + UnavailableReason)}）：`list` 查检查点，`diff(from, to)` 对比快照，`restore(id)` 会先自动拍撤销点再还原文件。{ShadowGitHistory.RestoreNotice}\n" +
                "recall：当工具输出被截断或上下文压缩后需要原始细节时，按折叠提示给出的 `from`/`to` 事件序号（或 `last` + `kind`）配合 `offset`/`limit` 分页取回事件日志全文。");
        yield return new(CapabilityDescriptor.Meta(WorkspaceDefinition, ToolEffect.Write) with
        {
            MaxResultChars = 48 * 1024,
            TracksOwnCheckpoints = true,
            IsReadOnlyCall = IsReadOnlyWorkspaceCall,
            CustomClaim = static (call, _) => IsReadOnlyWorkspaceCall(call)
                ? new("workspace", ResourceAccess.Read)
                : new("*", ResourceAccess.Barrier),
            Prompt = timelineGuide,
        },
            async (call, ct) =>
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");
                if (!ToolJsonArgs.TryGetNormalizedAction(args, "list", out var action, out var actionErr))
                    return new PureToolResult(call.Id, false, actionErr!);

                switch (action)
                {
                    case "list":
                    {
                        if (_history is null)
                            return new PureToolResult(call.Id, false, $"当前工作区未启用检查点：{UnavailableReason ?? "不可用"}");
                        var recorded = _log.Read()
                            .Where(e => !string.IsNullOrWhiteSpace(e.Checkpoint))
                            .ToArray();
                        if (recorded.Length == 0)
                            return new PureToolResult(call.Id, true, $"当前尚无工作区检查点（后端：{Backend}）。");
                        var distinct = new List<KernelEvent>(recorded.Length);
                        foreach (var entry in recorded)
                        {
                            if (distinct.Count == 0 || !string.Equals(distinct[^1].Checkpoint, entry.Checkpoint, StringComparison.Ordinal))
                                distinct.Add(entry);
                        }
                        var lines = distinct.Select(e =>
                        {
                            var tag = e.Call?.Name is { Length: > 0 } toolName ? $"{e.Kind}:{toolName}" : e.Kind;
                            return $"- {e.Checkpoint}  [{tag}, seq={e.Sequence}]";
                        });
                        return new PureToolResult(call.Id, true,
                            $"工作区检查点（共 {distinct.Count} 个，后端：{Backend}，最早 {distinct[0].Checkpoint} -> 最新 {distinct[^1].Checkpoint}）：\n" +
                            string.Join('\n', lines));
                    }
                    case "diff":
                    {
                        if (_history is null)
                            return new PureToolResult(call.Id, false, $"当前工作区未启用检查点：{UnavailableReason ?? "不可用"}");
                        if (!TryReadOptionalCheckpointId(doc, "from", out var fromId, out var fromErr))
                            return new PureToolResult(call.Id, false, fromErr!);
                        if (!TryReadOptionalCheckpointId(doc, "to", out var toId, out var toErr))
                            return new PureToolResult(call.Id, false, toErr!);
                        if (fromId is null || toId is null)
                        {
                            var recorded = _log.Read()
                                .Where(e => !string.IsNullOrWhiteSpace(e.Checkpoint))
                                .ToArray();
                            if (recorded.Length == 0)
                                return new PureToolResult(call.Id, false, "当前会话尚无可用检查点。");
                            fromId ??= recorded[0].Checkpoint!;
                            toId ??= recorded[^1].Checkpoint!;
                        }
                        var diff = await _history.DiffAsync(fromId, toId, ct).ConfigureAwait(false);
                        return new PureToolResult(call.Id, true, string.IsNullOrEmpty(diff) ? "（两个检查点之间无差异）" : diff);
                    }
                    case "restore":
                    {
                        if (_history is null)
                            return new PureToolResult(call.Id, false, $"当前工作区未启用检查点：{UnavailableReason ?? "不可用"}");
                        if (!TryReadCheckpointId(doc, "id", "checkpoint", out var id, out var err))
                            return new PureToolResult(call.Id, false, err!);
                        try
                        {
                            // 统一走 RestoreToAsync：持 _writes 串行锁、先拍 restore-point 撤销点再还原并记录 restored 审计事件。
                            var undo = await RestoreToAsync(id!, ct).ConfigureAwait(false);
                            var notice = _shadow is not null
                                ? $"{ShadowGitHistory.RestoreNotice}\n（撤销点：{undo}）"
                                : $"已将工作区还原至检查点 {id}（后端：{Backend}，撤销点：{undo}）。";
                            return new PureToolResult(call.Id, true, notice);
                        }
                        catch (NotSupportedException ex)
                        {
                            MarkUnavailable(ex.Message);
                            return new PureToolResult(call.Id, false, $"无法还原工作区检查点：{ex.Message}");
                        }
                    }
                    default:
                        return new PureToolResult(call.Id, false,
                            $"未知 action '{action}'；支持 list / diff / restore。");
                }
            });
        yield return new(CapabilityDescriptor.Meta(RecallDefinition, ToolEffect.Read) with
        {
            MaxResultChars = 48 * 1024,
            Prompt = timelineGuide with { Snippet = null },
        },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。"));

                if (!ToolJsonArgs.TryGetOptionalInt(args, out var reqFrom, out var fromErr, "from"))
                    return Task.FromResult(new PureToolResult(call.Id, false, fromErr!));
                if (!ToolJsonArgs.TryGetOptionalInt(args, out var reqTo, out var toErr, "to"))
                    return Task.FromResult(new PureToolResult(call.Id, false, toErr!));
                // 与下方 last: 0 / limit: 0 保持一致：严格 Schema 的 0 占位按省略处理，负数仍报错。
                if (reqFrom == 0) reqFrom = null;
                if (reqTo == 0) reqTo = null;

                var lastCount = 20;
                var hasExplicitLast = false;
                if (args.TryGetProperty("last", out var lastElem) && lastElem.ValueKind != JsonValueKind.Null &&
                    !(lastElem.ValueKind == JsonValueKind.Number && lastElem.TryGetInt32(out var lz) && lz == 0))
                {
                    if (lastElem.ValueKind != JsonValueKind.Number || !lastElem.TryGetInt32(out var parsedLast) || parsedLast < 1)
                        return Task.FromResult(new PureToolResult(call.Id, false, "参数 'last' 必须是大于 0 的整数。"));
                    lastCount = Math.Clamp(parsedLast, 1, 500);
                    hasExplicitLast = true;
                }

                if (!ToolJsonArgs.TryGetStringOrArray(args, out var kinds, out var kindErr, emptyAsOmitted: true, "kind", "kinds"))
                    return Task.FromResult(new PureToolResult(call.Id, false, kindErr!));

                var totalEvents = _log.Count;
                if (totalEvents == 0)
                    return Task.FromResult(new PureToolResult(call.Id, false, "当前会话尚无事件记录。"));

                var (first, last) = (reqFrom, reqTo) switch
                {
                    ({ } f, { } t) => (f, t),
                    ({ } f, null) => (f, hasExplicitLast ? Math.Min(totalEvents, f + lastCount - 1) : totalEvents),
                    (null, { } t) => (Math.Max(1, t - lastCount + 1), t),
                    (null, null) => (Math.Max(1, totalEvents - lastCount + 1), totalEvents),
                };

                if (first < 1 || last < first || last > totalEvents)
                    return Task.FromResult(new PureToolResult(call.Id, false,
                        $"事件范围 {first}..{last} 无效；当前可用范围为 1..{totalEvents}。"));
                var slice = _log.Read(first - 1).Take(last - first + 1).ToArray();
                if (_log.HasPrunedEntries && slice.Any(e =>
                    (e.Kind == "generation" && e.View is null) ||
                    (e.Kind is "result" or "executed" && e.Result is not null && e.Result.Content.Length == 0) ||
                    (e.Kind is "result" or "dispatched" or "executed" or "interrupted" or "before" or "checkpoint" &&
                     e.Call is not null && e.Call.ArgumentsJson.Length == 0)))
                    slice = _log.ReadFull(first - 1).Take(last - first + 1).ToArray();

                if (kinds is { Count: > 0 })
                {
                    var kindSet = new HashSet<string>(kinds, StringComparer.OrdinalIgnoreCase);
                    slice = slice.Where(e => kindSet.Contains(e.Kind)).ToArray();
                    if (slice.Length == 0)
                        return Task.FromResult(new PureToolResult(call.Id, true,
                            $"事件范围 {first}..{last} 中没有 kind 匹配 [{string.Join(", ", kinds)}] 的事件。"));
                }

                var text = string.Join('\n', slice.Select(e => $"[{e.Sequence} {e.Kind}] " +
                    (e.Result?.Content ?? (e.Message is { } m ? JsonSerializer.Serialize(m) : JsonSerializer.Serialize(e)))));
                var offset = 0;
                if (args.TryGetProperty("offset", out var o) && o.ValueKind != JsonValueKind.Null)
                {
                    if (o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out offset) || offset < 0)
                        return Task.FromResult(new PureToolResult(call.Id, false, "参数 'offset' 必须是非负整数。"));
                }
                var limit = 16_000;
                if (args.TryGetProperty("limit", out var l) && l.ValueKind != JsonValueKind.Null &&
                    !(l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var limitZero) && limitZero == 0))
                {
                    if (l.ValueKind != JsonValueKind.Number || !l.TryGetInt32(out var requestedLimit) || requestedLimit < 1)
                        return Task.FromResult(new PureToolResult(call.Id, false, "参数 'limit' 必须是大于 0 的整数。"));
                    limit = Math.Clamp(requestedLimit, 1, 32_000);
                }
                if (offset > text.Length)
                    return Task.FromResult(new PureToolResult(call.Id, false,
                        $"offset {offset} 超出区间文本长度（共 {text.Length} 字符）。"));
                if (offset < text.Length && char.IsLowSurrogate(text[offset]))
                    offset++;
                var count = Math.Min(limit, text.Length - offset);
                if (count > 0 && offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]))
                    count--;
                return Task.FromResult(new PureToolResult(call.Id, true, text.Substring(offset, count) +
                    (offset + count < text.Length ? $"\n[recall {first}..{last}，共 {text.Length} 字符，next offset={offset + count}]" : "")));
            });
    }
    private bool TryReadOptionalCheckpointId(JsonDocument doc, string key, out string? id, out string? error)
    {
        id = null;
        error = null;
        if (!doc.RootElement.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null)
            return true;
        if (elem.ValueKind != JsonValueKind.String)
        {
            error = $"参数 '{key}' 必须是字符串。";
            return false;
        }
        var raw = elem.GetString();
        if (string.IsNullOrWhiteSpace(raw))
            return true;
        try
        {
            id = OwnedCheckpoint(raw);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }
    private bool TryReadCheckpointId(JsonDocument doc, string key, string? alias, out string? id, out string? error)
    {
        id = null;
        string? raw = null;
        if (doc.RootElement.TryGetProperty(key, out var elem) && elem.ValueKind != JsonValueKind.Null)
        {
            if (elem.ValueKind != JsonValueKind.String)
            {
                error = $"参数 '{key}' 必须是字符串。";
                return false;
            }
            raw = elem.GetString();
        }
        if (string.IsNullOrWhiteSpace(raw) && alias is not null &&
            doc.RootElement.TryGetProperty(alias, out var aliasElem) && aliasElem.ValueKind != JsonValueKind.Null)
        {
            if (aliasElem.ValueKind != JsonValueKind.String)
            {
                error = $"参数 '{alias}' 必须是字符串。";
                return false;
            }
            raw = aliasElem.GetString();
        }
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"缺少必需参数 '{key}'。";
            return false;
        }
        try
        {
            id = OwnedCheckpoint(raw);
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
