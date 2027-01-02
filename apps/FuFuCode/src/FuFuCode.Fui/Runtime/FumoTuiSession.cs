using Fumo.Kernel;
using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

/// <summary>
/// FumoHost 里一个 FUMO 会话在本窗口的代理。会话只由宿主持有：本端经 <see cref="RemoteSession"/> 按序收帧、发命令，
/// 帧投影成 <see cref="TuiEvent"/>；审批与交互只显示发给本窗口或未指定窗口的那些。关闭代理只是退订，回合在宿主里继续。
/// </summary>
internal sealed partial class FumoTuiSession : ITuiSession, IFuiWorkbenchSession, IChatAttachments, IFuiStructuredPromptSession,
    IFuiPlanSession, IFuiSessionInspector, IFuiStatusProvider, IFuiRuntimeCatalogManagement, IFuiProviderSession,
    IFuiBusyPromptSession, IFuiBusyAttachmentSession, IFuiQueueControlSession, IFuiContextNoteSession,
    IFuiSessionSyncSession, IFuiDialogSession, IFuiBackgroundWaitSession, IFuiExtensionSession,
    IFuiAppSettingsSession, IFuiTabSession, IFuiHostControlSession, IFuiDirectoriesSession,
    IFuiSessionPermissionsSession
{
    private static readonly string NativeBackend = BackendCapabilities.StorageId(BackendId.NativeCSharp);

    private readonly RemoteSession _remote;
    private readonly FumoClientRuntime _runtime;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Lock _gate = new();
    private readonly HashSet<string> _visibleApprovals = new(StringComparer.Ordinal);
    private readonly HashSet<string> _visibleDialogs = new(StringComparer.Ordinal);
    private readonly Task _pump;
    private readonly AdaptiveIdleReclaimer _reclaimer;
    private IReadOnlyList<TuiLine> _history;
    private IReadOnlyList<string?> _historySources;
    private FumoEventProjection _projection;
    private IReadOnlyList<HostBackgroundCommand> _background;
    private IReadOnlyList<SessionDirectoryBinding> _additionalDirectories = [];
    private string _lastProjectPath;
    private string? _lastTitle;
    private string? _blockedWaitingFor;
    private long? _lastContextTokens;
    private long? _lastContextWindow;
    private double? _lastCompactionThreshold;
    private string? _lastModel;
    private string? _lastThinkingLevel;
    private string? _lastExecutionMode;
    // 回合落定后等宿主宣布空闲再投影，期间的普通发送会被宿主当成后续消息。
    private SessionEvent.TurnSettled? _settled;
    // 本端已提交、宿主还没宣布空闲的回合（其他窗口发起的回合也算）。
    private bool _workerPending;
    private bool _sawHostBusy;
    private bool _settledWhileInflight;
    private int _inflight;
    private bool _closing;
    private Task? _shutdown;

    private FumoTuiSession(RemoteSession remote, FumoClientRuntime runtime,
        IReadOnlyList<HostExtension>? hostExtensions = null, string? startupNotice = null)
    {
        _remote = remote;
        _runtime = runtime;
        var snapshot = remote.Snapshot;
        var history = FumoEventProjection.ToSessionHistory(snapshot.History);
        var projected = FumoEventProjection.ReadHistoryWithSources(history, snapshot.History.Native, snapshot.History.FilePath,
            snapshot.Timeline);
        _history = projected.Lines;
        _historySources = projected.Sources;
        _projection = NewProjection(history);
        _background = snapshot.State.BackgroundCommands;
        _additionalDirectories = snapshot.State.AdditionalDirectories ?? snapshot.Session.AdditionalDirectories ?? [];
        _lastProjectPath = snapshot.Session.ProjectPath;
        _reclaimer = new AdaptiveIdleReclaimer(() => _remote.State.Busy || Volatile.Read(ref _workerPending));
        lock (_gate) ApplySnapshotLocked(snapshot, announceHistory: false);
        var releasedBytes = _remote.ReleaseSnapshotPayloadBytes();
        if (releasedBytes > 0) _reclaimer.NoteBurstBytes(releasedBytes);
        var reportedFailures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (hostExtensions is not null)
        {
            foreach (var status in hostExtensions)
                if (status.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Failed && reportedFailures.Add(status.Id))
                    _events.Writer.TryWrite(new TuiEvent.Message("extension:" + status.Id, "info", $"扩展 {status.Id}：{status.Error}"));
        }
        foreach (var status in runtime.Extensions.List())
            if (status.Phase == FuFuCode.Core.Extensions.ExtensionPhase.Failed && reportedFailures.Add(status.Id))
                _events.Writer.TryWrite(new TuiEvent.Message("extension:" + status.Id, "info", $"扩展 {status.Id}：{status.Error}"));
        if (!string.IsNullOrWhiteSpace(startupNotice))
            _events.Writer.TryWrite(new TuiEvent.Message("startup:model-sync", "info", startupNotice));
        if (snapshot.State.PreviousRunInterrupted && !snapshot.State.Busy)
            _events.Writer.TryWrite(new TuiEvent.Status("上次运行已中断", false));
        runtime.Retain();
        _pump = Task.Run(PumpAsync);
    }

    public string Project => _remote.Info.ProjectPath;
    public IReadOnlyList<SessionDirectoryBinding> AdditionalDirectories => _remote.AdditionalDirectories;
    public string Id => _remote.Id;
    public AppSettingsStore AppSettings => _runtime.Settings;
    public string? Model => _remote.State.Model;
    public string? CurrentPlanSnippet => _remote.State.PlanSnippet;
    public string ExecutionMode => _remote.State.ExecutionMode ?? "unknown";
    public bool IsPlanMode => _remote.State.IsPlanMode;
    public string? ApprovalLevel => _remote.State.ApprovalLevel;
    public int ActiveSessionOverrides => _remote.State.ActiveSessionOverrides;
    public string? ThinkingLevel => _remote.State.ThinkingLevel;
    public long? ContextWindow => _remote.State.ContextWindow;
    public long? ContextTokens => _remote.State.ContextTokens;
    public double? CompactionThreshold => _remote.State.CompactionThreshold;
    public string RuntimeLabel => "FUMO";
    public bool? HostIsElevated => _remote.HostIsElevated;
    public int? HostPid => _remote.HostPid;
    public string? HostEpoch => _remote.HostEpoch;
    public int QueuedCount => _remote.State.QueuedCount;
    public bool CanSendImages => _remote.State.CanSendImages;
    public FuiUsageInfo? LiveUsage => _remote.State.Usage is { AssistantMessageCount: > 0 } usage
        ? new(usage.Input.Value, usage.Output.Value, usage.TotalTokens.Value, usage.CacheRead.Value, usage.CacheWrite.Value)
        : null;
    public string? UsageSummary
    {
        get
        {
            if (_remote.State.Usage is not { AssistantMessageCount: > 0 } usage) return null;
            static string Number(long? value) => value is { } known
                ? known >= 1_000_000 ? (known / 1_000_000d).ToString("0.0", CultureInfo.InvariantCulture) + "M"
                : known >= 1_000 ? (known / 1_000d).ToString("0.0", CultureInfo.InvariantCulture) + "k"
                : known.ToString(CultureInfo.InvariantCulture)
                : "?";
            return Number(usage.Input.Value) + "/" + Number(usage.Output.Value);
        }
    }
    public IReadOnlyList<TuiLine> History => _history;
    public IReadOnlyList<string?> HistorySources => _historySources;

    /// <summary>控制器将初始历史复制到自有时间线后释放本代理的重复引用，避免后续重同步或切换时钉住旧列表。</summary>
    internal void ReleaseInitialHistory()
    {
        _history = [];
        _historySources = [];
    }
    public ChannelReader<TuiEvent> Events => _events.Reader;

    // ── 打开 ──────────────────────────────────────────────────────

    public static async Task<FumoTuiSession> OpenAsync(string project, string? dataRoot, string? sessionId,
        bool resumeLatest, CancellationToken ct, string? checkpointsMode = null, bool allowOtherProjects = false,
        IReadOnlyList<string>? additionalDirs = null)
    {
        ct.ThrowIfCancellationRequested();
        if (sessionId is not null && resumeLatest)
            throw new ArgumentException("--session 与 --continue 不能同时使用。");
        project = AppDataLayout.NormalizeProjectPath(project);
        var runtime = new FumoClientRuntime(new AppDataLayout(dataRoot), checkpointsMode);
        try
        {
            var selected = SelectSession(runtime, project, sessionId, resumeLatest, allowOtherProjects: allowOtherProjects);
            var targetProject = selected is null ? project : runtime.Metadata.GetProject(selected.ProjectId).Path;
            var reusedEmpty = false;
            if (selected is null && sessionId is null && !resumeLatest)
            {
                selected = await FindReusableEmptySessionAsync(runtime, targetProject, ct);
                reusedEmpty = selected is not null;
            }
            IReadOnlyList<SessionDirectoryBinding>? parsedExtraDirs = null;
            if (additionalDirs is { Count: > 0 })
            {
                var list = new List<SessionDirectoryBinding>(additionalDirs.Count);
                foreach (var raw in additionalDirs)
                {
                    if (!SessionDirectoryBinding.TryParseSpec(raw, targetProject, out var parsed, out var err))
                        throw new ArgumentException($"无效的 --add-dir 参数 '{raw}'：{err}");
                    list.Add(parsed!);
                }
                parsedExtraDirs = list;
            }
            await runtime.StartAsync(targetProject, ct);
            return await OpenSelectedAsync(runtime, targetProject, selected, ct, reusedEmpty, runtime.NextTabId(), parsedExtraDirs);
        }
        finally { await runtime.ReleaseAsync(); }
    }

    public async Task<ITuiSession> CloneTabAsync(string tabId, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var remote = await FuiHostCalls.Run(() => RemoteSession.OpenAsync(_runtime.RemoteForTab(tabId), Id, operation.Token));
        try { return new FumoTuiSession(remote, _runtime); }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }
    }

    public async Task<ITuiSession> OpenTabAsync(string tabId, string? sessionId, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var token = operation.Token;
        if (string.IsNullOrWhiteSpace(sessionId))
            return await OpenSelectedAsync(_runtime, Project, null, token, clientId: tabId);
        var target = SelectSession(_runtime, Project, sessionId.Trim(), false, allowOtherProjects: true)!;
        var targetProject = _runtime.Metadata.GetProject(target.ProjectId).Path;
        return await OpenSelectedAsync(_runtime, targetProject, target, token, clientId: tabId);
    }

    public void NotifyFocused()
    {
        var sessionId = Id;
        _ = Task.Run(async () =>
        {
            try { await _runtime.Host.FocusSessionAsync(sessionId).ConfigureAwait(false); }
            catch { }
        });
    }

    /// <summary>新开或订阅宿主里的会话。新会话默认完全访问权限并立即落盘，空会话同样可恢复。</summary>
    private static async Task<FumoTuiSession> OpenSelectedAsync(FumoClientRuntime runtime, string project, SessionRecord? selected,
        CancellationToken ct, bool reusedEmpty = false, string? clientId = null,
        IReadOnlyList<SessionDirectoryBinding>? additionalDirs = null)
    {
        var hadMessages = selected is not null && CheckPersistedHistory(runtime.Layout, selected);
        ct.ThrowIfCancellationRequested();
        var options = runtime.RemoteForTab(clientId);
        var defaultMode = FuiPermissionModes.FromApprovalLevel((runtime.Settings.Current.Fumo ?? new FumoSettings()).EffectiveDefaultApproval);
        var remote = await FuiHostCalls.Run(() => selected is null
            ? RemoteSession.CreateAsync(options,
                new HostCreateArgs(project, Backend: NativeBackend, ExecutionMode: defaultMode,
                    AdditionalDirectories: additionalDirs), ct)
            : RemoteSession.OpenAsync(options, selected.Id, ct));
        try
        {
            if (hadMessages && remote.Snapshot.History.Native.Count == 0)
                throw new InvalidDataException("FUMO 未能恢复已有历史；未打开替代会话。");
            if (selected is not null && additionalDirs is { Count: > 0 })
            {
                foreach (var dir in additionalDirs)
                    await FuiHostCalls.Run(() => remote.AddDirectoryAsync(dir.Path, dir.Access, dir.Alias, ct));
            }
            string? startupNotice = null;
            if (selected is not null)
            {
                var missingFile = !File.Exists(NativeSessionFactory.SessionFilePath(runtime.Layout, selected.ProjectId, selected.Id));
                if ((missingFile || reusedEmpty) && !IsTeamMember(await runtime.Teams.TeamAsync(new("list"), ct), selected.Id))
                {
                    if (missingFile) await FuiHostCalls.Run(() => remote.SetModeAsync(defaultMode, ct));
                    if (reusedEmpty) startupNotice = await SyncReusedEmptyDefaultsAsync(runtime.Settings.Current, remote, ct);
                }
            }
            await runtime.SyncHostExtensionsAsync(ct).ConfigureAwait(false);
            return new FumoTuiSession(remote, runtime, runtime.HostExtensionStates?.Values.ToArray(), startupNotice);
        }
        catch
        {
            await remote.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 沿用空会话时把模型与思考等级对齐当前默认值；
    /// 默认模型不在端点目录或端点暂不可达时不阻断启动，保留原会话模型并返回非阻断提示；
    /// 思考等级新模型不接受时同样保留会话原值。
    /// </summary>
    private static async Task<string?> SyncReusedEmptyDefaultsAsync(AppSettings settings, RemoteSession remote, CancellationToken ct)
    {
        string? startupNotice = null;
        var desiredModel = settings.ResolveEffectiveModelId();
        var desiredThinking = string.IsNullOrWhiteSpace(settings.ThinkingLevel) ? "off" : FuiThinkingLevels.Normalize(settings.ThinkingLevel);
        if (!string.IsNullOrWhiteSpace(desiredModel) && !string.Equals(remote.State.Model, desiredModel, StringComparison.Ordinal))
        {
            try { await remote.SetModelAsync(desiredModel, null, ct); }
            catch (HostRequestException ex)
            {
                startupNotice = $"默认模型 {desiredModel} 当前不可用（{ex.Message}）；已保留会话模型 {remote.State.Model ?? "未设置"}，请使用 /model 切换。";
            }
        }
        if (!string.Equals(remote.State.ThinkingLevel ?? "off", desiredThinking, StringComparison.OrdinalIgnoreCase))
        {
            try { await remote.SetThinkingAsync(desiredThinking, ct); }
            catch (HostRequestException) { }
        }
        return startupNotice;
    }

    /// <summary>不在宿主里被任何窗口打开、也没被其他端占用的已知空会话；两个新窗口不会落到同一条空会话上。</summary>
    private static async Task<SessionRecord?> FindReusableEmptySessionAsync(FumoClientRuntime runtime, string project,
        CancellationToken ct)
    {
        var owner = runtime.Metadata.TryGetProject(project);
        if (owner is null) return null;
        var fumoDir = Path.Combine(runtime.Layout.ProjectSessionsDirectory(owner.Id), "fumo");
        HashSet<string>? open = null;
        TeamResult? teams = null;
        foreach (var record in runtime.Metadata.ListSessions(owner.Id))
        {
            if (record.ProjectId != owner.Id) continue;
            if (record.Backend != BackendId.NativeCSharp) continue;
            if (!string.IsNullOrWhiteSpace(record.Name)) continue;
            if (!IsKnownEmptySession(runtime.Layout, record)) continue;
            if (SessionTurnLock.IsBusy(fumoDir, record.Id, out _)) continue;
            open ??= (await LiveSessionsAsync(runtime, ct)).Where(s => s.Subscribers > 0).Select(s => s.Id)
                .ToHashSet(StringComparer.Ordinal);
            if (open.Contains(record.Id)) continue;
            teams ??= await runtime.Teams.TeamAsync(new("list"), ct);
            if (IsTeamMember(teams, record.Id)) continue;
            return record;
        }
        return null;
    }

    /// <summary>宿主当前持有的会话（连不上宿主时拉起它）。</summary>
    private static async Task<IReadOnlyList<HostLiveSession>> LiveSessionsAsync(FumoClientRuntime runtime, CancellationToken ct) =>
        (await FuiHostCalls.Run(() => RemoteSession.QueryAsync<HostStatus>(runtime.Remote, HostProtocol.Ops.Status, null, ct)))
        .Sessions;

    private static bool IsKnownEmptySession(AppDataLayout layout, SessionRecord record)
    {
        if (!string.IsNullOrWhiteSpace(record.Name)) return false;
        var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        if (!File.Exists(path)) return string.IsNullOrWhiteSpace(record.FilePath);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            return KernelEventLog.InspectSummary(stream).MessageCount == 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool ShouldSkipForContinue(AppDataLayout layout, SessionRecord record)
    {
        var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        var info = new FileInfo(path);
        if (!info.Exists)
            return string.IsNullOrWhiteSpace(record.Name) && string.IsNullOrWhiteSpace(record.FilePath);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                64 * 1024, FileOptions.SequentialScan);
            var summary = KernelEventLog.InspectSummary(stream);
            if (summary.MessageCount == 0 && string.IsNullOrWhiteSpace(record.Name))
                return true;
            var entry = new SessionSummaryEntry(info.Length, info.LastWriteTimeUtc.Ticks, Readable: true,
                summary.MessageCount, summary.FirstUserText, summary.HasHumanMessage, summary.HasNonHumanInbound);
            // 共享注意力谓词：没有人类输入（含未与人类对话过的团队成员）或“未继续的 fork 副本”都不算可继续会话。
            return !SessionAttention.IsResumable(record, entry, fileExists: true);
        }
        catch
        {
            return false;
        }
    }

    internal static string? TryResolveSessionProject(DesktopMetadataStore metadata, string project, string sessionId)
    {
        var normalized = TuiOptions.NormalizeSessionId(sessionId);
        if (normalized.Length == 0) return null;
        var record = metadata.TryGetSession(normalized);
        if (record is null)
        {
            var owner = metadata.TryGetProject(AppDataLayout.NormalizeProjectPath(project));
            if (owner is not null)
            {
                var local = metadata.ListSessions(owner.Id)
                    .Where(c => c.ProjectId == owner.Id && c.Backend == BackendId.NativeCSharp &&
                                c.Id.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                    .Take(2).ToArray();
                if (local.Length == 1) record = local[0];
            }
        }
        if (record is null)
        {
            var global = metadata.ListAllSessions()
                .Where(c => c.Backend == BackendId.NativeCSharp &&
                            c.Id.StartsWith(normalized, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
            if (global.Length == 1) record = global[0];
        }
        if (record is null) return null;
        try { return metadata.GetProject(record.ProjectId).Path; }
        catch { return null; }
    }

    private static SessionRecord? SelectSession(FumoClientRuntime runtime, string project,
        string? id, bool resumeLatest, bool allowOtherProjects = false)
    {
        if (id is null && !resumeLatest) return null;
        var metadata = runtime.Metadata;
        var owner = metadata.TryGetProject(project);
        if (id is not null)
        {
            id = TuiOptions.NormalizeSessionId(id);
            if (id.Length == 0)
                throw new KeyNotFoundException("会话 ID 不能为空。");
            var record = metadata.TryGetSession(id);
            if (record is null && owner is not null)
            {
                var localMatches = metadata.ListSessions(owner.Id)
                    .Where(candidate => candidate.ProjectId == owner.Id &&
                                        candidate.Backend == BackendId.NativeCSharp &&
                                        candidate.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (localMatches.Length == 1) record = localMatches[0];
                else if (localMatches.Length > 1)
                    throw new InvalidOperationException($"会话前缀“{id}”匹配当前项目的多条会话，请使用更长前缀或完整 ID。");
            }
            if (record is null && allowOtherProjects)
            {
                var globalMatches = metadata.ListAllSessions()
                    .Where(candidate => candidate.Backend == BackendId.NativeCSharp &&
                                        candidate.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (globalMatches.Length == 1) record = globalMatches[0];
                else if (globalMatches.Length > 1)
                    throw new InvalidOperationException($"会话前缀“{id}”匹配多条会话，请使用更长前缀或完整 ID。");
            }
            record ??= metadata.GetSession(id);
            if (!allowOtherProjects && !metadata.SessionContainsDirectory(record.Id, project))
                throw new InvalidOperationException("所选会话不属于当前项目。");
            if (record.Backend != BackendId.NativeCSharp)
                throw new InvalidOperationException("所选会话不是 FUMO 会话。");
            var recordProject = metadata.GetProject(record.ProjectId);
            if (!Directory.Exists(recordProject.Path))
                throw new DirectoryNotFoundException($"会话所属项目目录已不存在：{recordProject.Path}");
            return record;
        }
        // ListSessions is ordered by last_opened_utc. Skip known-empty ghost sessions and untouched
        // non-human team members so --continue lands on a real conversation, while never hiding
        // corrupt or missing persisted files.
        if (owner is not null)
        {
            var candidates = metadata.ListSessions(owner.Id)
                .Where(record => record.ProjectId == owner.Id && record.Backend == BackendId.NativeCSharp)
                .ToArray();
            var nonEmpty = candidates.FirstOrDefault(record => !ShouldSkipForContinue(runtime.Layout, record));
            if (nonEmpty is not null) return nonEmpty;
            var fallback = candidates.FirstOrDefault();
            if (fallback is not null) return fallback;
        }
        throw new InvalidOperationException("当前项目没有可继续的 FUMO 会话。");
    }

    private static bool CheckPersistedHistory(AppDataLayout layout, SessionRecord record)
    {
        // An explicit terminal resume must not claim that an empty replacement is the previous conversation.
        if (Path.GetFileName(record.Id) != record.Id)
            throw new InvalidDataException("FUMO 会话历史路径无效。");
        var path = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        if (!File.Exists(path))
        {
            if (!string.IsNullOrWhiteSpace(record.FilePath))
                throw new FileNotFoundException("找不到 FUMO 会话历史文件。", path);
            return false;
        }
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var relocatedMatch = record.FilePath is { Length: > 0 } stored &&
            string.Equals(Path.GetFileName(stored), record.Id + ".jsonl", comparison) &&
            string.Equals(Path.GetFileName(Path.GetDirectoryName(stored)), "fumo", comparison) &&
            File.Exists(path);
        if (record.FilePath is not null &&
            !string.Equals(Path.GetFullPath(path), Path.GetFullPath(record.FilePath), comparison) &&
            !relocatedMatch)
            throw new InvalidDataException("FUMO 会话历史路径无效。");
        // On Linux, KernelEventLog takes an exclusive flock (FileShare.None) briefly while appending;
        // retry transient sharing violations so reopening an active streaming session succeeds cleanly.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    64 * 1024, FileOptions.SequentialScan);
                return KernelEventLog.InspectSummary(stream).MessageCount != 0;
            }
            catch (IOException) when (attempt < 20)
            {
                Thread.Sleep(15);
            }
        }
    }

    // ── 发送、队列与停止 ──────────────────────────────────────────

    public Task SendAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync(text, HostDelivery.Immediate, null, null, null, ct);
    }

    public Task SteerAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync(text, HostDelivery.Steer, null, null, null, ct);
    }

    public Task QueueAsync(string text, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return SubmitAsync(text, HostDelivery.FollowUp, null, null, null, ct);
    }

    /// <summary>
    /// 立即发送要求当前空闲；插话与排队在运行中直接挂载，若回合已结束或刚进入收尾则自动降级为新回合立即发送。
    /// 立即发送在请求发出前就标记回合与待显示的图片：宿主可能在应答之前就推来这条用户消息。
    /// </summary>
    private async Task SubmitAsync(string text, HostDelivery delivery, IReadOnlyList<ChatImage>? images,
        IReadOnlyList<string?>? imageHashes, IReadOnlyList<TuiImage>? display, CancellationToken ct)
    {
        if (delivery == HostDelivery.Immediate)
        {
            await SendSingleAttemptAsync(text, HostDelivery.Immediate, images, imageHashes, display, requireIdle: true, ct)
                .ConfigureAwait(false);
            return;
        }

        HostDelivery initialDelivery;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (_remote.State.Activity == SessionActivity.Cancelling)
                throw new InvalidOperationException("正在停止当前回合，暂不接受新消息。");
            var isBlockedWait = !string.IsNullOrWhiteSpace(_blockedWaitingFor);
            if (delivery == HostDelivery.FollowUp)
            {
                // 运行中或阻塞等待协作回复时保持 FollowUp 排队，不降级成 Immediate、不打断等待。
                initialDelivery = IsRunningForBusyDeliveryLocked() || isBlockedWait
                    ? HostDelivery.FollowUp
                    : HostDelivery.Immediate;
            }
            else
            {
                // Steer：运行中直接插话；阻塞等待协作回复时走 Immediate，由宿主无损将等待转入后台并立刻启动新回合。
                initialDelivery = IsRunningForBusyDeliveryLocked() ? delivery : HostDelivery.Immediate;
            }
        }

        try
        {
            await SendSingleAttemptAsync(text, initialDelivery, images, imageHashes, display, requireIdle: false, ct)
                .ConfigureAwait(false);
            if (initialDelivery == HostDelivery.Immediate) AnnounceDegradedImmediateStart();
            return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && initialDelivery != HostDelivery.Immediate && IsHostNotRunningError(ex))
        {
            // 兼容尚未重启的旧 FumoHost：插话/排队撞上回合刚结束时降级为新回合立即发送。
            try
            {
                await SendSingleAttemptAsync(text, HostDelivery.Immediate, images, imageHashes, display, requireIdle: false, ct)
                    .ConfigureAwait(false);
                AnnounceDegradedImmediateStart();
                return;
            }
            catch (Exception retryEx) when (!ct.IsCancellationRequested && IsHostBusyError(retryEx))
            {
                // 旧宿主刚接收完上一条立即发送、ActivityChanged(Running) 尚未回传的毫秒空窗：短暂让出后重试原投递。
                await Task.Delay(25, ct).ConfigureAwait(false);
                await SendSingleAttemptAsync(text, delivery, images, imageHashes, display, requireIdle: false, ct)
                    .ConfigureAwait(false);
                return;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && initialDelivery == HostDelivery.Immediate && IsHostBusyError(ex))
        {
            // 降级为立即发送期间另一端恰好开了新回合：退回原插话/排队语义挂载上去。
            await SendSingleAttemptAsync(text, delivery, images, imageHashes, display, requireIdle: false, ct)
                .ConfigureAwait(false);
        }
    }

    private async Task SendSingleAttemptAsync(string text, HostDelivery delivery, IReadOnlyList<ChatImage>? images,
        IReadOnlyList<string?>? imageHashes, IReadOnlyList<TuiImage>? display, bool requireIdle, CancellationToken ct)
    {
        var immediate = delivery == HostDelivery.Immediate;
        var reserveTurn = immediate && images is not { Count: > 0 };
        var expectedImages = immediate && display is { Count: > 0 };
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (immediate)
            {
                if (requireIdle) EnsureIdleLocked();
                else FlushSettledLocked();
            }
            if (reserveTurn)
            {
                _inflight++;
                _workerPending = true;
                _sawHostBusy = false;
                _settledWhileInflight = false;
            }
            if (expectedImages) _projection.ExpectUserImages(display);
        }
        try
        {
            await FuiHostCalls.Run(() => _remote.SendAsync(text, delivery, images, ct, imageHashes));
        }
        catch
        {
            lock (_gate)
            {
                if (expectedImages) _projection.ExpectUserImages(null);
                if (reserveTurn)
                {
                    _workerPending = _remote.State.Busy;
                    _sawHostBusy = _workerPending;
                }
            }
            throw;
        }
        finally
        {
            if (reserveTurn)
                lock (_gate)
                {
                    _inflight--;
                    if (_inflight == 0 && _settledWhileInflight && _settled is null)
                    {
                        _settledWhileInflight = false;
                        _workerPending = false;
                        _sawHostBusy = false;
                    }
                }
        }
    }

    private void AnnounceDegradedImmediateStart()
    {
        lock (_gate)
        {
            if (_closing || _sawHostBusy || !_workerPending) return;
            _events.Writer.TryWrite(new TuiEvent.Status("运行中", true));
        }
    }

    private void EnsureIdleLocked()
    {
        var state = _remote.State;
        var hasTeamWait = !string.IsNullOrWhiteSpace(_blockedWaitingFor) &&
            !string.Equals(_blockedWaitingFor, "human", StringComparison.Ordinal);
        if (_workerPending || state.Busy || (!hasTeamWait && state.QueuedCount != 0))
            throw new InvalidOperationException("会话仍在运行；请使用 /queue 排队或 /steer 插话。");
    }

    private bool IsRunningForBusyDeliveryLocked()
    {
        var state = _remote.State;
        if (_settled is not null || state.Activity == SessionActivity.Cancelling)
            return false;
        if (state.Activity is SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Retrying)
            return _workerPending || state.Busy;
        // 刚提交完上一条立即发送、宿主尚未推回 ActivityChanged(Running) 时仍视为运行中，避免误报。
        return (_workerPending || state.Busy) && state.Activity == SessionActivity.Idle;
    }

    private static bool IsHostBusyError(Exception ex) =>
        ex is HostRequestException { Error: "busy" } ||
        ex.InnerException is HostRequestException { Error: "busy" };

    private static bool IsHostNotRunningError(Exception ex) =>
        (ex is HostRequestException hre && hre.Error.Contains("仅能向运行中的会话插话或排队", StringComparison.Ordinal)) ||
        (ex.InnerException is HostRequestException inner && inner.Error.Contains("仅能向运行中的会话插话或排队", StringComparison.Ordinal));

    public async Task<FuiDequeuedPrompt?> DequeueLastAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        var dequeued = await FuiHostCalls.Run(() => _remote.DequeueLastAsync(ct));
        return dequeued is null ? null : new(dequeued.Text, dequeued.WasSteering, dequeued.Images);
    }

    /// <summary>备注追加在下一轮请求的尾部；宿主拒绝时如实报错。</summary>
    public void AddContextNote(string note)
    {
        ThrowIfClosing();
        _ = AddContextNoteAsync(note);
    }

    private async Task AddContextNoteAsync(string note)
    {
        try { await FuiHostCalls.Run(() => _remote.AddContextNoteAsync(note, _lifetime.Token)); }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) { Notice("error", "上下文备注未能送达：" + e.Message); }
    }

    public async Task<FuiHostElevationSnapshot> ReadHostElevationAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        using var operation = BeginOperation(ct);
        var clientElevated = HostElevation.IsCurrentProcessElevated();
        try
        {
            var status = await FuiHostCalls.Run(() => _runtime.Host.StatusAsync(operation.Token)).ConfigureAwait(false);
            HostResourceSnapshot? resources = null;
            try { resources = await _runtime.Host.ResourcesAsync(operation.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
            return new FuiHostElevationSnapshot(
                ClientElevated: clientElevated,
                HostElevated: status.IsElevated,
                HostPid: status.Pid,
                HostEpoch: status.Epoch,
                LiveSessions: status.Sessions.Count,
                ActiveTurns: resources?.ActiveTurns ?? 0,
                WaitingTurns: resources?.WaitingTurns ?? 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new FuiHostElevationSnapshot(
                ClientElevated: clientElevated,
                HostElevated: _remote.HostIsElevated,
                HostPid: _remote.HostPid,
                HostEpoch: _remote.HostEpoch,
                LiveSessions: 0,
                ActiveTurns: 0,
                WaitingTurns: 0);
        }
    }

    public async Task<HostWelcome> RestartHostAsync(bool force, CancellationToken ct)
    {
        ThrowIfClosing();
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => _runtime.Host.RestartHostAsync(force, operation.Token)).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        return FuiHostCalls.Run(() => _remote.StopAsync(ct));
    }

    public Task<string> BackgroundWaitAsync(CancellationToken ct)
    {
        ThrowIfClosing();
        return FuiHostCalls.Run(() => _remote.BackgroundWaitAsync(ct));
    }

    // ── 元数据（草稿、标题标记）直接读写数据根 ────────────────────

    public string? LoadPersistedDraft()
    {
        try { return _runtime.Metadata.GetDraft(Id); }
        catch { return null; }
    }

    public void SavePersistedDraft(string text)
    {
        try { _runtime.Metadata.SetDraft(Id, text ?? ""); }
        catch { }
    }

    public bool CanAutoTitle()
    {
        try
        {
            var pres = SessionNamingState.Load(_runtime.Metadata, Id);
            return !pres.NameUserSet && !pres.NameAutoAttempted;
        }
        catch { return true; }
    }

    public bool IsNameUserSet
    {
        get
        {
            try { return SessionNamingState.Load(_runtime.Metadata, Id).NameUserSet; }
            catch { return false; }
        }
    }

    public void MarkAutoTitleAttempted()
    {
        try
        {
            var metadata = _runtime.Metadata;
            var pres = SessionNamingState.Load(metadata, Id);
            if (!pres.NameAutoAttempted)
                SessionNamingState.Save(metadata, Id, pres with { NameAutoAttempted = true });
        }
        catch { }
    }

    // ── 审批与交互 ────────────────────────────────────────────────

    public Task RespondAsync(string id, bool allow, CancellationToken ct) => DecideAsync(id, allow ? "approve" : "deny", ct);

    // Grants an outside command start directory for the rest of this session (only offered when AllowSession).
    public Task RespondForSessionAsync(string id, CancellationToken ct) => DecideAsync(id, "approve-session", ct);

    private async Task DecideAsync(string id, string decision, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (!_visibleApprovals.Contains(id)) throw new InvalidOperationException("审批不存在或已失效。");
        }
        var result = await FuiHostCalls.Run(() => _remote.ApproveAsync(id, decision, ct));
        if (!result.Accepted) throw new InvalidOperationException(result.Message ?? "审批已失效。");
    }

    public async Task RespondDialogAsync(string id, PiExtensionUiResponse response, CancellationToken ct)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            ct.ThrowIfCancellationRequested();
            if (!_visibleDialogs.Remove(id)) throw new InvalidOperationException("交互请求不存在或已失效。");
        }
        await FuiHostCalls.Run(() => _remote.RespondDialogAsync(id, response, ct));
    }

    private bool ForThisWindow(string? target) => target is null || target == _remote.ClientName;

    private void ShowApprovalLocked(HostApproval approval)
    {
        if (!ForThisWindow(approval.Target))
        {
            CloseApprovalLocked(approval.ApprovalId);
            return;
        }
        if (!_visibleApprovals.Add(approval.ApprovalId)) return;
        // 只显示请求里给出的说明；没有说明时给出工具名与原始参数，不做无内容的是非提问。
        string? text = null;
        try
        {
            using var data = JsonDocument.Parse(approval.ArgsJson);
            if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.String)
                text = message.GetString();
        }
        catch (JsonException) { }
        _events.Writer.TryWrite(new TuiEvent.Approval(approval.ApprovalId,
            string.IsNullOrWhiteSpace(text) ? $"{approval.ToolName}\n{approval.ArgsJson}" : text, approval.AllowSession));
    }

    private void CloseApprovalLocked(string id)
    {
        if (_visibleApprovals.Remove(id)) _events.Writer.TryWrite(new TuiEvent.ApprovalClosed(id));
    }

    private void ShowDialogLocked(HostDialog dialog)
    {
        if (!ForThisWindow(dialog.Target))
        {
            CloseDialogLocked(dialog.DialogId);
            return;
        }
        if (!_visibleDialogs.Add(dialog.DialogId)) return;
        var payload = dialog.Payload;
        string? Field(string name) =>
            payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
                ? prop.GetString()
                : null;
        string[]? options = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("options", out var arr) &&
                            arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToArray()
            : null;
        var title = Field("title") ?? dialog.Method switch
        {
            "ask_user" => "模型提问",
            "select" => "请选择一项",
            "input" => "请输入内容",
            "editor" => "编辑内容",
            _ => $"交互请求（{dialog.Method}）"
        };
        _events.Writer.TryWrite(new TuiEvent.DialogRequest(dialog.DialogId, dialog.Method, title, Field("message"), options,
            Field("placeholder"), Field("prefill"), dialog.Method == "ask_user" ? payload.GetRawText() : null));
    }

    private void CloseDialogLocked(string id)
    {
        if (_visibleDialogs.Remove(id)) _events.Writer.TryWrite(new TuiEvent.DialogClosed(id));
    }

    private void CloseInteractionsLocked()
    {
        foreach (var id in _visibleApprovals) _events.Writer.TryWrite(new TuiEvent.ApprovalClosed(id));
        _visibleApprovals.Clear();
        foreach (var id in _visibleDialogs) _events.Writer.TryWrite(new TuiEvent.DialogClosed(id));
        _visibleDialogs.Clear();
    }

    // ── 帧 ────────────────────────────────────────────────────────

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var update in _remote.Updates.ReadAllAsync(_lifetime.Token).ConfigureAwait(false))
                lock (_gate)
                {
                    if (_closing) return;
                    Apply(update);
                }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception e) { Notice("error", "会话连接异常：" + e.GetBaseException().Message); }
    }

    /// <summary>持锁调用。状态与审批只按帧携带的值处理：<see cref="RemoteSession.State"/> 可能已领先于正在处理的帧。</summary>
    private void Apply(RemoteUpdate update)
    {
        switch (update)
        {
            case RemoteUpdate.Event e: OnSessionEventLocked(e.Value); break;
            case RemoteUpdate.State s: OnStateLocked(s.Value); break;
            case RemoteUpdate.Approval a: ShowApprovalLocked(a.Value); break;
            case RemoteUpdate.ApprovalClosed a: CloseApprovalLocked(a.Value.ApprovalId); break;
            case RemoteUpdate.Dialog d: ShowDialogLocked(d.Value); break;
            case RemoteUpdate.DialogClosed d: CloseDialogLocked(d.Value.DialogId); break;
            case RemoteUpdate.Notice n when n.Value.Kind == "background":
                _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(ToCommands(_background), n.Value.Text));
                break;
            case RemoteUpdate.Notice n: Notice(n.Value.Kind == "error" ? "error" : "info", n.Value.Text); break;
            case RemoteUpdate.Resynced r:
                _runtime.OnExtensionsChanged();
                ApplySnapshotLocked(r.Snapshot, announceHistory: true);
                var releasedBytes = _remote.ReleaseSnapshotPayloadBytes();
                if (releasedBytes > 0) _reclaimer.NoteBurstBytes(releasedBytes);
                break;
            case RemoteUpdate.Connection { Connected: false }:
                _events.Writer.TryWrite(new TuiEvent.Status("与宿主的连接已断开，正在重连", _workerPending));
                break;
            case RemoteUpdate.Connection { Connected: true }:
                _events.Writer.TryWrite(new TuiEvent.Status(_workerPending ? "运行中" : "已重新连接", _workerPending));
                break;
        }
    }

    private void OnSessionEventLocked(SessionEvent e)
    {
        FlushSettledLocked();
        if (e is SessionEvent.ActivityChanged { Activity: SessionActivity.Running } ||
            (e is SessionEvent.QueueChanged { QueuedCount: > 0 } && string.IsNullOrWhiteSpace(_blockedWaitingFor)))
        {
            _workerPending = true;
            _sawHostBusy = true;
            _settledWhileInflight = false;
        }
        // 宿主先公布可接手的审批与问答，再发 Suspended。它们要保留到对应的关闭帧。
        if (e is SessionEvent.TurnSettled { Outcome: not SessionOutcome.Suspended } or
            SessionEvent.ActivityChanged { Activity: SessionActivity.Cancelling })
            CloseInteractionsLocked();
        if (e is SessionEvent.TurnSettled settled &&
            (settled.Outcome == SessionOutcome.Suspended || _projection.QueuedCount == 0))
        {
            _settled = settled;
            return;
        }
        if (e is SessionEvent.ActivityChanged { Activity: SessionActivity.Idle } &&
            _projection.Activity == SessionActivity.Compacting &&
            _inflight == 0)
        {
            _workerPending = false;
            _sawHostBusy = false;
            _settledWhileInflight = false;
        }
        _projection.OnEvent(e);
    }

    private void OnStateLocked(HostSessionState state)
    {
        var previousBlocked = _blockedWaitingFor;
        _blockedWaitingFor = state.BlockedWaitingFor;
        _projection.SetBlockedWaitingFor(state.BlockedWaitingFor);
        if (state.Busy)
        {
            _sawHostBusy = true;
        }
        else
        {
            var hadSettled = _settled is not null;
            FlushSettledLocked();
            // 避免回合尚未被宿主确认 Busy 时，前序操作残留的 Busy=false 状态帧误发“已完成”。
            if (_workerPending && (hadSettled || _sawHostBusy))
            {
                if (_inflight == 0)
                {
                    _workerPending = false;
                    _sawHostBusy = false;
                    _settledWhileInflight = false;
                }
                else
                {
                    _settledWhileInflight = true;
                }
                if (!hadSettled && string.IsNullOrWhiteSpace(state.BlockedWaitingFor))
                    _events.Writer.TryWrite(new TuiEvent.Status(state.RecoverableQueue.Count > 0 ? "已取消排队" : "已完成", false));
            }
            if (state.BlockedWaitingFor is { Length: > 0 } waiting && _visibleApprovals.Count == 0 && _visibleDialogs.Count == 0)
            {
                if (!string.Equals(previousBlocked, waiting, StringComparison.Ordinal) || hadSettled)
                    _events.Writer.TryWrite(new TuiEvent.Status(
                        FumoEventProjection.FormatBlockedWaitStatus(waiting, state.Queue.Count),
                        false, CanStop: true, BlockedWaitingFor: waiting));
            }
            else if (!string.IsNullOrWhiteSpace(previousBlocked) && string.IsNullOrWhiteSpace(state.BlockedWaitingFor) && !hadSettled)
            {
                _events.Writer.TryWrite(new TuiEvent.Status("已解除等待", false, CanStop: false, BlockedWaitingFor: null));
            }
        }
        if (!string.Equals(_lastTitle, state.Title, StringComparison.Ordinal))
        {
            _lastTitle = state.Title;
            _events.Writer.TryWrite(new TuiEvent.TitleChanged(
                string.IsNullOrWhiteSpace(state.Title) ? null : state.Title));
        }
        if (!SameCommands(_background, state.BackgroundCommands))
        {
            _background = state.BackgroundCommands;
            _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(ToCommands(_background), null));
        }
        var nextDirs = state.AdditionalDirectories ?? [];
        if (!_additionalDirectories.SequenceEqual(nextDirs))
        {
            _additionalDirectories = nextDirs;
            _events.Writer.TryWrite(new TuiEvent.DirectoriesChanged(nextDirs));
        }
        var statusChanged = _lastContextTokens != state.ContextTokens ||
            _lastContextWindow != state.ContextWindow ||
            _lastCompactionThreshold != state.CompactionThreshold ||
            !string.Equals(_lastModel, state.Model, StringComparison.Ordinal) ||
            !string.Equals(_lastThinkingLevel, state.ThinkingLevel, StringComparison.Ordinal) ||
            !string.Equals(_lastExecutionMode, state.ExecutionMode, StringComparison.Ordinal);
        if (statusChanged)
        {
            _lastContextTokens = state.ContextTokens;
            _lastContextWindow = state.ContextWindow;
            _lastCompactionThreshold = state.CompactionThreshold;
            _lastModel = state.Model;
            _lastThinkingLevel = state.ThinkingLevel;
            _lastExecutionMode = state.ExecutionMode;
            _events.Writer.TryWrite(new TuiEvent.SessionStateChanged(state.ContextTokens, state.ContextWindow));
        }
    }

    public async Task<IReadOnlyList<SessionDirectoryBinding>> AddDirectoryAsync(string path, SessionDirectoryAccess access,
        string? alias, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var state = await FuiHostCalls.Run(() => _remote.AddDirectoryAsync(path, access, alias, operation.Token));
        return state.AdditionalDirectories ?? _remote.AdditionalDirectories;
    }

    public async Task<IReadOnlyList<SessionDirectoryBinding>> RemoveDirectoryAsync(string pathOrAlias, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var state = await FuiHostCalls.Run(() => _remote.RemoveDirectoryAsync(pathOrAlias, operation.Token));
        return state.AdditionalDirectories ?? _remote.AdditionalDirectories;
    }

    public async Task<IReadOnlyList<SessionDirectoryBinding>> SetDirectoriesAsync(IReadOnlyList<SessionDirectoryBinding> directories, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var state = await FuiHostCalls.Run(() => _remote.SetDirectoriesAsync(directories, operation.Token));
        return state.AdditionalDirectories ?? _remote.AdditionalDirectories;
    }

    public async Task<HostSwitchDirectoryResult> SwitchDirectoryAsync(
        string pathOrAlias, bool keepOldAsAdditional, bool trust, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        try
        {
            var result = await _remote.SwitchDirectoryAsync(pathOrAlias, keepOldAsAdditional, trust, operation.Token)
                .ConfigureAwait(false);
            lock (_gate)
            {
                var nextDirs = result.State.AdditionalDirectories ?? result.Session.AdditionalDirectories ?? [];
                if (!string.Equals(_lastProjectPath, result.NewProjectPath, PlatformFs.PathComparison))
                {
                    _lastProjectPath = result.NewProjectPath;
                    _additionalDirectories = nextDirs;
                    _events.Writer.TryWrite(new TuiEvent.ProjectChanged(result.NewProjectPath, nextDirs));
                }
            }
            _ = _runtime.Extensions.SetProjectAsync(result.NewProjectPath);
            return result;
        }
        catch (HostRequestException ex) when (ex.Error == "project-trust-required")
        {
            var resolved = SessionPrimaryWorkspaceSwitch.ResolveTargetPath(
                _runtime.Metadata, Id, Project, pathOrAlias);
            var status = ProjectTrustState.Inspect(_runtime.Metadata, _runtime.Layout.Root, resolved);
            throw new ProjectTrustDecisionRequiredException(status);
        }
        catch (HostRequestException ex)
        {
            throw FuiHostCalls.Translate(ex);
        }
    }

    public async Task<HostHandoverSessionResult> HandoverSessionAsync(
        string targetProjectPath,
        string? targetSessionId,
        string? name,
        string? goal,
        bool trust,
        CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        var resolved = SessionPrimaryWorkspaceSwitch.ResolveTargetPath(
            _runtime.Metadata, Id, Project, targetProjectPath);
        try
        {
            return await RemoteSession.QueryAsync<HostHandoverSessionResult>(
                _runtime.Remote,
                HostProtocol.Ops.Handover,
                new HostHandoverSessionArgs(Id, resolved, targetSessionId, name, goal, trust),
                operation.Token).ConfigureAwait(false);
        }
        catch (HostRequestException ex) when (ex.Error == "project-trust-required")
        {
            var status = ProjectTrustState.Inspect(_runtime.Metadata, _runtime.Layout.Root, resolved);
            throw new ProjectTrustDecisionRequiredException(status);
        }
        catch (HostRequestException ex)
        {
            throw FuiHostCalls.Translate(ex);
        }
    }

    public async Task<ProjectTrustStatus> SaveProjectTrustAsync(string projectPath, ProjectTrustDecision decision, CancellationToken ct)
    {
        using var operation = BeginOperation(ct);
        return await FuiHostCalls.Run(() => RemoteSession.QueryAsync<ProjectTrustStatus>(
            _runtime.Remote,
            HostProtocol.Ops.ProjectTrust,
            new HostProjectTrustArgs(projectPath, decision),
            operation.Token)).ConfigureAwait(false);
    }

    private void FlushSettledLocked()
    {
        if (_settled is not { } settled) return;
        _settled = null;
        if (_inflight == 0)
        {
            _workerPending = false;
            _sawHostBusy = false;
            _settledWhileInflight = false;
        }
        else
        {
            _settledWhileInflight = true;
        }
        _projection.OnEvent(settled);
    }

    /// <summary>
    /// 打开时与重同步时的整份状态。重同步丢弃本地的流式内容与待批项：时间线、交互与状态都以快照为准。
    /// </summary>
    private void ApplySnapshotLocked(HostSnapshot snapshot, bool announceHistory)
    {
        var state = snapshot.State;
        _lastTitle = state.Title;
        _lastContextTokens = state.ContextTokens;
        _lastContextWindow = state.ContextWindow;
        _lastCompactionThreshold = state.CompactionThreshold;
        _lastModel = state.Model;
        _lastThinkingLevel = state.ThinkingLevel;
        _lastExecutionMode = state.ExecutionMode;
        var nextDirs = state.AdditionalDirectories ?? snapshot.Session.AdditionalDirectories ?? [];
        var projectChanged = !string.Equals(_lastProjectPath, snapshot.Session.ProjectPath, PlatformFs.PathComparison);
        if (projectChanged)
        {
            _lastProjectPath = snapshot.Session.ProjectPath;
            _additionalDirectories = nextDirs;
            if (announceHistory)
                _events.Writer.TryWrite(new TuiEvent.ProjectChanged(snapshot.Session.ProjectPath, nextDirs));
            _ = _runtime.Extensions.SetProjectAsync(snapshot.Session.ProjectPath);
        }
        else if (!_additionalDirectories.SequenceEqual(nextDirs))
        {
            _additionalDirectories = nextDirs;
            if (announceHistory)
                _events.Writer.TryWrite(new TuiEvent.DirectoriesChanged(nextDirs));
        }
        if (announceHistory)
        {
            var history = FumoEventProjection.ToSessionHistory(snapshot.History);
            var projected = FumoEventProjection.ReadHistoryWithSources(history, snapshot.History.Native, snapshot.History.FilePath,
                snapshot.Timeline);
            _events.Writer.TryWrite(new TuiEvent.HistorySynced(projected.Lines, projected.Sources,
                string.IsNullOrWhiteSpace(state.Title) ? null : state.Title));
            _projection = NewProjection(history);
            CloseInteractionsLocked();
            _settled = null;
        }
        _projection.Seed(state, snapshot.Timeline);
        _workerPending = state.Busy || _inflight > 0;
        _sawHostBusy = state.Busy;
        _blockedWaitingFor = state.BlockedWaitingFor;
        if (announceHistory || state.Queue.Count > 0)
            _events.Writer.TryWrite(new TuiEvent.QueueUpdated(state.Queue.Select(q => new FuiQueueEntry(q.Text, q.Steering)).ToArray()));
        if (state.Busy) _events.Writer.TryWrite(new TuiEvent.Status(BusyText(state), true, CanStop: true, BlockedWaitingFor: null));
        else if (state.BlockedWaitingFor is { Length: > 0 } waiting && snapshot.Approvals.Count == 0 && snapshot.Dialogs.Count == 0)
            _events.Writer.TryWrite(new TuiEvent.Status(
                FumoEventProjection.FormatBlockedWaitStatus(waiting, state.Queue.Count),
                false, CanStop: true, BlockedWaitingFor: waiting));
        else if (announceHistory) _events.Writer.TryWrite(new TuiEvent.Status("已与宿主同步", false, BlockedWaitingFor: null));
        _background = state.BackgroundCommands;
        if (announceHistory || _background.Count > 0)
            _events.Writer.TryWrite(new TuiEvent.BackgroundCommandsUpdated(ToCommands(_background), null));
        foreach (var approval in snapshot.Approvals) ShowApprovalLocked(approval);
        foreach (var dialog in snapshot.Dialogs) ShowDialogLocked(dialog);
    }

    private FumoEventProjection NewProjection(SessionHistory history)
    {
        var messages = history.CurrentBranchMessages;
        return new(_events.Writer, messages.Count,
            messages.Sum(message => message.Content.OfType<PiToolCallBlock>().Count()),
            messages.Sum(message => message.Content.OfType<PiThinkingBlock>().Count()));
    }

    private static string BusyText(HostSessionState state) => state.Activity switch
    {
        SessionActivity.Cancelling => "正在停止",
        SessionActivity.Compacting => "正在压缩上下文",
        SessionActivity.Retrying => "正在重试",
        _ => state.QueuedCount > 0 ? $"运行中 · 排队 {state.QueuedCount}" : "运行中"
    };

    private static FuiBackgroundCommand[] ToCommands(IReadOnlyList<HostBackgroundCommand> commands) =>
        commands.Select(c => new FuiBackgroundCommand(c.Id, c.Command, c.StartedAt)).ToArray();

    private static bool SameCommands(IReadOnlyList<HostBackgroundCommand> a, IReadOnlyList<HostBackgroundCommand> b) =>
        a.Count == b.Count && a.Zip(b).All(pair => pair.First.Id == pair.Second.Id);

    private void Notice(string kind, string text) =>
        _events.Writer.TryWrite(new TuiEvent.Message(Guid.NewGuid().ToString("N"), kind, text));

    private void ThrowIfClosing() => ObjectDisposedException.ThrowIf(_closing, this);

    private CancellationTokenSource BeginOperation(CancellationToken ct)
    {
        ThrowIfClosing();
        return CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
    }

    // ── 关闭 ──────────────────────────────────────────────────────

    /// <summary>退订并断开；回合在宿主里继续（关窗时是否停止由窗口按设置决定）。</summary>
    public ValueTask DisposeAsync()
    {
        lock (_gate) return new ValueTask(_shutdown ??= ShutdownAsync());
    }

    private async Task ShutdownAsync()
    {
        lock (_gate)
        {
            _closing = true;
            CloseInteractionsLocked();
        }
        _lifetime.Cancel();
        _reclaimer.Dispose();
        try { await _pump.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        try { await _remote.DisposeAsync().ConfigureAwait(false); }
        finally
        {
            _events.Writer.TryComplete();
            _lifetime.Dispose();
            await _runtime.ReleaseAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>把宿主的拒绝换成本端可读的异常：宿主给的原因原样保留，只把约定的错误码翻成说明。</summary>
internal static class FuiHostCalls
{
    public static async Task<T> Run<T>(Func<Task<T>> call)
    {
        try { return await call().ConfigureAwait(false); }
        catch (HostRequestException e) { throw Translate(e); }
    }

    public static async Task Run(Func<Task> call)
    {
        try { await call().ConfigureAwait(false); }
        catch (HostRequestException e) { throw Translate(e); }
    }

    public static Exception Translate(HostRequestException e) => e.Error switch
    {
        "busy" => new InvalidOperationException("会话仍在运行；请使用 /queue 排队或 /steer 插话。", e),
        "project-trust-required" => new InvalidOperationException("项目尚未确认信任；重开 fui 会先询问，也可在桌面端改选。", e),
        _ => new InvalidOperationException(e.Error, e),
    };
}
