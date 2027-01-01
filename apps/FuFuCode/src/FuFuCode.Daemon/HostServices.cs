using Fumo.Kernel;
using System.Collections.Concurrent;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>宿主内各会话共用的服务。</summary>
internal sealed class HostServices(PersistentSessionManager manager, ExtensionRuntime extensions, HostResourcePool resources, HostLog log)
{
    internal TeamRuntime? Teams { get; set; }
    internal ParticipantRegistry Participants { get; } = new(manager.Layout.Root);
    internal WorkbenchSurfaceCoordinator? Surfaces { get; set; }
    internal Func<HubSession, WorkspaceSwitchHandoff, string?,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)>,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)>, Task>? CompleteAiWorkspaceSwitchAsync { get; set; }
    public PersistentSessionManager Manager => manager;

    public ExtensionRuntime Extensions => extensions;

    public HostResourcePool Resources => resources;

    public HostLog Log => log;

    public ICredentialResolver Credentials => manager.Credentials;

    public SessionLaunches Launches { get; } = new();

    public SessionBridges Bridges { get; } = new();
}

/// <summary>
/// 打开会话的客户端带来的装载选项：工具进程环境（§8 第 6 条）、工作区检查点模式、最大迭代与可选受管执行规格。
/// <see cref="Environment"/> 为 null 时继承宿主环境；<see cref="CheckpointsMode"/> 为 null 时按项目与全局设置。
/// </summary>
internal sealed record SessionLaunch(
    IReadOnlyDictionary<string, string>? Environment,
    string? CheckpointsMode,
    int? MaxIterations = null,
    HostExecutionSpec? Execution = null)
{
    // 客户端名来自 hello，连接标识由宿主分配。均不接受工具参数或执行规格自报。
    public string? DelegationClient { get; init; }
    public Guid? CreatorConnection { get; init; }

    public static SessionLaunch? Of(IReadOnlyDictionary<string, string>? environment, string? checkpointsMode,
        int? maxIterations = null, HostExecutionSpec? execution = null) =>
        environment is null && checkpointsMode is null && maxIterations is null && execution is null
            ? null
            : new(environment is null ? null : Copy(environment), checkpointsMode, maxIterations, execution);

    private static Dictionary<string, string> Copy(IReadOnlyDictionary<string, string> source)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var copy = new Dictionary<string, string>(comparer);
        foreach (var (name, value) in source)
            if (!string.IsNullOrEmpty(name)) copy[name] = value;
        return copy;
    }
}

/// <summary>
/// 各会话的装载选项，会话装载期间固定。新建会话时还不知道会话 ID，装载期间用 <see cref="Use"/> 把选项挂在当前异步流上，
/// 绑定内核（<see cref="PersistentSessionManager.BindKernel"/>）时按会话 ID 记下。
/// </summary>
internal sealed class SessionLaunches
{
    private readonly ConcurrentDictionary<string, SessionLaunch> _sessions = new(StringComparer.Ordinal);
    private readonly AsyncLocal<SessionLaunch?> _loading = new();

    /// <summary>装载期间生效；返回值释放后恢复。</summary>
    public IDisposable Use(SessionLaunch? launch)
    {
        var previous = _loading.Value;
        _loading.Value = launch;
        return new Restore(this, previous);
    }

    /// <summary>重装时可替换进程环境和检查点设置，不能通过普通订阅覆盖受管工具与执行限制。</summary>
    public SessionLaunch? Bind(string sessionId)
    {
        var known = Of(sessionId);
        if (_loading.Value is not { } loading) return known;
        if (loading.Execution is null && known?.Execution?.DelegatedTools is { Count: > 0 })
            loading = known with { Environment = loading.Environment, CheckpointsMode = loading.CheckpointsMode ?? known.CheckpointsMode };
        return _sessions[sessionId] = loading;
    }

    public SessionLaunch? Of(string sessionId) => _sessions.TryGetValue(sessionId, out var known) ? known : null;

    /// <summary>空闲卸载不保留进程环境。委派工具与约束在本宿主进程内随会话保留，删除时统一清理。</summary>
    public void Unload(string sessionId)
    {
        if (Of(sessionId) is not { } current) return;
        if (current.Execution?.DelegatedTools is { Count: > 0 })
            _sessions.TryUpdate(sessionId, current with { Environment = null }, current);
        else
            _sessions.TryRemove(new KeyValuePair<string, SessionLaunch>(sessionId, current));
    }

    public void Forget(string sessionId) => _sessions.TryRemove(sessionId, out _);

    private sealed class Restore(SessionLaunches owner, SessionLaunch? previous) : IDisposable
    {
        public void Dispose() => owner._loading.Value = previous;
    }
}

/// <summary>
/// 会话级反向桥接：把内核产生的每轮检查点通知与受管客户端委派工具调用转发给对应的活 <see cref="HubSession"/>。
/// 宿主本身不认识具体领域，仅按声明的 <see cref="HostToolSpec"/> 登记通用能力。
/// </summary>
internal sealed class SessionBridges
{
    private readonly ConcurrentDictionary<string, HubSession> _sessions = new(StringComparer.Ordinal);

    public void Attach(string sessionId, HubSession session) => _sessions[sessionId] = session;

    public void Detach(string sessionId, HubSession session) =>
        _sessions.TryRemove(new KeyValuePair<string, HubSession>(sessionId, session));

    public void NotifyCheckpoint(string sessionId, string workingDirectory, string checkpointId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
            session.EmitCheckpoint(workingDirectory, checkpointId);
    }

    public ICapabilityProvider CreateDelegatedProvider(string sessionId, IReadOnlyList<HostToolSpec> specs) =>
        new DelegatedCapabilityProvider(this, sessionId, specs);

    private Task<PureToolResult> InvokeToolAsync(string sessionId, PureToolCall call, CancellationToken ct)
    {
        if (!_sessions.TryGetValue(sessionId, out var session))
            return Task.FromResult(new PureToolResult(call.Id, false, "托管工具所属的会话未连接。"));
        return session.InvokeDelegatedToolAsync(call, ct);
    }

    private sealed class DelegatedCapabilityProvider(
        SessionBridges bridges,
        string sessionId,
        IReadOnlyList<HostToolSpec> specs) : ICapabilityProvider
    {
        public IEnumerable<Capability> Capabilities => specs.Select(spec =>
        {
            var definition = new PureToolDefinition(spec.Name, spec.Description, spec.ParametersJsonSchema);
            var readOnly = (spec.Effects & ~ToolEffect.Read) == 0;
            var descriptor = new CapabilityDescriptor(definition, spec.Effects, TrustTier.Kernel)
            {
                Source = ToolSource.Delegated,
                Origin = "host:delegated",
                TracksOwnCheckpoints = spec.TracksOwnCheckpoints,
                Resources = [new("delegated:" + sessionId, readOnly ? ResourceAccess.Read : ResourceAccess.Exclusive)]
            };
            return new Capability(descriptor, (call, ct) => bridges.InvokeToolAsync(sessionId, call, ct));
        });
    }
}
