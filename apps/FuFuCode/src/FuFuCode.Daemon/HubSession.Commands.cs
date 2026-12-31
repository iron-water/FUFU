using Fumo.Kernel;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Daemon;

/// <summary>
/// 发送、停止与队列。回合不绑任何连接的取消令牌：只随显式停止或宿主退出结束。
/// 立即发送要求会话空闲；插话与后续消息在回合刚结束或已空闲时自动降级为新回合立即发送。
/// </summary>
internal sealed partial class HubSession
{
    private CancellationTokenSource? _inboundAdmission;

    /// <summary>返回时收件已落盘，空闲唤醒已排队。发送者可能占着唯一的槽，不能在此等待准入。</summary>
    internal Task DeliverAsync(KernelInbound input)
    {
        if (Session.Chat is not NativeCSharpChatSession native)
            throw new NotSupportedException("当前会话不支持 inbound。");
        lock (_gate)
        {
            if (_closed) throw new InvalidOperationException("会话已卸载。");
            if (!native.ReceiveInbound(input) || _inboundAdmission is not null) return Task.CompletedTask;
            _turnRevision++;
            _workerPending = true;
            _inboundAdmission = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _ = AdmitInboundAsync(native, _inboundAdmission, _settling, Pin());
        }
        RefreshState();
        return Task.CompletedTask;
    }

    private async Task AdmitInboundAsync(NativeCSharpChatSession native, CancellationTokenSource admission,
        Task settling, IDisposable pin)
    {
        IDisposable? slot = null;
        try
        {
            await Task.Yield();
            await settling.WaitAsync(admission.Token).ConfigureAwait(false);
            while (true)
            {
                lock (_gate)
                {
                    admission.Token.ThrowIfCancellationRequested();
                    if (_closed) return;
                    _workerPending = true;
                    if (_maintenance == 0 && !Session.Coordinator.IsInIdleMaintenance) break;
                }
                await Task.Delay(20, admission.Token).ConfigureAwait(false);
            }
            slot = await _services.Resources.AcquireTurnSlotAsync(admission.Token).ConfigureAwait(false);
            lock (_gate)
            {
                admission.Token.ThrowIfCancellationRequested();
                if (_closed || !native.TryStartInbound()) return;
                ReplaceTurnSlot(slot);
                slot = null;
                _inboundAdmission = null;
            }
        }
        catch (OperationCanceledException) when (admission.IsCancellationRequested) { }
        catch (Exception e) { _services.Log.Write($"inbound wake {Info.Id}: {e.Message}"); }
        finally
        {
            slot?.Dispose();
            lock (_gate)
            {
                if (ReferenceEquals(_inboundAdmission, admission))
                {
                    _inboundAdmission = null;
                    if (_activity == SessionActivity.Idle && (_queue.Count == 0 || IsBlockedWaitLocked())) _workerPending = false;
                }
            }
            admission.Dispose();
            pin.Dispose();
            if (!_lifetime.IsCancellationRequested) RefreshState();
        }
    }

    public Task SendAsync(string client, HostSendArgs args) => SendAsync(client, args, default);

    // A phone disconnect cancels admission only. Once submitted, a turn belongs to this host.
    public async Task SendAsync(string client, HostSendArgs args, CancellationToken admissionToken)
    {
        using var admission = admissionToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, admissionToken) : null;
        var waiting = admission?.Token ?? _lifetime.Token;
        waiting.ThrowIfCancellationRequested();
        var images = args.Images ?? [];
        if (string.IsNullOrWhiteSpace(args.Text) && images.Count == 0) throw new ArgumentException("消息不能为空。");
        if (images.Any(image => !ImageFormats.IsNativeModelMime(image.MimeType)))
        {
            (images, var hashes) = NormalizeImages(images, args.ImageHashes);
            args = args with { Images = images, ImageHashes = hashes };
        }
        long? expectedRevision = null;
        (string Model, bool? Declared)? probedImages = null;
        if (images.Count > 0)
        {
            lock (_gate)
            {
                if (_closed) throw new InvalidOperationException("会话已卸载。");
                expectedRevision = _turnRevision;
            }
            probedImages = await ProbeImagesAsync().ConfigureAwait(false);
        }
        // 立即发送要求空闲并占槽；插话/排队在运行中直接挂载，若回合正在收尾或已空闲则自动降级为立即发送。
        IDisposable? acquiredSlot = null;
        var effectiveDelivery = args.Delivery;
        var isHumanClient = !string.Equals(client, "cron", StringComparison.Ordinal);
        var preemptedTeamWait = false;
        Task submitted;
        Origin origin;
        try
        {
            while (true)
            {
                Task? waitSettling = null;
                var needSlot = false;
                var needBackgroundWait = false;
                lock (_gate)
                {
                    if (_closed) throw new InvalidOperationException("会话已卸载。");
                    var hasTeamWait = HasBackgroundableTeamWaitLocked();
                    var isBlockedWait = IsBlockedWaitLocked();
                    if (args.Delivery == HostDelivery.Immediate)
                    {
                        if (!_settling.IsCompleted)
                        {
                            waitSettling = _settling;
                        }
                        else if (hasTeamWait && isHumanClient && !_workerPending && _activity == SessionActivity.Idle)
                        {
                            RequireNotInMaintenanceLocked();
                            needBackgroundWait = true;
                        }
                        else
                        {
                            RequireIdleLocked(allowExistingQueue: preemptedTeamWait);
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) needSlot = true;
                        }
                    }
                    else if (args.Delivery == HostDelivery.FollowUp)
                    {
                        if (_activity == SessionActivity.Cancelling)
                            throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
                        if (!_settling.IsCompleted)
                        {
                            waitSettling = _settling;
                        }
                        else if (IsRunningForBusyDeliveryLocked() || isBlockedWait)
                        {
                            // 运行中或阻塞等待协作回复时直接入队，不打断等待，等协作回复汇总完自动执行。
                            effectiveDelivery = HostDelivery.FollowUp;
                        }
                        else if (_inboundAdmission is not null)
                        {
                            throw new InvalidOperationException("会话正在唤醒中，请稍候再发送。");
                        }
                        else
                        {
                            RequireIdleLocked();
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) needSlot = true;
                        }
                    }
                    else
                    {
                        // HostDelivery.Steer
                        if (_activity == SessionActivity.Cancelling)
                            throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
                        if (!_settling.IsCompleted)
                        {
                            waitSettling = _settling;
                        }
                        else if (IsRunningForBusyDeliveryLocked())
                        {
                            effectiveDelivery = HostDelivery.Steer;
                        }
                        else if (hasTeamWait && isHumanClient && !_workerPending && _activity == SessionActivity.Idle)
                        {
                            RequireNotInMaintenanceLocked();
                            needBackgroundWait = true;
                        }
                        else if (_inboundAdmission is not null)
                        {
                            throw new InvalidOperationException("会话正在唤醒中，请稍候再发送。");
                        }
                        else
                        {
                            RequireIdleLocked(allowExistingQueue: preemptedTeamWait);
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) needSlot = true;
                        }
                    }
                }

                if (waitSettling is not null)
                {
                    acquiredSlot?.Dispose();
                    acquiredSlot = null;
                    await waitSettling.WaitAsync(waiting).ConfigureAwait(false);
                    continue;
                }
                if (needBackgroundWait)
                {
                    if (_services.Teams is { } teams)
                    {
                        var reason = args.Delivery == HostDelivery.Steer ? "人类插入新指令" : "人类发送新指令";
                        await teams.BackgroundMemberWaitAsync(this, reason).ConfigureAwait(false);
                        preemptedTeamWait = true;
                    }
                    continue;
                }
                if (needSlot)
                {
                    acquiredSlot = await _services.Resources.AcquireTurnSlotAsync(waiting).ConfigureAwait(false);
                    continue;
                }

                waiting.ThrowIfCancellationRequested();
                if (effectiveDelivery == HostDelivery.Immediate)
                {
                    if (_services.Teams?.ReconcileOrphanSuspensions(this) == true) RefreshState();
                    _services.Teams?.PrepareTurn(this);
                }

                var retry = false;
                lock (_gate)
                {
                    if (_closed) throw new InvalidOperationException("会话已卸载。");
                    if (expectedRevision is { } expected &&
                        (_turnRevision != expected || (probedImages is { } p && Session.Chat.CurrentModel != p.Model)))
                        throw new InvalidOperationException("模型或回合已切换；请重新发送。");
                    if (probedImages is { } checkedImages)
                        VerifyImagesAllowed(checkedImages.Model, checkedImages.Declared);

                    var hasTeamWait = HasBackgroundableTeamWaitLocked();
                    var isBlockedWait = IsBlockedWaitLocked();
                    if (args.Delivery == HostDelivery.Immediate)
                    {
                        if (!_settling.IsCompleted || (hasTeamWait && isHumanClient && !_workerPending && _activity == SessionActivity.Idle))
                        {
                            retry = true;
                        }
                        else
                        {
                            RequireIdleLocked(allowExistingQueue: preemptedTeamWait);
                            effectiveDelivery = HostDelivery.Immediate;
                        }
                    }
                    else if (args.Delivery == HostDelivery.FollowUp)
                    {
                        if (_activity == SessionActivity.Cancelling)
                            throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
                        if (!_settling.IsCompleted)
                        {
                            retry = true;
                        }
                        else if (IsRunningForBusyDeliveryLocked() || isBlockedWait)
                        {
                            effectiveDelivery = HostDelivery.FollowUp;
                        }
                        else if (_inboundAdmission is not null)
                        {
                            throw new InvalidOperationException("会话正在唤醒中，请稍候再发送。");
                        }
                        else
                        {
                            RequireIdleLocked();
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) retry = true;
                        }
                    }
                    else
                    {
                        if (_activity == SessionActivity.Cancelling)
                            throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
                        if (!_settling.IsCompleted || (hasTeamWait && isHumanClient && !_workerPending && _activity == SessionActivity.Idle))
                        {
                            retry = true;
                        }
                        else if (IsRunningForBusyDeliveryLocked())
                        {
                            effectiveDelivery = HostDelivery.Steer;
                        }
                        else if (_inboundAdmission is not null)
                        {
                            throw new InvalidOperationException("会话正在唤醒中，请稍候再发送。");
                        }
                        else
                        {
                            RequireIdleLocked(allowExistingQueue: preemptedTeamWait);
                            effectiveDelivery = HostDelivery.Immediate;
                            if (acquiredSlot is null) retry = true;
                        }
                    }

                    if (!retry)
                    {
                        waiting.ThrowIfCancellationRequested();
                        if (effectiveDelivery != HostDelivery.Immediate && acquiredSlot is not null)
                        {
                            acquiredSlot.Dispose();
                            acquiredSlot = null;
                        }
                        var effectiveArgs = effectiveDelivery == args.Delivery
                            ? args
                            : args with { Delivery = effectiveDelivery };
                        _turnRevision++;
                        origin = new(client, effectiveArgs.Text.Trim(), effectiveDelivery);
                        _origins.Add(origin);
                        var wasPending = _workerPending;
                        var enqueuedWhileBlocked = effectiveDelivery == HostDelivery.FollowUp && isBlockedWait &&
                            _activity == SessionActivity.Idle && !wasPending;
                        if (!enqueuedWhileBlocked) _workerPending = true;
                        var markedHumanSideTurn = effectiveDelivery == HostDelivery.Immediate &&
                            !string.Equals(client, "cron", StringComparison.Ordinal);
                        if (markedHumanSideTurn) _services.Teams?.BeginHumanDirectTurn(Info.Id);
                        try { submitted = Submit(effectiveArgs, images); }
                        catch
                        {
                            if (markedHumanSideTurn) _services.Teams?.RollbackHumanDirectTurn(Info.Id);
                            _origins.Remove(origin);
                            _workerPending = wasPending;
                            throw;
                        }
                        if (acquiredSlot is not null)
                        {
                            ReplaceTurnSlot(acquiredSlot);
                            acquiredSlot = null;
                        }
                        break;
                    }
                }
            }
        }
        catch
        {
            acquiredSlot?.Dispose();
            throw;
        }
        try { await submitted.ConfigureAwait(false); }
        catch
        {
            if (effectiveDelivery == HostDelivery.Immediate && !string.Equals(client, "cron", StringComparison.Ordinal))
                _services.Teams?.RollbackHumanDirectTurn(Info.Id);
            var released = false;
            lock (_gate)
            {
                _origins.Remove(origin);
                if (_activity == SessionActivity.Idle && (_queue.Count == 0 || IsBlockedWaitLocked()))
                {
                    _workerPending = false;
                    released = true;
                }
            }
            if (released) ReleaseTurnSlot();
            RefreshState();
            throw;
        }
        // 提交成功可能早于用户消息落盘。立即发送在应答前就要有归属，排队和插话仍以实际开工为准。
        if (effectiveDelivery == HostDelivery.Immediate)
        {
            lock (_gate)
                if (_origins.Any(pending => ReferenceEquals(pending, origin))) _turnOwner = client;
        }
        // 先刷新 _state（使 _workerPending 立刻反映到 State.Busy），再通知 TeamRuntime；
        // 否则 HumanInputAccepted 读到旧的 State.Busy==false，会把刚启动的根会话错留在 idle 态。
        RefreshState();
        _services.Teams?.HumanInputAccepted(this,
            isDirectImmediate: effectiveDelivery == HostDelivery.Immediate && !string.Equals(client, "cron", StringComparison.Ordinal),
            isCron: string.Equals(client, "cron", StringComparison.Ordinal));
        if (effectiveDelivery == HostDelivery.Immediate)
        {
            TouchSessionMetadata();
        }
        else
        {
            // 插话/排队仅更新会话排序时间戳，异步脱钩 desktop.db 写入以免阻塞 FUI 回车响应。
            _ = Task.Run(TouchSessionMetadata);
        }
        Publish(HostProtocol.Frames.Sent, HostProtocol.ToElement(new HostSent(client, args.Text, effectiveDelivery, images.Count)));
    }

    private void TouchSessionMetadata()
    {
        try
        {
            var metadata = _services.Manager.Metadata;
            metadata.TouchSession(Info.Id);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException)
        {
            _services.Log.Write($"Touch {Info.Id}: {e.Message}");
        }
    }

    /// <summary>
    /// 附件图片里模型不收的格式（BMP、TIFF、HEIC 等）在宿主转成 PNG，超限的顺带缩小；
    /// 原生格式原样不动，保住客户端算好的内容哈希。转过的图没有客户端哈希。
    /// </summary>
    internal static (IReadOnlyList<ChatImage> Images, IReadOnlyList<string?>? Hashes) NormalizeImages(
        IReadOnlyList<ChatImage> images, IReadOnlyList<string?>? hashes)
    {
        var result = images.ToArray();
        var resultHashes = hashes?.ToArray();
        for (var i = 0; i < result.Length; i++)
        {
            if (ImageFormats.IsNativeModelMime(result[i].MimeType)) continue;
            try
            {
                var normalized = FuFuCode.Imaging.ModelImage.Normalize(Convert.FromBase64String(result[i].Data), result[i].MimeType);
                result[i] = new(Convert.ToBase64String(normalized.Bytes), normalized.MimeType);
            }
            catch (Exception error) when (error is FormatException or InvalidDataException or IOException)
            {
                throw new InvalidOperationException($"第 {i + 1} 张图片（{result[i].MimeType}）无法转码：{error.Message}", error);
            }
            if (resultHashes is not null && i < resultHashes.Length) resultHashes[i] = null;
        }
        return (result, resultHashes);
    }

    /// <summary>持锁调用，只做同步校验与提交；返回的任务在锁外等待。</summary>
    private Task Submit(HostSendArgs args, IReadOnlyList<ChatImage> images)
    {
        var chat = Session.Chat;
        var token = CancellationToken.None;
        if (chat is NativeCSharpChatSession native)
        {
            if (args.Delivery == HostDelivery.Immediate && images.Count > 0 && args.ImageHashes is { } hashes)
                return native.SendStructuredAsync(new ChatPromptPayload(args.Text, images,
                    images.Select((image, i) => new ChatInputPart(ChatInputPartKind.Image, Image: image, MimeType: image.MimeType,
                        ContentHash: i < hashes.Count ? hashes[i] : null)).ToArray()), token);
            return (args.Delivery, images.Count > 0) switch
            {
                (HostDelivery.Steer, true) => native.SteerWithImagesAsync(args.Text, images, token),
                (HostDelivery.Steer, false) => native.SteerAsync(args.Text, token),
                (HostDelivery.FollowUp, true) => native.EnqueueWithImagesAsync(args.Text, images, token),
                (HostDelivery.FollowUp, false) => native.EnqueueAsync(args.Text, token),
                (_, true) => native.SendWithImagesAsync(args.Text, images, token),
                _ => native.SendAsync(args.Text, token),
            };
        }
        if (images.Count > 0)
        {
            if (chat is not IChatAttachments attachments || !attachments.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (args.Delivery != HostDelivery.Immediate) throw new NotSupportedException("该后端不支持带图片的插话或排队。");
            return attachments.SendWithImagesAsync(args.Text, images, token);
        }
        return chat.SendAsync(args.Text, token);
    }

    private bool HasBackgroundableTeamWaitLocked() =>
        Session.Chat is NativeCSharpChatSession { HasBackgroundableTeamWait: true };

    private bool IsBlockedWaitLocked() =>
        Session.Chat is NativeCSharpChatSession { BlockedWaitingFor.Length: > 0 };

    private void RequireNotInMaintenanceLocked()
    {
        if (Session.Coordinator.IsInIdleMaintenance || _maintenance > 0)
            throw new InvalidOperationException("会话正在进行工作台操作。");
    }

    private void RequireIdleLocked(bool allowExistingQueue = false)
    {
        RequireNotInMaintenanceLocked();
        if (_workerPending || _activity != SessionActivity.Idle || (!allowExistingQueue && _queue.Count != 0))
            throw new InvalidOperationException("busy");
    }

    private bool IsRunningForBusyDeliveryLocked() =>
        _workerPending && _settling.IsCompleted && _activity != SessionActivity.Cancelling &&
        (_activity is SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying ||
         (_activity == SessionActivity.Idle && _inboundAdmission is null));

    /// <summary>人类显式将当前会话的协作等待送入后台（不杀子成员），若有已排队消息则自动启动下一条。</summary>
    public async Task<string> BackgroundWaitAsync()
    {
        string? result = null;
        if (_services.Teams is { } teams)
            result = await teams.BackgroundMemberWaitAsync(this, "人类将协作等待转入后台").ConfigureAwait(false);
        if (result is null)
            return "当前没有可转入后台的协作等待。";

        if (Session.Chat is NativeCSharpChatSession native)
        {
            var shouldStartQueue = false;
            lock (_gate)
                shouldStartQueue = !_closed && !_workerPending && _activity == SessionActivity.Idle && _queue.Count > 0;
            if (shouldStartQueue)
            {
                IDisposable? slot = null;
                try
                {
                    slot = await _services.Resources.AcquireTurnSlotAsync(_lifetime.Token).ConfigureAwait(false);
                    var started = false;
                    lock (_gate)
                    {
                        if (!_closed && !_workerPending && _activity == SessionActivity.Idle && _queue.Count > 0 &&
                            native.TryStartPendingQueue())
                        {
                            _turnRevision++;
                            _workerPending = true;
                            ReplaceTurnSlot(slot);
                            slot = null;
                            started = true;
                        }
                    }
                    if (started)
                    {
                        RefreshState();
                        _services.Teams?.HumanInputAccepted(this, isDirectImmediate: true, isCron: false);
                        return result + " 已自动开始执行排队消息。";
                    }
                }
                finally { slot?.Dispose(); }
            }
        }
        RefreshState();
        return result;
    }

    public async Task StopAsync()
    {
        lock (_gate)
        {
            _turnRevision++;
            _inboundAdmission?.Cancel();
        }
        await Session.Coordinator.StopAsync(CancellationToken.None).ConfigureAwait(false);
        Task settling;
        lock (_gate)
        {
            // 停止可能清掉了一条刚提升、还没开工的后续消息：不会再有第二条终态事件，
            // 仍需等工作线程把 Activity 放回 Idle 再宣布空闲。
            if (_settling.IsCompleted && _workerPending && _queue.Count == 0)
                _settling = SettleAsync();
            settling = _settling;
        }
        await settling.ConfigureAwait(false);
        await CancelSuspendedInteractionsAsync().ConfigureAwait(false);
        if (_services.Teams is { } teams)
            await teams.CancelMemberWaitAsync(this).ConfigureAwait(false);
        RefreshState();
    }

    public HostDequeued? DequeueLast()
    {
        if (Session.Chat is not NativeCSharpChatSession native ||
            !native.TryDequeueLast(out var text, out var wasSteering, out var stored))
            return null;
        List<ChatImage>? images = null;
        if (stored is { Count: > 0 })
        {
            images = new(stored.Count);
            foreach (var image in stored)
                if (SessionImageStore.Resolve(image) is { Length: > 0 } data) images.Add(new(data, image.MimeType));
        }
        RefreshState();
        return new(text, wasSteering, images);
    }

    public void AddContextNote(string note)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(note);
        if (Session.Chat is not NativeCSharpChatSession native) throw new NotSupportedException("当前会话不支持上下文备注。");
        native.AddUserContextNote(note);
    }

    /// <summary>在 AI 工具触发主工作区热切换并重载新会话实例后，保持原回合归属与待发队列无缝续跑。</summary>
    internal async Task ContinueAfterWorkspaceSwitchAsync(
        string? turnOwner,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> steer,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> queue,
        WorkspaceSwitchHandoff handoff)
    {
        if (Session.Chat is not NativeCSharpChatSession native) return;
        native.RestorePendingQueues(steer, queue);
        IDisposable? slot = null;
        var started = false;
        try
        {
            slot = await _services.Resources.AcquireTurnSlotAsync(_lifetime.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_closed) return;
                _turnRevision++;
                _workerPending = true;
                _turnOwner = turnOwner;
                if (native.TryContinueAfterWorkspaceSwitch())
                {
                    ReplaceTurnSlot(slot);
                    slot = null;
                    started = true;
                }
                else
                {
                    _workerPending = false;
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _services.Log.Write($"continue workspace switch {Info.Id}: {ex.Message}");
            lock (_gate)
            {
                if (_activity == SessionActivity.Idle) _workerPending = false;
            }
        }
        finally
        {
            slot?.Dispose();
        }
        if (started)
        {
            RefreshState();
            EmitNotice("info", $"主工作区已热切换至 {Info.ProjectPath}（已重载项目约定、权限与检查点）");
        }
        else if (_services.Teams is { } teams)
        {
            await teams.SettledAsync(this).ConfigureAwait(false);
        }
    }

    /// <summary>重发当前分支最后一条有文字的真实用户消息；历史不改。</summary>
    public async Task<string> RetryLastAsync(string client)
    {
        if (Session.Chat is not NativeCSharpChatSession native)
            throw new InvalidOperationException("当前会话没有 FUMO 原生发送接口，无法重试。");
        var previous = native.LastUserPrompt
            ?? throw new InvalidOperationException("当前分支没有可重发的用户文本消息，历史未修改。");
        await SendAsync(client, new HostSendArgs(Info.Id, previous)).ConfigureAwait(false);
        return previous;
    }
}
