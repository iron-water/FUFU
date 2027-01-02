using System.Collections.Concurrent;
using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主进程里全部活会话的唯一持有者。会话按需从磁盘装载；没有订阅者、没在跑、没被命令钉住，
/// 且闲置超过宽限期才卸载。单会话装卸按 <c>sessionId</c> 分片串行（多会话重启重连可完全并发装载），
/// 跨会话/全局操作（项目重定位、团队重绑、宿主退出）通过读写屏障独占互斥。
/// </summary>
internal sealed partial class SessionHub : IAsyncDisposable, IBrowserSessionHost
{
    private readonly HostServices services;
    private readonly TimeSpan idleGrace;
    private readonly AsyncHubBarrier _barrier = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _sessionGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HubSession> _live = new(StringComparer.Ordinal);
    private readonly AdaptiveIdleReclaimer _reclaimer;
    private volatile string? _focusedSessionId;
    private bool _disposed;

    private async Task<IDisposable> EnterSessionAsync(string sessionId, CancellationToken ct)
    {
        var shared = await _barrier.EnterSharedAsync(ct).ConfigureAwait(false);
        var gate = _sessionGates.GetOrAdd(sessionId, static _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            return new CompositeLease(shared, gate);
        }
        catch
        {
            shared.Dispose();
            throw;
        }
    }

    private sealed class CompositeLease(IDisposable outer, SemaphoreSlim inner) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { inner.Release(); }
            finally { outer.Dispose(); }
        }
    }

    /// <summary>写者优先的异步读写屏障：不同会话的装载/订阅/卸载可并发进入，全局重定位/关机独占等待。</summary>
    private sealed class AsyncHubBarrier
    {
        private readonly Lock _sync = new();
        private int _readers;
        private bool _writerActive;
        private int _waitingWriters;
        private readonly Queue<Waiter> _readerWaiters = new();
        private readonly Queue<Waiter> _writerWaiters = new();

        private sealed class Waiter
        {
            public readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool Canceled;
        }

        public Task<IDisposable> EnterSharedAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Waiter waiter;
            lock (_sync)
            {
                if (!_writerActive && _waitingWriters == 0)
                {
                    _readers++;
                    return Task.FromResult<IDisposable>(new Lease(this, exclusive: false));
                }
                waiter = new Waiter();
                _readerWaiters.Enqueue(waiter);
            }
            return WaitAsync(waiter, exclusive: false, ct);
        }

        public Task<IDisposable> EnterExclusiveAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Waiter waiter;
            lock (_sync)
            {
                if (!_writerActive && _readers == 0)
                {
                    _writerActive = true;
                    return Task.FromResult<IDisposable>(new Lease(this, exclusive: true));
                }
                _waitingWriters++;
                waiter = new Waiter();
                _writerWaiters.Enqueue(waiter);
            }
            return WaitAsync(waiter, exclusive: true, ct);
        }

        private async Task<IDisposable> WaitAsync(Waiter waiter, bool exclusive, CancellationToken ct)
        {
            using var reg = ct.CanBeCanceled
                ? ct.Register(() => OnCanceled(waiter, exclusive))
                : default;
            await waiter.Ready.Task.ConfigureAwait(false);
            return new Lease(this, exclusive);
        }

        private void OnCanceled(Waiter waiter, bool exclusive)
        {
            List<Waiter>? toWake = null;
            lock (_sync)
            {
                if (waiter.Ready.Task.IsCompleted) return;
                waiter.Canceled = true;
                if (exclusive)
                {
                    _waitingWriters--;
                    if (!_writerActive && _waitingWriters == 0)
                        toWake = DrainReadersLocked();
                }
            }
            waiter.Ready.TrySetCanceled();
            if (toWake is not null)
                foreach (var r in toWake) r.Ready.TrySetResult();
        }

        private void ExitShared()
        {
            Waiter? nextWriter = null;
            lock (_sync)
            {
                if (--_readers == 0)
                    nextWriter = DequeueNextWriterLocked();
            }
            nextWriter?.Ready.TrySetResult();
        }

        private void ExitExclusive()
        {
            Waiter? nextWriter = null;
            List<Waiter>? readers = null;
            lock (_sync)
            {
                _writerActive = false;
                nextWriter = DequeueNextWriterLocked();
                if (nextWriter is null)
                    readers = DrainReadersLocked();
            }
            if (nextWriter is not null)
                nextWriter.Ready.TrySetResult();
            else if (readers is not null)
                foreach (var r in readers) r.Ready.TrySetResult();
        }

        private Waiter? DequeueNextWriterLocked()
        {
            while (_writerWaiters.Count > 0)
            {
                var candidate = _writerWaiters.Dequeue();
                if (candidate.Canceled) continue;
                _waitingWriters--;
                _writerActive = true;
                return candidate;
            }
            return null;
        }

        private List<Waiter>? DrainReadersLocked()
        {
            List<Waiter>? woken = null;
            while (_readerWaiters.Count > 0)
            {
                var candidate = _readerWaiters.Dequeue();
                if (candidate.Canceled) continue;
                _readers++;
                (woken ??= []).Add(candidate);
            }
            return woken;
        }

        private sealed class Lease(AsyncHubBarrier owner, bool exclusive) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (exclusive) owner.ExitExclusive();
                else owner.ExitShared();
            }
        }
    }

    public SessionHub(HostServices services, TimeSpan idleGrace)
    {
        this.services = services;
        this.idleGrace = idleGrace;
        Teams = new TeamRuntime(this, services);
        services.CompleteAiWorkspaceSwitchAsync = CompleteAiWorkspaceSwitchAsync;
        _reclaimer = new AdaptiveIdleReclaimer(
            () => AnyBusy,
            LiveSessionCount,
            trimCachesAction: aggressive => Fumo.Coding.CodingResourceCaches.Trim(aggressive));
    }

    internal void NoteLargePayloadBytes(long bytes) => _reclaimer.NoteBurstBytes(bytes);

    internal TeamRuntime Teams { get; }
    public PersistentSessionManager Manager => services.Manager;
    public string? FocusedSessionId => _focusedSessionId;

    /// <summary>记录最近聚焦的会话并同步无头扩展的当前项目上下文（H5 computer-use / H7 浏览器发送目标）。</summary>
    public void SetFocused(string sessionId, string? projectPath = null)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return;
        _focusedSessionId = sessionId;
        var resolved = projectPath;
        if (string.IsNullOrWhiteSpace(resolved))
        {
            if (FindLive(sessionId) is { } live)
            {
                resolved = live.Info.ProjectPath;
            }
            else if (services.Manager.Metadata.TryGetSession(sessionId) is { } record)
            {
                try { resolved = services.Manager.Metadata.GetProject(record.ProjectId).Path; }
                catch (KeyNotFoundException) { }
            }
        }
        if (!string.IsNullOrWhiteSpace(resolved))
            _ = services.Extensions.SetProjectAsync(resolved);
        services.Surfaces?.NotifyChanged();
    }

    internal HubSession? FindFocusedInteractiveSession()
    {
        var focused = _focusedSessionId;
        var sessions = SnapshotLive();
        return sessions.FirstOrDefault(s => s.Info.Id == focused && s.SubscriberCount > 0)
            ?? sessions.FirstOrDefault(s => s.SubscriberCount > 0);
    }

    public bool TryNotifyFocused(string kind, string text)
    {
        var target = FindFocusedInteractiveSession();
        if (target is null) return false;
        target.EmitNotice(kind, text);
        return true;
    }

    public bool TryNotifySession(string sessionId, string kind, string text)
    {
        if (FindLive(sessionId) is not { SubscriberCount: > 0 } live) return false;
        live.EmitNotice(kind, text);
        return true;
    }

    public async Task<HubSession> SubscribeAsync(HostSubscribeArgs args, IFrameSink sink, Func<HostSubscribeResult, bool> respond,
        CancellationToken cancellationToken)
    {
        services.Manager.Settings.ReloadIfChanged();
        var configuredSettings = services.Manager.Settings.Current;
        var configuredEndpoint = configuredSettings.Endpoint;
        HubSession? existing;
        lock (_live) _live.TryGetValue(args.SessionId, out existing);
        if (existing is not null && configuredEndpoint is { BaseUrl.Length: > 0 } &&
            !string.IsNullOrWhiteSpace(configuredEndpoint.ResolveModelId(configuredSettings.SelectedModel)) &&
            existing.NeedsEndpointSync(configuredEndpoint))
            await existing.SyncEndpointIfIdleAsync(configuredEndpoint, cancellationToken).ConfigureAwait(false);

        HubSession session;
        IDisposable pin;
        using (await EnterSessionAsync(args.SessionId, cancellationToken).ConfigureAwait(false))
        {
            session = await GetOrLoadLockedAsync(args.SessionId, SessionLaunch.Of(args.Environment, args.CheckpointsMode),
                cancellationToken).ConfigureAwait(false);
            pin = session.Pin();
        }
        try
        {
            await session.SubscribeAsync(sink, args.Epoch, args.Since, respond, cancellationToken).ConfigureAwait(false);
            SetFocused(session.Info.Id, session.Info.ProjectPath);
            return session;
        }
        finally
        {
            pin.Dispose();
        }
    }

    /// <summary>取得活会话并钉住；调用方用完释放返回的钉。</summary>
    async Task<(IBrowserSessionCommands Session, IDisposable Pin)> IBrowserSessionHost.AcquireAsync(
        string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return (session, pin);
    }

    public async Task<(HubSession Session, IDisposable Pin)> AcquireAsync(string sessionId, CancellationToken cancellationToken)
    {
        using (await EnterSessionAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            var session = await GetOrLoadLockedAsync(sessionId, null, cancellationToken).ConfigureAwait(false);
            return (session, session.Pin());
        }
    }

    /// <summary>新建会话；模式 / 模型 / 思考级别在交给任何客户端之前设好并落盘，任一步失败就不留下这条会话的活实例。</summary>
    public Task<HostSessionInfo> CreateAsync(HostCreateArgs args, CancellationToken cancellationToken, bool focus = true) =>
        CreateCoreAsync(args, cancellationToken, focus, null);

    internal Task<HostSessionInfo> CreateForClientAsync(HostCreateArgs args, IFrameSink creator, CancellationToken cancellationToken) =>
        CreateCoreAsync(args, cancellationToken, true, creator);

    private async Task<HostSessionInfo> CreateCoreAsync(HostCreateArgs args, CancellationToken cancellationToken, bool focus,
        IFrameSink? creator)
    {
        var manager = services.Manager;
        manager.Settings.ReloadIfChanged();
        var path = AppDataLayout.NormalizeProjectPath(args.ProjectPath);
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException($"项目目录不存在：{path}");
        if (manager.GetProjectTrustStatus(path).RequiresDecision)
        {
            if (!args.Trust) throw new InvalidOperationException("project-trust-required");
            manager.SetProjectTrustDecision(path, ProjectTrustDecision.Trust);
        }
        if (!string.IsNullOrWhiteSpace(args.Backend)) BackendCapabilities.Parse(args.Backend);
        HubSession session;
        using (await _barrier.EnterSharedAsync(cancellationToken).ConfigureAwait(false))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            PersistentSession created;
            var launch = SessionLaunch.Of(args.Environment, args.CheckpointsMode, args.MaxIterations, args.Execution);
            if (launch?.Execution?.DelegatedTools is { Count: > 0 } && creator is not null)
                launch = launch with { DelegationClient = creator.Client, CreatorConnection = creator.ConnectionId };
            using (services.Launches.Use(launch))
                created = await manager.CreateAsync(path, args.Name, cancellationToken).ConfigureAwait(false);
            session = Track(created);
        }

        try
        {
            using (session.Pin())
            {
                if (args.AdditionalDirectories is { Count: > 0 } extraDirs)
                    session.SetDirectories(extraDirs);
                await session.ConfigureAsync(args.Model, args.ThinkingLevel, args.ExecutionMode, cancellationToken,
                        args.MaxIterations, args.Execution?.Workspace?.RestoreCheckpointId)
                    .ConfigureAwait(false);
            }
        }
        catch
        {
            await RemoveAsync(session, () => true).ConfigureAwait(false);
            throw;
        }
        ScheduleIdleCheck(session, allowImmediateReclaim: false);
        if (focus) SetFocused(session.Info.Id, session.Info.ProjectPath);
        return session.Info;
    }

    public async Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(string sessionId, CancellationToken cancellationToken)
    {
        var (session, pin) = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        using (pin) return await session.ForkPointsAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 分叉出新会话并由宿主持有，工具环境沿用父会话。原生会话分叉后父会话照常可用；Pi 系后端把运行中的进程交给子会话，
    /// 父会话的活实例随之作废，这里把它卸载，订阅者收到 closed 帧后重新订阅即重新装载。
    /// </summary>
    public async Task<HostForkResult> ForkAsync(HostForkArgs args, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(args.EntryId);
        var (parent, pin) = await AcquireAsync(args.SessionId, cancellationToken).ConfigureAwait(false);
        SessionForkResult? fork = null;
        try
        {
            fork = await parent.ForkAsync(args.EntryId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            pin.Dispose();
            if (fork is not null && parent.Session.Session.Backend != BackendId.NativeCSharp) await RetireAsync(parent).ConfigureAwait(false);
        }

        var child = await AdoptAsync(fork.Session).ConfigureAwait(false);
        return new(child.Info, fork.ParentSessionId, fork.ForkEntryId);
    }

    public IReadOnlyList<ProjectInventoryEntry> ListProjects() =>
        ProjectRelocation.ListProjects(services.Manager.Layout, services.Manager.Metadata);

    /// <summary>
    /// 在宿主独占闸门下原子删除会话（消除 CLI 先 status 再本地删盘的 TOCTOU 竞态）：
    /// 拒绝删除运行中、已订阅、有浏览器连接或仍属活跃 Labmem 团队的会话；自动卸载零订阅空闲实例后执行删除。
    /// </summary>
    public async Task DeleteSessionAsync(HostDeleteSessionArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(args.ProjectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(args.SessionId);
        using (await _barrier.EnterExclusiveAsync(cancellationToken).ConfigureAwait(false))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            HubSession? idleToUnload = null;
            lock (_live)
            {
                if (_live.TryGetValue(args.SessionId, out var live))
                {
                    if (live.Busy || live.SubscriberCount > 0 || live.HasBrowserSubscribers)
                        throw new InvalidOperationException("Session is currently open in FumoHost; close or wait for idle unload before deleting.");
                    idleToUnload = live;
                }
            }
            if (Teams.FindTeamForMember(args.SessionId) is { } team &&
                team.Members.Any(m => string.Equals(m.Id, args.SessionId, StringComparison.Ordinal) && m.State is "running" or "waiting"))
            {
                throw new InvalidOperationException("Session is currently active in a Labmem team; stop or retire it before deleting.");
            }
            if (idleToUnload is not null)
            {
                lock (_live) _live.Remove(idleToUnload.Info.Id);
                services.Launches.Unload(idleToUnload.Info.Id);
                await idleToUnload.DisposeAsync().ConfigureAwait(false);
            }
            SessionDeletion.Delete(services.Manager.Layout, services.Manager.Metadata, args.ProjectPath, args.SessionId);
        }
    }

    /// <summary>
    /// 在宿主唯一闸门下执行或预演项目重定位：拒绝存在活跃/已订阅会话或运行中 Labmem 团队的迁移，
    /// 自动卸载零订阅空闲会话后再原子更新元数据、标记文件、检查点库与安全策略。
    /// </summary>
    public async Task<ProjectRelocationResult> RelocateProjectAsync(HostProjectRelocateArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        var metadata = services.Manager.Metadata;
        using (await _barrier.EnterExclusiveAsync(cancellationToken).ConfigureAwait(false))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var source = ProjectRelocation.ResolveSourceProject(metadata, args.OldPathOrId);
            var oldFull = AppDataLayout.NormalizePathWithoutExistence(source.Path);
            var newFull = args.DryRun
                ? AppDataLayout.NormalizePathWithoutExistence(args.NewPath)
                : (Directory.Exists(args.NewPath)
                    ? AppDataLayout.NormalizeProjectPath(args.NewPath)
                    : throw new DirectoryNotFoundException($"目标项目目录不存在，请先在磁盘上完成目录改名或移动后再执行迁移：{AppDataLayout.NormalizePathWithoutExistence(args.NewPath)}"));
            var oldKey = AppDataLayout.PathKey(oldFull);
            var newKey = AppDataLayout.PathKey(newFull);
            if (string.Equals(oldKey, newKey, StringComparison.Ordinal))
                throw new ArgumentException($"新旧项目路径相同，无需迁移：{newFull}");

            var existingTarget = metadata.TryGetProjectByPathWithoutExistence(newFull);
            var affectedProjectIds = new HashSet<string>(StringComparer.Ordinal) { source.Id };
            var affectedSessionIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in metadata.ListSessions(source.Id))
            {
                affectedProjectIds.Add(s.ProjectId);
                affectedSessionIds.Add(s.Id);
            }
            if (existingTarget is not null)
            {
                affectedProjectIds.Add(existingTarget.Id);
                foreach (var s in metadata.ListSessions(existingTarget.Id))
                {
                    affectedProjectIds.Add(s.ProjectId);
                    affectedSessionIds.Add(s.Id);
                }
            }

            var liveSnapshot = SnapshotLive();
            var activeBlockers = new List<string>();
            var idleToUnload = new List<HubSession>();
            var hostOwnedAffectedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var live in liveSnapshot)
            {
                var matchesProject = affectedProjectIds.Contains(live.Info.ProjectId) ||
                    string.Equals(AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(live.Info.ProjectPath)), oldKey, StringComparison.Ordinal);
                var dirs = live.State.AdditionalDirectories ?? live.Info.AdditionalDirectories;
                var matchesAdditionalDir = dirs is { Count: > 0 } && dirs.Any(d =>
                    string.Equals(AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(d.Path)), oldKey, StringComparison.Ordinal));
                if (!matchesProject && !matchesAdditionalDir) continue;

                hostOwnedAffectedIds.Add(live.Info.Id);
                if (live.Busy || live.SubscriberCount > 0 || live.HasBrowserSubscribers)
                {
                    var reasons = new List<string>();
                    if (live.Busy) reasons.Add("运行中");
                    if (live.SubscriberCount > 0) reasons.Add($"{live.SubscriberCount} 个客户端订阅");
                    if (live.HasBrowserSubscribers) reasons.Add("浏览器端连接");
                    activeBlockers.Add($"{live.Info.Id} ({string.Join("/", reasons)})");
                }
                else
                {
                    idleToUnload.Add(live);
                }
            }

            var activeTeams = new List<string>();
            foreach (var team in Teams.List())
            {
                var hitsTeam = team.Members.Any(m =>
                    m.State is "running" or "waiting" &&
                    (affectedSessionIds.Contains(m.Id) ||
                     (!string.IsNullOrWhiteSpace(m.Project) &&
                      string.Equals(AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(m.Project)), oldKey, StringComparison.Ordinal))));
                if (hitsTeam) activeTeams.Add(team.Id);
            }

            var hostWarnings = new List<string>();
            if (activeBlockers.Count > 0)
            {
                var msg = $"有 {activeBlockers.Count} 条受影响会话正在打开或运行（{string.Join("、", activeBlockers)}），请先关闭对应会话窗口或等待回合结束后再迁移。";
                if (!args.DryRun) throw new InvalidOperationException(msg);
                hostWarnings.Add("预检提示：" + msg);
            }
            if (activeTeams.Count > 0)
            {
                var msg = $"有 {activeTeams.Count} 个活跃 Labmem 团队正在旧项目上运行（{string.Join("、", activeTeams)}），请先结束团队后再迁移。";
                if (!args.DryRun) throw new InvalidOperationException(msg);
                hostWarnings.Add("预检提示：" + msg);
            }

            if (!args.DryRun && idleToUnload.Count > 0)
            {
                lock (_live)
                    foreach (var idle in idleToUnload) _live.Remove(idle.Info.Id);
                foreach (var idle in idleToUnload)
                {
                    services.Launches.Unload(idle.Info.Id);
                    try { await idle.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception e) { services.Log.Write("relocate unload " + idle.Info.Id + " failed: " + e.Message); }
                }
            }

            var result = ProjectRelocation.Relocate(
                services.Manager.Layout,
                args.OldPathOrId,
                args.NewPath,
                new ProjectRelocationOptions(args.Merge, args.DryRun),
                metadata,
                hostOwnedSessionIds: args.DryRun ? hostOwnedAffectedIds : null);

            if (!args.DryRun)
            {
                var extPath = services.Extensions.Project.Path;
                if (!string.IsNullOrWhiteSpace(extPath) &&
                    string.Equals(AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(extPath)), oldKey, StringComparison.Ordinal))
                {
                    await services.Extensions.SetProjectAsync(result.NewPath).ConfigureAwait(false);
                }
                services.Surfaces?.NotifyChanged();
            }

            if (hostWarnings.Count > 0)
                result = result with { Warnings = [.. hostWarnings, .. result.Warnings] };
            return result;
        }
    }

    public IReadOnlyList<HostSessionInfo> List(string? projectPath)
    {
        var metadata = services.Manager.Metadata;
        var filter = string.IsNullOrWhiteSpace(projectPath) ? null : AppDataLayout.NormalizeProjectPath(projectPath);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var projectMap = metadata.ListProjects().ToDictionary(p => p.Id, p => p, StringComparer.Ordinal);
        var rows = new List<(ProjectRecord Project, SessionRecord Session)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var project in projectMap.Values)
        {
            if (filter is not null && !comparer.Equals(project.Path, filter)) continue;
            foreach (var session in metadata.ListSessions(project.Id))
            {
                if (seen.Add(session.Id))
                    rows.Add((project, session));
            }
        }

        if (filter is not null)
        {
            foreach (var session in metadata.ListSessionsByAdditionalDirectory(filter))
            {
                if (!seen.Add(session.Id)) continue;
                var proj = projectMap.GetValueOrDefault(session.ProjectId);
                if (proj is null)
                {
                    try { proj = metadata.GetProject(session.ProjectId); }
                    catch (KeyNotFoundException) { continue; }
                }
                rows.Add((proj, session));
            }
            rows.Sort((a, b) => b.Session.LastOpened.CompareTo(a.Session.LastOpened));
        }

        var dirMap = metadata.ListSessionDirectoriesMap(rows.Select(r => r.Session.Id));
        var importMap = metadata.MapSessionImportsBySessionId();
        return rows.Select(r => new HostSessionInfo(
            r.Session.Id,
            r.Project.Id,
            r.Project.Path,
            SessionTitles.Display(r.Session),
            BackendCapabilities.StorageId(r.Session.Backend),
            r.Session.ParentSessionId,
            dirMap.GetValueOrDefault(r.Session.Id))
        {
            SourceAgent = importMap.GetValueOrDefault(r.Session.Id)?.SourceAgent,
        })
            .ToArray();
    }

    // HubSession 在持有会话锁时会通过 LiveSessionCount 读取 _live（结算、发帧）。
    // _live 锁只保护成员表，读取 Busy、State、SubscriberCount 等会话属性前必须释放它。
    private HubSession[] SnapshotLive()
    {
        lock (_live) return [.. _live.Values];
    }

    public IReadOnlyList<HostLiveSession> Live() =>
        SnapshotLive().Select(s => new HostLiveSession(s.Info.Id, s.State.Activity, s.SubscriberCount, s.Busy)).ToArray();

    public IReadOnlyList<HostLiveSessionOverview> LiveOverviews(
        IReadOnlyDictionary<string, List<HostSessionTeamRef>> teamIndex)
    {
        return SnapshotLive()
            .Select(s => s.ReadOverview(teamIndex.TryGetValue(s.Info.Id, out var refs) ? refs : []))
            .OrderByDescending(s => s.Busy)
            .ThenByDescending(s => s.PendingApprovals + s.PendingDialogs)
            .ThenBy(s => s.ProjectPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Id, StringComparer.Ordinal)
            .ToArray();
    }

    public HostPendingApprovalsSnapshot ListPendingApprovals(string? sessionId = null)
    {
        HubSession[] sessions;
        lock (_live)
        {
            sessions = string.IsNullOrWhiteSpace(sessionId)
                ? [.. _live.Values]
                : _live.TryGetValue(sessionId, out var matched) ? [matched] : [];
        }
        var approvals = new List<HostPendingApprovalEntry>();
        var dialogs = new List<HostPendingDialogEntry>();
        foreach (var session in sessions)
        {
            var (pendingApprovals, pendingDialogs) = session.PendingInteractionSnapshot();
            foreach (var a in pendingApprovals)
                approvals.Add(new(session.Info.Id, session.Info.ProjectPath, session.Info.Name, a));
            foreach (var d in pendingDialogs)
                dialogs.Add(new(session.Info.Id, session.Info.ProjectPath, session.Info.Name, d));
        }
        return new(approvals, dialogs);
    }

    internal HubSession? FindLive(string sessionId)
    {
        lock (_live) return _live.GetValueOrDefault(sessionId);
    }

    internal HubSession? FindActiveLive()
    {
        var sessions = SnapshotLive();
        HubSession? singleRunning = null;
        var runningCount = 0;
        foreach (var session in sessions)
        {
            if (session.State.Activity == FuFuCode.App.Abstractions.SessionActivity.Running)
            {
                singleRunning = session;
                runningCount++;
            }
        }
        if (runningCount == 1) return singleRunning;
        var focused = _focusedSessionId;
        return sessions.FirstOrDefault(s => s.Info.Id == focused) ?? singleRunning ?? sessions.FirstOrDefault();
    }

    internal Task UnloadIfIdleAsync(string sessionId) =>
        FindLive(sessionId) is { } live ? UnloadIfIdleAsync(live) : Task.CompletedTask;

    // Commit the new bindings while no Acquire/Subscribe can observe a stale generation. Failure before
    // commit leaves the old sessions intact; once committed, cancellation must not interrupt retirement.
    internal async Task<TeamResult> RebindIdleAsync(string[] ids, bool loadTarget,
        Func<IReadOnlyDictionary<string, HubSession>, TeamResult> commit, CancellationToken token, Action? afterUnload = null)
    {
        using (await _barrier.EnterExclusiveAsync(token).ConfigureAwait(false))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (loadTarget) await GetOrLoadLockedAsync(ids[0], null, token).ConfigureAwait(false);
            var live = new Dictionary<string, HubSession>(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (FindLive(id) is not { } session) continue;
                if (session.Busy || session.Session.Chat.Activity != FuFuCode.App.Abstractions.SessionActivity.Idle ||
                    session.State.BackgroundCommands.Count != 0 ||
                    session.Session.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog { IsBlocked: true } })
                    throw new InvalidOperationException("busy");
                live.Add(id, session);
            }
            token.ThrowIfCancellationRequested();
            var result = commit(live);
            lock (_live)
                foreach (var id in live.Keys) _live.Remove(id);
            foreach (var session in live.Values)
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception e) { services.Log.Write("retire " + session.Info.Id + " failed: " + e.Message); }
            }
            afterUnload?.Invoke();
            return result;
        }
    }

    /// <summary>刷新设置并安全卸载空闲会话；所有订阅者随后收到 closed 帧并按新配置重装。</summary>
    public async Task RestartAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        services.Manager.Settings.ReloadIfChanged();
        var live = FindLive(sessionId);
        if (live is null) return;
        if (live.Busy) throw new InvalidOperationException("busy");
        using (await EnterSessionAsync(sessionId, cancellationToken).ConfigureAwait(false))
        {
            // 按会话分片串行装卸与 Pin 准入，复核实例和忙态时无需嵌套 _live 与会话锁。
            if (_disposed || !ReferenceEquals(FindLive(sessionId), live)) return;
            if (live.Busy) throw new InvalidOperationException("busy");
            lock (_live) _live.Remove(sessionId);
            await live.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void EnsureSessionWorkspaceSwitchAllowed(string sessionId)
    {
        var member = Teams.Binding(sessionId);
        if (member is { OperatorId: not null } || member is { ForkKey: not null })
            throw new InvalidOperationException("受管团队子成员或隔离分叉工作区会话不支持切换主工作区。");

        if (Teams.FindTeamForMember(sessionId) is { } team)
        {
            // 仅检查除当前会话本身之外的其他成员：根会话在 AI 工具回合内触发热切换时，自身在团队中的状态天然为 running，不能自我阻塞。
            var activeOthers = team.Members
                .Where(m => !string.Equals(m.Id, sessionId, StringComparison.Ordinal) && m.State is "running" or "waiting")
                .ToArray();
            if (activeOthers.Length > 0)
                throw new InvalidOperationException(
                    $"当前会话正关联运行中的 Labmem 团队（{team.Id}，仍有 {activeOthers.Length} 个其他成员处于运行/等待状态），请先结束或停止其他成员后再切换主工作区。");
        }
    }

    /// <summary>供 AI 工具（workspace(action="switch") / kernel(set_permission, session.workspace)）在回合内校验并受理主工作区热切换。</summary>
    internal Task<WorkspaceSwitchOutcome> PrepareAiWorkspaceSwitchAsync(
        string sessionId,
        WorkspaceSwitchRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            EnsureSessionWorkspaceSwitchAllowed(sessionId);
            var metadata = services.Manager.Metadata;
            var session = metadata.GetSession(sessionId);
            if (session.Backend != BackendId.NativeCSharp)
                return Task.FromResult(new WorkspaceSwitchOutcome(false, "仅 FUMO 原生会话支持热切换主工作区。"));

            var oldProject = metadata.GetProject(session.ProjectId);
            if (FindLive(sessionId) is { } live && live.State.BackgroundCommands.Count > 0)
                return Task.FromResult(new WorkspaceSwitchOutcome(false, "当前会话仍有运行中的后台命令，请等待或停止后再切换主工作区。"));

            var targetPath = SessionPrimaryWorkspaceSwitch.ResolveTargetPath(
                metadata, sessionId, oldProject.Path, request.PathOrAlias);
            var oldKey = AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(oldProject.Path));
            var targetKey = AppDataLayout.PathKey(targetPath);
            if (string.Equals(oldKey, targetKey, StringComparison.Ordinal))
            {
                return Task.FromResult(new WorkspaceSwitchOutcome(
                    Success: true,
                    Message: $"当前主工作区已经是 {targetPath}，无需切换。",
                    PreviousWorkspace: oldProject.Path,
                    NewWorkspace: targetPath,
                    PendingHandoff: false));
            }

            var trust = ProjectTrustState.Inspect(metadata, services.Manager.Layout.Root, targetPath);
            if (trust.RequiresDecision)
            {
                var names = string.Join("、", trust.ProtectedResources.Select(p => Path.GetFileName(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
                return Task.FromResult(new WorkspaceSwitchOutcome(
                    Success: false,
                    Message: $"目标项目 '{targetPath}' 包含受保护配置（{names}）且尚未由人类确认信任。请提示人类执行 `/dir switch \"{targetPath}\"` 完成信任确认后再切入。"));
            }

            var keepNote = request.KeepOldAsAdditional ? "（原主工作区将保留为附加目录）" : "（原主工作区检查点已独立保留，可随时切回）";
            return Task.FromResult(new WorkspaceSwitchOutcome(
                Success: true,
                Message: $"已受理主工作区热切换：{oldProject.Path} → {targetPath}{keepNote}。即将重载目标项目约定、权限与 Starry 检查点库并继续执行。",
                PreviousWorkspace: oldProject.Path,
                NewWorkspace: targetPath,
                PendingHandoff: true));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DirectoryNotFoundException
            or KeyNotFoundException or NotSupportedException or IOException)
        {
            return Task.FromResult(new WorkspaceSwitchOutcome(false, ex.Message));
        }
    }

    /// <summary>单会话主工作区热切换（供 FUI /dir switch、CLI dirs switch、App 与 BrowserRelay 调用）：保留会话 ID、上下文、历史与计费，无须重启 FUI 或宿主。</summary>
    public async Task<HostSwitchDirectoryResult> SwitchPrimaryDirectoryAsync(
        HostSwitchDirectoryArgs args,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(args.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(args.Path);

        services.Manager.Settings.ReloadIfChanged();
        var metadata = services.Manager.Metadata;
        var layout = services.Manager.Layout;

        HubSession newSession;
        SessionWorkspaceSwitchResult switched;
        using (await EnterSessionAsync(args.SessionId, cancellationToken).ConfigureAwait(false))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureSessionWorkspaceSwitchAllowed(args.SessionId);

            var record = metadata.GetSession(args.SessionId);
            if (record.Backend != BackendId.NativeCSharp)
                throw new NotSupportedException("仅 FUMO 原生会话支持热切换主工作区。");

            var oldProject = metadata.GetProject(record.ProjectId);
            var targetPath = SessionPrimaryWorkspaceSwitch.ResolveTargetPath(
                metadata, args.SessionId, oldProject.Path, args.Path);

            var oldKey = AppDataLayout.PathKey(AppDataLayout.NormalizePathWithoutExistence(oldProject.Path));
            var targetKey = AppDataLayout.PathKey(targetPath);
            if (string.Equals(oldKey, targetKey, StringComparison.Ordinal))
            {
                var current = await GetOrLoadLockedAsync(args.SessionId, null, cancellationToken).ConfigureAwait(false);
                var (cpOk, cpNote) = ReadCheckpointAvailability(current);
                return new HostSwitchDirectoryResult(
                    Changed: false,
                    Session: current.Info,
                    State: current.State,
                    PreviousProjectPath: oldProject.Path,
                    NewProjectPath: oldProject.Path,
                    CheckpointsAvailable: cpOk,
                    CheckpointsNote: cpNote);
            }

            // 先校验项目信任与忙态，失败时不卸载也不打扰当前活会话。
            var trust = ProjectTrustState.Inspect(metadata, layout.Root, targetPath);
            if (trust.RequiresDecision && !args.Trust)
                throw new InvalidOperationException("project-trust-required");

            var live = FindLive(args.SessionId);
            if (live is not null && live.Busy)
                throw new InvalidOperationException("busy");

            var preservedLaunch = services.Launches.Of(args.SessionId);
            if (live is not null)
            {
                lock (_live) _live.Remove(args.SessionId);
                await live.DisposeAsync().ConfigureAwait(false);
            }

            switched = SessionPrimaryWorkspaceSwitch.Execute(
                layout,
                metadata,
                args.SessionId,
                targetPath,
                new SessionWorkspaceSwitchOptions(
                    KeepOldAsAdditional: args.KeepOldAsAdditional,
                    Trust: args.Trust,
                    CheckSessionLease: true));

            PersistentSession reopened;
            using (services.Launches.Use(preservedLaunch))
                reopened = await Task.Run(() => services.Manager.ResumeAsync(args.SessionId, cancellationToken), cancellationToken)
                    .ConfigureAwait(false);

            if (reopened.Chat is NativeCSharpChatSession nativeReopened)
                nativeReopened.ReloadWorkspaceContext();

            newSession = Track(reopened);
        }

        Teams.UpdateRootProject(newSession.Info.Id, switched.NewProject.Path);
        ScheduleIdleCheck(newSession, allowImmediateReclaim: false);
        SetFocused(newSession.Info.Id, newSession.Info.ProjectPath);
        var (checkpointsAvailable, checkpointsNote) = ReadCheckpointAvailability(newSession);
        return new HostSwitchDirectoryResult(
            Changed: switched.Changed,
            Session: newSession.Info,
            State: newSession.State,
            PreviousProjectPath: switched.PreviousProject.Path,
            NewProjectPath: switched.NewProject.Path,
            CheckpointsAvailable: checkpointsAvailable,
            CheckpointsNote: checkpointsNote);
    }

    /// <summary>
    /// 原房间留档跨项目交接（Leave-Archive Handover）：
    /// 1) 源会话保留全部对话历史与检查点留在原项目，仅在安全点剥离便携思维快照并记入 <c>participant-departed</c>；
    /// 2) 目标项目独立执行 <c>ProjectTrust</c> 与 <c>locks.json</c> 权限重算，清空目标既有房间临时提权，独立本地化图片资产；
    /// 3) 不向目标会话活跃上下文硬灌目标房间既有旧历史（旧历史保留供按需 <c>recall</c>）；
    /// 4) 若源会话仍属 Labmem 团队，须先执行 <c>team detach</c> 脱离团队，严守 Labmem 单项目拓扑不变量。
    /// </summary>
    public async Task<HostHandoverSessionResult> HandoverSessionAsync(
        HostHandoverSessionArgs args,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentException.ThrowIfNullOrWhiteSpace(args.SourceSessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(args.TargetProjectPath);

        var sourceId = args.SourceSessionId.Trim();
        var targetSessionId = string.IsNullOrWhiteSpace(args.TargetSessionId) ? null : args.TargetSessionId.Trim();
        if (targetSessionId is not null && string.Equals(sourceId, targetSessionId, StringComparison.Ordinal))
            throw new ArgumentException("源会话与目标会话不能相同。");

        var normalizedTargetProject = AppDataLayout.NormalizeProjectPath(args.TargetProjectPath);
        if (!Directory.Exists(normalizedTargetProject))
            throw new DirectoryNotFoundException($"目标项目目录不存在：{normalizedTargetProject}");

        if (Teams.FindTeamForMember(sourceId) is not null)
            throw new InvalidOperationException("该会话当前属于 Labmem 团队，请先执行 team detach 脱离团队后再跨项目交接。");

        var manager = services.Manager;
        manager.Settings.ReloadIfChanged();
        if (manager.GetProjectTrustStatus(normalizedTargetProject).RequiresDecision)
        {
            if (!args.Trust) throw new InvalidOperationException("project-trust-required");
            manager.SetProjectTrustDecision(normalizedTargetProject, ProjectTrustDecision.Trust);
        }

        // 预检目标会话（若显式指定），在剥离源会话之前挡掉全部无效目标，避免白白在源会话写入 participant-departed。
        if (targetSessionId is not null)
        {
            if (Teams.FindTeamForMember(targetSessionId) is not null)
                throw new InvalidOperationException("目标会话当前属于 Labmem 团队，不能直接覆盖接纳外部思维上下文。");

            var (preflightTarget, preflightPin) = await AcquireAsync(targetSessionId, cancellationToken).ConfigureAwait(false);
            using (preflightPin)
            {
                if (preflightTarget.State.Busy)
                    throw new InvalidOperationException("目标会话正在运行回合，无法接纳交接上下文。");
                if (preflightTarget.State.BackgroundCommands.Count > 0)
                    throw new InvalidOperationException("目标会话仍有运行中的后台命令，请等待或停止后再接纳交接上下文。");
                if (preflightTarget.Session.Chat is not NativeCSharpChatSession)
                    throw new NotSupportedException("仅 FUMO 原生会话支持跨项目思维交接。");
                var dstProject = AppDataLayout.NormalizeProjectPath(preflightTarget.Info.ProjectPath);
                if (!PlatformFs.PathComparer.Equals(dstProject, normalizedTargetProject))
                    throw new InvalidOperationException($"目标会话 '{targetSessionId}' 属于项目 '{dstProject}'，与目标项目 '{normalizedTargetProject}' 不一致。");
            }
        }

        // Phase 1：在源会话安全点剥离便携思维快照（原房间历史、文件与检查点完整留在原项目）。
        ParticipantMindSnapshot snapshot;
        string sourceProjectPath;
        string? sourceName;
        var (srcSession, srcPin) = await AcquireAsync(sourceId, cancellationToken).ConfigureAwait(false);
        using (srcPin)
        {
            if (srcSession.State.Busy)
                throw new InvalidOperationException("源会话正在运行回合，请在安全点停机后再交接。");
            if (srcSession.Session.Chat is not NativeCSharpChatSession srcNative)
                throw new NotSupportedException("仅 FUMO 原生会话支持跨项目思维交接。");
            sourceProjectPath = AppDataLayout.NormalizeProjectPath(srcSession.Info.ProjectPath);
            sourceName = srcSession.Info.Name;
            snapshot = srcNative.DetachParticipantMind(sourceId, sourceName, args.Goal);
            srcSession.EmitNotice("handover", $"已将思维上下文交接至项目 {normalizedTargetProject}（本会话历史与检查点完整保留）。");
            srcSession.RefreshState();
        }

        // Phase 2：在目标项目创建或复用空闲原生会话并接纳思维快照（按目标项目重算 locks.json 并清空旧提权）。
        var createdTarget = false;
        string resolvedTargetId;
        if (targetSessionId is null)
        {
            var targetName = !string.IsNullOrWhiteSpace(args.Name)
                ? args.Name.Trim()
                : !string.IsNullOrWhiteSpace(sourceName)
                    ? $"{sourceName} (handover)"
                    : null;
            var created = await CreateAsync(
                new HostCreateArgs(normalizedTargetProject, Name: targetName, Trust: args.Trust),
                cancellationToken,
                focus: false).ConfigureAwait(false);
            resolvedTargetId = created.Id;
            createdTarget = true;
        }
        else
        {
            resolvedTargetId = targetSessionId;
        }

        HostSessionInfo targetInfo;
        ApprovalLevel effectiveApproval;
        bool approvalLocked;
        var (dstSession, dstPin) = await AcquireAsync(resolvedTargetId, cancellationToken).ConfigureAwait(false);
        using (dstPin)
        {
            if (dstSession.State.Busy)
                throw new InvalidOperationException("目标会话正在运行回合，无法接纳交接上下文。");
            if (dstSession.Session.Chat is not NativeCSharpChatSession dstNative)
                throw new NotSupportedException("仅 FUMO 原生会话支持跨项目思维交接。");
            var dstProject = AppDataLayout.NormalizeProjectPath(dstSession.Info.ProjectPath);
            if (!PlatformFs.PathComparer.Equals(dstProject, normalizedTargetProject))
                throw new InvalidOperationException($"目标会话 '{resolvedTargetId}' 属于项目 '{dstProject}'，与目标项目 '{normalizedTargetProject}' 不一致。");

            dstNative.AdoptParticipantMind(snapshot);
            var goalSuffix = string.IsNullOrWhiteSpace(snapshot.Goal) ? string.Empty : $"（目标：{snapshot.Goal}）";
            dstSession.EmitNotice("handover", $"已从项目 {sourceProjectPath} 的会话 {sourceId} 交接思维上下文至此房间{goalSuffix}。");
            dstSession.RefreshState();

            targetInfo = dstSession.Info;
            effectiveApproval = dstNative.CurrentApprovalLevel;
            approvalLocked = dstNative.Governance?.FindEntry(CapabilityRegistry.SessionApproval)?.Locked == true
                || dstNative.Host?.Permissions.Locked == true;
        }

        return new HostHandoverSessionResult(
            SourceSessionId: sourceId,
            SourceProjectPath: sourceProjectPath,
            TargetSession: targetInfo,
            EffectiveTargetApproval: effectiveApproval,
            TargetApprovalLocked: approvalLocked,
            CreatedTargetSession: createdTarget);
    }

    Task<HostSwitchDirectoryResult> IBrowserSessionHost.SwitchDirectoryAsync(
        HostSwitchDirectoryArgs args, CancellationToken cancellationToken) =>
        SwitchPrimaryDirectoryAsync(args, cancellationToken);

    private async Task CompleteAiWorkspaceSwitchAsync(
        HubSession oldSession,
        WorkspaceSwitchHandoff handoff,
        string? turnOwner,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> steer,
        IReadOnlyList<(string Text, IReadOnlyList<PureImageAttachment>? Images)> queue)
    {
        var sessionId = oldSession.Info.Id;
        HubSession? newSession = null;
        HubSession? recoveredToSettle = null;
        SessionWorkspaceSwitchResult? switched = null;
        var sessionLease = await EnterSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_disposed || !ReferenceEquals(FindLive(sessionId), oldSession)) return;
            var preservedLaunch = services.Launches.Of(sessionId);

            lock (_live) _live.Remove(sessionId);
            await oldSession.DisposeAsync().ConfigureAwait(false);

            try
            {
                switched = SessionPrimaryWorkspaceSwitch.Execute(
                    services.Manager.Layout,
                    services.Manager.Metadata,
                    sessionId,
                    handoff.TargetPath,
                    new SessionWorkspaceSwitchOptions(
                        KeepOldAsAdditional: handoff.KeepOldAsAdditional,
                        Trust: false,
                        CheckSessionLease: true));
            }
            catch (Exception ex)
            {
                services.Log.Write($"AI workspace switch failed for {sessionId}: {ex.Message}");
                // 失败后按原位置重新装载，保证已订阅客户端可无缝恢复。
                using (services.Launches.Use(preservedLaunch))
                {
                    var recovered = await Task.Run(() => services.Manager.ResumeAsync(sessionId, CancellationToken.None))
                        .ConfigureAwait(false);
                    var restoredHub = Track(recovered);
                    restoredHub.EmitNotice("error", $"主工作区热切换失败，已保持原工作区：{ex.Message}");
                    recoveredToSettle = restoredHub;
                }
                return;
            }

            PersistentSession reopened;
            using (services.Launches.Use(preservedLaunch))
                reopened = await Task.Run(() => services.Manager.ResumeAsync(sessionId, CancellationToken.None))
                    .ConfigureAwait(false);

            if (reopened.Chat is NativeCSharpChatSession nativeReopened)
                nativeReopened.ReloadWorkspaceContext();

            newSession = Track(reopened);
        }
        catch (Exception ex)
        {
            services.Log.Write($"AI workspace switch reload failed for {sessionId}: {ex.Message}");
            return;
        }
        finally
        {
            sessionLease.Dispose();
            if (recoveredToSettle is not null)
            {
                ScheduleIdleCheck(recoveredToSettle, allowImmediateReclaim: false);
                await Teams.SettledAsync(recoveredToSettle).ConfigureAwait(false);
            }
        }

        if (switched is not null)
            Teams.UpdateRootProject(sessionId, switched.NewProject.Path);
        ScheduleIdleCheck(newSession, allowImmediateReclaim: false);
        if (string.Equals(_focusedSessionId, sessionId, StringComparison.Ordinal))
            SetFocused(sessionId, newSession.Info.ProjectPath);
        await newSession.ContinueAfterWorkspaceSwitchAsync(turnOwner, steer, queue, handoff).ConfigureAwait(false);
    }

    private static (bool Available, string? Note) ReadCheckpointAvailability(HubSession session)
    {
        if (session.Session.Chat is NativeCSharpChatSession { WorkspaceTimeline: { } timeline })
            return (timeline.IsAvailable, timeline.IsAvailable ? timeline.Backend : timeline.UnavailableReason);
        return (false, "当前会话未挂载工作区时间线。");
    }

    public bool AnyBusy => SnapshotLive().Any(s => s.Busy);

    /// <summary>
    /// 移动 / 分叉产生的会话已经打开，直接交给宿主持有。<paramref name="replacing"/> 是同一会话 ID 的旧活实例，
    /// 在同一把门内卸载，期间到来的订阅只会看到新实例。
    /// </summary>
    private async Task<HubSession> AdoptAsync(PersistentSession opened, HubSession? replacing = null)
    {
        HubSession session;
        var primaryId = opened.Session.Id;
        var replacingId = replacing?.Info.Id;
        if (replacingId is null || string.Equals(replacingId, primaryId, StringComparison.Ordinal))
        {
            using (await EnterSessionAsync(primaryId, CancellationToken.None).ConfigureAwait(false))
                session = await AdoptLockedAsync(opened, replacing).ConfigureAwait(false);
        }
        else
        {
            using (await _barrier.EnterExclusiveAsync(CancellationToken.None).ConfigureAwait(false))
                session = await AdoptLockedAsync(opened, replacing).ConfigureAwait(false);
        }
        ScheduleIdleCheck(session, allowImmediateReclaim: false);
        return session;
    }

    private async Task<HubSession> AdoptLockedAsync(PersistentSession opened, HubSession? replacing)
    {
        if (_disposed)
        {
            await opened.DisposeAsync().ConfigureAwait(false);
            throw new ObjectDisposedException(nameof(SessionHub));
        }
        if (replacing is not null)
        {
            lock (_live)
                if (_live.TryGetValue(replacing.Info.Id, out var current) && ReferenceEquals(current, replacing))
                    _live.Remove(replacing.Info.Id);
            try { await replacing.DisposeAsync().ConfigureAwait(false); }
            catch (Exception e) { services.Log.Write("retire " + replacing.Info.Id + " failed: " + e.Message); }
        }
        return Track(opened);
    }

    private async Task<HubSession> GetOrLoadLockedAsync(string sessionId, SessionLaunch? launch, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_live)
            if (_live.TryGetValue(sessionId, out var live)) return live;
        // 续接的前半段是同步的 JSON / SQLite / 历史解析，放到线程池上；装载选项在装载期间挂在当前异步流上。
        PersistentSession resumed;
        using (services.Launches.Use(launch))
            resumed = await Task.Run(() => services.Manager.ResumeAsync(sessionId, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
        var session = Track(resumed);
        if (resumed.Session.FilePath is { Length: > 0 } filePath && File.Exists(filePath))
        {
            try
            {
                var length = new FileInfo(filePath).Length;
                if (length >= 512 * 1024) _reclaimer.NoteBurstBytes(length);
            }
            catch (IOException) { }
        }
        // 新装会话马上还要序列化发送初始快照，此处不抢先触发立即回收以免提前消耗冷却窗口；
        // 由上面的 NoteBurstBytes 与快照发送合并进同一防抖空闲窗后统一归还。
        ScheduleIdleCheck(session, allowImmediateReclaim: false);
        return session;
    }

    private int LiveSessionCount()
    {
        lock (_live) return Math.Max(1, _live.Count);
    }

    private HubSession Track(PersistentSession session)
    {
        var tracked = new HubSession(session, services, s => ScheduleIdleCheck(s, allowImmediateReclaim: true), LiveSessionCount);
        lock (_live) _live[tracked.Info.Id] = tracked;
        return tracked;
    }

    private void ScheduleIdleCheck(HubSession session, bool allowImmediateReclaim)
    {
        if (_disposed) return;
        _ = Task.Delay(idleGrace).ContinueWith(_ => UnloadIfIdleAsync(session), TaskScheduler.Default).Unwrap();
        if (allowImmediateReclaim) MaybeCompactLohWhenIdle();
    }

    private Task UnloadIfIdleAsync(HubSession session) =>
        RemoveAsync(session, () => session.SubscriberCount == 0 && !session.HasBrowserSubscribers && !session.Busy, idle: true);

    async Task IBrowserSessionHost.DeleteAsync(string sessionId)
    {
        using (await EnterSessionAsync(sessionId, CancellationToken.None).ConfigureAwait(false))
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var metadata = Manager.Metadata;
            var project = metadata.GetProject(metadata.GetSession(sessionId).ProjectId);
            if (FindLive(sessionId) is { } live)
            {
                if (live.Busy || live.SubscriberCount > 0)
                    throw new InvalidOperationException("会话正在运行或仍有其他客户端打开，请先关闭后再删除。");
                lock (_live) _live.Remove(sessionId);
                await live.DisposeAsync().ConfigureAwait(false);
            }
            try { SessionDeletion.Delete(Manager.Layout, metadata, project.Path, sessionId); }
            finally
            {
                // 元数据删除成功后，隔离文件的最终清理仍可能报错。按实际提交结果清除委派。
                if (metadata.TryGetSession(sessionId) is null) services.Launches.Forget(sessionId);
            }
        }
    }

    private Task RetireAsync(HubSession session) => RemoveAsync(session, () => true);

    internal Task RetireSessionAsync(string sessionId) =>
        FindLive(sessionId) is { } live ? RetireAsync(live) : Task.CompletedTask;

    private async Task RemoveAsync(HubSession session, Func<bool> when, bool idle = false)
    {
        var removed = false;
        using (await EnterSessionAsync(session.Info.Id, CancellationToken.None).ConfigureAwait(false))
        {
            try
            {
                if (_disposed || !when()) return;
                lock (_live)
                {
                    if (!_live.TryGetValue(session.Info.Id, out var current) || !ReferenceEquals(current, session)) return;
                    _live.Remove(session.Info.Id);
                    removed = true;
                }
                if (idle) services.Launches.Unload(session.Info.Id);
                else services.Launches.Forget(session.Info.Id);
                // 在分片门内释放：同一会话的下一次装载必须等旧持有者完全放手。
                await session.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception e) { services.Log.Write("unload " + session.Info.Id + " failed: " + e.Message); }
        }

        if (removed) MaybeCompactLohWhenIdle();
    }

    /// <summary>
    /// 在回合结算或会话卸载边界触发自适应回收：非忙期正常执行空闲 LOH 归还；
    /// 长期多回合并发忙期先执行零停顿的轻量检索缓存裁剪，仅当 LOH 严重碎片化且超过长冷却窗时执行一次受控压缩。
    /// </summary>
    private void MaybeCompactLohWhenIdle() => _reclaimer.TryReclaimAtBoundary();

    public async ValueTask DisposeAsync()
    {
        using (await _barrier.EnterExclusiveAsync(CancellationToken.None).ConfigureAwait(false))
        {
            if (_disposed) return;
            _disposed = true;
            _reclaimer.Dispose();
            // 先停止团队派发与定时器，待全部活会话安全结束回合后再关闭 TeamStore，
            // 避免收尾中的回合在读取动态成员权限/RulesStamp 时命中已释放的 TeamStore。
            Teams.BeginShutdown();
            try
            {
                HubSession[] sessions;
                lock (_live)
                {
                    sessions = [.. _live.Values];
                    _live.Clear();
                }
                await Task.WhenAll(sessions.Select(async session =>
                {
                    session.MarkHostShutdown();
                    try { await session.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception e) { services.Log.Write("dispose " + session.Info.Id + " failed: " + e); }
                })).ConfigureAwait(false);
            }
            finally
            {
                Teams.Dispose();
            }
        }
    }
}
