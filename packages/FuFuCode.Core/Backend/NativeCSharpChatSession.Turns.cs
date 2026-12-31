using Fumo;
using Fumo.Kernel;
using Fumo.Shell;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using Fumo.Kernel.Diagnostics;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    /// <summary>
    /// 接受后返回，运行终态通过 TurnSettled 通知。运行中再次发送会进入队列，
    /// 当前回合结束后自动执行（与 Pi/OMP 的 FollowUp 语义一致）。
    /// </summary>
    public Task SendAsync(string text, CancellationToken cancellationToken = default) =>
        SendCoreAsync(text, null, cancellationToken);

    /// <summary>运行中插队纠偏：在下一轮模型请求之前注入一条用户消息。空闲时退化为普通发送。</summary>
    public Task SteerAsync(string text, CancellationToken cancellationToken = default) =>
        SteerCoreAsync(text, null, cancellationToken);

    /// <summary>显式排队跟进消息：运行中或阻塞等待协作回复时挂入队列，空闲且未阻塞时立即发送。</summary>
    public Task EnqueueAsync(string text, CancellationToken cancellationToken = default) =>
        EnqueueCoreAsync(text, null, cancellationToken);

    /// <summary>显式带图排队跟进消息：运行中或阻塞等待协作回复时挂入队列，空闲且未阻塞时立即发送。</summary>
    public Task EnqueueWithImagesAsync(string text, IReadOnlyList<ChatImage> images,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(images);
        if (string.IsNullOrWhiteSpace(text) && images.Count == 0)
            throw new ArgumentException("排队内容和图片不能同时为空。", nameof(text));
        var attachments = images.Count == 0
            ? null
            : images.Select(i => new PureImageAttachment(i.Data, i.MimeType).Externalize(_persistFilePath)).ToArray();
        return EnqueueCoreAsync(text, attachments, cancellationToken);
    }

    private Task EnqueueCoreAsync(string text, IReadOnlyList<PureImageAttachment>? images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        bool queued;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity == SessionActivity.Cancelling)
                throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
            queued = _activity != SessionActivity.Idle || (!IsControlCommand(text) && IsKernelBlocked());
            if (queued)
            {
                _queue.Add((text, images));
            }
            else
            {
                StartTurnLocked(text, images, cancellationToken);
            }
        }

        if (queued) EmitQueueChanged();
        return Task.CompletedTask;
    }

    /// <summary>协作等待解除后，若会话当前空闲且存在排队消息，则立即推进下一条。</summary>
    public bool TryStartPendingQueue()
    {
        bool started;
        lock (_gate)
        {
            if (_disposed || _stopRequested || _activity != SessionActivity.Idle || IsKernelBlocked())
                return false;
            started = TryStartNextPendingTurnLocked();
        }
        if (started) EmitQueueChanged();
        return started;
    }

    /// <summary>运行中带图插队纠偏；空闲时退化为普通带图发送。</summary>
    public Task SteerWithImagesAsync(string text, IReadOnlyList<ChatImage> images,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(images);
        if (string.IsNullOrWhiteSpace(text) && images.Count == 0)
            throw new ArgumentException("插话内容和图片不能同时为空。", nameof(text));
        var attachments = images.Count == 0
            ? null
            : images.Select(i => new PureImageAttachment(i.Data, i.MimeType).Externalize(_persistFilePath)).ToArray();
        return SteerCoreAsync(text, attachments, cancellationToken);
    }

    private Task SteerCoreAsync(string text, IReadOnlyList<PureImageAttachment>? images, CancellationToken cancellationToken)
    {
        if (IsControlCommand(text)) return SendCoreAsync(text, images, cancellationToken);
        if (images is not { Count: > 0 }) ArgumentException.ThrowIfNullOrWhiteSpace(text);
        cancellationToken.ThrowIfCancellationRequested();
        bool running;
        TaskCompletionSource<bool>? signal = null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (IsKernelBlocked()) throw new InvalidOperationException(DescribeBlockedWait());
            running = _activity is SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying;
            if (running)
            {
                _steerQueue.Add((text, images));
                if (_pendingApprovals.Count == 0 && _pendingInteractiveUi.Count == 0 && !_stopRequested)
                    signal = _steerSignal;
            }
        }
        if (!running) return SendCoreAsync(text, images, cancellationToken);

        signal?.TrySetResult(true);
        EmitQueueChanged();
        return Task.CompletedTask;
    }

    private void EnterRetrying()
    {
        bool changed;
        lock (_gate)
        {
            changed = _activity == SessionActivity.Running;
            if (changed) _activity = SessionActivity.Retrying;
        }
        if (changed) Emit(new SessionEvent.ActivityChanged(SessionActivity.Retrying));
    }

    private void ResumeFromRetrying()
    {
        bool changed;
        lock (_gate)
        {
            changed = _activity == SessionActivity.Retrying;
            if (changed) _activity = SessionActivity.Running;
        }
        if (changed) Emit(new SessionEvent.ActivityChanged(SessionActivity.Running));
    }

    private static TaskCompletionSource<bool> CreateSteerSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private Task WaitForSteeringSignalAsync(CancellationToken cancellationToken)
    {
        Task<bool> waitTask;
        lock (_gate)
        {
            if (_steerQueue.Count > 0 && _pendingApprovals.Count == 0 && _pendingInteractiveUi.Count == 0 && !_stopRequested)
                return Task.CompletedTask;
            if (_steerSignal.Task.IsCompleted)
                _steerSignal = CreateSteerSignal();
            waitTask = _steerSignal.Task;
        }
        return waitTask.WaitAsync(cancellationToken);
    }

    private CancellationToken GetToolCancellationToken(PureToolCall call)
    {
        if ((_engine as PureCSharpAgentEngine)?.Describe(call.Name).SuspendOnSteer is not null)
        {
            lock (_gate) return _backgroundToolsCts.Token;
        }
        lock (_gate) return _activeCts?.Token ?? CancellationToken.None;
    }

    public sealed record BackgroundCommandInfo(string Id, string Command, DateTimeOffset StartedAt);

    public IReadOnlyList<BackgroundCommandInfo> BackgroundCommands
    {
        get { lock (_gate) return _backgroundCommands.ToArray(); }
    }

    public event Action<IReadOnlyList<BackgroundCommandInfo>, string?>? BackgroundCommandsChanged;

    private void HandleToolSuspendedToBackground(PureToolCall call, Task<PureToolResult> task)
    {
        if (_engine is PureCSharpAgentEngine { Primitives: ProductionToolDispatcher dispatcher })
            dispatcher.SuspendCommand(call.Id);
        var label = ExtractBackgroundPreview(call);
        var info = new BackgroundCommandInfo(call.Id, label, DateTimeOffset.UtcNow);
        var trackingId = Guid.NewGuid();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        BackgroundCommandInfo[] snapshot;
        lock (_gate)
        {
            if (_disposed) return;
            _backgroundCommands.Add(info);
            snapshot = _backgroundCommands.ToArray();
            var observed = ObserveDetachedBackgroundCommandAsync(trackingId, started.Task, info, task);
            _detachedTasks[trackingId] = observed;
        }
        try
        {
            const string prefix = "命令已转入后台继续运行：";
            NotifyBackgroundCommandsChanged(snapshot, $"{prefix}{label}");
        }
        finally
        {
            started.TrySetResult();
        }
    }

    private async Task ObserveDetachedBackgroundCommandAsync(
        Guid trackingId, Task ready, BackgroundCommandInfo info, Task<PureToolResult> task)
    {
        try
        {
            await ready.ConfigureAwait(false);
            PureToolResult? result = null;
            string? error = null;
            try
            {
                result = await task.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                error = "已取消";
            }
            catch (Exception ex)
            {
                error = ex.GetBaseException().Message;
            }

            BackgroundCommandInfo[] snapshot;
            bool disposed;
            lock (_gate)
            {
                _backgroundCommands.RemoveAll(item => string.Equals(item.Id, info.Id, StringComparison.Ordinal));
                snapshot = _backgroundCommands.ToArray();
                disposed = _disposed;
            }
            if (disposed) return;

            string notice;
            const string sigil = "$ ";
            if (error is not null)
            {
                notice = $"{sigil}{info.Command} [后台{error}]";
            }
            else
            {
                // The scheduler records K1 resumed and queues exactly one inbound. This observer only updates the UI.
                var state = result!.Success ? "完成" : "失败";
                notice = $"{sigil}{info.Command} [后台已{state} · 输出已加入上下文]";
            }
            NotifyBackgroundCommandsChanged(snapshot, notice);
        }
        finally
        {
            lock (_gate)
            {
                _detachedTasks.Remove(trackingId);
            }
        }
    }

    private void NotifyBackgroundCommandsChanged(IReadOnlyList<BackgroundCommandInfo> snapshot, string? notice)
    {
        var handlers = BackgroundCommandsChanged;
        if (handlers is null) return;
        foreach (Action<IReadOnlyList<BackgroundCommandInfo>, string?> handler in handlers.GetInvocationList())
        {
            try { handler(snapshot, notice); }
            catch (Exception ex) { Trace.TraceError("Native background command subscriber: {0}", ex); }
        }
    }

    private static string ExtractBackgroundPreview(PureToolCall call)
    {
        if (!string.IsNullOrWhiteSpace(call.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in new[] { "command", "cmd", "CommandLine" })
                    {
                        if (doc.RootElement.TryGetProperty(prop, out var value) && value.ValueKind == JsonValueKind.String)
                        {
                            var text = value.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(text))
                                return text.Length <= 80 ? text : text[..80] + "…";
                        }
                    }
                }
            }
            catch (JsonException) { }
        }
        return call.Name;
    }

    /// <summary>显式触发上下文压缩（供 /compact 命令使用）。</summary>
    public async Task<string> CompactContextAsync(bool aggressive = false, CancellationToken cancellationToken = default)
    {
        if (_engine is not PureCSharpAgentEngine pureEngine)
            throw new InvalidOperationException("当前 FUMO 引擎不支持手动上下文压缩。");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity != SessionActivity.Idle)
                throw new InvalidOperationException("请等待当前回合结束后再执行 /compact。");
            _activity = SessionActivity.Compacting;
        }
        SessionTurnLock? turnLock = null;
        var emittedCompacting = false;
        try
        {
            if (!string.IsNullOrWhiteSpace(_turnLockDirectory) &&
                !SessionTurnLock.TryAcquire(_turnLockDirectory, SessionId, _turnLockClientName, out turnLock, out _))
            {
                throw new InvalidOperationException("该会话正在另一个客户端运行回合，暂不能执行 /compact。");
            }
            emittedCompacting = true;
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Compacting));
            TrySyncFromDiskIfNewer(out _);
            var res = await pureEngine.CompactNowDetailedAsync(_modelId, aggressive, cancellationToken).ConfigureAwait(false);
            if (!res.Compacted)
            {
                if (!string.IsNullOrWhiteSpace(res.FailureReason))
                    throw new InvalidOperationException(res.FailureReason);
                return $"当前上下文尚无需压缩（{res.BeforeMessages} 条消息 · {res.BeforeChars:N0} 字符）。";
            }
            PersistHistory();
            return $"上下文已压缩：{res.BeforeMessages} → {res.AfterMessages} 条消息（{res.BeforeChars:N0} → {res.AfterChars:N0} 字符）。";
        }
        finally
        {
            turnLock?.Dispose();
            if (emittedCompacting)
                Emit(new SessionEvent.ActivityChanged(SessionActivity.Idle));
            var queueAdvanced = false;
            lock (_gate)
            {
                if (_activity == SessionActivity.Compacting)
                    _activity = SessionActivity.Idle;
                if (!_disposed && !_stopRequested && _activity == SessionActivity.Idle)
                    queueAdvanced = TryStartNextPendingTurnLocked();
            }
            if (queueAdvanced) EmitQueueChanged();
        }
    }

    private PureAgentMessage? PollHumanInput()
    {
        string? steerText = null;
        IReadOnlyList<PureImageAttachment>? steerImages = null;
        lock (_gate)
        {
            if (_stopRequested || IsKernelBlocked()) return null;
            if (_steerQueue.Count > 0)
            {
                var pending = _steerQueue[0];
                _steerQueue.RemoveAt(0);
                steerText = pending.Text;
                steerImages = pending.Images;
                if (_steerQueue.Count == 0 && _steerSignal.Task.IsCompleted)
                    _steerSignal = CreateSteerSignal();
            }
            else
            {
                return null;
            }
        }
        EmitQueueChanged();
        return new PureAgentMessage(PureAgentRole.User, steerText!, Images: steerImages);
    }

    /// <summary>将一条待发送排队/插话条目弹出回编辑器（优先最近插话，再最近排队）。</summary>
    public bool TryDequeueLast(out string text, out bool wasSteering, out IReadOnlyList<PureImageAttachment>? images)
    {
        text = "";
        wasSteering = false;
        images = null;
        lock (_gate)
        {
            if (_disposed) return false;
            if (_steerQueue.Count > 0)
            {
                var entry = _steerQueue[^1];
                _steerQueue.RemoveAt(_steerQueue.Count - 1);
                text = entry.Text;
                images = entry.Images;
                wasSteering = true;
            }
            else if (_queue.Count > 0)
            {
                var entry = _queue[^1];
                _queue.RemoveAt(_queue.Count - 1);
                text = entry.Text;
                images = entry.Images;
                wasSteering = false;
            }
            else
            {
                return false;
            }
        }
        EmitQueueChanged();
        return true;
    }

    /// <summary>记录由宿主执行的本地上下文摘要（如 !cmd 输出），随下一次用户请求一并送入模型。</summary>
    public void AddUserContextNote(string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _pendingContextNotes.Add(note.Trim());
        }
    }

    private Task SendCoreAsync(string text, IReadOnlyList<PureImageAttachment>? images, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        bool queued;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity == SessionActivity.Cancelling)
                throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
            if (!IsControlCommand(text) && IsKernelBlocked())
                throw new InvalidOperationException(DescribeBlockedWait());
            queued = _activity != SessionActivity.Idle;
            if (queued)
            {
                _queue.Add((text, images));
            }
            else
            {
                StartTurnLocked(text, images, cancellationToken);
            }
        }

        if (queued) EmitQueueChanged();
        return Task.CompletedTask;
    }

    private WorkspaceSwitchHandoff? _pendingWorkspaceSwitch;

    /// <summary>取出并清空当前回合在工具批中登记的主工作区热切换交接请求。</summary>
    public WorkspaceSwitchHandoff? TakePendingWorkspaceSwitch()
    {
        lock (_gate)
        {
            var pending = _pendingWorkspaceSwitch;
            _pendingWorkspaceSwitch = null;
            return pending;
        }
    }

    public bool HasPendingWorkspaceSwitch { get { lock (_gate) return _pendingWorkspaceSwitch is not null; } }

    /// <summary>在热切换主工作区前提取尚未消费的插话与排队消息，以便在重载后的新会话上无损续接。</summary>
    public (IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> Steer,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> Queue) DrainPendingQueues()
    {
        lock (_gate)
        {
            var steer = _steerQueue.ToArray();
            var queue = _queue.ToArray();
            _steerQueue.Clear();
            _queue.Clear();
            return (steer, queue);
        }
    }

    /// <summary>将切换前保留的插话与排队消息恢复到新会话队列。</summary>
    public void RestorePendingQueues(
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> steer,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> queue)
    {
        var changed = false;
        lock (_gate)
        {
            if (steer.Count > 0) { _steerQueue.AddRange(steer); changed = true; }
            if (queue.Count > 0) { _queue.AddRange(queue); changed = true; }
        }
        if (changed) EmitQueueChanged();
    }

    /// <summary>主工作区热切换后刷新系统前缀并按需换代，让新项目的约定、规则、权限、技能与 MCP 立即生效。</summary>
    public void ReloadWorkspaceContext()
    {
        InvalidateStablePrefix();
        if (_engine is PureCSharpAgentEngine pureEngine && pureEngine.GetState().MessageCount > 0)
            pureEngine.ReloadGeneration();
    }

    /// <summary>主工作区热切换并重载新一代后，在不追加伪用户消息的前提下无缝续跑原回合。</summary>
    public bool TryContinueAfterWorkspaceSwitch()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_activity != SessionActivity.Idle || IsKernelBlocked()) return false;
            StartTurnLocked(null, null, CancellationToken.None);
            return true;
        }
    }

    private void StartTurnLocked(string? text, IReadOnlyList<PureImageAttachment>? images,
        CancellationToken cancellationToken)
    {
        _stopRequested = false;
        _pendingWorkspaceSwitch = null;
        _activity = SessionActivity.Running;
        _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (Host?.Budget.WallTime is { } time) _activeCts.CancelAfter(time);
        var cts = _activeCts;
        var queuedAt = Stopwatch.GetTimestamp();
        _activeTurn = Task.Run(() => RunTurnAsync(text, images, cts, queuedAt), CancellationToken.None);
    }

    private async Task RunTurnAsync(string? text, IReadOnlyList<PureImageAttachment>? images, CancellationTokenSource cts,
        long? queuedAt = null)
    {
        // 回合根 span：所有模型请求、工具、审批、持久化都挂在它下面（trace id 即回合 id）。
        using var turnSpan = PerfTracer.Step("turn", "model", _modelId);
        turnSpan.Tag("executionMode", ExecutionMode);
        turnSpan.Tag("promptChars", text?.Length ?? 0);
        turnSpan.Tag("images", images?.Count ?? 0);
        turnSpan.Tag("backend", "fumo");
        turnSpan.Tag("sessionId", SessionId);
        turnSpan.PublishProgress();
        if (queuedAt is { } start) turnSpan.Tag("queueMs", (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        var recorder = new RoundRecorder(this);
        var outcome = SessionOutcome.Failed;
        string? summary = null;
        SessionTurnLock? turnLock = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(_turnLockDirectory) &&
                !SessionTurnLock.TryAcquire(_turnLockDirectory, SessionId, _turnLockClientName, out turnLock, out var lockHolder))
            {
                outcome = SessionOutcome.Failed;
                summary = string.IsNullOrWhiteSpace(lockHolder)
                    ? "该会话正在另一个客户端（App/FUI）中运行回合，请等待完成后再发送。"
                    : $"该会话正在另一个客户端（App/FUI）中运行回合（{lockHolder}），请等待完成后再发送。";
                return;
            }
            // Shared App/FUI session sync: pick up any turns completed by another client before building our prompt.
            TrySyncFromDiskIfNewer(out _);
            Emit(new SessionEvent.ActivityChanged(SessionActivity.Running));
            if (text?.Trim() is "/kernel rollback" or "/reload" && _engine is PureCSharpAgentEngine kernel)
            {
                if (text.Trim() == "/reload")
                {
                    if (RefreshSources is not null) await RefreshSources(cts.Token).ConfigureAwait(false);
                    kernel.ReloadGeneration();
                    summary = $"已切换至第 {kernel.Events.CurrentGeneration} 代。";
                }
                else summary = kernel.RollbackGeneration();
                ReplayMessage(MessageRole.Assistant, summary);
                outcome = SessionOutcome.Completed;
                return;
            }
            if (_scripts is not null) await _scripts.RefreshAsync(cts.Token).ConfigureAwait(false);
            if (RefreshSources is not null) await RefreshSources(cts.Token).ConfigureAwait(false);
            if (text is not null && !IsControlCommand(text) && IsKernelBlocked())
            {
                outcome = SessionOutcome.Suspended;
                summary = DescribeBlockedWait();
                return;
            }
            if (text is not null) ReplayMessage(MessageRole.User, text);
            // 会话构建请求时动态读取当前启用插件的人格片段（停用插件后下一次请求立即不再携带）。
            PureModelRequest request;
            using (var buildSpan = PerfTracer.Step("context.build"))
            {
                var messages = BuildTurnMessages(text, images);
                var toolDefinitions = BuildToolDefinitions();
                var effectiveFumo = (Governance as PermissionCatalogService)?.EffectiveFumoSettings()
                    ?? Fumo.Shell.FumoRuntimeSettings.Current;
                var nativeWebSearch = effectiveFumo.NativeWebSearch &&
                                      (Host?.EffectiveAllowed.HasFlag(ToolEffect.Network) ?? true);
                request = new PureModelRequest(
                    messages,
                    toolDefinitions.Select(d => d.Name).ToArray(),
                    _modelId,
                    toolDefinitions,
                    _thinkingLevel == "off" ? null : _thinkingLevel,
                    NativeWebSearch: nativeWebSearch);
                buildSpan.Tag("messages", messages.Count);
                buildSpan.Tag("toolDefinitions", toolDefinitions.Count);

            }
            PureAgentTurnResult result;
            if (_engine is IObservablePureCSharpAgentEngine observable)
            {
                result = await observable.RunObservedTurnAsync(request, new NativeAgentCallbacks
                {
                    Stream = new ModelStreamCallbacks
                    {
                        OnTextDelta = delta => { ResumeFromRetrying(); recorder.OnTextDelta(delta); },
                        OnThinkingDelta = delta => { ResumeFromRetrying(); recorder.OnThinkingDelta(delta); },
                        OnUsage = recorder.OnUsage,
                        OnToolCallChunkIndexed = (index, id, name, args) => { ResumeFromRetrying(); recorder.OnToolCallChunk(index, id, name, args); },
                        OnWebSearch = search => { ResumeFromRetrying(); recorder.OnWebSearch(search); },
                        OnRestart = recorder.OnStreamRestart,
                        OnRetry = (_, _, _, _) => EnterRetrying(),
                    },
                    OnMessageAppended = message =>
                    {
                        ResumeFromRetrying();
                        recorder.OnMessageAppended(message);
                    },
                    OnToolStarting = recorder.OnToolStarting,
                    OnToolSettled = recorder.OnToolSettled,
                    OnToolCompleted = recorder.OnToolCompleted,
                }, cts.Token).ConfigureAwait(false);
            }
            else
            {
                result = await _engine.RunTurnAsync(request, cts.Token).ConfigureAwait(false);
                if (result.Usage is { } usage) recorder.OnUsage(usage);
                // 旧实现没有中间通知能力，按真实聚合结果生成完整块，避免发往不存在消息的状态事件。
                recorder.OnMessageAppended(new PureAgentMessage(
                    PureAgentRole.Assistant, result.Response.Text ?? "", ToolCalls: result.Response.ToolCalls)
                    { ReasoningContent = result.Response.ReasoningContent, WebSearches = result.Response.WebSearches });
                foreach (var toolResult in result.ToolResults)
                    recorder.OnLegacyToolCompleted(toolResult);
            }
            if (result.PendingWorkspaceSwitch is { } handoff && !cts.IsCancellationRequested)
            {
                lock (_gate) _pendingWorkspaceSwitch = handoff;
                outcome = SessionOutcome.Completed;
                summary = $"正在热切换主工作区至 {handoff.TargetPath}";
            }
            else
            {
                outcome = result.Status switch
                {
                    PureAgentTurnStatus.Failed => SessionOutcome.Failed,
                    PureAgentTurnStatus.Suspended => SessionOutcome.Suspended,
                    _ => result.Truncated ? SessionOutcome.Truncated : SessionOutcome.Completed,
                };
                summary = result.Error ?? (outcome switch
                {
                    SessionOutcome.Completed => "已完成",
                    SessionOutcome.Suspended => "已挂起，等待协作回复。",
                    SessionOutcome.Truncated => "外部任务预算耗尽，结果可能不完整。",
                    _ => "模型请求失败。"
                });
            }
            turnSpan.Tag("toolCalls", result.ToolResults.Count);
            if (outcome == SessionOutcome.Failed) turnSpan.Fail(result.Error ?? "model_failed");
            if (outcome == SessionOutcome.Suspended) turnSpan.Tag("suspended", true);
            if (outcome == SessionOutcome.Truncated) turnSpan.Tag("truncated", true);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            outcome = SessionOutcome.Interrupted;
            summary = _hostShuttingDown ? "host-shutdown" : "已中断";
            turnSpan.Cancel();
        }
        catch (Exception error)
        {
            summary = error.Message;
            turnSpan.Fail(error.GetType().Name);
        }
        finally
        {
            turnSpan.Tag("outcome", outcome.ToString());
            try
            {
                try
                {
                    if (_engine is PureCSharpAgentEngine finished) finished.Events.Append(new("settled", Detail: $"{outcome}: {summary}"));
                }
                catch (Exception error)
                {
                    Trace.TraceError("Native settled event append failed: {0}", error);
                }
                try
                {
                    recorder.Finish(outcome);
                }
                catch (Exception error)
                {
                    Trace.TraceError("Native recorder finish failed: {0}", error);
                }
                if (turnLock is not null || string.IsNullOrWhiteSpace(_turnLockDirectory))
                {
                    try { PersistHistory(); }
                    catch (Exception error) { Trace.TraceError("Native persist history failed: {0}", error); }
                }
            }
            finally
            {
                turnLock?.Dispose();
            }

            bool ownsTurn;
            lock (_gate)
            {
                ownsTurn = ReferenceEquals(_activeCts, cts);
                if (ownsTurn)
                {
                    _lastOutcome = outcome;
                }
                // 保持当前所有权直到终态事件派发完毕；同步重入 Send 只能追加队列，
                // 宿主 SettleAsync 也借此确认工作线程彻底放手后再宣布 Idle。
            }

            try
            {
                // 事件在锁外派发：订阅者可以安全地再次调用会话方法，不会被持锁回调卡住。
                if (outcome == SessionOutcome.Failed)
                    Emit(new SessionEvent.SessionError(SessionErrorKind.ModelFailed, summary ?? "模型请求失败。", null));
                Emit(new SessionEvent.ActivityChanged(SessionActivity.Idle));
                Emit(new SessionEvent.TurnSettled(outcome, summary));
                var handled = PromptHandled;
                if (handled is not null)
                {
                    foreach (Action handler in handled.GetInvocationList())
                    {
                        try { handler(); }
                        catch (Exception error) { Trace.TraceError("Native prompt subscriber: {0}", error); }
                    }
                }
            }
            finally
            {
                var queueAdvanced = false;
                lock (_gate)
                {
                    if (ownsTurn && ReferenceEquals(_activeCts, cts))
                    {
                        _activeCts = null;
                        _activity = SessionActivity.Idle;
                        // 插话可能恰好在模型终态检查之后或终态回调期间抵达；不能静默遗留到下次人工发送。
                        // 若本回合因主工作区热切换让出，则留给宿主把队列无损移交到新会话。
                        if (!_disposed && !_stopRequested && _pendingWorkspaceSwitch is null)
                            queueAdvanced = TryStartNextPendingTurnLocked();
                    }
                    cts.Dispose();
                }
                if (queueAdvanced) EmitQueueChanged();
            }
        }
    }

    private static bool IsControlCommand(string? text) =>
        text?.Trim() is "/reload" or "/kernel rollback";

    private bool IsKernelBlocked() =>
        _engine is PureCSharpAgentEngine { Events.IsBlocked: true };

    private static bool IsBackgroundableTeamSuspension(KernelEvent entry) =>
        entry.Call is { Id.Length: > 0, Name: CapabilityNames.Team or CapabilityNames.Msg } &&
        entry.Result?.Suspension is { Blocking: true, BeforeApproval: false } suspension &&
        !string.Equals(suspension.WaitingFor, "human", StringComparison.Ordinal);

    /// <summary>当前是否存在可由人类无损转入后台的协作等待（如 team wait / 等待其他成员回复）。</summary>
    public bool HasBackgroundableTeamWait
    {
        get
        {
            if (_engine is not PureCSharpAgentEngine { Events: { IsBlocked: true, PendingSuspensions: { Count: > 0 } pending } })
                return false;
            return pending.Any(IsBackgroundableTeamSuspension);
        }
    }

    /// <summary>当前是否存在需人类先确认的阻塞门控（审批门或等待人类回答的交互）。</summary>
    public bool HasHumanOrApprovalBlock
    {
        get
        {
            if (_engine is not PureCSharpAgentEngine { Events: { IsBlocked: true, PendingSuspensions: { Count: > 0 } pending } })
                return false;
            return pending.Any(e => e.Result?.Suspension?.Blocking == true &&
                e.Call?.Name != "host.window" && !IsBackgroundableTeamSuspension(e));
        }
    }

    /// <summary>当前阻塞挂起等待的目标（如 team / human）；未阻塞或仅有窗口暂停标记时为 null。</summary>
    public string? BlockedWaitingFor
    {
        get
        {
            if (_engine is not PureCSharpAgentEngine { Events: { IsBlocked: true, PendingSuspensions: { Count: > 0 } pending } })
                return null;
            var targets = string.Join("、", pending
                .Where(e => e.Result?.Suspension?.Blocking == true && e.Call?.Name != "host.window")
                .Select(e => e.Result?.Suspension?.WaitingFor ?? e.Call?.Name ?? "wait")
                .Distinct(StringComparer.Ordinal));
            return string.IsNullOrEmpty(targets) ? null : targets;
        }
    }

    private string DescribeBlockedWait()
    {
        var targets = BlockedWaitingFor;
        return string.IsNullOrEmpty(targets)
            ? "会话当前已挂起等待确认，请先答复或停止等待，再发送新消息。"
            : $"会话正在等待确认（{targets}），请先在收件箱/弹窗答复或停止等待。";
    }

    /// <summary>在持锁条件下按优先级推进下一条待执行请求（插话 &gt; 待消费入站回复 &gt; 排队）。</summary>
    private bool TryStartNextPendingTurnLocked()
    {
        var blocked = IsKernelBlocked();
        if (_steerQueue.Count > 0 && (!blocked || IsControlCommand(_steerQueue[0].Text)))
        {
            var pending = _steerQueue[0];
            _steerQueue.RemoveAt(0);
            StartTurnLocked(pending.Text, pending.Images, CancellationToken.None);
            return true;
        }
        if (!blocked && TryStartInboundLocked()) return true;
        if (_queue.Count > 0 && (!blocked || IsControlCommand(_queue[0].Text)))
        {
            var pending = _queue[0];
            _queue.RemoveAt(0);
            StartTurnLocked(pending.Text, pending.Images, CancellationToken.None);
            return true;
        }
        return false;
    }

    // 原始消息已在产生时逐条持久化；这里只追加会话选择的差量。
    private void PersistHistory(bool persistEmpty = false)
    {
        if (_engine is not PureCSharpAgentEngine kernel || _persistFilePath is null) return;
        lock (_persistGate)
        {
            var selection = new SessionSelection(_modelId, _thinkingLevel, ExecutionMode, Permissions.Level);
            if (kernel.Events.LastSelection != selection) kernel.Events.Append(new("selection") { Selection = selection });
            SyncDiskWatermark();
        }
    }
}
