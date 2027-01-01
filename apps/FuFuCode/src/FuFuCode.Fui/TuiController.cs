using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

// Only the terminal loop mutates view state. Backend callbacks and commands never write to the screen.
internal sealed partial class TuiController
{
    internal static string KeyHelp => KeyHelpFor(FuiSettings.Default);

    internal static string KeyHelpFor(FuiSettings settings) =>
        FuiEnterProfiles.Help(settings.EnterScheme) + " · Alt+Enter / Ctrl+J 换行 · ↑↓ 历史 · PgUp/PgDn 滚动\n" +
        "Esc 清选择 / 关闭候选 / 停止 · Ctrl+C 复制选区 / 停止 / 清空 / 退出 · Ctrl+D 退出\n" +
        "Ctrl+A 全选 · Shift+方向/Home/End/PgUp/PgDn 扩选 · Ctrl+X 剪切 · Ctrl+V/Shift+Insert 粘贴\n" +
        "Ctrl+Space 本地词补全 · :smile: Emoji 短码 · /settings vim 切换 Insert/Normal\n" +
        "Vim Normal：h/j/k/l · 0/$ · w/b · x · dd · yy/p · u · i/a/o · Esc\n" +
        "Ctrl+P 命令 · Tab 补全 /命令 或 @文件 · Alt+V 粘贴图片 · Ctrl+R 输入历史 · Ctrl+F 搜索\n" +
        "Shift+Tab 切换权限：请求编辑 → 自动批准 → 完全访问\n" +
        "Ctrl+Z 撤销 · Ctrl+Shift+Z / Alt+Z 重做 · Ctrl+Y / Alt+Y 粘贴 / 轮换删除\n" +
        "Ctrl+U / Ctrl+K / Ctrl+W 删除至行首 / 行尾 / 前一词\n审批：F2 允许 · F3 / Esc 拒绝 · F4 本会话允许在此启动命令";

    private readonly CancellationToken token;
    private readonly (FuiInputHistoryStore? History, Composer Composer) _editor;
    private FuiInputHistoryStore? _inputHistory => _editor.History;
    private Composer _composer => _editor.Composer;
    private readonly FuiSettingsStore _settingsStore;
    private FuiSettings _settings;
    private string? _previewBorderColor;
    private readonly FuiTerminalDetection _terminal;
    private readonly FuiTerminalRuntimeState? _terminalState;
    private readonly Func<FuiTerminalRuntimeState>? _terminalStateProvider;
    private readonly Action<FuiSettings, string, string>? _notification;
    private readonly Action<string, bool>? _soundPlayer;
    private readonly Dictionary<FuiNotificationEventKind, long> _lastSoundTickByKind = [];
    private readonly Action<string>? _osc52Copy;
    private readonly Func<string, FuiLinkOpenResult> _openLink;
    private readonly Action? _wake;
    private readonly Func<double> _clock;
    private List<TuiLine> _lines;
    private List<string?> _lineSources;
    private readonly IFuiClipboard _clipboard;
    private Dictionary<string, int> _indices = new(StringComparer.Ordinal);
    private Dictionary<int, StringBuilder> _deltas = [];
    private List<TuiEvent.Approval> _approvals = [];
    private string? _paintedApproval, _answeredApproval;
    private bool _canApprove, _approvalFocusChanged, _stopping;
    private string _status = "就绪";
    private bool _busy;
    private bool _canStop;
    private string? _blockedWaitingFor;
    private bool IsWaitingForCollaborator =>
        !string.IsNullOrWhiteSpace(_blockedWaitingFor) &&
        !string.Equals(_blockedWaitingFor, "human", StringComparison.Ordinal);
    private long? _busySince;
    private TimeSpan? _lastTurnDuration;
    private FuiTokenSpeedTracker _tokenSpeed = new();
    private int _scroll;
    private readonly TranscriptWheel _transcriptWheel = new();
    private readonly TranscriptWheel _leftSidebarWheel = new();
    private readonly TranscriptWheel _rightSidebarWheel = new();
    private readonly TranscriptDragAutoScroll _dragAutoScroll = new();
    private bool _scrollAnchorRequested;
    private int? _scrollAnchorRow;
    private bool _userScrollChanged;
    private enum SelectionGranularity { Character, Word, Line }
    private sealed record PendingTranscriptPress(MouseHit Hit, int Row, int ChatCol, bool Ctrl, int Streak, bool Alt = false);

    private const double MultiClickWindowMs = 650.0;
    private const int MultiClickColumnTolerance = 2;

    private FuiTranscriptSelection? _transcriptSelection;
    private bool _selectingTranscript;
    private SelectionGranularity _transcriptSelectionMode;
    private int _transcriptAnchorRow = -1;
    private int? _transcriptAnchorLogicalRow;
    private bool? _transcriptSelectionLockTopChrome;
    private bool? _transcriptSelectionLockBottomChrome;
    private int _transcriptAnchorStartCol;
    private int _transcriptAnchorEndCol;
    private PendingTranscriptPress? _pendingTranscriptPress;
    private bool _selectingComposer;
    private SelectionGranularity _composerSelectionMode;
    private int _composerAnchorStart;
    private int _composerAnchorEnd;
    private bool _composerMarkdownPreview;
    private int _composerPreviewScroll;
    private int _composerScroll;
    private PickerControlHit? _draggingPickerSlider;
    private bool _draggingPickerScrollbar;
    private bool _draggingTranscriptScrollbar;
    private bool _draggingComposerResize;
    private int _composerResizeStartRow;
    private int _composerResizeStartMaxRows;
    private long _lastClickTicks;
    private int _lastClickRow = -1;
    private int _lastClickCol = -1;
    private int _clickStreak;
    private string? _liveThinkingLine;
    private string? _liveWorkingLabel;
    private string _planDockMode;
    private List<FuiQueueEntry> _queuedEntries = [];
    private List<FuiBackgroundCommand> _backgroundCommands = [];
    private readonly object _shellDockGate = new();
    private string? _shellDockCommand;
    private DateTimeOffset _shellDockStartedAt;
    private bool _shellDockIncludeInContext;
    private readonly List<string> _shellDockLines = [];
    private volatile bool _shellDockDirty;
    private sealed record Submission(Task Acknowledged, long DraftRevision, FileAttachment[] Files,
        string? HistoryText = null);
    private sealed class BusyPromptProgress
    {
        public int SentCount;
        public string[] RemainingSegments = [];
    }
    private Submission? _send;
    private ComposerDraftState? _pendingSendDraft;
    private ComposerDraftState? _busyPromptDraft;
    private readonly PasteCacheStore _pasteCache;
    private string? _lastFoldedPasteToken;
    private long _lastClipboardHintMs;
    private Task? _stop, _reply, _busyPrompt;
    private Task<string>? _backgroundWait;
    private BusyPromptProgress? _busyPromptProgress;
    private CancellationTokenSource? _busyPromptCts;
    private FuiEnterAction _busyPromptAction;
    private long _busyPromptRevision;
    private FileAttachment[] _busyPromptFiles = [];
    private string? _busyPromptHistoryText;
    private ITuiSession _active;
    private readonly string? _checkpointsMode;

    internal TuiController(ITuiSession session, CancellationToken token, string? dataRoot = null,
        FuiSettingsStore? settings = null, IFuiClipboard? clipboard = null, FuiTerminalDetection? terminal = null,
        FuiTerminalRuntimeState? terminalState = null,
        Action<FuiSettings, string, string>? notification = null,
        Action<string>? osc52Copy = null,
        Action? wake = null,
        Func<double>? clock = null,
        Action<string, bool>? soundPlayer = null,
        string? checkpointsMode = null,
        Func<string, FuiLinkOpenResult>? openLink = null,
        Func<FuiTerminalRuntimeState>? terminalStateProvider = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        this.token = token;
        _dataRoot = dataRoot;
        if (!string.IsNullOrWhiteSpace(dataRoot)) FuiAudioPlayer.ConfigureDataRoot(dataRoot);
        _checkpointsMode = checkpointsMode;
        _pasteCache = new PasteCacheStore(dataRoot);
        _settingsStore = settings ?? FuiSettingsStore.CreateEphemeral();
        _settings = _settingsStore.Current;
        _editor = CreateEditor(_settings, dataRoot, _pasteCache, session);
        _terminal = terminal ?? FuiTerminalDetector.DetectCurrent();
        _terminalState = terminalState;
        _terminalStateProvider = terminalStateProvider;
        _notification = notification;
        _soundPlayer = soundPlayer;
        _osc52Copy = osc52Copy;
        _openLink = openLink ?? FuiFileLinks.Open;
        _wake = wake;
        _clock = clock ?? TranscriptWheel.NowMs;
        _lines = InitialLines(session, settings);
        _lineSources = InitialSources(session, settings);
        if (session is FumoTuiSession fumoInitial) fumoInitial.ReleaseInitialHistory();
        _clipboard = clipboard ?? (OperatingSystem.IsWindows()
            ? WindowsTextClipboard.Instance
            : new LinuxTextClipboard(osc52Copy));
        _planDockMode = _settings.PlanDockMode;
        _expandTools = _settings.ExpandTools;
        _detailedTools = string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _showThinking = _settings.ShowThinking;
        InitSlashCommandUsage();
        InitNavigationSettings(_settings);
        _active = session;
        AttachExtensionInteraction(session);
        EnsureInboxSidebarPanelRegistered();
        InitTabs();
        ObserveLabmem();
        ObserveSurfaces();
        CheckHostElevationMismatch();
    }

    public bool Dirty { get; private set; } = true;
    public bool Exiting { get; private set; }
    internal FuiRelaunchRequest? PendingRelaunch { get; private set; }
    public bool NeedsAnimation =>
        _busy || _shellDockCommand is not null || _backgroundCommands.Count > 0 ||
        _approvals.Count > 0 || _dialog is { IsExtensionDialog: true };
    internal bool IsTranscriptAutoScrolling =>
        _selectingTranscript && _transcriptSelection is not null &&
        VisibleLabmem is null && FullscreenRichViewport is null &&
        _dragAutoScroll.IsActive &&
        CanTranscriptAutoScrollInDirection(_dragAutoScroll.Direction);
    internal ChannelReader<TuiEvent> ActiveEvents => _active.Events;
    internal bool HasPendingBackgroundWork =>
        _job is not null || _send is not null || _stop is not null || _reply is not null ||
        _busyPrompt is not null || _backgroundWait is not null || _sidebarChangesTask is not null ||
        _sidebarContextTask is not null || _versionCheckTask is not null || _autoTitleTask is not null ||
        _inboxApprovalTask is not null || _remoteImageDirty || _shellDockDirty || HasBackgroundTabWork;
    internal FuiTranscriptSelection? TranscriptSelection => _transcriptSelection;
    internal string PlanDockMode => _planDockMode;

    private bool HasScrollLockSelection =>
        _selectingTranscript ||
        (_transcriptSelection is { } sel && !TranscriptSelectionHelper.IsEmpty(sel));

    private bool ShouldPreserveTranscriptViewport => _scroll > 0 || HasScrollLockSelection;

    private int? ActiveSelectionAnchorRow =>
        _transcriptSelection is { } sel
            ? Math.Min(sel.AnchorRow, sel.HeadRow)
            : null;

    private void MarkUserScrollChanged()
    {
        _userScrollChanged = true;
        _scrollAnchorRequested = false;
        _scrollAnchorRow = null;
    }

    internal void RequestScrollAnchor(int? screenRow = null)
    {
        if (!ShouldPreserveTranscriptViewport && screenRow is null) return;
        _userScrollChanged = false;
        _scrollAnchorRequested = true;
        if (screenRow is not null) _scrollAnchorRow = screenRow;
    }

    internal bool TakeScrollAnchorRequest(out int? screenRow)
    {
        if (_scrollAnchorRequested)
        {
            _scrollAnchorRequested = false;
            _userScrollChanged = false;
            screenRow = _scrollAnchorRow;
            _scrollAnchorRow = null;
            return true;
        }
        if (_userScrollChanged)
        {
            _userScrollChanged = false;
            screenRow = null;
            return false;
        }
        if (ShouldPreserveTranscriptViewport)
        {
            screenRow = HasScrollLockSelection ? ActiveSelectionAnchorRow : null;
            return true;
        }
        screenRow = null;
        return false;
    }

    private void ResetWheelGestures()
    {
        _transcriptWheel.Reset();
        _leftSidebarWheel.Reset();
        _rightSidebarWheel.Reset();
    }

    private static string?[] HistorySources(ITuiSession session)
    {
        var stored = session.HistorySources;
        return Enumerable.Range(0, session.History.Count)
            .Select(i => i < stored.Count ? stored[i] : null)
            .ToArray();
    }

    public TuiView View()
    {
        var statusProvider = _active as IFuiStatusProvider;
        var planSnapshot = CurrentPlan;
        FuiShellDock? shellDock = null;
        lock (_shellDockGate)
        {
            if (_shellDockCommand is not null)
                shellDock = new(_shellDockCommand, _shellDockStartedAt, [.. _shellDockLines], _shellDockIncludeInContext);
        }
        return new(_active.Project, _active.Id, _active.Model ?? "未配置模型", StatusText, _lines,
        _composer.Text, _composer.Cursor, _scroll, _approvals.FirstOrDefault()?.Text,
        _busy, Overlay(), _expandTools, _showThinking,
        _attachments.Count == 0 ? null : [.. _attachments], _settings.CompactCards, _settings.MouseWheel,
        _settings.Theme, FuiTerminalDetector.HyperlinksEnabled(_settings, _terminal), StatusSegments(), CommandKeyHint,
        ResolveProjectImage, _composer.SelectionStart, _composer.SelectionEnd, _composer.ModeLabel,
        _settings.ComposerShape, _settings.ShowWelcome, statusProvider?.ThinkingLevel,
        statusProvider?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode,
        CurrentContextWindow(),
        CurrentContextTokens(), _busySince, _lastTurnDuration,
        _detailedTools, _settings.EnterScheme, _unseenLines, BuildSidePanelView(), CurrentSessionTitle,
        Volatile.Read(ref _imageGeneration),
        _toolOverrides.Count == 0 ? null : CachedToolOverridesSnapshot(),
        BuildRightPanelView(), _transcriptSelection, _liveThinkingLine, _liveWorkingLabel,
        planSnapshot.HasItems ? planSnapshot : null, _planDockMode, shellDock,
        _backgroundCommands.Count == 0 ? null : [.. _backgroundCommands],
        _queuedEntries.Count == 0 ? null : [.. _queuedEntries],
        _draggingTranscriptScrollbar ? 3 : _draggingDivider,
        _settings.MaxDraftRows, _inlineEdit?.Hint, _approvals.FirstOrDefault()?.AllowSession == true, _dialog?.Snapshot(),
        MarkdownOptions: new MarkdownRenderOptions(
            Typographer: _settings.MarkdownTypographer,
            NumberedHeadings: _settings.MarkdownNumberedHeadings),
        MathOptions: new FormulaRenderOptions(
            Scale: (float)_settings.MathScale,
            Brightness: (float)_settings.MathBrightness,
            ColorMode: _settings.MathColorMode,
            InlineMode: _settings.InlineMathMode,
            MathSyntax: _settings.MathSyntax,
            TikzMode: _settings.TikzRenderer),
        ComposerAtoms: _composer.HasAtoms ? _composer.ExportDraft().Atoms : null,
        BorderColor: _previewBorderColor ?? _settings.BorderColor,
        GraphicsMode: _settings.GraphicsMode,
        Tabs: BuildTabInfos(),
        ComposerMarkdownPreview: _composerMarkdownPreview,
        ComposerPreviewScroll: _composerPreviewScroll,
        MarkdownPreviewKey: MarkdownPreviewKeyHint,
        LiveTokensPerSecond: _tokenSpeed.LiveTokensPerSecond,
        LastTurnTokensPerSecond: _tokenSpeed.LastTurnTokensPerSecond,
        ClientIsElevated: HostElevation.IsCurrentProcessElevated(),
        HostIsElevated: statusProvider?.HostIsElevated,
        CompactionThreshold: CurrentCompactionThreshold(),
        ToolBadges: CurrentToolBadges(), Labmem: VisibleLabmem,
        TerminalProgress: _settings.TerminalProgress,
        KeyboardProtocol: _settings.KeyboardProtocol,
        AdditionalDirectories: CurrentAdditionalDirectories is { Count: > 0 } extraDirs ? extraDirs : null,
        ComposerScroll: _composerScroll,
        TranscriptGeneration: _transcriptGeneration,
        RichViewport: VisibleRichViewport,
        RichPanX: _richPanX.Count == 0 ? null : new Dictionary<string, int>(_richPanX, StringComparer.Ordinal),
        RichTextModeKeys: _richTextModeKeys.Count == 0 ? null : new HashSet<string>(_richTextModeKeys, StringComparer.Ordinal),
        RichModeVersion: _richModeVersion,
        RichViewportFocused: _richViewportFocused,
        RichViewportRatio: _richViewportRatio);
    }

    private double NowSeconds() => _clock() / 1000.0;

    private long? CurrentAuthoritativeOutputTokens() =>
        (_active as IFuiStatusProvider)?.LiveUsage?.Output ?? _sidebarContextInfo?.Usage?.Output;

    private string MarkdownPreviewKeyHint =>
        FuiKeyBindingCatalog.Format(_settings, FuiKeyBindingCatalog.ToggleMarkdownPreview);

    private void ExitComposerMarkdownPreview()
    {
        _composerMarkdownPreview = false;
        _composerPreviewScroll = 0;
    }

    private void ToggleComposerMarkdownPreview()
    {
        _composerMarkdownPreview = !_composerMarkdownPreview;
        _composerPreviewScroll = 0;
        if (_composerMarkdownPreview)
        {
            CloseCompletion();
            _composer.ClearSelection();
            _status = $"输入框 Markdown 预览 · 再按 {MarkdownPreviewKeyHint} 返回编辑";
        }
        else
        {
            _status = "已返回原始输入格式";
        }
        Dirty = true;
    }

    private static (FuiInputHistoryStore? History, Composer Composer) CreateEditor(FuiSettings settings, string? dataRoot,
        PasteCacheStore pasteCache, ITuiSession session)
    {
        var history = FuiInputHistoryStore.OpenOrNull(dataRoot);
        var composer = new Composer();
        composer.SetVimEnabled(settings.VimMode);
        if (history is not null)
            composer.LoadInitialStructuredHistory(history.RecentStructured(pasteCache));
        composer.SyncSessionRefFloor(Composer.ScanMaxSessionRefId(session.History));
        if (session is IFuiSessionSyncSession sync && sync.LoadPersistedDraft() is { Length: > 0 } draft)
            composer.Replace(draft, draft.Length);
        return (history, composer);
    }

    /// <summary>
    /// Debounced focus-regain hook (Claude Code <c>clipboard-image-hint</c> pattern): surfaces a subtle
    /// status hint when returning to the terminal with an image sitting in the clipboard.
    /// </summary>
    internal void NotifyTerminalFocusGained()
    {
        if (_busy || _picker is not null || _dialog is not null || _approvals.Count != 0) return;
        var now = Environment.TickCount64;
        if (now - _lastClipboardHintMs < 30_000) return;
        if (!_clipboard.HasImage()) return;
        _lastClipboardHintMs = now;
        _status = _terminal.Profile.Id == "windows-terminal"
            ? "剪贴板有图片 · Alt+V 或 /paste 粘贴"
            : "剪贴板有图片 · Alt+V / Ctrl+V 粘贴";
        Dirty = true;
    }

    private static List<TuiLine> InitialLines(ITuiSession session, FuiSettingsStore? store)
    {
        var lines = new List<TuiLine>(session.History);
        if (store?.LoadIssue is { Length: > 0 } issue) lines.Add(new("error", issue));
        return lines;
    }

    private static List<string?> InitialSources(ITuiSession session, FuiSettingsStore? store)
    {
        var sources = HistorySources(session).ToList();
        if (store?.LoadIssue is { Length: > 0 }) sources.Add(null);
        return sources;
    }

    public void Painted(int maxScroll, bool canApprove)
    {
        _paintedApproval = _approvals.FirstOrDefault()?.Id;
        _canApprove = canApprove;
        _approvalFocusChanged = false;
        _scroll = Math.Clamp(_scroll, 0, maxScroll);
        if (_scroll == 0) _unseenLines = 0;
        _userScrollChanged = false;
        Dirty = false;
    }

    public void InvalidateApprovalFrame() => _canApprove = false;

    private long _observedDiagramGeneration;

    public void Update()
    {
        var diagrams = FuiDiagramHost.Default.Generation;
        if (_observedDiagramGeneration != diagrams)
        {
            _observedDiagramGeneration = diagrams;
            _transcriptGeneration++;
            Dirty = true;
        }
        if (_remoteImageDirty)
        {
            _remoteImageDirty = false;
            _transcriptGeneration++;
            Dirty = true;
        }
        if (_shellDockDirty)
        {
            _shellDockDirty = false;
            Dirty = true;
        }
        DrainActiveSessionEvents();
        ObserveSend();
        ObserveBusyPrompt();
        ObserveStop();
        ObserveBackgroundWait();
        Observe(ref _reply, () => _answeredApproval = null);
        DrainBackgroundTabs();
        DrainExtensionUiEvents();
        // There may still be an approval behind a large batch of streaming events.
        if (!_active.Events.TryPeek(out _)) UpdateWorkbench();
        ObserveLabmem();
        ObserveSurfaces();
        ObserveSidebarTasks();
        ObserveAutoTitle();
        TickTranscriptDragAutoScroll();
        RefreshOpenTranscriptPanels();
        RefreshPendingCompletion();
    }

    internal string? BuildResumeCommand(string? appData = null) =>
        TuiOptions.FormatResumeCommand(_active.Id, CurrentSessionTitle, _active.Project, appData);

    internal FuiExitResumeInfo? PrepareExitResume(string? appData = null)
    {
        var command = BuildResumeCommand(appData);
        if (string.IsNullOrWhiteSpace(command)) return null;
        var result = _clipboard.CopyText(command);
        _osc52Copy?.Invoke(command);
        return new(_active.Id, command, result.Success || _osc52Copy is not null);
    }

    private static bool HasStandaloneAttachment(IReadOnlyList<FileAttachment> files) =>
        files.Any(file => file.MimeType is not null ||
                          file.Source == FileAttachmentSource.External ||
                          file.Kind is FileAttachmentKind.Document or FileAttachmentKind.Directory
                              or FileAttachmentKind.Archive or FileAttachmentKind.Binary);

    private void Info(string text, IReadOnlyList<TuiImage>? images = null, string? source = null)
    {
        AppendLine("info", text, source: source, images: images);
        _scroll = 0;
        MarkUserScrollChanged();
    }

    private static Task Invoke(Func<Task> command)
    {
        try { return command(); }
        catch (Exception e) { return Task.FromException(e); }
    }

    private static Task<T> Invoke<T>(Func<Task<T>> command)
    {
        try { return command(); }
        catch (Exception e) { return Task.FromException<T>(e); }
    }

    private void Observe(ref Task? task, Action onError)
    {
        if (task is not { IsCompleted: true } finished) return;
        task = null;
        try { finished.GetAwaiter().GetResult(); }
        catch (Exception e)
        {
            AppendLine("error", e.GetBaseException().Message);
            Dirty = true;
            onError();
        }
    }

    public async Task FinishAsync()
    {
        try
        {
            CancelPendingBusyPrompt();
            CancelAutoTitle();
            var finishJob = _job is { } job ? FinishJobAsync(job) : Task.CompletedTask;
            await Task.WhenAll(new[] { finishJob, _reply, _send?.Acknowledged, _busyPrompt, _stop, _backgroundWait, _release }.OfType<Task>());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            DetachExtensionInteraction(_active);
            FailClosedPendingInteractionDialogs(markDisposed: true);
            (_active as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
            _busyPromptCts?.Dispose();
            _busyPromptCts = null;
            _job?.Lifetime.Dispose();
            await StopLabmemFeedAsync();
            await StopSurfaceFeedAsync();
            await DisposeAllTabsAsync();
        }
    }

    private async Task FinishJobAsync(Job job)
    {
        if (job.Cancellable) job.Lifetime.Cancel();
        try
        {
            var result = await job.Task;
            if (result.Action?.Replacement is { } next && !ReferenceEquals(next, _active)) await next.DisposeAsync();
            if (result.NewTab is { } newTab && !ReferenceEquals(newTab, _active)) await newTab.DisposeAsync();
        }
        catch (OperationCanceledException) when (job.Lifetime.IsCancellationRequested) { }
    }
}
