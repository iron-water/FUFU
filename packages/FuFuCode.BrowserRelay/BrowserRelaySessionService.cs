using FuFuCode.Core;
using Fumo.Kernel;
using Fumo.Security;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Approvals;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.BrowserRelay;

/// <summary>
/// 无 UI 依赖的会话、工作区、审批与 Git 差异桥接层：
/// 把 FuFuCode.Core 的真实能力（PersistentSessionManager / DesktopMetadataStore / SharedApprovalGate /
/// ChangeRangeQuery / DiffQuery）投影为 HTTP JSON 与真增量 seq 事件流，供 App、FUI 与 Chrome 扩展平级复用。
/// </summary>
public sealed partial class BrowserRelaySessionService : IAsyncDisposable
{
    private const int RingCapacity = 512;

    private readonly AppDataLayout _layout;
    private readonly DesktopMetadataStore _metadata;
    private readonly PersistentSessionManager _manager;
    private readonly Lock _tracking = new();
    private readonly ConcurrentDictionary<string, TrackedSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ChannelWriter<BrowserRelayStreamFrame>> _globalListeners = new();
    private long _globalSeq;
    private bool _disposed;

    public BrowserRelaySessionService(
        AppDataLayout layout,
        PersistentSessionManager? manager = null,
        Func<string?>? activeSessionIdAccessor = null,
        Func<string, PersistentSession?>? hostSessionResolver = null,
        Func<string?>? activeProjectPathAccessor = null)
    {
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        // Daemon 注入 SessionHub 的管理器；独立网关测试可显式构造本服务。Native Messaging 不持有此服务。
        _manager = manager ?? new PersistentSessionManager(layout);
        if (!string.Equals(_manager.Layout.DatabasePath, layout.DatabasePath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new ArgumentException("会话管理器和浏览器网关的数据根不同。", nameof(manager));
        _metadata = _manager.Metadata;
        ActiveSessionIdAccessor = activeSessionIdAccessor;
        HostSessionResolver = hostSessionResolver;
        ActiveProjectPathAccessor = activeProjectPathAccessor;
    }

    public AppDataLayout Layout => _layout;
    public DesktopMetadataStore Metadata => _metadata;
    public PersistentSessionManager Manager => _manager;
    public IBrowserSessionHost? Host { get; init; }
    public Func<string?>? ActiveSessionIdAccessor { get; set; }
    public Func<string, PersistentSession?>? HostSessionResolver { get; set; }
    public Func<string?>? ActiveProjectPathAccessor { get; set; }
    public Action<string, bool>? PromptSentObserver { get; set; }
    public Action<string, int>? SubscriberCountChangedObserver { get; set; }
    public Func<string, bool>? ShouldDeliverUiToExtension { get; set; }

    private static string ProjectName(ProjectRecord project) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(project.Path)) is { Length: > 0 } name ? name : project.Path;

    public string WorkspaceTreeJson()
    {
        var activeSessionId = ActiveSessionIdAccessor?.Invoke();
        var projects = _metadata.ListProjects();
        var sessionsByProject = projects.ToDictionary(p => p.Id, p => _metadata.ListSessions(p.Id), StringComparer.Ordinal);
        var dirMap = _metadata.ListSessionDirectoriesMap(sessionsByProject.Values.SelectMany(list => list).Select(s => s.Id));
        var projectList = new List<WorkspaceProjectDto>(projects.Count);
        foreach (var project in projects)
        {
            var sessions = sessionsByProject[project.Id];
            var sessionList = new List<WorkspaceSessionDto>(sessions.Count);
            foreach (var s in sessions)
            {
                // 列目录不装载会话，也不为每条记录挂一套事件监听。
                var live = HostSessionResolver?.Invoke(s.Id) ?? _sessions.GetValueOrDefault(s.Id)?.Session;
                var activity = live?.Chat.Activity.ToString() ?? (s.WasActive ? "Running" : "Idle");
                var pendingCount = live?.Chat is IExtensionUiSession ui ? SharedApprovalRegistry.For(ui).Pending.Count : 0;
                var extraDirs = live?.Directories?.Snapshot() ?? dirMap.GetValueOrDefault(s.Id) ?? [];
                sessionList.Add(new WorkspaceSessionDto(
                    Id: s.Id,
                    ProjectId: s.ProjectId,
                    Name: SessionTitles.Display(s),
                    Backend: BackendCapabilities.StorageId(s.Backend),
                    BackendName: BackendCapabilities.For(s.Backend).Name,
                    LastOpenedUtc: s.LastOpened,
                    // v1 扩展仍要求这三个字段；所有索引记录均可见，不再读取展示偏好。
                    Archived: false,
                    Pinned: false,
                    Established: true,
                    Activity: activity,
                    IsActiveHostSession: string.Equals(s.Id, activeSessionId, StringComparison.Ordinal),
                    PendingApprovals: pendingCount,
                    ParentSessionId: s.ParentSessionId,
                    ForkEntryId: s.ForkEntryId,
                    AdditionalDirectories: MapDirectoriesDto(extraDirs)));
            }
            projectList.Add(new WorkspaceProjectDto(
                Id: project.Id,
                Path: project.Path,
                Name: ProjectName(project),
                Sessions: sessionList));
        }
        return JsonSerializer.Serialize(new WorkspaceTreeDto(
            ActiveSessionId: activeSessionId,
            ActiveProjectPath: ActiveProjectPathAccessor?.Invoke(),
            Sections: Array.Empty<WorkspaceSectionDto>(),
            Projects: projectList));
    }

    public string PastSessionsJson(IReadOnlyList<string>? cwds)
    {
        var projects = _metadata.ListProjects();
        HashSet<string>? filter = cwds is { Count: > 0 }
            ? cwds.Where(p => !string.IsNullOrWhiteSpace(p))
                  .Select(AppDataLayout.NormalizeProjectPath)
                  .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
        var items = projects
            .Where(project => filter is null || filter.Contains(project.Path))
            .SelectMany(project => _metadata.ListSessions(project.Id).Select(session => new PastSessionDto(
                Id: session.Id,
                ProjectId: project.Id,
                Cwd: project.Path,
                ProjectName: ProjectName(project),
                Title: string.IsNullOrWhiteSpace(session.Name) ? null : session.Name,
                Backend: BackendCapabilities.StorageId(session.Backend),
                Modified: session.LastOpened.ToUnixTimeMilliseconds())))
            .OrderByDescending(item => item.Modified)
            .Take(40);
        return JsonSerializer.Serialize(items);
    }

    public string RegisterProjectJson(string projectPath)
    {
        var normalized = AppDataLayout.NormalizeProjectPath(projectPath);
        if (!Directory.Exists(normalized))
            throw new DirectoryNotFoundException($"项目目录不存在：{normalized}");
        var project = _metadata.GetOrCreateProject(normalized);
        return JsonSerializer.Serialize(new RegisteredProjectDto(
            Id: project.Id,
            Path: project.Path,
            Name: ProjectName(project)));
    }

    public async Task<string> CreateSessionJsonAsync(string projectIdOrPath, string? backendId, string? name,
        CancellationToken cancellationToken, IReadOnlyList<SessionDirectoryBinding>? additionalDirectories = null)
    {
        var project = ResolveProject(projectIdOrPath);
        if (!string.IsNullOrWhiteSpace(backendId)) BackendCapabilities.Parse(backendId);
        var trust = _manager.GetProjectTrustStatus(project.Path);
        if (trust.RequiresDecision)
            throw new ProjectTrustDecisionRequiredException(trust);
        if (Host is { } host)
        {
            var info = await host.CreateAsync(
                new HostCreateArgs(project.Path, name, backendId, AdditionalDirectories: additionalDirectories),
                cancellationToken, focus: false).ConfigureAwait(false);
            return await GetSnapshotJsonAsync(info.Id, cancellationToken).ConfigureAwait(false);
        }
        var created = await _manager.CreateAsync(project.Path, name, cancellationToken).ConfigureAwait(false);
        if (additionalDirectories is { Count: > 0 } && created.Directories is { } dirSet)
            dirSet.ReplaceAll(additionalDirectories, requireExists: true);
        var tracked = TrackOwned(created);
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> GetDirectoriesJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var s = lease.Tracked.Session;
        var extraDirs = s.Directories?.Snapshot() ?? _metadata.ListSessionDirectories(sessionId);
        return JsonSerializer.Serialize(new SessionDirectoriesDto(
            SessionId: sessionId,
            PrimaryRoot: s.Project.Path,
            AdditionalDirectories: MapDirectoriesDto(extraDirs)));
    }

    public async Task<string> AddDirectoryJsonAsync(string sessionId, string pathOrSpec, string? access, string? alias,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrSpec);
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var primaryRoot = lease.Tracked.Session.Project.Path;
        SessionDirectoryBinding binding;
        if (string.IsNullOrWhiteSpace(access) && string.IsNullOrWhiteSpace(alias))
        {
            if (!SessionDirectoryBinding.TryParseSpec(pathOrSpec, primaryRoot, out var parsed, out var error))
                throw new ArgumentException(error);
            binding = parsed!;
        }
        else
        {
            var resolvedAccess = SessionDirectoryBinding.ParseAccess(access);
            binding = new SessionDirectoryBinding(SessionDirectoryBinding.NormalizePath(pathOrSpec, primaryRoot), resolvedAccess, alias);
        }
        if (lease.Commands is { } commands)
            commands.AddDirectory(binding.Path, binding.Access, binding.Alias);
        else
        {
            var set = lease.Tracked.Session.Directories ?? throw new NotSupportedException("当前会话不支持附加目录绑定。");
            set.AddOrUpdate(binding.Path, binding.Access, binding.Alias, requireExists: true);
            lease.Tracked.PublishStatus();
        }
        return BuildSnapshotJson(lease.Tracked);
    }

    public async Task<string> SetDirectoriesJsonAsync(string sessionId, IReadOnlyList<SessionDirectoryBinding> directories,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(directories);
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (lease.Commands is { } commands)
            commands.SetDirectories(directories);
        else
        {
            var set = lease.Tracked.Session.Directories ?? throw new NotSupportedException("当前会话不支持附加目录绑定。");
            set.ReplaceAll(directories, requireExists: true);
            lease.Tracked.PublishStatus();
        }
        return BuildSnapshotJson(lease.Tracked);
    }

    public async Task<string> RemoveDirectoryJsonAsync(string sessionId, string pathOrAlias, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrAlias);
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (lease.Commands is { } commands)
            commands.RemoveDirectory(pathOrAlias);
        else
        {
            var set = lease.Tracked.Session.Directories ?? throw new NotSupportedException("当前会话不支持附加目录绑定。");
            set.Remove(pathOrAlias, out _);
            lease.Tracked.PublishStatus();
        }
        return BuildSnapshotJson(lease.Tracked);
    }

    public async Task<string> SwitchPrimaryDirectoryJsonAsync(
        string sessionId,
        string pathOrAlias,
        bool keepOldAsAdditional,
        bool trust,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pathOrAlias);
        if (Host is { } host)
        {
            var switched = await host.SwitchDirectoryAsync(
                new HostSwitchDirectoryArgs(sessionId, pathOrAlias, keepOldAsAdditional, trust),
                cancellationToken).ConfigureAwait(false);
            BroadcastGlobal("workspace_tree_changed", new WorkspaceTreeChangedEventDto(sessionId, switched.Session.ProjectId, switched.NewProjectPath));
            return await GetSnapshotJsonAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }

        if (_sessions.TryRemove(sessionId, out var existing))
            await existing.DisposeAsync().ConfigureAwait(false);

        var result = SessionPrimaryWorkspaceSwitch.Execute(
            _layout,
            _metadata,
            sessionId,
            pathOrAlias,
            new SessionWorkspaceSwitchOptions(keepOldAsAdditional, trust, CheckSessionLease: true));
        var resumed = await _manager.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (resumed.Chat is NativeCSharpChatSession native)
            native.ReloadWorkspaceContext();
        var tracked = TrackOwned(resumed);
        BroadcastGlobal("workspace_tree_changed", new WorkspaceTreeChangedEventDto(sessionId, result.NewProject.Id, result.NewProject.Path));
        return BuildSnapshotJson(tracked);
    }

    private static SessionDirectoryDto[] MapDirectoriesDto(IReadOnlyList<SessionDirectoryBinding>? dirs) =>
        dirs is null or { Count: 0 }
            ? []
            : dirs.Select(d => new SessionDirectoryDto(
                Path: d.Path,
                Access: d.AccessCode,
                Alias: d.Alias,
                DisplayName: d.DisplayName)).ToArray();

    public async Task<string> PatchSessionJsonAsync(string sessionId, string? name, bool? archived, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (archived is not null)
            throw new ArgumentException("浏览器会话只支持重命名，不再支持归档。", nameof(archived));
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
            await commands.RenameAsync(name, true, cancellationToken).ConfigureAwait(false);
        else
        {
            await tracked.Session.RenameAsync(name.Trim(), cancellationToken).ConfigureAwait(false);
            SessionNamingState.Save(_metadata, sessionId, new(NameUserSet: true, NameAutoAttempted: true));
        }
        tracked.PublishSnapshotEvent();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> ForkSessionJsonAsync(string sessionId, string? entryId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        var targetEntryId = entryId;
        if (string.IsNullOrWhiteSpace(targetEntryId))
        {
            // 展示用的消息 ID 不是工作区检查点。沿用桌面端的分叉点规则，最新用户消息在前。
            var points = lease.Commands is { } commands
                ? await commands.ForkPointsAsync(cancellationToken).ConfigureAwait(false)
                : await SessionForks.PointsAsync(tracked.Session, cancellationToken).ConfigureAwait(false);
            targetEntryId = points.FirstOrDefault()?.EntryId;
        }
        if (string.IsNullOrWhiteSpace(targetEntryId))
            throw new InvalidOperationException("当前会话没有可分叉的历史节点。");
        if (Host is { } host)
        {
            var fork = await host.ForkAsync(new HostForkArgs(sessionId, targetEntryId), cancellationToken).ConfigureAwait(false);
            return await GetSnapshotJsonAsync(fork.Session.Id, cancellationToken).ConfigureAwait(false);
        }
        var forked = await _manager.ForkAsync(tracked.Session, targetEntryId, cancellationToken).ConfigureAwait(false);
        var childTracked = TrackOwned(forked.Session);
        return BuildSnapshotJson(childTracked);
    }

    public async Task DeleteSessionAsync(string sessionId)
    {
        if (Host is { } host)
        {
            await host.DeleteAsync(sessionId).ConfigureAwait(false);
            return;
        }
        var record = _metadata.GetSession(sessionId);
        var project = _metadata.GetProject(record.ProjectId);
        if (_sessions.TryRemove(sessionId, out var tracked))
            await tracked.DisposeAsync().ConfigureAwait(false);
        SessionDeletion.Delete(_layout, _metadata, project.Path, sessionId);
    }

    public async Task<string> GetEntriesJsonAsync(string sessionId, string? beforeId, int limit, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        return BuildEntriesPageJson(tracked, beforeId, Math.Clamp(limit, 1, 200));
    }

    public async Task<string> GetSnapshotJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        return BuildSnapshotJson(tracked);
    }

    /// <summary>由移动 RPC 根据本连接的审批权限选择投影，保留原快照的 epoch 与 seq。</summary>
    public async Task<string> GetMobileSnapshotJsonAsync(string sessionId, bool includeUi, CancellationToken ct)
    {
        using var lease = await AcquireAsync(sessionId, ct).ConfigureAwait(false);
        return BuildSnapshotJson(lease.Tracked, includeUi ? SnapshotAudience.MobileApprover : SnapshotAudience.MobileReader);
    }

    public async Task SendMobilePromptAsync(string sessionId, string deviceId, string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        using var lease = await AcquireAsync(sessionId, ct).ConfigureAwait(false);
        if (lease.Commands is { } commands)
            await commands.SendAsync(MobileClient(deviceId), new HostSendArgs(sessionId, text), ct).ConfigureAwait(false);
        else
            await lease.Tracked.Session.Chat.SendAsync(text, ct).ConfigureAwait(false);
    }

    private static string MobileClient(string deviceId) => IBrowserSessionCommands.MobileClientPrefix + deviceId;

    private bool CanDeliverUiToExtension(TrackedSession tracked) => tracked.Commands?.IsMobileTurn != true &&
        ShouldDeliverUiToExtension?.Invoke(tracked.Session.Session.Id) != false;

    public async Task SendPromptAsync(string sessionId, string text, IReadOnlyList<ChatImage>? images,
        bool steer, bool followUp, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(text) && (images is null || images.Count == 0))
            throw new ArgumentException("消息不能为空。");
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
        {
            var delivery = steer ? HostDelivery.Steer : followUp ? HostDelivery.FollowUp : HostDelivery.Immediate;
            await commands.SendBrowserAsync(new HostSendArgs(sessionId, text, delivery, images)).ConfigureAwait(false);
            return;
        }
        PromptSentObserver?.Invoke(sessionId, steer);
        var chat = tracked.Session.Chat;
        if (images is { Count: > 0 })
        {
            if (chat is not IChatAttachments attach || !attach.CanSendImages)
                throw new InvalidOperationException("当前模型或后端不支持图片附件。");
            if (steer && chat is NativeCSharpChatSession nativeSteer)
            {
                await nativeSteer.SteerWithImagesAsync(text, images, cancellationToken).ConfigureAwait(false);
                return;
            }
            await attach.SendWithImagesAsync(text, images, cancellationToken).ConfigureAwait(false);
            return;
        }
        if (steer && chat is NativeCSharpChatSession native)
        {
            await native.SteerAsync(text, cancellationToken).ConfigureAwait(false);
            return;
        }
        await chat.SendAsync(text, cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        if (lease.Commands is { } commands) await commands.StopAsync().ConfigureAwait(false);
        else await lease.Tracked.Session.Chat.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> DequeueLastJsonAsync(string sessionId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        HostDequeued? item = null;
        if (lease.Commands is { } commands) item = commands.DequeueLast();
        else if (lease.Tracked.Session.Chat is NativeCSharpChatSession native &&
                 native.TryDequeueLast(out var text, out var wasSteering, out _))
            item = new HostDequeued(text, wasSteering, null);
        return item is null
            ? JsonSerializer.Serialize(new DequeueLastResultDto(Ok: false, Message: "当前没有可撤回的待发消息。"))
            : JsonSerializer.Serialize(new DequeueLastResultDto(Ok: true, Text: item.Text, WasSteering: item.WasSteering));
    }

    public async Task<string> GetModelsJsonAsync(string? sessionId, CancellationToken cancellationToken)
    {
        var settings = _manager.Settings.Current;
        var models = new List<ModelOptionDto>();
        if (settings.Endpoint is { } ep)
        {
            foreach (var m in ep.AvailableModels)
                models.Add(new ModelOptionDto(
                    Provider: ep.ProviderName,
                    Id: m,
                    Label: m,
                    Current: string.Equals(m, ep.ModelId, StringComparison.Ordinal)));
        }
        using var lease = string.IsNullOrWhiteSpace(sessionId) ? null : await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease?.Tracked;
        var thinkingLevels = tracked is not null
            ? (await tracked.Session.Coordinator.QueryThinkingLevelsAsync(cancellationToken).ConfigureAwait(false)).Levels.ToArray()
            : ThinkingLevels.KnownOrder.ToArray();
        return JsonSerializer.Serialize(new ModelsResponseDto(
            CurrentModel: tracked?.Session.Chat.CurrentModel ?? settings.ResolveEffectiveModelId(),
            CurrentThinking: (tracked?.Session.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? settings.ThinkingLevel ?? "off",
            ThinkingLevels: thinkingLevels,
            Models: models));
    }

    public async Task<string> SetModelJsonAsync(string sessionId, string provider, string modelId, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
        {
            var model = tracked.Session.Session.Backend == BackendId.NativeCSharp || string.IsNullOrWhiteSpace(provider)
                ? modelId : $"{provider}/{modelId}";
            await commands.SetModelAsync(model, null, cancellationToken).ConfigureAwait(false);
            return BuildSnapshotJson(tracked);
        }
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            native.SetModel(modelId);
            _manager.Settings.Update(s => s with
            {
                SelectedModel = $"{provider}/{modelId}",
                Endpoint = s.Endpoint is { } ep ? ep with { ModelId = modelId } : null
            });
            tracked.PublishStatus();
            return BuildSnapshotJson(tracked);
        }
        var spec = string.IsNullOrWhiteSpace(provider) ? modelId : $"{provider}/{modelId}";
        await SessionModelPreference.ApplyAsync(tracked.Session, _manager.Settings, spec, cancellationToken).ConfigureAwait(false);
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> SetThinkingLevelJsonAsync(string sessionId, string level, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        var normalized = ThinkingLevels.Normalize(level);
        if (lease.Commands is { } commands)
        {
            await commands.SetThinkingAsync(normalized, cancellationToken).ConfigureAwait(false);
            return BuildSnapshotJson(tracked);
        }
        if (tracked.Session.Chat is NativeCSharpChatSession)
        {
            var rpc = await tracked.Session.Coordinator.SetThinkingLevelAsync(normalized, cancellationToken).ConfigureAwait(false);
            if (!rpc.Success)
                throw new ArgumentException(rpc.Error ?? $"不支持的思考等级：{level}");
            _manager.Settings.Update(s => s with { ThinkingLevel = normalized });
        }
        tracked.PublishStatus();
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> SetExecutionModeJsonAsync(string sessionId, string mode, CancellationToken cancellationToken)
    {
        if (mode is not ("plan" or "manual" or "auto" or "full"))
            throw new ArgumentException("执行模式必须是 plan / manual / auto / full。");
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (lease.Commands is { } commands)
            await commands.SetModeAsync(mode, cancellationToken).ConfigureAwait(false);
        else if (tracked.Session.Chat is IExecutionModeSession exec)
        {
            await exec.SetExecutionModeAsync(mode, cancellationToken).ConfigureAwait(false);
            tracked.PublishStatus();
        }
        return BuildSnapshotJson(tracked);
    }

    public async Task<string> CompactAsync(string sessionId, bool aggressive, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (tracked.Session.Chat is NativeCSharpChatSession native)
        {
            var summary = lease.Commands is { } commands
                ? await commands.CompactAsync(aggressive, cancellationToken).ConfigureAwait(false)
                : await native.CompactContextAsync(aggressive, cancellationToken).ConfigureAwait(false);
            tracked.PublishSnapshotEvent();
            return JsonSerializer.Serialize(new CompactResultDto(Ok: true, Summary: summary));
        }
        throw new InvalidOperationException("当前会话后端不支持远程压缩。");
    }

    /// <summary>deviceId 由已通过 approve 鉴权的连接提供。移动端只接受当前代的完整请求标识。</summary>
    public async Task<string> RespondMobileUiJsonAsync(string sessionId, string deviceId, string requestId,
        string? decision, string? value, bool cancelled, CancellationToken ct)
    {
        static string Reject() => JsonSerializer.Serialize(new UiResponseResultDto(
            Ok: false, Accepted: false, Message: "交互请求已关闭、不存在或答复无效。"));
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(requestId) ||
            decision is not ("approve" or "deny" or "value" or "cancel") ||
            (cancelled && decision != "cancel") || (decision == "value") != (value is not null)) return Reject();

        using var lease = await AcquireAsync(sessionId, ct).ConfigureAwait(false);
        var tracked = lease.Tracked;
        var request = PendingMobileUi(tracked).FirstOrDefault(r => UiRequestId(r) == requestId);
        if (request is null) return Reject();
        var source = MobileClient(deviceId);
        try
        {
            if (request.Method == "confirm")
            {
                // 任何 value 都不能送入 confirm，包括代表会话授权的特殊值。
                if (decision == "value") return Reject();
                var approve = decision == "approve";
                if (lease.Commands is { } host)
                {
                    var result = await host.ApproveAsync(source, requestId, approve ? "approve" : "deny", ct).ConfigureAwait(false);
                    return JsonSerializer.Serialize(new UiResponseResultDto(
                        Ok: result.Accepted, Accepted: result.Accepted, Approved: result.Approved, Message: result.Message));
                }
                var resolution = await tracked.Approvals.DecideAsync(requestId, approve, source, ct).ConfigureAwait(false);
                return JsonSerializer.Serialize(new UiResponseResultDto(
                    Ok: resolution.Accepted, Accepted: resolution.Accepted, Approved: resolution.Approved, Message: resolution.Message));
            }

            if (decision is not ("value" or "cancel") ||
                (request.Method == "ask_user" && value is not null && !IsMobileAnswer(value))) return Reject();
            var kind = decision == "cancel" ? PiExtensionUiResponseKind.Cancelled : PiExtensionUiResponseKind.Value;
            var args = new HostDialogArgs(sessionId, requestId, kind, value);
            if (lease.Commands is { } commands)
                await commands.RespondDialogAsync(args, ct).ConfigureAwait(false);
            else
                await ((IExtensionUiSession)tracked.Session.Chat).RespondToExtensionUiAsync(request, args.ToResponse(), ct).ConfigureAwait(false);
            return JsonSerializer.Serialize(new UiResponseResultDto(Ok: true, Accepted: true));
        }
        catch (InvalidOperationException)
        {
            // 快照与提交之间，另一端可能已消费请求，或宿主已将它转交给新的代次。
            return Reject();
        }
    }

    // ask_user 的 value 会由宿主再次解析并应用提权决定，移动答复不允许借此授予更长的权限。
    private static bool IsMobileAnswer(string value)
    {
        try
        {
            using var doc = JsonDocument.Parse(value);
            var root = doc.RootElement;
            return root.ValueKind == JsonValueKind.Object &&
                (!root.TryGetProperty("elevationDecisions", out var decisions) ||
                 (decisions.ValueKind == JsonValueKind.Array && decisions.GetArrayLength() == 0));
        }
        catch (JsonException) { return true; } // 普通文本沿用宿主的自由输入处理。
    }

    private static string UiRequestId(ExtensionUiRequest request) => $"{request.Generation:N}:{request.Id}";

    private static IEnumerable<ExtensionUiRequest> PendingMobileUi(TrackedSession tracked) =>
        (tracked.Commands?.ReadPendingMobileUi() ?? ((IExtensionUiSession)tracked.Session.Chat).PendingExtensionUiRequests)
            .Where(r => r.Method is "confirm" or "ask_user" or "input" or "editor" or "select");

    private static PendingUiRequestDto MobileUiDto(ExtensionUiRequest request)
    {
        var payload = request.Payload;
        if (SharedApprovalGate.AllowsSession(request))
        {
            var fields = payload.Deserialize<Dictionary<string, JsonElement>>()!;
            fields["allowSession"] = JsonSerializer.SerializeToElement(false);
            payload = JsonSerializer.SerializeToElement(fields);
        }
        return new PendingUiRequestDto(
            Id: UiRequestId(request),
            RawId: request.Id,
            Method: request.Method,
            AllowSession: false,
            ReceivedAtUtc: request.ReceivedAt,
            Payload: payload);
    }

    public async Task<string> RespondUiJsonAsync(string sessionId, string requestId, string? decision,
        string? value, bool cancelled, CancellationToken cancellationToken)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        if (!CanDeliverUiToExtension(tracked))
            return JsonSerializer.Serialize(new UiResponseResultDto(
                Ok: false, Accepted: false, Message: "该交互由其他在线客户端处理。"));
        if (tracked.Session.Chat is not IExtensionUiSession ui)
            throw new InvalidOperationException("当前会话不支持扩展交互审批。");

        // 旧扩展允许原始 id。所有 confirm（包括取消）仍由共享 gate 仲裁。
        var gatePending = tracked.Approvals.Pending.FirstOrDefault(p =>
            string.Equals(p.ApprovalId, requestId, StringComparison.Ordinal) ||
            string.Equals(p.ToolCallId, requestId, StringComparison.Ordinal));
        if (gatePending is not null)
        {
            if (cancelled || decision == "cancel") decision = "deny";
            if (decision is not ("approve" or "approve-session" or "deny"))
                return JsonSerializer.Serialize(new UiResponseResultDto(Ok: false, Accepted: false, Message: "审批决定无效。"));
            var resolution = decision == "approve-session"
                ? await tracked.Approvals.DecideForSessionAsync(gatePending.ApprovalId, "browser-extension", cancellationToken).ConfigureAwait(false)
                : await tracked.Approvals.DecideAsync(gatePending.ApprovalId, decision == "approve", "browser-extension", cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new UiResponseResultDto(
                Ok: resolution.Accepted,
                Accepted: resolution.Accepted,
                Approved: resolution.Approved,
                Message: resolution.Message));
        }

        var match = ui.PendingExtensionUiRequests.FirstOrDefault(r =>
            string.Equals(r.Id, requestId, StringComparison.Ordinal) ||
            string.Equals($"{r.Generation:N}:{r.Id}", requestId, StringComparison.Ordinal));
        if (match is null || match.Method == "confirm")
            return JsonSerializer.Serialize(new UiResponseResultDto(Ok: false, Accepted: false, Message: "交互请求已关闭或不存在。"));

        PiExtensionUiResponse response = cancelled || decision == "deny"
            ? PiExtensionUiResponse.Cancel()
            : decision == "approve"
                ? PiExtensionUiResponse.Confirm(true)
                : value is not null
                    ? PiExtensionUiResponse.WithValue(value)
                    : PiExtensionUiResponse.Cancel();

        try
        {
            if (lease.Commands is { } host)
                await host.RespondDialogAsync(new HostDialogArgs(sessionId, UiRequestId(match), response.Kind,
                    response.Value, response.Confirmed), cancellationToken).ConfigureAwait(false);
            else
                await ui.RespondToExtensionUiAsync(match, response, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Serialize(new UiResponseResultDto(Ok: true, Accepted: true));
        }
        catch (InvalidOperationException)
        {
            return JsonSerializer.Serialize(new UiResponseResultDto(Ok: false, Accepted: false, Message: "交互请求已关闭或不存在。"));
        }
    }

    public async Task<string> GetGitChangesJsonAsync(string projectIdOrPath, CancellationToken cancellationToken)
    {
        var project = ResolveGitDirectory(projectIdOrPath);
        var report = await ChangeRangeQuery.WorkspaceAsync(project.Path, cancellationToken).ConfigureAwait(false);
        var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(_layout.Root), project.Path);
        var visible = report.Files.Where(f => !IsPathSensitive(evaluator, project.Path, f.Path)).ToArray();
        return JsonSerializer.Serialize(new GitChangesResponseDto(
            ProjectId: project.Id,
            ProjectPath: project.Path,
            Available: report.Available,
            Root: report.Root,
            Error: report.Error,
            Files: visible.Select(f => new GitChangeFileDto(
                Path: f.Path,
                OldPath: f.OldPath,
                Kind: f.Kind,
                IndexStatus: f.IndexStatus,
                WorktreeStatus: f.WorktreeStatus,
                Exists: f.Exists,
                IsBinary: f.IsBinary,
                AddedLines: f.AddedLines,
                RemovedLines: f.RemovedLines)).ToArray()));
    }

    public async Task<string> GetGitDiffJsonAsync(string projectIdOrPath, string relativePath, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
            throw new ArgumentException("缺少 path 参数。");
        var project = ResolveGitDirectory(projectIdOrPath);
        var evaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(_layout.Root), project.Path);
        if (IsPathSensitive(evaluator, project.Path, relativePath))
            throw new UnauthorizedAccessException("安全策略禁止预览该文件差异。");
        var diff = await DiffQuery.FileAsync(project.Path, relativePath, cancellationToken: cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(new GitDiffResponseDto(
            Path: diff.Path,
            OldPath: diff.OldPath,
            IsBinary: diff.IsBinary,
            Truncated: diff.Truncated,
            Error: diff.Error,
            Hunks: diff.Hunks.Select(h => new GitDiffHunkDto(
                Header: h.Header,
                OldStart: h.OldStart,
                OldLines: h.OldLines,
                NewStart: h.NewStart,
                NewLines: h.NewLines,
                Lines: h.Lines.Select(l => new GitDiffLineDto(Kind: l.Kind.ToString(), Text: l.Text)).ToArray())).ToArray()));
    }

    public async Task<(IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot, ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Subscription)>
        SubscribeSessionAsync(string sessionId, long? lastSeq, CancellationToken cancellationToken, string? epoch = null)
    {
        using var lease = await AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
        var tracked = lease.Tracked;
        var stream = tracked.Subscribe(epoch is null || epoch == tracked.Epoch ? lastSeq : null, mobileCanApprove: null);
        return (stream.Catchup, stream.NeedSnapshot, stream.Live, stream.Subscription);
    }

    public async Task<(string Epoch, long Seq, IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot,
        ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Subscription)>
        SubscribeMobileAsync(string sessionId, string? epoch, long? after, CancellationToken ct, bool mobileCanApprove)
    {
        using var lease = await AcquireAsync(sessionId, ct).ConfigureAwait(false);
        var tracked = lease.Tracked;
        return tracked.Subscribe(epoch == tracked.Epoch ? after : null, mobileCanApprove);
    }

    public (ChannelReader<BrowserRelayStreamFrame> Reader, IDisposable Subscription) SubscribeGlobal()
    {
        var id = Guid.NewGuid();
        var channel = Channel.CreateUnbounded<BrowserRelayStreamFrame>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
        _globalListeners[id] = channel.Writer;
        return (channel.Reader, new GlobalSubscription(this, id, channel.Writer));
    }

    private void BroadcastGlobal(string type, object payload)
    {
        var seq = Interlocked.Increment(ref _globalSeq);
        var frame = new BrowserRelayStreamFrame(seq, type, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow);
        foreach (var writer in _globalListeners.Values)
            writer.TryWrite(frame);
    }

    private ProjectRecord ResolveGitDirectory(string projectIdOrPath)
    {
        try { return ResolveProject(projectIdOrPath); }
        catch (KeyNotFoundException)
        {
            if (!string.IsNullOrWhiteSpace(projectIdOrPath))
            {
                var normalized = AppDataLayout.NormalizeProjectPath(projectIdOrPath);
                if (Directory.Exists(normalized) && _metadata.ListSessionsByAdditionalDirectory(normalized).Count > 0)
                    return new ProjectRecord(AppDataLayout.PathKey(normalized), normalized);
            }
            throw;
        }
    }

    private ProjectRecord ResolveProject(string projectIdOrPath)
    {
        if (string.IsNullOrWhiteSpace(projectIdOrPath))
        {
            var activePath = ActiveProjectPathAccessor?.Invoke();
            if (!string.IsNullOrWhiteSpace(activePath))
                return _metadata.GetOrCreateProject(activePath);
            throw new KeyNotFoundException("未指定项目且当前无活动项目。");
        }
        return _metadata.ListProjects().FirstOrDefault(p => string.Equals(p.Id, projectIdOrPath, StringComparison.Ordinal))
            ?? _metadata.TryGetProject(AppDataLayout.NormalizeProjectPath(projectIdOrPath))
            ?? throw new KeyNotFoundException($"未找到项目：{projectIdOrPath}");
    }

    private sealed record Lease(TrackedSession Tracked, IDisposable? Pin = null) : IDisposable
    {
        public IBrowserSessionCommands? Commands => Tracked.Commands;
        public void Dispose() => Pin?.Dispose();
    }

    private async Task<Lease> AcquireAsync(string sessionId, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Host is { } host)
        {
            // 每次向宿主借用。相同 ID 在重启或闲置卸载后可能已是另一条内存实例。
            var (live, pin) = await host.AcquireAsync(sessionId, cancellationToken).ConfigureAwait(false);
            try { return new Lease(TrackBorrowed(live.Session, live), pin); }
            catch { pin.Dispose(); throw; }
        }
        if (_sessions.TryGetValue(sessionId, out var tracked)) return new Lease(tracked);
        if (HostSessionResolver?.Invoke(sessionId) is { } borrowed)
            return new Lease(TrackBorrowed(borrowed));
        var resumed = await _manager.ResumeAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return new Lease(TrackOwned(resumed));
    }

    private TrackedSession TrackBorrowed(PersistentSession session, IBrowserSessionCommands? commands = null)
    {
        var id = session.Session.Id;
        var lifetime = commands?.Lifetime ?? CancellationToken.None;
        lock (_tracking)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            lifetime.ThrowIfCancellationRequested();
            if (_sessions.TryGetValue(id, out var existing) && ReferenceEquals(existing.Session, session)) return existing;
            var tracked = new TrackedSession(this, session, ownedByRelay: false, commands);
            _sessions[id] = tracked;
            tracked.WatchLifetime(lifetime);
            return tracked;
        }
    }

    private TrackedSession TrackOwned(PersistentSession session)
    {
        var tracked = new TrackedSession(this, session, ownedByRelay: true);
        if (_sessions.TryAdd(session.Session.Id, tracked))
            return tracked;
        _ = tracked.DisposeAsync();
        return _sessions[session.Session.Id];
    }

    private enum SnapshotAudience { Extension, MobileReader, MobileApprover }

    private SessionSnapshotDto BuildSnapshotDto(TrackedSession tracked, SnapshotAudience audience = SnapshotAudience.Extension)
    {
        var s = tracked.Session;
        var (messages, seq, state) = tracked.ReadView();
        var page = messages.Skip(Math.Max(0, messages.Count - 30)).ToArray();
        var pending = audience switch
        {
            SnapshotAudience.Extension => BuildPendingUiDtos(tracked),
            SnapshotAudience.MobileApprover => PendingMobileUi(tracked).Select(MobileUiDto).ToArray(),
            _ => Array.Empty<PendingUiRequestDto>()
        };
        var queued = state?.Queue.Select(item => item.Text).ToArray() ?? (s.Chat as IQueuedChatSession)?.PendingQueue.QueuedTexts ?? [];
        var thinking = state?.ThinkingLevel ?? (s.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? _manager.Settings.Current.ThinkingLevel ?? "off";
        var execMode = state?.ExecutionMode ?? (s.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual";
        var canImages = state?.CanSendImages ?? (s.Chat as IChatAttachments)?.CanSendImages ?? false;
        var usage = s.Coordinator.GetUsage().Session;

        return new SessionSnapshotDto(
            Epoch: tracked.Epoch,
            Seq: seq,
            Session: new SessionSummaryDto(
                Id: s.Session.Id,
                ProjectId: s.Project.Id,
                ProjectPath: s.Project.Path,
                ProjectName: ProjectName(s.Project),
                AdditionalDirectories: MapDirectoriesDto(state?.AdditionalDirectories ?? s.Directories?.Snapshot()),
                Name: state?.Title ?? SessionTitles.Display(s.Session),
                Backend: BackendCapabilities.StorageId(s.Session.Backend),
                BackendName: BackendCapabilities.For(s.Session.Backend).Name,
                Model: state?.Model ?? s.Chat.CurrentModel,
                ThinkingLevel: thinking,
                ExecutionMode: execMode,
                CanSendImages: canImages,
                Connection: (state?.Connection ?? s.Chat.Connection).ToString(),
                Activity: (state?.Activity ?? s.Chat.Activity).ToString(),
                CanSend: state?.CanSend ?? s.Chat.CanSend,
                CanStop: state?.CanStop ?? s.Chat.CanStop,
                QueuedCount: state?.QueuedCount ?? s.Chat.QueuedCount,
                QueuedTexts: queued,
                PlanSnippet: (s.Chat as NativeCSharpChatSession)?.CurrentPlanSnippet,
                Usage: new SessionUsageDto(
                    Input: usage.Input.Value,
                    Output: usage.Output.Value,
                    AssistantMessages: usage.AssistantMessageCount)),
            HasEarlier: messages.Count > 30,
            TotalMessages: messages.Count,
            Messages: page.Select(message => ChatMessageDto.From(message, audience != SnapshotAudience.MobileReader)).ToArray(),
            PendingUi: pending);
    }

    private string BuildSnapshotJson(TrackedSession tracked, SnapshotAudience audience = SnapshotAudience.Extension) =>
        JsonSerializer.Serialize(BuildSnapshotDto(tracked, audience));

    private static string BuildEntriesPageJson(TrackedSession tracked, string? beforeId, int limit)
    {
        var messages = tracked.ReadView().Messages;
        var end = messages.Count;
        if (!string.IsNullOrWhiteSpace(beforeId))
        {
            for (var i = 0; i < messages.Count; i++)
            {
                if (string.Equals(messages[i].Id, beforeId, StringComparison.Ordinal))
                {
                    end = i;
                    break;
                }
            }
        }
        var start = Math.Max(0, end - limit);
        var slice = messages.Skip(start).Take(end - start).Select(message => ChatMessageDto.From(message)).ToArray();
        return JsonSerializer.Serialize(new SessionEntriesPageDto(
            Epoch: tracked.Epoch,
            HasEarlier: start > 0,
            Total: messages.Count,
            Messages: slice));
    }

    private PendingUiRequestDto[] BuildPendingUiDtos(TrackedSession tracked)
    {
        if (!CanDeliverUiToExtension(tracked)) return [];
        var ui = tracked.Session.Chat as IExtensionUiSession;
        if (ui is null) return [];
        var list = new List<PendingUiRequestDto>();
        foreach (var req in ui.PendingExtensionUiRequests)
        {
            list.Add(new PendingUiRequestDto(
                Id: UiRequestId(req),
                RawId: req.Id,
                Method: req.Method,
                AllowSession: SharedApprovalGate.AllowsSession(req),
                ReceivedAtUtc: req.ReceivedAt,
                Payload: req.Payload));
        }
        return list.ToArray();
    }

    private static JsonElement ParseJsonElementOrEmpty(string? json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        return doc.RootElement.Clone();
    }

    private static bool IsPathSensitive(SecurityPolicyEvaluator evaluator, string projectRoot, string relativePath)
    {
        var clean = relativePath.Replace('\\', '/').TrimStart('/');
        if (clean.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            clean.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ||
            clean.Contains("..", StringComparison.Ordinal))
            return true;
        var full = Path.GetFullPath(Path.Combine(projectRoot, relativePath));
        if (!AppDataLayout.IsUnderDirectory(full, projectRoot)) return true;
        var decision = evaluator.Evaluate(new PureToolCall("read_" + Guid.NewGuid().ToString("N")[..6],
            "read_file", JsonSerializer.Serialize(new PathSecurityProbeDto(relativePath))));
        return decision.Action == SecurityAction.Deny;
    }

    public async ValueTask DisposeAsync()
    {
        TrackedSession[] sessions;
        lock (_tracking)
        {
            if (_disposed) return;
            _disposed = true;
            sessions = _sessions.Values.ToArray();
            _sessions.Clear();
        }
        foreach (var tracked in sessions) await tracked.DisposeAsync().ConfigureAwait(false);
        foreach (var writer in _globalListeners.Values)
            writer.TryComplete();
        _globalListeners.Clear();
    }

    private sealed class GlobalSubscription(BrowserRelaySessionService owner, Guid id, ChannelWriter<BrowserRelayStreamFrame> writer) : IDisposable
    {
        public void Dispose()
        {
            owner._globalListeners.TryRemove(id, out _);
            writer.TryComplete();
        }
    }

    private sealed class TrackedSession : IAsyncDisposable
    {
        private readonly BrowserRelaySessionService _owner;
        private readonly PersistentSession _session;
        private readonly bool _ownedByRelay;
        private readonly SharedApprovalGate _approvals;
        private readonly IExtensionUiSession? _ui;
        private readonly Lock _gate = new();
        private readonly LinkedList<BrowserRelayStreamFrame> _ring = new();
        private readonly Dictionary<Guid, Sub> _subscribers = new();
        private CancellationTokenRegistration _lifetime;
        private long _seq;
        private bool _disposed;

        public TrackedSession(BrowserRelaySessionService owner, PersistentSession session, bool ownedByRelay,
            IBrowserSessionCommands? commands = null)
        {
            _owner = owner;
            Commands = commands;
            Epoch = commands?.Epoch ?? Guid.NewGuid().ToString("N");
            _session = session;
            _ownedByRelay = ownedByRelay;
            _ui = session.Chat as IExtensionUiSession;
            _approvals = _ui is not null ? SharedApprovalRegistry.For(_ui) : throw new InvalidOperationException("会话缺少 IExtensionUiSession。");
            if (commands is not null)
            {
                commands.TimelineChanged += OnTimelineChanged;
                commands.BrowserStateChanged += OnBrowserStateChanged;
                commands.MobileUiChanged += OnMobileUiChanged;
            }
            _session.Chat.Event += OnChatEvent;
            _approvals.Requested += OnApprovalRequested;
            _approvals.Decided += OnApprovalDecided;
            if (_ui is not null)
            {
                _ui.ExtensionUiRequestReceived += OnUiRequestReceived;
                _ui.ExtensionUiRequestClosed += OnUiRequestClosed;
            }
            if (Commands is null && _session.Chat is IExecutionModeSession exec)
                exec.ExecutionModeChanged += OnExecutionModeChanged;
        }

        public PersistentSession Session => _session;
        public IBrowserSessionCommands? Commands { get; }
        public string Epoch { get; }
        public SharedApprovalGate Approvals => _approvals;
        public void WatchLifetime(CancellationToken token)
        {
            _lifetime = token.UnsafeRegister(static state =>
            {
                var tracked = (TrackedSession)state!;
                tracked._owner._sessions.TryRemove(new KeyValuePair<string, TrackedSession>(tracked.Session.Session.Id, tracked));
                tracked.Detach();
            }, this);
        }
        private long ReadSequence() { lock (_gate) return _seq; }

        public BrowserSessionView ReadView() =>
            Commands?.ReadBrowserView(ReadSequence) ??
            new(MessageBlockMapper.MapTranscript(Session.History.CurrentBranchMessages, Session.Chat.CurrentModel), ReadSequence());

        public (string Epoch, long Seq, IReadOnlyList<BrowserRelayStreamFrame> Catchup, bool NeedSnapshot,
            ChannelReader<BrowserRelayStreamFrame> Live, IDisposable Subscription) Subscribe(long? lastSeq, bool? mobileCanApprove)
        {
            var id = Guid.NewGuid();
            // 手机仅排队游标信号。满时 TryWrite 返回 false，不能静默丢弃中间序号或阻塞宿主。
            var ch = mobileCanApprove.HasValue
                ? Channel.CreateBounded<BrowserRelayStreamFrame>(new BoundedChannelOptions(RingCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    AllowSynchronousContinuations = false,
                    SingleReader = false // 溢出或会话关闭时生产端也会清空已失效的游标。
                })
                : Channel.CreateUnbounded<BrowserRelayStreamFrame>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
            List<BrowserRelayStreamFrame> catchup = [];
            var needSnapshot = false;
            var lifetime = mobileCanApprove is bool canApprove ? Commands?.SubscribeMobile(canApprove) : Commands?.SubscribeBrowser();
            var sub = new Sub(this, id, ch, lifetime, mobileCanApprove.HasValue);
            int count;
            long cursor;
            try
            {
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    _subscribers[id] = sub;
                    count = sub.Mobile ? 0 : _subscribers.Values.Count(s => !s.Mobile);
                    cursor = _seq;
                    var minSeq = _ring.First?.Value.Seq ?? (_seq + 1);
                    if (lastSeq is { } seq && (sub.Mobile || seq > 0) && seq <= _seq && seq >= minSeq - 1)
                        catchup = _ring.Where(f => f.Seq > seq).Select(sub.Project).ToList();
                    else needSnapshot = true;
                }
                if (!sub.Mobile) _owner.SubscriberCountChangedObserver?.Invoke(_session.Session.Id, count);
                return (Epoch, cursor, catchup, needSnapshot, ch.Reader, sub);
            }
            catch
            {
                // 释放订阅会回到宿主锁，不能持有网关锁。
                sub.Dispose();
                throw;
            }
        }

        // 宿主在锁内推送与桌面一致的状态，包括其他客户端改名、切换模型和结束维护。
        private void OnBrowserStateChanged(HostSessionState state) => Emit("status", new SessionStatusEventDto(
            SessionId: _session.Session.Id,
            Name: state.Title,
            Activity: state.Activity.ToString(),
            Connection: state.Connection.ToString(),
            Model: state.Model,
            ThinkingLevel: state.ThinkingLevel,
            ExecutionMode: state.ExecutionMode,
            CanSend: state.CanSend,
            CanStop: state.CanStop,
            QueuedCount: state.QueuedCount,
            QueuedTexts: state.Queue.Select(item => item.Text).ToArray(),
            AdditionalDirectories: MapDirectoriesDto(state.AdditionalDirectories)));

        public void PublishStatus()
        {
            if (Commands is not null) return; // 仅独立网关需要从聊天对象合成状态。
            Emit("status", new SessionStatusEventDto(
                SessionId: _session.Session.Id,
                Name: null,
                Activity: _session.Chat.Activity.ToString(),
                Connection: _session.Chat.Connection.ToString(),
                Model: _session.Chat.CurrentModel,
                ThinkingLevel: (_session.Chat as NativeCSharpChatSession)?.ThinkingLevel ?? "off",
                ExecutionMode: (_session.Chat as IExecutionModeSession)?.ExecutionMode ?? "manual",
                CanSend: _session.Chat.CanSend,
                CanStop: _session.Chat.CanStop,
                QueuedCount: _session.Chat.QueuedCount,
                QueuedTexts: (_session.Chat as IQueuedChatSession)?.PendingQueue.QueuedTexts ?? [],
                AdditionalDirectories: MapDirectoriesDto(_session.Directories?.Snapshot())));
        }

        public void PublishSnapshotEvent()
        {
            var snapshot = _owner.BuildSnapshotDto(this);
            // 序列化期间若已发出更新，通知客户端重读，不能给旧内容盖上新序号。
            lock (_gate)
            {
                if (snapshot.Seq == _seq) Emit("snapshot", snapshot);
                else Emit("history_sync", EmptyEventPayloadDto.Instance);
            }
        }

        private void OnExecutionModeChanged(string _) => PublishStatus();

        private void OnMobileUiChanged() => Emit("uiChanged", EmptyEventPayloadDto.Instance);

        private void OnApprovalRequested(SharedApprovalRequest req)
        {
            if (Commands is null) OnMobileUiChanged();
            if (!_owner.CanDeliverUiToExtension(this)) return;
            Emit("uiRequest", new UiRequestEventDto(
                Id: req.ApprovalId,
                RawId: req.ToolCallId,
                Method: "confirm",
                AllowSession: req.AllowSession,
                Payload: ParseJsonElementOrEmpty(req.ArgsJson),
                ToolName: req.ToolName,
                Summary: req.Summary));
            _owner.BroadcastGlobal("uiRequest", new GlobalUiRequestEventDto(
                SessionId: _session.Session.Id,
                ProjectId: _session.Project.Id,
                ProjectName: ProjectName(_session.Project),
                ApprovalId: req.ApprovalId,
                Summary: req.Summary ?? req.ToolName,
                AllowSession: req.AllowSession));
        }

        private void OnApprovalDecided(SharedApprovalResolution res)
        {
            if (Commands?.IsMobileTurn == true) return;
            var source = res.Source.StartsWith(IBrowserSessionCommands.MobileClientPrefix, StringComparison.Ordinal) ? "mobile" : res.Source;
            Emit("uiRequestClosed", new UiRequestClosedEventDto(
                Id: res.ApprovalId,
                Accepted: res.Accepted,
                Approved: res.Approved,
                Source: source,
                Message: res.Message));
            _owner.BroadcastGlobal("uiRequestClosed", new GlobalUiRequestClosedEventDto(
                SessionId: _session.Session.Id,
                ApprovalId: res.ApprovalId));
        }

        private void OnUiRequestReceived(ExtensionUiRequest req)
        {
            if (req.Method == "confirm") return; // Handled by SharedApprovalGate
            if (Commands is null) OnMobileUiChanged();
            if (!_owner.CanDeliverUiToExtension(this)) return;
            Emit("uiRequest", new UiRequestEventDto(
                Id: UiRequestId(req),
                RawId: req.Id,
                Method: req.Method,
                AllowSession: SharedApprovalGate.AllowsSession(req),
                Payload: req.Payload));
        }

        private void OnUiRequestClosed(ExtensionUiRequest req)
        {
            if (Commands is null) OnMobileUiChanged();
            if (req.Method == "confirm" || Commands?.IsMobileTurn == true) return;
            Emit("uiRequestClosed", new UiRequestClosedEventDto(Id: UiRequestId(req)));
        }

        // 此回调和 ReadView 中的游标读取都在宿主时间线锁内，只映射事件本身。
        private void OnTimelineChanged(SessionEvent e)
        {
            switch (e)
            {
                case SessionEvent.MessageStarted ms:
                    Emit("messageStarted", new MessageStartedEventDto(
                        MessageId: ms.MessageId,
                        Role: ms.Role == MessageRole.User ? "user" : "assistant",
                        Model: ms.Model));
                    break;
                case SessionEvent.BlockStarted bs:
                    Emit("blockStarted", new BlockStartedEventDto(
                        MessageId: bs.MessageId,
                        ContentIndex: bs.ContentIndex,
                        Kind: bs.Kind.ToString(),
                        ToolCallId: bs.ToolCallId,
                        ToolName: bs.ToolName));
                    break;
                case SessionEvent.TextAppended ta:
                    Emit("textDelta", new TextDeltaEventDto(
                        MessageId: ta.MessageId,
                        ContentIndex: ta.ContentIndex,
                        Delta: ta.Delta));
                    break;
                case SessionEvent.ThinkingAppended th:
                    Emit("thinkingDelta", new ThinkingDeltaEventDto(
                        MessageId: th.MessageId,
                        ContentIndex: th.ContentIndex,
                        Delta: th.Delta));
                    break;
                case SessionEvent.ToolCallAppended tc:
                    Emit("toolDelta", new ToolDeltaEventDto(
                        MessageId: tc.MessageId,
                        ContentIndex: tc.ContentIndex,
                        ToolCallId: tc.ToolCallId,
                        JsonFragment: tc.JsonFragment));
                    break;
                case SessionEvent.ToolCallStatusChanged st:
                    Emit("toolStatus", new ToolStatusEventDto(
                        MessageId: st.MessageId,
                        ContentIndex: st.ContentIndex,
                        ToolCallId: st.ToolCallId,
                        Status: st.Status.ToString(),
                        StatusText: st.StatusText,
                        DurationMs: st.DurationMs));
                    break;
                case SessionEvent.BlockFinished bf:
                    Emit("blockFinished", new BlockFinishedEventDto(
                        MessageId: bf.MessageId,
                        ContentIndex: bf.ContentIndex,
                        Block: ChatBlockDto.From(bf.FinalBlock)));
                    break;
                case SessionEvent.MessageFinished mf:
                    Emit("messageFinished", new MessageFinishedEventDto(
                        Message: ChatMessageDto.From(mf.FinalMessage),
                        Usage: mf.CumulativeUsage));
                    break;
            }
        }

        private void OnChatEvent(object? sender, SessionEvent e)
        {
            if (Commands is null) OnTimelineChanged(e);
            switch (e)
            {
                case SessionEvent.ActivityChanged ac:
                    PublishStatus();
                    _owner.BroadcastGlobal("sessionActivity", new GlobalSessionActivityEventDto(
                        SessionId: _session.Session.Id,
                        ProjectId: _session.Project.Id,
                        Activity: ac.Activity.ToString()));
                    break;
                case SessionEvent.ConnectionChanged:
                    PublishStatus();
                    break;
                case SessionEvent.QueueChanged qc:
                    Emit("queueChanged", new QueueChangedEventDto(
                        QueuedCount: qc.QueuedCount,
                        QueuedTexts: qc.QueuedTexts,
                        Steering: qc.Steering));
                    break;
                case SessionEvent.QueueCleared qcl:
                    Emit("queueCleared", new QueueClearedEventDto(ClearedTexts: qcl.ClearedTexts));
                    break;
                case SessionEvent.TurnSettled ts:
                    Emit("turnSettled", new TurnSettledEventDto(
                        Outcome: ts.Outcome.ToString(),
                        Summary: ts.Summary));
                    _owner.BroadcastGlobal("turnSettled", new GlobalTurnSettledEventDto(
                        SessionId: _session.Session.Id,
                        ProjectId: _session.Project.Id,
                        Outcome: ts.Outcome.ToString(),
                        Summary: ts.Summary));
                    break;
                case SessionEvent.SessionError se:
                    Emit("sessionError", new SessionErrorEventDto(
                        Kind: se.Kind.ToString(),
                        Message: se.Message));
                    break;
            }
        }

        private void Emit(string type, object payload)
        {
            lock (_gate)
            {
                if (_disposed) return;
                var frame = new BrowserRelayStreamFrame(++_seq, type, JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow);
                _ring.AddLast(frame);
                while (_ring.Count > RingCapacity) _ring.RemoveFirst();
                foreach (var sub in _subscribers.Values) sub.PublishLocked(frame);
            }
        }

        private bool Detach()
        {
            Sub[] subscriptions;
            lock (_gate)
            {
                if (_disposed) return false;
                _disposed = true;
                subscriptions = _subscribers.Values.ToArray();
                _ring.Clear();
            }
            if (Commands is not null)
            {
                Commands.TimelineChanged -= OnTimelineChanged;
                Commands.BrowserStateChanged -= OnBrowserStateChanged;
                Commands.MobileUiChanged -= OnMobileUiChanged;
            }
            _session.Chat.Event -= OnChatEvent;
            _approvals.Requested -= OnApprovalRequested;
            _approvals.Decided -= OnApprovalDecided;
            if (_ui is not null)
            {
                _ui.ExtensionUiRequestReceived -= OnUiRequestReceived;
                _ui.ExtensionUiRequestClosed -= OnUiRequestClosed;
            }
            if (Commands is null && _session.Chat is IExecutionModeSession exec)
                exec.ExecutionModeChanged -= OnExecutionModeChanged;
            foreach (var sub in subscriptions) sub.Dispose();
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            _lifetime.Unregister();
            if (Detach() && _ownedByRelay) await _session.DisposeAsync().ConfigureAwait(false);
        }

        private sealed class Sub(TrackedSession owner, Guid id, Channel<BrowserRelayStreamFrame> channel,
            IDisposable? lifetime, bool mobile) : IDisposable
        {
            private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(EmptyEventPayloadDto.Instance);
            private bool _lagged;
            public bool Mobile { get; } = mobile;

            public void PublishLocked(BrowserRelayStreamFrame frame)
            {
                if (_lagged || channel.Writer.TryWrite(Project(frame))) return;
                // 锁内只关闭流。传输层看到完成后断线并释放订阅，避免在网关锁内回调宿主。
                _lagged = true;
                Complete();
            }

            private void Complete()
            {
                channel.Writer.TryComplete();
                if (Mobile)
                    while (channel.Reader.TryRead(out _)) { }
            }

            // 旧扩展帧可能含审批原文。回放和实时流保留同一个序号，让手机按自己的权限重读。
            public BrowserRelayStreamFrame Project(BrowserRelayStreamFrame frame) => !Mobile ? frame : frame with
            {
                Type = frame.Type is "uiRequest" or "uiRequestClosed" or "snapshot" ? "uiChanged" : frame.Type,
                Payload = Empty
            };

            private int _done;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) != 0) return;
                int count;
                lock (owner._gate)
                {
                    owner._subscribers.Remove(id);
                    count = Mobile ? 0 : owner._subscribers.Values.Count(s => !s.Mobile);
                }
                Complete();
                lifetime?.Dispose();
                if (!Mobile) owner._owner.SubscriberCountChangedObserver?.Invoke(owner._session.Session.Id, count);
            }
        }
    }
}
