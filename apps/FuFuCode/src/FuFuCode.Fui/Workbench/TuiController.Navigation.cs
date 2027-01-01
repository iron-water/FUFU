using System.Collections.Concurrent;
using System.Globalization;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string ExtensionPanelActionPrefix = "ext-panel-action:";
    private readonly SidebarPanelRegistry _fallbackSidebarRegistry = new();
    private readonly ConcurrentDictionary<string, HostExtensionPanelSnapshot> _hostPanelSnapshots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _hostPanelFetches = new(StringComparer.OrdinalIgnoreCase);

    internal ISidebarPanelRegistry SidebarRegistry =>
        (_active as IFuiExtensionSession)?.Extensions.SidebarPanels ?? _fallbackSidebarRegistry;

    private int _unseenLines;
    // Left panel state (backwards-compatible with SidePanel* properties)
    private bool _sidePanelOpen;
    private bool _sidePanelFocused;
    private bool _sidePanelZoomed;
    private string _sidePanelId = FuiSidePanelCatalog.DefaultId;
    private double _sidePanelRatio = FuiSidePanelCatalog.DefaultRatio;
    private bool _sidePanelTimeline = true;
    private int _sidePanelScroll;
    private bool _sidePanelTimelinePreview;
    private int _sidePanelPreviewTurn = -1;
    private int _sidePanelPreviewScroll;
    private int _sidePanelTimelinePage = -1;

    // Right panel state (panel r — dual sidebar support matching FuFuCode Desktop)
    private bool _rightPanelOpen;
    private bool _rightPanelFocused;
    private bool _rightPanelZoomed;
    private string _rightPanelId = FuiSidePanelCatalog.DefaultId;
    private double _rightPanelRatio = FuiSidePanelCatalog.DefaultRightRatio;
    private bool _rightPanelTimeline = true;

    private void InitNavigationSettings(FuiSettings settings)
    {
        _sidePanelOpen = settings.SidePanelOpen;
        _sidePanelId = FuiSidePanelCatalog.NormalizeStoredId(settings.SidePanelId);
        _sidePanelRatio = settings.SidePanelRatio;
        _sidePanelTimeline = settings.SidePanelTimeline;
        _rightPanelOpen = settings.RightPanelOpen;
        _rightPanelId = FuiSidePanelCatalog.NormalizeStoredId(settings.RightPanelId);
        _rightPanelRatio = settings.RightPanelRatio;
        _rightPanelTimeline = settings.RightPanelTimeline;
    }

    private void NormalizeActiveSidebarIds()
    {
        _sidePanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _sidePanelId);
        _rightPanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _rightPanelId);
    }
    private int _rightPanelScroll;
    private bool _rightPanelTimelinePreview;
    private int _rightPanelPreviewTurn = -1;
    private int _rightPanelPreviewScroll;
    private int _rightPanelTimelinePage = -1;
    private string? _cachedWorkspaceKey;
    private FuiWorkspaceStatus _cachedWorkspace = new("未知", "未知", false);
    private string? _cachedShellLabel;
    private string? _cachedBuildLabel;

    private void InvalidateWorkspaceStatusCache()
    {
        _cachedWorkspaceKey = null;
        _cachedShellLabel = null;
        _cachedBuildLabel = null;
    }

    private string CurrentShellLabel() => _cachedShellLabel ??= FuiDoctor.ShortShellLabel();

    private string CurrentBuildLabel() => _cachedBuildLabel ??= FuiDoctor.ShortBuildLabel();

    private string LatestBuildLabel()
    {
        if (_versionSnapshot is null && _active is IFuiDoctorSession)
            RefreshLatestVersion(force: false);
        var snap = _versionSnapshot ?? FuiVersionChecker.GetQuickSnapshot(RunningFuiBuild);
        if (!string.IsNullOrWhiteSpace(snap.PendingLocalVersion))
            return $"v{snap.PendingLocalVersion} 本机待切入";
        if (!string.IsNullOrWhiteSpace(snap.LatestRemoteVersion))
        {
            var latest = snap.LatestRemoteVersion.TrimStart('v', 'V');
            return snap.UpdateAvailable == true
                ? $"v{latest} 可更新"
                : $"v{latest} (已是最新)";
        }
        return _versionCheckTask is { IsCompleted: false } ? "检查中…" : "点击检查 (GitHub)";
    }

    private long? CurrentContextTokens()
    {
        if (_active is IFuiStatusProvider statusProvider)
            return statusProvider.ContextTokens;
        return _sidebarContextDirty ? null : _sidebarContextInfo?.Round?.PromptTokens;
    }

    private long? CurrentContextWindow() =>
        (_active as IFuiStatusProvider)?.ContextWindow ?? _sidebarContextInfo?.ContextWindow ?? _sidebarContextInfo?.Round?.Request?.CapacityTokens;

    private double CurrentCompactionThreshold() =>
        (_active as IFuiStatusProvider)?.CompactionThreshold ?? _sidebarContextInfo?.CompactionThreshold ?? 0.85;

    private FuiWorkspaceStatus CurrentWorkspaceStatus()
    {
        var dataRoot = _dataRoot ?? _terminalState?.DataRoot;
        var project = _active.Project;
        var key = $"{dataRoot}\0{project}";
        if (!string.Equals(_cachedWorkspaceKey, key, StringComparison.Ordinal))
        {
            _cachedWorkspace = FuiDoctor.ResolveWorkspace(dataRoot, project);
            _cachedWorkspaceKey = key;
        }
        return _cachedWorkspace;
    }

    // Divider drag state: 0 = none, 1 = left divider, 2 = right divider
    private int _draggingDivider;

    private int _lastTerminalWidth;
    private int _lastSidebarWidth;
    private int _lastSidebarMaxScroll;
    private int _lastRightSidebarWidth;
    private int _lastRightSidebarMaxScroll;
    private TerminalFrame? _lastFrame;
    private Task<ChangeRangeReport>? _sidebarChangesTask;
    private ChangeRangeReport? _sidebarChangesReport;
    private string? _sidebarChangesProject;
    private Task<FuiSessionInfo?>? _sidebarContextTask;
    private long _sidebarContextVersion;
    private long _sidebarContextTaskVersion;
    private FuiSessionInfo? _sidebarContextInfo;
    private string? _sidebarContextSessionId;
    private bool _sidebarContextDirty = true;
    private Task<FuiVersionSnapshot?>? _versionCheckTask;
    private FuiVersionSnapshot? _versionSnapshot;

    private string? CurrentSessionTitle =>
        (_active as IFuiSessionTitleSession)?.SessionTitle ?? (_active as IFuiStatusProvider)?.SessionTitle;

    internal bool SidePanelOpen => _sidePanelOpen;
    internal bool SidePanelFocused => _sidePanelFocused;
    internal string SidePanelId => _sidePanelId;
    internal bool SidePanelTimeline => _sidePanelTimeline;
    internal bool SidePanelTimelinePreview => _sidePanelTimelinePreview;
    internal int SidePanelPreviewTurn => _sidePanelPreviewTurn;
    internal int SidePanelTimelinePage => _sidePanelTimelinePage;
    internal bool RightPanelOpen => _rightPanelOpen;
    internal bool RightPanelFocused => _rightPanelFocused;
    internal string RightPanelId => _rightPanelId;
    internal bool RightPanelTimeline => _rightPanelTimeline;
    internal bool RightPanelTimelinePreview => _rightPanelTimelinePreview;
    internal int RightPanelPreviewTurn => _rightPanelPreviewTurn;
    internal int RightPanelTimelinePage => _rightPanelTimelinePage;
    internal double SidePanelRatio => _sidePanelRatio;
    internal double RightPanelRatio => _rightPanelRatio;
    private int ComposerWrapWidth => _lastFrame?.Mouse?.ComposerDraftWidth ?? 0;

    internal void UpdateLayoutMetrics(int terminalWidth, int sidebarWidth, int sidebarMaxScroll,
        int rightSidebarWidth = 0, int rightSidebarMaxScroll = 0, TerminalFrame? lastFrame = null)
    {
        _lastTerminalWidth = terminalWidth;
        _lastSidebarWidth = sidebarWidth;
        _lastSidebarMaxScroll = sidebarMaxScroll;
        _lastRightSidebarWidth = rightSidebarWidth;
        _lastRightSidebarMaxScroll = rightSidebarMaxScroll;
        if (lastFrame is not null)
        {
            _lastFrame = lastFrame;
            SyncTranscriptSelectionScreenRows(lastFrame);
            if (lastFrame.Mouse is { } mouseRegions)
            {
                _composerScroll = mouseRegions.ComposerScroll;
                if (_dialog is not null && mouseRegions.DialogTop >= 0)
                    _dialog.SyncPaintedScroll(mouseRegions.DialogScroll);
                if (_pickerDetailAutoReveal)
                {
                    _pickerDetailScroll = mouseRegions.PickerDetailScroll;
                    _pickerDetailAutoReveal = false;
                }
            }
        }
        if (_sidePanelTimelinePreview)
        {
            if (_sidePanelPreviewScroll > sidebarMaxScroll) _sidePanelPreviewScroll = Math.Max(0, sidebarMaxScroll);
        }
        else if (_sidePanelScroll > sidebarMaxScroll) _sidePanelScroll = Math.Max(0, sidebarMaxScroll);
        if (_rightPanelTimelinePreview)
        {
            if (_rightPanelPreviewScroll > rightSidebarMaxScroll) _rightPanelPreviewScroll = Math.Max(0, rightSidebarMaxScroll);
        }
        else if (_rightPanelScroll > rightSidebarMaxScroll) _rightPanelScroll = Math.Max(0, rightSidebarMaxScroll);
        if (sidebarWidth == 0 && _sidePanelFocused) _sidePanelFocused = false;
        if (rightSidebarWidth == 0 && _rightPanelFocused) _rightPanelFocused = false;
    }

    private void NoteTranscriptAppended(string kind)
    {
        if (ShouldPreserveTranscriptViewport && kind is not "info")
            _unseenLines++;
    }

    private void JumpToLatest()
    {
        _scroll = 0;
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        MarkUserScrollChanged();
        Dirty = true;
    }

    private int _helpScroll;

    private void CloseSidePanel(FuiSidePanelSide side)
    {
        ExitTimelinePreview(side);
        if (side == FuiSidePanelSide.Left)
        {
            if (!_sidePanelOpen) return;
            _sidePanelOpen = false;
            _sidePanelFocused = false;
            _status = "已关闭左侧栏";
        }
        else
        {
            if (!_rightPanelOpen) return;
            _rightPanelOpen = false;
            _rightPanelFocused = false;
            _status = "已关闭右侧栏";
        }
        PersistSidePanelSettings();
        Dirty = true;
    }

    private void OpenSidePanel(string id, bool focus, FuiSidePanelSide side = FuiSidePanelSide.Left)
    {
        var desc = SidebarRegistry.Find(id) ?? SidebarRegistry.Find(FuiSidePanelCatalog.DefaultId) ?? SidebarRegistry.All.FirstOrDefault();
        if (desc is null)
        {
            Error("尚未启用侧栏扩展，请使用 /extensions。");
            return;
        }
        var otherOpen = side == FuiSidePanelSide.Left ? _rightPanelOpen : _sidePanelOpen;
        var minCols = otherOpen ? FuiSidePanelCatalog.MinDualTotalColumns : FuiSidePanelCatalog.MinTotalColumns;
        if (_lastTerminalWidth > 0 && _lastTerminalWidth < minCols)
        {
            if (string.IsNullOrWhiteSpace(desc.FullscreenCommand) || !TriggerUiAction(desc.FullscreenCommand))
                Error($"窗口宽度不足（需 ≥ {minCols} 列）以显示侧栏。");
            return;
        }
        if (side == FuiSidePanelSide.Left)
        {
            _sidePanelOpen = true;
            _sidePanelId = desc.Id;
            _sidePanelFocused = focus;
            if (focus) _rightPanelFocused = false;
            _sidePanelScroll = 0;
            _status = $"左侧栏 · {desc.Title}";
        }
        else
        {
            _rightPanelOpen = true;
            _rightPanelId = desc.Id;
            _rightPanelFocused = focus;
            if (focus) _sidePanelFocused = false;
            _rightPanelScroll = 0;
            _status = $"右侧栏 · {desc.Title}";
        }
        PersistSidePanelSettings();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private void UpdateDraggedDivider(int mouseColumn)
    {
        if (_draggingDivider == 0) return;
        var totalCols = Math.Max(1, (_lastTerminalWidth > 0 ? _lastTerminalWidth : 120) - 1);
        if (_draggingDivider == 1)
        {
            _sidePanelZoomed = false;
            var desiredWidth = Math.Clamp(mouseColumn, FuiSidePanelCatalog.MinPanelColumns, totalCols - FuiSidePanelCatalog.MinChatColumns);
            _sidePanelRatio = Math.Clamp(desiredWidth / (double)totalCols, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
            _status = $"左侧栏宽度：{(int)Math.Round(_sidePanelRatio * 100)}%";
            Dirty = true;
        }
        else if (_draggingDivider == 2)
        {
            var desiredWidth = Math.Clamp(totalCols - mouseColumn - 1, FuiSidePanelCatalog.MinPanelColumns, totalCols - FuiSidePanelCatalog.MinChatColumns);
            if (DockedRichViewport is not null)
            {
                _richViewportRatio = Math.Clamp(desiredWidth / (double)totalCols, 0.24, 0.68);
                _status = $"审阅窗宽度：{(int)Math.Round(_richViewportRatio * 100)}%";
            }
            else
            {
                _rightPanelZoomed = false;
                _rightPanelRatio = Math.Clamp(desiredWidth / (double)totalCols, FuiSidePanelCatalog.MinRatio, FuiSidePanelCatalog.MaxRatio);
                _status = $"右侧栏宽度：{(int)Math.Round(_rightPanelRatio * 100)}%";
            }
            Dirty = true;
        }
    }

    private void FinishDividerDrag()
    {
        if (_draggingDivider == 0) return;
        var wasInspector = _draggingDivider == 2 && DockedRichViewport is not null;
        _draggingDivider = 0;
        if (!wasInspector)
            PersistSidePanelSettings();
        Dirty = true;
    }

    private void PersistSidePanelSettings()
    {
        var updated = _settingsStore.Update(s => s with
        {
            SidePanelOpen = _sidePanelOpen,
            SidePanelId = _sidePanelId,
            SidePanelRatio = _sidePanelRatio,
            SidePanelTimeline = _sidePanelTimeline,
            RightPanelOpen = _rightPanelOpen,
            RightPanelId = _rightPanelId,
            RightPanelRatio = _rightPanelRatio,
            RightPanelTimeline = _rightPanelTimeline
        });
        if (updated.Ok) _settings = _settingsStore.Current;
    }

    private void EnsureSidebarPanelData()
    {
        if ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context"))
            RefreshSidebarContext(force: false);
        if (_sidePanelOpen && SidebarRegistry.Find(_sidePanelId) is { Source: SidebarPanelSource.HostExtension } leftHost)
            EnsureHostSidebarSnapshot(leftHost, force: false);
        if (_rightPanelOpen && SidebarRegistry.Find(_rightPanelId) is { Source: SidebarPanelSource.HostExtension } rightHost)
            EnsureHostSidebarSnapshot(rightHost, force: false);
    }

    private void RefreshActiveSidePanel(string panelId)
    {
        if (string.Equals(panelId, InboxSidebarPanelId, StringComparison.OrdinalIgnoreCase))
        {
            ActivateInboxSidebarAction(InboxActionPrefix + "refresh");
            return;
        }
        if (string.Equals(panelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) &&
            IsSessionsSidebarEnabled())
        {
            HandleSessionsSidebarAction(SessionsActionPrefix + "refresh");
            return;
        }
        if (string.Equals(panelId, "context", StringComparison.OrdinalIgnoreCase))
        {
            RefreshSidebarContext(force: true);
            _status = "正在刷新上下文采样…";
            return;
        }
        var desc = SidebarRegistry.Find(panelId);
        if (desc is null) return;
        if (desc.Source == SidebarPanelSource.HostExtension)
        {
            EnsureHostSidebarSnapshot(desc, force: true);
            _status = $"正在刷新 {desc.Title}…";
            return;
        }
        if (TryFindLocalExtensionPanel(desc.Id) is { } local)
        {
            var refreshAction = local.Panel.BuildSnapshot().Actions
                .FirstOrDefault(a => string.Equals(a.Id, "refresh", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(a.Id, "reload", StringComparison.OrdinalIgnoreCase));
            if (refreshAction is not null)
            {
                RunExtensionSidebarAction(local.ExtensionId, local.Panel.PanelId, refreshAction.Id);
                return;
            }
        }
        _status = $"已刷新 {desc.Title}";
    }

    private void ResetSidebarContextState()
    {
        _sidebarContextVersion++;
        _sidebarContextTask = null;
        _sidebarContextInfo = null;
        _sidebarContextSessionId = null;
        _sidebarContextDirty = true;
    }

    private void MarkSidebarContextDirty(bool clearRound = false)
    {
        _sidebarContextDirty = true;
        if (clearRound)
        {
            _sidebarContextVersion++;
            if (_sidebarContextInfo is { Round: not null } cached)
                _sidebarContextInfo = cached with { Round = null };
        }
        if ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context"))
            RefreshSidebarContext(force: true);
    }

    private void RefreshSidebarContext(bool force)
    {
        if (_active is not IFuiSessionInspector inspector) return;
        if (_sidebarContextTask is { IsCompleted: false } && _sidebarContextTaskVersion == _sidebarContextVersion) return;
        if (!force && !_sidebarContextDirty && _sidebarContextInfo is not null &&
            string.Equals(_sidebarContextSessionId, _active.Id, StringComparison.Ordinal))
            return;
        var sessionId = _active.Id;
        var version = _sidebarContextVersion;
        _sidebarContextSessionId = sessionId;
        _sidebarContextDirty = false;
        _sidebarContextTaskVersion = version;
        _sidebarContextTask = Task.Run(async () =>
        {
            try { return (FuiSessionInfo?)await inspector.InspectAsync(token).ConfigureAwait(false); }
            catch { return null; }
        }, token);
    }

    private void RefreshSidebarChanges(bool force)
    {
        if (_sidebarChangesTask is { IsCompleted: false }) return;
        if (!force && _sidebarChangesReport is not null &&
            string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal))
            return;
        var project = _active.Project;
        _sidebarChangesProject = project;
        _sidebarChangesTask = Task.Run(() => ChangeRangeQuery.WorkspaceAsync(project, token), token);
    }

    private void RefreshLatestVersion(bool force)
    {
        if (_active is not IFuiDoctorSession) return;
        if (_versionCheckTask is { IsCompleted: false }) return;
        if (!force && _versionSnapshot is { } snap &&
            DateTimeOffset.UtcNow - snap.CheckedAt < TimeSpan.FromMinutes(10))
            return;
        _versionCheckTask = Task.Run<FuiVersionSnapshot?>(async () =>
        {
            try { return await FuiVersionChecker.CheckLatestAsync(RunningFuiBuild, force: force, timeoutMs: 4000, ct: token).ConfigureAwait(false); }
            catch { return null; }
        }, token);
    }

    private void ObserveSidebarTasks()
    {
        if (_sidebarChangesTask is { IsCompleted: true } changesTask)
        {
            _sidebarChangesTask = null;
            try
            {
                _sidebarChangesReport = changesTask.GetAwaiter().GetResult();
                RefreshToolsHubIfOpen();
                Dirty = true;
            }
            catch
            {
                // Keep sidebar resilient if git is unavailable in a temp/non-repo folder.
            }
        }
        if (_sidebarContextTask is { IsCompleted: true } contextTask)
        {
            var taskVersion = _sidebarContextTaskVersion;
            _sidebarContextTask = null;
            try
            {
                var info = contextTask.GetAwaiter().GetResult();
                if (taskVersion == _sidebarContextVersion && info is not null &&
                    string.Equals(info.Id, _active.Id, StringComparison.Ordinal))
                {
                    _sidebarContextInfo = info;
                    RefreshToolsHubIfOpen();
                    Dirty = true;
                }
                else if (taskVersion != _sidebarContextVersion &&
                    ((_sidePanelOpen && _sidePanelId == "context") || (_rightPanelOpen && _rightPanelId == "context")))
                {
                    RefreshSidebarContext(force: true);
                }
            }
            catch
            {
                // Keep sidebar resilient if background context inspection fails.
            }
        }
        if (_versionCheckTask is { IsCompleted: true } versionTask)
        {
            _versionCheckTask = null;
            try
            {
                if (versionTask.GetAwaiter().GetResult() is { } ver)
                {
                    _versionSnapshot = ver;
                    if (_status == "正在检查最新版本…")
                        _status = ver.Summary;
                    RefreshToolsHubIfOpen();
                    Dirty = true;
                }
            }
            catch
            {
                // Keep UI resilient if background version check fails.
            }
        }
    }

    private void RefreshToolsHubIfOpen()
    {
        if (_picker is null || _pickerAction != "tools-hub") return;
        _picker.ReplaceChoices(BuildToolsHubChoices());
    }

    private int EstimateSidePanelInnerWidth(FuiSidePanelSide side)
    {
        var totalCols = Math.Max(1, (_lastTerminalWidth > 0 ? _lastTerminalWidth : 120) - 1);
        FuiSidePanelView? leftStub = _sidePanelOpen
            ? new(_sidePanelId, false, _sidePanelZoomed, _sidePanelRatio, 0, [], [], "")
            : null;
        FuiSidePanelView? rightStub = _rightPanelOpen
            ? new(_rightPanelId, false, _rightPanelZoomed, _rightPanelRatio, 0, [], [], "", FuiSidePanelSide.Right)
            : null;
        FuiSidePanelCatalog.ComputeWidths(totalCols, leftStub, rightStub, out var leftW, out var rightW);
        var isLeft = side == FuiSidePanelSide.Left;
        var panelWidth = isLeft ? leftW : rightW;
        if (panelWidth <= 0) panelWidth = FuiSidePanelCatalog.MinPanelColumns;
        var timelineExpanded = isLeft ? _sidePanelTimeline : _rightPanelTimeline;
        var timelineCols = timelineExpanded && panelWidth >= 18 ? FuiSidePanelCatalog.TimelineColumns : 0;
        return Math.Max(8, panelWidth - timelineCols - 2);
    }

    private FuiSidePanelView? BuildSidePanelView()
    {
        if (!_sidePanelOpen) return null;
        EnsureInboxSidebarPanelRegistered();
        var tabs = BuildSidePanelTabs(_sidePanelId);
        var innerWidth = EstimateSidePanelInnerWidth(FuiSidePanelSide.Left);
        var (lines, actions, zones) = _sidePanelTimelinePreview
            ? ((IReadOnlyList<ScreenRow>)[], (IReadOnlyList<string?>?)null, (IReadOnlyList<MouseZone[]?>?)null)
            : BuildSidePanelLines(_sidePanelId, innerWidth);
        var leftKey = FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleLeftPanel);
        var hint = _sidePanelFocused
            ? (string.Equals(_sidePanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) && !_sidePanelTimelinePreview && IsSessionsSidebarEnabled()
                ? "↑↓选 · Enter开 · /筛 · n新建 · Esc收/退"
                : "←→切页 · Esc返回 · t刻度 · +/-宽")
            : $"{leftKey} 开关 · 拖边调宽";
        var scroll = _sidePanelTimelinePreview ? _sidePanelPreviewScroll : _sidePanelScroll;
        return new(_sidePanelId, _sidePanelFocused, _sidePanelZoomed, _sidePanelRatio, scroll, tabs, lines, hint,
            FuiSidePanelSide.Left, _sidePanelTimeline,
            TimelinePreviewOpen: _sidePanelTimelinePreview,
            TimelinePreviewTurn: _sidePanelPreviewTurn,
            TimelinePage: _sidePanelTimelinePage,
            TimelinePageSize: _settings.TimelinePageSize,
            LineActions: actions,
            LineZones: zones);
    }

    private FuiSidePanelView? BuildRightPanelView()
    {
        if (!_rightPanelOpen) return null;
        EnsureInboxSidebarPanelRegistered();
        var tabs = BuildSidePanelTabs(_rightPanelId);
        var innerWidth = EstimateSidePanelInnerWidth(FuiSidePanelSide.Right);
        var (lines, actions, zones) = _rightPanelTimelinePreview
            ? ((IReadOnlyList<ScreenRow>)[], (IReadOnlyList<string?>?)null, (IReadOnlyList<MouseZone[]?>?)null)
            : BuildSidePanelLines(_rightPanelId, innerWidth);
        var rightKey = FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleRightPanel);
        var hint = _rightPanelFocused
            ? (string.Equals(_rightPanelId, SessionsSidebarPanelId, StringComparison.OrdinalIgnoreCase) && !_rightPanelTimelinePreview && IsSessionsSidebarEnabled()
                ? "↑↓选 · Enter开 · /筛 · n新建 · Esc收/退"
                : "←→切页 · Esc返回 · t刻度 · +/-宽")
            : $"{rightKey} 开关 · 拖边调宽";
        var scroll = _rightPanelTimelinePreview ? _rightPanelPreviewScroll : _rightPanelScroll;
        return new(_rightPanelId, _rightPanelFocused, _rightPanelZoomed, _rightPanelRatio, scroll, tabs, lines, hint,
            FuiSidePanelSide.Right, _rightPanelTimeline,
            TimelinePreviewOpen: _rightPanelTimelinePreview,
            TimelinePreviewTurn: _rightPanelPreviewTurn,
            TimelinePage: _rightPanelTimelinePage,
            TimelinePageSize: _settings.TimelinePageSize,
            LineActions: actions,
            LineZones: zones);
    }
}
