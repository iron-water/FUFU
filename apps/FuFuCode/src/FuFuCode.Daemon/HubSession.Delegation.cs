using Fumo.Kernel;
using System.Buffers.Text;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HubSession
{
    // 与序号和订阅表共用 _gate。模型可以在不同轮次（甚至同一轮）复用 Id，线上回执号不能复用。
    private sealed record Delegation(IFrameSink Owner, string ModelCallId, HostToolCallRequest Request)
    {
        public TaskCompletionSource<PureToolResult> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Dictionary<string, Delegation> _pendingDelegatedTools = new(StringComparer.Ordinal);
    private long _lastDelegationSeq;

    private bool NeedsDelegationSnapshotLocked(IFrameSink sink, long since) =>
        since < _lastDelegationSeq && sink.Client == _services.Launches.Of(Info.Id)?.DelegationClient;

    private IFrameSink? DelegationOwnerLocked(string toolName)
    {
        var launch = _services.Launches.Of(Info.Id);
        if (launch?.DelegationClient is not { } client || client is "" or "unknown" ||
            launch.Execution is not { BlockAllTools: false, DelegatedTools: { } specs } ||
            !specs.Any(spec => spec.Name == toolName)) return null;

        // RemoteSession.CreateAsync 使用短连接创建，再以同一客户端名订阅。优先使用原连接，
        // 否则只能有一个匹配者。实际派发之后，连接归属固定，断开不转派。
        IFrameSink? only = null;
        var ambiguous = false;
        foreach (var sink in _subscribers)
        {
            if (sink.Client != client) continue;
            if (sink.ConnectionId == launch.CreatorConnection) return sink;
            if (only is not null) ambiguous = true;
            only = sink;
        }
        return ambiguous ? null : only;
    }

    internal async Task<PureToolResult> InvokeDelegatedToolAsync(PureToolCall call, CancellationToken cancellationToken)
    {
        Delegation pending;
        lock (_gate)
        {
            if (_closed || cancellationToken.IsCancellationRequested)
                return new(call.Id, false, "委派工具调用已取消。") { Cancelled = true };
            if (DelegationOwnerLocked(call.Name) is not { } owner)
                return new(call.Id, false, "委派工具没有唯一在线的所属客户端。");

            var request = new HostToolCallRequest(Guid.NewGuid().ToString("N"), call.Name, call.ArgumentsJson, owner.Client);
            pending = new(owner, call.Id, request);
            _pendingDelegatedTools.Add(request.CallId, pending);
            try { Emit(HostProtocol.Frames.ToolCall, HostProtocol.ToElement(request), owner); }
            catch
            {
                _pendingDelegatedTools.Remove(request.CallId);
                throw;
            }
        }

        using var registration = cancellationToken.Register(() =>
        {
            lock (_gate)
                FinishDelegationLocked(pending, new(call.Id, false, "委派工具调用已取消。") { Cancelled = true });
        });
        return await pending.Completion.Task.ConfigureAwait(false);
    }

    internal bool CompleteDelegatedTool(IFrameSink sender, HostToolCallResultArgs args)
    {
        if (args.SessionId != Info.Id || string.IsNullOrWhiteSpace(args.CallId) || args.Output is null) return false;
        Delegation pending;
        lock (_gate)
        {
            if (!_pendingDelegatedTools.TryGetValue(args.CallId, out var active) || !ReferenceEquals(active.Owner, sender))
                return false;
            pending = active;
        }

        // 大图片在锁外校验。只接收字节，不允许委派端以路径或附件引用指示宿主读取文件。
        var images = args.Images?.ToArray();
        if (images is not null)
            foreach (var image in images)
                if (image is not { FilePath: null, AttachmentId: null, Base64Data.Length: > 0 } ||
                    image.MimeType is not ("image/png" or "image/jpeg" or "image/webp" or "image/gif" or "image/bmp") ||
                    !Base64.IsValid(image.Base64Data.AsSpan(), out var length) || length == 0) return false;

        lock (_gate)
            return FinishDelegationLocked(pending, new(pending.ModelCallId, args.Success && !args.Cancelled, args.Output)
            {
                Images = images, ExitCode = args.ExitCode, Cancelled = args.Cancelled
            });
    }

    private bool FinishDelegationLocked(Delegation pending, PureToolResult result)
    {
        if (!_pendingDelegatedTools.Remove(pending.Request.CallId)) return false;
        pending.Completion.SetResult(result);
        Emit(HostProtocol.Frames.State, HostProtocol.ToElement(_state), pending.Owner, pending.Request.CallId);
        return true;
    }

    // 掉线时不在 Emit 的订阅循环中递归发帧。失去接收者的调用直接结束，空 owner 代表关闭整个会话。
    private void DisconnectDelegationsLocked(IFrameSink? owner)
    {
        if (_pendingDelegatedTools.Count == 0) return;
        foreach (var pending in _pendingDelegatedTools.Values.ToArray())
        {
            if (owner is not null && !ReferenceEquals(owner, pending.Owner)) continue;
            _pendingDelegatedTools.Remove(pending.Request.CallId);
            pending.Completion.SetResult(new(pending.ModelCallId, false, owner is null ? "会话已关闭。" : "委派工具所属连接已断开。")
            { Cancelled = true });
        }
    }
}
