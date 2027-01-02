using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private readonly string? _dataRoot;
    private ProjectFiles? _files;
    private string? _filesRoot;
    private ProjectFiles Files()
    {
        if (_files is not null && string.Equals(_filesRoot, _active.Project, Fumo.Kernel.PlatformFs.PathComparison))
            return _files;
        _filesRoot = _active.Project;
        _files = new ProjectFiles(_active.Project, _dataRoot ?? AppDataLayout.DefaultRoot(), CurrentAdditionalDirectories);
        return _files;
    }
    private List<FileAttachment> _attachments = [];
    private Dictionary<string, FileAttachment> _detachedAtomFiles = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (ComposerDraftState Draft, FileAttachment[] Files)> _drafts = new();
    private FuiPicker? _picker;
    private string? _pickerAction;
    private int _mentionStart = -1;
    private readonly Queue<Action> _pendingPastes = [];
    private FuiEnterAction? _pendingSubmitAfterPaste;
    private string? _pendingLargePasteToken;
    private bool _expandTools;
    private bool _detailedTools;
    private Dictionary<int, string> _toolOverrides = [];
    private IReadOnlyDictionary<int, string>? _toolOverridesSnapshot;
    private bool _showThinking = true;

    private IReadOnlyDictionary<int, string> CachedToolOverridesSnapshot() =>
        _toolOverridesSnapshot ??= new Dictionary<int, string>(_toolOverrides);

    private void ClearToolOverrides()
    {
        if (_toolOverrides.Count == 0) return;
        _toolOverrides.Clear();
        _toolOverridesSnapshot = null;
        _transcriptGeneration++;
    }

    private void ToggleSingleToolCard(int blockIndex, int screenRow)
    {
        var current = _toolOverrides.TryGetValue(blockIndex, out var over)
            ? over
            : _detailedTools ? "detailed" : _expandTools ? "compact" : "collapsed";
        var next = current switch
        {
            "collapsed" => "compact",
            "compact" => "detailed",
            _ => "collapsed"
        };
        var globalState = _detailedTools ? "detailed" : _expandTools ? "compact" : "collapsed";
        if (next == globalState) _toolOverrides.Remove(blockIndex);
        else _toolOverrides[blockIndex] = next;
        _toolOverridesSnapshot = null;
        _transcriptGeneration++;
        RequestScrollAnchor(screenRow);
        _status = next switch
        {
            "compact" => "工具卡片：紧凑展开（单项）",
            "detailed" => "工具卡片：详细展开（单项）",
            _ => "工具卡片：已折叠（单项）"
        };
        Dirty = true;
    }
    private int? _scrollTarget;
    private Task? _release;
    private (FuiCommand Command, string Argument)? _deferred;
    private sealed record ResolvedPasteItem(
        string? LiteralText = null,
        FileAttachment? Attachment = null,
        string? Warning = null,
        bool AppendTrailingSpace = true);

    private sealed record Result(FuiActionResult? Action = null, IReadOnlyList<FuiChoice>? Choices = null,
        string? Title = null, FileAttachment? File = null, FuiPrompt? Prompt = null,
        FuiCopyCatalog? Copy = null, FuiTranscriptCatalog? Transcript = null,
        IReadOnlyList<TuiImage>? Images = null,
        string? Message = null, string? Footer = null, FuiOverlayKind PanelKind = FuiOverlayKind.Picker,
        FuiRuntimeCatalog? Runtime = null,
        IReadOnlyList<FuiProviderModel>? ProviderModels = null,
        string? HistoryText = null,
        IReadOnlyList<string>? AutoAttachedPaths = null,
        FuiDequeuedPrompt? Dequeued = null,
        string? Query = null,
        string? SelectedValue = null,
        string? Error = null,
        ToolCallSnapshot? Tool = null,
        IReadOnlyList<FileAttachment>? Files = null,
        IReadOnlyList<ResolvedPasteItem>? ResolvedPaste = null,
        string? PasteFallbackText = null,
        string? PasteFormatBadge = null,
        ComposerDraftState? DraftSnapshot = null,
        int StrippedInvisibleCount = 0,
        ITuiSession? NewTab = null,
        string? NewTabId = null,
        FuiRelaunchRequest? Relaunch = null,
        FuiHostElevationSnapshot? HostElevation = null,
        LabmemResponse? Labmem = null,
        HostImportScanResult? ImportScan = null,
        HostImportRunResult? ImportRun = null);
    private sealed record Job(string Id, Task<Result> Task, CancellationTokenSource Lifetime, bool Cancellable)
    {
        public bool PreemptedByApproval { get; set; }
    }
    private Job? _job;
    private string StatusText
    {
        get
        {
            return (_job is null || _approvals.Count != 0 ? _status : JobStatusLabel(_job.Id)) +
                (_attachments.Count == 0 ? "" : $" · 附件 {_attachments.Count}");
        }
    }

    private static string JobStatusLabel(string jobId) =>
        FuiCommands.Get(jobId)?.Label ?? jobId switch
        {
            "resume-all" => "恢复会话",
            "preview" => "预览项目文件",
            "skills" => "选择本会话技能",
            "mcp" => "MCP 只读目录",
            "export" => "导出 Markdown",
            "usage" => "查看用量",
            "stats" => "会话统计",
            "info" => "会话详情",
            "title-model" => "会话命名模型",
            "rename-ai" => "AI 总结重命名",
            "attach-paste" => "读取粘贴附件",
            "settings-render-ext" => "更新图表渲染扩展",
            "host-status" => "读取宿主权限状态",
            "host-restart" => "重启 FumoHost",
            "sess-rename" => "重命名会话",
            "sess-delete" => "删除会话",
            "sess-fork" => "读取分叉点",
            "sess-fork-exec" => "分叉会话",
            "extensions" => "已安装的扩展",
            "extension-detail" => "扩展详情",
            "extension-panel" => "扩展面板",
            "ext-mcp" => "MCP 服务器",
            "ext-mcp-detail" => "MCP 服务器详情",
            "ext-skills" => "技能列表",
            "ext-skill-detail" => "技能详情",
            "ext-scripts" => "脚本与工具",
            "ext-script-detail" => "脚本详情",
            "ext-project" => "当前项目配置",
            "ext-lock-detail" => "权限锁详情",
            "dir-switch" => "热切换主工作区",
            "dir-handover" => "跨项目留档交接",
            "import-sources" => "探测外部会话源",
            "import-scan" => "扫描外部会话",
            "import-run" => "导入外部会话",
            _ => "读取上下文"
        };

    private long _imageGeneration;
    private volatile bool _remoteImageDirty;

    private ResolvedImage? ResolveProjectImage(string reference)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        if (MarkdownImages.IsRemoteUrl(reference))
            return RemoteImageCache.TryGetOrFetch(reference, () =>
            {
                Interlocked.Increment(ref _imageGeneration);
                _remoteImageDirty = true;
                _wake?.Invoke();
            });
        if (string.IsNullOrWhiteSpace(_active.Project)) return null;
        try { return Files().TryReadDisplayImage(reference); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public int? TakeScrollTarget() { var target = _scrollTarget; _scrollTarget = null; return target; }
    public void ScrollTo(int scroll) => _scroll = scroll;
    private void Error(string message) { AppendLine("error", message); _scroll = 0; MarkUserScrollChanged(); Dirty = true; }

    private void Begin(string id, Func<CancellationToken, Task<Result>> work, bool cancellable = false)
    {
        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        // SQLite, project policy, filesystem and model registry can all do synchronous work before
        // returning a Task. Keep them off the terminal thread. Only UpdateWorkbench changes UI state.
        _job = new(id, Task.Run(() => work(lifetime.Token), lifetime.Token), lifetime, cancellable);
        Dirty = true;
    }

    private void PreemptWorkbench()
    {
        _deferred = null;
        _labmem = null;
        _pendingPastes.Clear();
        _pendingSubmitAfterPaste = null;
        ClosePicker();
        if (_dialog is { IsExtensionDialog: false }) CloseDialog(invokeCancel: true);
        _scrollTarget = null;
        CancelPendingBusyPrompt();
        if (_job is not { } job) return;
        job.PreemptedByApproval = true;
        if (job.Cancellable) job.Lifetime.Cancel();
    }

    private void UpdateWorkbench()
    {
        PollImportPreview();
        var releasing = _release is not null;
        Observe(ref _release, () => { _deferred = null; });
        if (releasing && _release is null && _deferred is { } deferred && _job is null)
        {
            _deferred = null;
            if (CanRun(deferred.Command, deferred.Argument))
                Run(deferred.Command, deferred.Argument);
        }
        if (_job is not { Task.IsCompleted: true } done) return;
        _job = null;
        Dirty = true;
        try
        {
            var result = done.Task.GetAwaiter().GetResult();
            if (done.Id.StartsWith(SessionsActionPrefix, StringComparison.Ordinal) ||
                done.Id.StartsWith("sess-", StringComparison.Ordinal))
            {
                if (!done.PreemptedByApproval && !done.Lifetime.IsCancellationRequested)
                    OnSessionsSidebarJobCompleted(done.Id);
            }
            if (result.NewTab is { } openedTab)
            {
                if (done.PreemptedByApproval || done.Lifetime.IsCancellationRequested)
                {
                    _closingTabs.Add(Invoke(() => openedTab.DisposeAsync().AsTask()));
                    return;
                }
                AddAndActivateTab(openedTab, result.NewTabId ?? NextControllerTabId());
                if (!string.IsNullOrWhiteSpace(result.Message)) Info(result.Message);
                return;
            }
            if (result.Relaunch is { } relaunch)
            {
                if (result.Action?.Notice is { Length: > 0 } updateNotice) Info(updateNotice);
                if (!done.PreemptedByApproval && !done.Lifetime.IsCancellationRequested)
                    RequestInPlaceRelaunch(relaunch);
                return;
            }
            if (result.Action?.Replacement is { } replacement && !ReferenceEquals(replacement, _active))
            {
                // A committed new/fork may already exist on disk. Keep the approval's session and release
                // the unused lease, even if its approval opened and closed while the switch was running.
                if (done.PreemptedByApproval || done.Lifetime.IsCancellationRequested)
                {
                    _release = Invoke(() => replacement.DisposeAsync().AsTask());
                    AppendLine("info", $"保留当前会话。可用 /resume {replacement.Id} 打开目标会话。");
                    return;
                }
                SwitchTo(replacement);
            }
            if (done.Lifetime.IsCancellationRequested) return;
            if (result.Labmem is { } response && !done.PreemptedByApproval) ApplyLabmem(response);
            if (result.ImportScan is { } importScan && !done.PreemptedByApproval)
                ApplyImportScanResult(importScan, result.Query ?? "", result.SelectedValue);
            if (result.ImportRun is { } importRun && !done.PreemptedByApproval)
                ApplyImportRunResult(importRun);
            if (result.ProviderModels is { } providerModels && _providerSetup is { } setup)
                setup.Models = providerModels;
            if (result.Runtime is { } runtime) _runtimeCatalog = runtime;
            if (result.Copy is { } copy)
                OpenCopyPicker(copy);
            else if (result.Transcript is { } transcript)
                OpenTranscriptPicker(transcript, result.Query ?? "");
            else if (result.Choices is { Count: >= 2 } thinkingChoices && done.Id == "thinking")
                OpenThinkingSliderDialog(thinkingChoices);
            else if (result.Choices is { } regularChoices)
            {
                OpenPicker(done.Id, result.Title ?? JobStatusLabel(done.Id), regularChoices,
                    query: result.Query ?? "",
                    options: new(
                        GroupHeader: FuiChoiceGroups.IsGroup,
                        PreserveOrder: true,
                        Footer: result.Footer ?? (done.Id is "resume" or "resume-all"
                            ? "↑↓ 选择 · Enter 切换会话 · Tab 切换全部记录 · 输入标题/消息/路径/ID 搜索"
                                : null),
                        Kind: result.PanelKind,
                        EmptyMessage: result.Message),
                    selectedValue: result.SelectedValue);
                if (done.Id is "resume" or "resume-all" && regularChoices.Count > 1 &&
                    string.Equals(regularChoices[0].Value, _active.Id, StringComparison.Ordinal))
                {
                    for (var idx = 1; idx < regularChoices.Count; idx++)
                    {
                        if (!FuiChoiceGroups.IsGroup(regularChoices[idx]))
                        {
                            SelectPicker(idx);
                            break;
                        }
                    }
                }
            }
            if (result.Prompt is { } prompt)
            {
                if (!done.PreemptedByApproval && _approvals.Count == 0 && !_busy && _send is null && _stop is null)
                    Send(prompt, result.HistoryText, result.AutoAttachedPaths, result.DraftSnapshot);
            }
            if (result.Dequeued is { } dequeued)
            {
                RestoreDequeuedPrompt(dequeued);
            }
            else if (done.Id == "dequeue-queue")
            {
                _status = "当前没有待撤回的排队/插话消息";
            }
            if (result.HostElevation is { } hostElevation && !done.PreemptedByApproval)
                ShowHostElevationDialog(hostElevation);
            if (result.File is { } file)
            {
                var fromMention = _mentionStart >= 0;
                if (fromMention)
                {
                    var start = Math.Clamp(_mentionStart, 0, _composer.Text.Length);
                    var end = Math.Clamp(_composer.Cursor, start, _composer.Text.Length);
                    _composer.ReplaceRange(start, end, "");
                }
                _mentionStart = -1;

                var existingIdx = _attachments.FindIndex(x => SamePath(x.Path, file.Path));
                var existingToken = existingIdx >= 0 ? _attachments[existingIdx].AtomToken : null;
                if (fromMention)
                {
                    if (!string.IsNullOrEmpty(existingToken)) _composer.RemoveAtomToken(existingToken);
                    var kind = Composer.AtomKindFor(file);
                    var name = AttachmentDisplayName(file);
                    var expansion = kind == ComposerAtomKind.Image ? "" : file.Path + (file.Selector ?? "");
                    var atom = _composer.InsertAttachmentAtom(kind, name, file.Path, expansion,
                        detailLabel: file.SummaryBadge, selector: file.Selector, formatBadge: file.FormatLabel,
                        contentHash: Convert.ToHexString(file.Digest).ToLowerInvariant());
                    file = file with { AtomToken = atom.Token };
                    if (existingIdx >= 0) _attachments[existingIdx] = file;
                    else _attachments.Add(file);
                    _status = $"已附加 {name}";
                }
                else
                {
                    if (existingIdx >= 0) _attachments[existingIdx] = file with { AtomToken = existingToken };
                    else _attachments.Add(file);
                    if (file.MimeType is not null && file.ImageBytes is not null)
                    {
                        var desc = file.ImageWidth > 0 ? $" ({file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType})" : "";
                        Info($"已附加 {file.Path}{desc}",
                            [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 8)],
                            DraftImagePreviewSourcePrefix + file.Path);
                    }
                    else Info($"已附加 {file.Path}");
                }
            }
            if (result.Files is { Count: > 0 } pastedFiles)
            {
                var attachedNames = new List<string>(pastedFiles.Count);
                foreach (var rawFile in pastedFiles)
                {
                    if (TryAttachChip(rawFile, appendTrailingSpace: true, out var name))
                        attachedNames.Add(name);
                }
                CloseCompletion();
                if (attachedNames.Count > 0)
                    _status = attachedNames.Count == 1 ? $"已附加 {attachedNames[0]}" : $"已附加 {attachedNames.Count} 项";
            }
            if (result.ResolvedPaste is { Count: > 0 } resolvedPaste)
            {
                PrepareComposerMutation();
                var attachedCount = 0;
                string? singleName = null;
                var warnings = new List<string>();
                if (!resolvedPaste.Any(item => item.Attachment is not null) &&
                    result.PasteFallbackText is { Length: > 0 } fallbackPaste)
                {
                    _composer.InsertPastedText(fallbackPaste, out var foldedAtom, _pasteCache, result.PasteFormatBadge);
                    SyncComposerAtomsWithAttachments();
                    CloseCompletion();
                    var stripNote = result.StrippedInvisibleCount > 0 ? $" · 已清洗 {result.StrippedInvisibleCount} 个隐形字符" : "";
                    if (foldedAtom is not null)
                    {
                        _lastFoldedPasteToken = foldedAtom.Token;
                        _pendingLargePasteToken = foldedAtom.Token;
                        var fmt = foldedAtom.FormatBadge is { Length: > 0 } b && b != "文本" ? $" · {b}" : "";
                        _status = $"已折叠粘贴 ({foldedAtom.LineCount} 行{fmt}) · 再次 Ctrl+V 展开{stripNote}";
                    }
                    else if (result.StrippedInvisibleCount > 0)
                    {
                        _status = $"已清洗 {result.StrippedInvisibleCount} 个隐形字符";
                    }
                }
                else
                {
                    foreach (var item in resolvedPaste)
                    {
                        if (item.Attachment is { } att)
                        {
                            if (TryAttachChip(att, item.AppendTrailingSpace, out var label))
                            {
                                attachedCount++;
                                singleName = label;
                            }
                            else if (item.LiteralText is { Length: > 0 } fallback)
                            {
                                _composer.InsertLiteralText(fallback);
                            }
                        }
                        else if (item.LiteralText is { Length: > 0 } literal)
                        {
                            _composer.InsertLiteralText(literal);
                        }
                        if (item.Warning is { Length: > 0 } warn)
                            warnings.Add(warn);
                    }
                    SyncComposerAtomsWithAttachments();
                    CloseCompletion();
                    foreach (var warn in warnings) Error(warn);
                    var stripNote = result.StrippedInvisibleCount > 0 ? $" · 已清洗 {result.StrippedInvisibleCount} 个隐形字符" : "";
                    if (attachedCount > 0)
                        _status = (attachedCount == 1 ? $"已识别并附加 {singleName}" : $"已识别并附加 {attachedCount} 项附件") + stripNote;
                    else if (result.StrippedInvisibleCount > 0)
                        _status = $"已清洗 {result.StrippedInvisibleCount} 个隐形字符";
                }
            }
            if (result.Tool is { } toolResult)
            {
                var toolIndex = _lines.Count;
                AppendLine("tool", toolResult.Output ?? "", tool: toolResult, images: result.Images);
                _toolOverrides[toolIndex] = "compact";
                _toolOverridesSnapshot = null;
                if (!done.PreemptedByApproval && !ShouldPreserveTranscriptViewport)
                {
                    _scroll = 0;
                    MarkUserScrollChanged();
                }
            }
            if (result.Action?.Notice is { Length: > 0 } notice)
            {
                if (done.Id == "rename")
                {
                    _autoTitleAttemptedSessions.Add(_active.Id);
                    _completedTurnsSinceAutoTitle[_active.Id] = 0;
                    _pendingAutoTitle = false;
                    CancelAutoTitle(_active.Id);
                }
                else if (done.Id == "rename-ai")
                {
                    _autoTitleAttemptedSessions.Add(_active.Id);
                    _completedTurnsSinceAutoTitle[_active.Id] = 0;
                    _autoTitleFailures.Remove(_active.Id);
                    _pendingAutoTitle = false;
                }
                if (done.Id == "settings-render-ext")
                {
                    Interlocked.Increment(ref _imageGeneration);
                    if (_picker is not null && _pickerAction == "settings")
                        _picker.ReplaceChoices(CurrentSettingsChoices());
                }
                if (done.Id is "compact" or "kernel")
                {
                    MarkSidebarContextDirty(clearRound: true);
                    RefreshToolsHubIfOpen();
                }
                var infoSource = done.Id == "attach" && result.Images is [{ } previewImg, ..] &&
                    _attachments.Any(a => SamePath(a.Path, previewImg.Label))
                    ? DraftImagePreviewSourcePrefix + previewImg.Label
                    : null;
                if (done.PreemptedByApproval) AppendLine("info", notice, source: infoSource, images: result.Images);
                else Info(notice, result.Images, infoSource);
            }
            else if (result.Action?.Replacement is not null) Info(done.Id switch { "fork" => "已打开分叉会话。", "new" => "已新建会话。", _ => "已恢复会话。" });
            if (result.Error is { Length: > 0 } errorNotice)
            {
                if (done.PreemptedByApproval) AppendLine("error", errorNotice);
                else Error(errorNotice);
            }
            if (!done.PreemptedByApproval && !done.Lifetime.IsCancellationRequested)
            {
                if (_pendingPastes.Count > 0 && _job is null)
                {
                    _pendingPastes.Dequeue()();
                }
                else if (_job is null && _pendingSubmitAfterPaste is { } pendingSubmit)
                {
                    _pendingSubmitAfterPaste = null;
                    if (_approvals.Count == 0 && _dialog is null && _picker is null && _providerSetup is null)
                    {
                        if (pendingSubmit == FuiEnterAction.Send)
                            Submit();
                        else if (pendingSubmit is FuiEnterAction.Steer or FuiEnterAction.Queue)
                        {
                            if (_busy) SubmitBusyPrompt(pendingSubmit);
                            else Submit();
                        }
                    }
                }
            }
        }
        catch (Exception) when (done.Cancellable && done.Lifetime.IsCancellationRequested)
        {
            _pendingPastes.Clear();
            _pendingSubmitAfterPaste = null;
            ClosePicker();
            if (done.Id == "shell") _status = "Shell 命令已取消";
            else if (done.Id == "compact") _status = "已取消上下文压缩";
        }
        catch (Exception ex)
        {
            _pendingPastes.Clear();
            _pendingSubmitAfterPaste = null;
            ClosePicker();
            if (done.Id == "team") _labmem = null;
            else if (done.Id == "team-bg") _inboxStatusError = ex.GetBaseException().Message;
            else if (done.Id.StartsWith("sess-", StringComparison.Ordinal))
                OnSessionsSidebarJobFailed(done.Id, ex.GetBaseException().Message);
            if (done.PreemptedByApproval) AppendLine("error", ex.GetBaseException().Message);
            else Error(ex.GetBaseException().Message);
        }
        finally { done.Lifetime.Dispose(); }
    }

    private void SwitchTo(ITuiSession next)
    {
        CancelPendingBusyPrompt();
        var prior = _active;
        CancelAutoTitle(prior.Id);
        _pendingAutoTitle = false;
        if (_composer.Text.Length != 0 || _attachments.Count != 0)
            _drafts[prior.Id] = (_composer.ExportDraft(), [.. _attachments]);
        (prior as IFuiSessionSyncSession)?.SavePersistedDraft(_composer.Text);
        FailClosedPendingInteractionDialogs();
        DetachExtensionInteraction(prior);
        _active = next;
        if (_activeTabIndex >= 0 && _activeTabIndex < _tabs.Count)
            _tabs[_activeTabIndex].Session = next;
        AttachExtensionInteraction(next);
        _pendingPastes.Clear();
        _pendingSubmitAfterPaste = null;
        ClosePicker(); CloseDialog(); _pendingExtensionDialogs.Clear(); _composer.Clear(); _attachments.Clear(); _detachedAtomFiles.Clear(); _lines.Clear(); _indices.Clear(); _deltas.Clear();
        _lineSources.Clear(); _toolOverrides.Clear(); _toolOverridesSnapshot = null;
        var sameProject = SamePath(prior.Project, next.Project);
        if (_drafts.Remove(next.Id, out var saved))
        {
            _composer.ImportDraft(saved.Draft);
            foreach (var att in saved.Files)
            {
                // 跨项目移动同一会话时保留外部/图片附件，剔除指向旧项目的相对路径文件附件。
                if (sameProject || att.Source != FileAttachmentSource.Project)
                    _attachments.Add(att);
            }
        }
        else if (next is IFuiSessionSyncSession sync && sync.LoadPersistedDraft() is { Length: > 0 } persistedDraft)
            _composer.Replace(persistedDraft, persistedDraft.Length);
        _files = null; _lines.AddRange(next.History);
        _composer.SyncSessionRefFloor(Composer.ScanMaxSessionRefId(next.History));
        _lastFoldedPasteToken = null;
        _lineSources.AddRange(HistorySources(next));
        if (next is FumoTuiSession fumoSwitched) fumoSwitched.ReleaseInitialHistory();
        _scroll = 0; _unseenLines = 0; _scrollTarget = null; _busy = false; _blockedWaitingFor = null; _backgroundWait = null; _status = "就绪"; _transcriptGeneration++;
        _tokenSpeed.Reset();
        ResetSidebarContextState();
        MarkUserScrollChanged();
        _sidePanelScroll = 0; _rightPanelScroll = 0; _sidebarChangesReport = null;
        _sessionsSidebarError = null; _lastSessionsSidebarSnapshot = null;
        _queuedEntries.Clear(); _backgroundCommands.Clear(); _transcriptSelection = null;
        _selectingTranscript = false; _liveThinkingLine = null; _liveWorkingLabel = null;
        _release = Invoke(() => prior.DisposeAsync().AsTask());
    }

    private static bool SamePath(string a, string b)
    {
        static string Norm(string p)
        {
            var unified = p.Replace('\\', '/');
            var trimmed = unified.TrimEnd('/');
            if (trimmed.Length == 2 && trimmed[1] == ':') return trimmed + "/";
            return trimmed.Length == 0 && unified.Length > 0 ? "/" : trimmed;
        }
        return Norm(a).Equals(Norm(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private string TakeComposerText(bool recordHistory = true)
    {
        var draft = _composer.HasAtoms ? _composer.ExportDraft() : null;
        var text = _composer.Take();
        _detachedAtomFiles.Clear();
        _lastFoldedPasteToken = null;
        if (recordHistory) RecordInputHistory(text, draft);
        return text;
    }

    private void RecordInputHistory(string? text, ComposerDraftState? draft = null)
    {
        if (!string.IsNullOrWhiteSpace(text))
            _inputHistory?.RecordStructured(text, draft, _pasteCache, _active.Project, _active.Id);
    }

    private void SendWithContext(string modelPrompt, string? historyText = null,
        IReadOnlyList<ChatInputPart>? baseParts = null, string? displayText = null,
        ComposerDraftState? draftSnapshot = null)
    {
        var attached = _attachments.ToArray();
        var files = Files();
        var project = _active.Project;
        Begin("send-files", async ct =>
        {
            var extracted = await ComposerInputExtractor.ExtractAsync(modelPrompt, attached, files, project, ct);
            if (string.IsNullOrWhiteSpace(extracted.Text) && !HasStandaloneAttachment(extracted.Attachments))
                throw new InvalidOperationException("请输入内容或附加有效文件后再发送。");
            var prompt = await files.PrepareAsync(extracted.Text, extracted.Attachments, ct, baseParts, displayText);
            return new Result(Prompt: prompt, HistoryText: historyText ?? modelPrompt,
                AutoAttachedPaths: extracted.AutoAttachedPaths, DraftSnapshot: draftSnapshot);
        }, cancellable: true);
    }

    private IReadOnlyList<FuiChoice> BuildHistoryChoices()
    {
        var choices = new List<FuiChoice>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in _composer.History.Reverse())
        {
            if (item.StartsWith("/history", StringComparison.OrdinalIgnoreCase) || !seen.Add(item)) continue;
            choices.Add(new(item, TerminalText.SingleLine(item), "当前/近期输入"));
        }
        if (_inputHistory is not null)
        {
            foreach (var entry in _inputHistory.Search("", 300))
            {
                if (entry.Text.StartsWith("/history", StringComparison.OrdinalIgnoreCase) || !seen.Add(entry.Text))
                    continue;
                var scope = string.IsNullOrWhiteSpace(entry.Project) ? "历史" : Path.GetFileName(entry.Project.TrimEnd('\\', '/'));
                var detail = entry.CommittedUtc == DateTimeOffset.MinValue
                    ? scope
                    : $"{scope} · {entry.CommittedUtc.ToLocalTime():MM-dd HH:mm}";
                choices.Add(new(entry.Text, TerminalText.SingleLine(entry.Text), detail));
            }
        }
        return choices;
    }

}
