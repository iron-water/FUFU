using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private bool TryHandleSessionRightClickCopy(MouseEvent mouse)
    {
        if (_lastFrame?.Mouse is not { } regions) return false;

        // 1) Top header `#<sessionId>` badge (works in both Chat and Labmem topology).
        if (regions.HeaderRow >= 0 && mouse.Row == regions.HeaderRow && regions.HeaderZones is { Length: > 0 } hZones)
        {
            var chatCol = mouse.Column - regions.ChatOffsetX;
            foreach (var zone in hZones)
            {
                if (chatCol >= zone.Start && chatCol < zone.End && zone.Action == "session-id")
                {
                    CopySessionReference(copyCommand: mouse.Ctrl);
                    return true;
                }
            }
        }

        // 2) Sidebar Info panel "ID：<shortId>" row.
        if (regions.SidebarWidth > 0 && mouse.Column >= 0 && mouse.Column < regions.SidebarWidth &&
            string.Equals(_sidePanelId, "info", StringComparison.OrdinalIgnoreCase) &&
            regions.LeftSidebarBodyActions is not null &&
            regions.LeftSidebarBodyActions.TryGetValue(mouse.Row, out var leftAct) && leftAct == "resume" &&
            mouse.Row >= 0 && mouse.Row < _lastFrame.Rows.Length &&
            _lastFrame.Rows[mouse.Row].Text.Contains("ID：", StringComparison.Ordinal))
        {
            CopySessionReference(copyCommand: mouse.Ctrl);
            return true;
        }
        if (regions.RightSidebarWidth > 0 && regions.RightSidebarStart >= 0 &&
            mouse.Column >= regions.RightSidebarStart &&
            mouse.Column < regions.RightSidebarStart + regions.RightSidebarWidth &&
            string.Equals(_rightPanelId, "info", StringComparison.OrdinalIgnoreCase) &&
            regions.RightSidebarBodyActions is not null &&
            regions.RightSidebarBodyActions.TryGetValue(mouse.Row, out var rightAct) && rightAct == "resume" &&
            mouse.Row >= 0 && mouse.Row < _lastFrame.Rows.Length &&
            _lastFrame.Rows[mouse.Row].Text.Contains("ID：", StringComparison.Ordinal))
        {
            CopySessionReference(copyCommand: mouse.Ctrl);
            return true;
        }
        return false;
    }

    private void CopySessionReference(bool copyCommand)
    {
        if (string.IsNullOrWhiteSpace(_active.Id)) return;
        var text = copyCommand ? BuildResumeCommand() ?? _active.Id : _active.Id;
        var result = _clipboard.CopyText(text);
        _osc52Copy?.Invoke(text);
        var label = copyCommand ? "恢复命令" : "会话 ID";
        var extraHint = copyCommand ? "" : " · Ctrl+右键复制恢复命令";
        var msg = result.Success || _osc52Copy is not null
            ? $"已复制{label}：{TerminalText.Clip(text, 48)}{extraHint}"
            : $"复制{label}失败：" + (result.Error ?? "未知原因");
        _status = msg;
        if (_labmem is not null) _labmem = _labmem with { Message = msg };
        Dirty = true;
    }

    internal void Mouse(MouseEvent mouse, int viewportRows, int maxScroll, int pickerRows, MouseHit hit)
    {
        Dirty = true;
        if (mouse.Wheel != MouseWheel.None || mouse.HorizontalWheel != 0)
        {
            _transcriptSelection = null;
            _selectingTranscript = false;
            _dragAutoScroll.Reset();
            _pendingTranscriptPress = null;
            _selectingComposer = false;
            if (_settings.MouseWheel)
            {
                if (FullscreenRichViewport is not null)
                {
                    RichViewportMouse(mouse, hit);
                    return;
                }
                if (DockedRichViewport is not null &&
                    _lastFrame?.Mouse is { RichViewportDocked: true, RichViewportStartCol: >= 0 } drm &&
                    mouse.Column >= drm.RichViewportStartCol &&
                    mouse.Column < drm.RichViewportStartCol + drm.RichViewportWidth)
                {
                    RichViewportMouse(mouse, hit);
                    return;
                }
                if (mouse.Wheel == MouseWheel.None && mouse.HorizontalWheel != 0)
                {
                    if (VisibleLabmem is not null) LabmemMouse(mouse, hit);
                    else TryPanInlineRichBlock(mouse, mouse.HorizontalWheel);
                    return;
                }
                if (mouse.Wheel != MouseWheel.None && mouse.Shift && _approvals.Count == 0 && _picker is null && _dialog is null &&
                    VisibleLabmem is null && TryPanInlineRichBlock(mouse, mouse.Wheel == MouseWheel.Up ? -1 : 1))
                {
                    return;
                }
                var nowMs = mouse.TimestampMs ?? _clock();
                var altMultiplier = mouse.Alt ? TranscriptWheel.AltMultiplier : 1;
                if (_approvals.Count == 0 && _sidePanelOpen && _lastSidebarWidth > 0 &&
                    mouse.Column >= 0 && mouse.Column < _lastSidebarWidth)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var lines = _leftSidebarWheel.Lines(dir, nowMs, _settings.WheelLines) * altMultiplier;
                    if (_sidePanelTimelinePreview)
                        _sidePanelPreviewScroll = Math.Clamp(_sidePanelPreviewScroll + dir * lines, 0, Math.Max(0, _lastSidebarMaxScroll));
                    else
                        _sidePanelScroll = Math.Clamp(_sidePanelScroll + dir * lines, 0, Math.Max(0, _lastSidebarMaxScroll));
                    return;
                }
                if (_approvals.Count == 0 && _rightPanelOpen && _lastRightSidebarWidth > 0 &&
                    _lastFrame?.Mouse is { RightSidebarStart: >= 0 } rm &&
                    mouse.Column >= rm.RightSidebarStart && mouse.Column < rm.RightSidebarStart + rm.RightSidebarWidth)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var lines = _rightSidebarWheel.Lines(dir, nowMs, _settings.WheelLines) * altMultiplier;
                    if (_rightPanelTimelinePreview)
                        _rightPanelPreviewScroll = Math.Clamp(_rightPanelPreviewScroll + dir * lines, 0, Math.Max(0, _lastRightSidebarMaxScroll));
                    else
                        _rightPanelScroll = Math.Clamp(_rightPanelScroll + dir * lines, 0, Math.Max(0, _lastRightSidebarMaxScroll));
                    return;
                }
                var paneStep = (_settings.WheelLines > 0
                    ? _settings.WheelLines
                    : Math.Max(2, TranscriptWheel.DefaultBaseLines())) * altMultiplier;
                if (_approvals.Count == 0 && _dialog is { } wheelDialog &&
                    _lastFrame?.Mouse is { DialogTop: >= 0, DialogMaxScroll: > 0 } dm &&
                    mouse.Row >= dm.DialogTop && mouse.Row <= dm.DialogBottom)
                {
                    var chatCol = mouse.Column - dm.ChatOffsetX;
                    if (chatCol >= 0 && (dm.ChatWidth <= 0 || chatCol < dm.ChatWidth))
                    {
                        var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                        wheelDialog.SetManualScroll(Math.Clamp(wheelDialog.Scroll + dir * paneStep, 0, dm.DialogMaxScroll));
                        return;
                    }
                }
                if (_approvals.Count == 0 && _picker is not null)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    if (_pickerAction == "help")
                    {
                        var maxHelp = Math.Max(0, _lastFrame?.Mouse?.PickerDetailMaxScroll ?? 0);
                        _helpScroll = Math.Clamp(_helpScroll + dir * paneStep, 0, maxHelp);
                        return;
                    }
                    if (_lastFrame?.Mouse is { PickerTop: >= 0, PickerDetailMaxScroll: > 0 } pm &&
                        mouse.Row >= pm.PickerTop && mouse.Row <= (pm.PickerBottom >= pm.PickerTop ? pm.PickerBottom : pm.PickerTop + pm.PickerVisible + 1))
                    {
                        var chatCol = mouse.Column - pm.ChatOffsetX;
                        if (chatCol >= pm.PickerDetailStartCol && chatCol <= pm.PickerDetailEndCol)
                        {
                            _pickerDetailScroll = Math.Clamp(_pickerDetailScroll + dir * paneStep, 0, pm.PickerDetailMaxScroll);
                            _pickerDetailAutoReveal = false;
                            return;
                        }
                    }
                    var arrow = mouse.Wheel == MouseWheel.Up ? ConsoleKey.UpArrow : ConsoleKey.DownArrow;
                    var prevSel = _picker.View.Selected;
                    _picker.Edit(new('\0', arrow, false, false, false), 1);
                    if (_picker.View.Selected != prevSel)
                    {
                        _pickerDetailScroll = 0;
                        _pickerDetailAutoReveal = false;
                    }
                    return;
                }
                if (_approvals.Count == 0 && _completion is not null &&
                    _lastFrame?.Mouse is { PickerTop: >= 0 } cm &&
                    mouse.Row >= cm.PickerTop && mouse.Row <= (cm.PickerBottom >= cm.PickerTop ? cm.PickerBottom : cm.PickerTop + cm.PickerVisible + 1))
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    var chatCol = mouse.Column - cm.ChatOffsetX;
                    if (cm.PickerDetailMaxScroll > 0 && chatCol >= cm.PickerDetailStartCol && chatCol <= cm.PickerDetailEndCol)
                    {
                        _completion.ScrollDetail(dir * paneStep, cm.PickerDetailMaxScroll);
                        return;
                    }
                    _completion.Move(dir);
                    return;
                }
                if (_approvals.Count == 0 && _composerMarkdownPreview &&
                    _lastFrame?.Mouse is { ComposerTop: >= 0, ComposerPreviewMaxScroll: > 0 } prevRegions &&
                    mouse.Row >= prevRegions.ComposerTop && mouse.Row < prevRegions.ComposerTop + prevRegions.ComposerRows)
                {
                    var dir = mouse.Wheel == MouseWheel.Up ? -1 : 1;
                    _composerPreviewScroll = Math.Clamp(_composerPreviewScroll + dir * paneStep, 0, prevRegions.ComposerPreviewMaxScroll);
                    return;
                }
                if (VisibleLabmem is not null)
                {
                    LabmemMouse(mouse, hit);
                    return;
                }
                var direction = mouse.Wheel == MouseWheel.Up ? 1 : -1;
                var step = _transcriptWheel.Lines(direction, nowMs, _settings.WheelLines) * altMultiplier;
                _scroll = Math.Clamp(_scroll + direction * step, 0, Math.Max(0, maxScroll));
                if (_scroll == 0) _unseenLines = 0;
                MarkUserScrollChanged();
            }
            return;
        }
        if (mouse.LeftClick)
        {
            ResetWheelGestures();
            _dragAutoScroll.Reset();
            _draggingDialogSlider = null;
            _draggingDialogScrollbar = false;
            _draggingPickerSlider = null;
            _draggingPickerScrollbar = false;
            _draggingTranscriptScrollbar = false;
            _draggingComposerResize = false;
            _draggingDivider = 0;
            _draggingLabmemCanvas = false;
            _labmemCanvasDragged = false;
            _draggingRichViewport = false;
            _pendingTranscriptPress = null;
            _selectingComposer = false;
        }

        // Handle active dragging: sliders, scrollbars, sidebar dividers, composer resize, and transcript selection.
        if (mouse.IsLeftDrag)
        {
            var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
            var chatCol = mouse.Column - chatOffsetX;
            if (_draggingDialogSlider is { } dlgSlider && _dialog is not null)
            {
                _dialog.DragSlider(dlgSlider, chatCol);
                return;
            }
            if (_draggingDialogScrollbar)
            {
                HandleDialogScrollbarClickOrDrag(mouse.Row);
                return;
            }
            if (_draggingPickerSlider is { } pickerSlider && _picker is not null)
            {
                HandlePickerSliderDrag(pickerSlider, chatCol);
                return;
            }
            if (_draggingPickerScrollbar)
            {
                ScrubPickerScrollbar(mouse.Row);
                return;
            }
            if (_draggingTranscriptScrollbar)
            {
                ScrubTranscriptScrollbar(mouse.Row, maxScroll);
                return;
            }
            if (_draggingComposerResize)
            {
                var delta = _composerResizeStartRow - mouse.Row;
                var nextRows = Math.Clamp(_composerResizeStartMaxRows + delta, 2, 16);
                if (nextRows != _settings.MaxDraftRows)
                {
                    _settings = _settings with { MaxDraftRows = nextRows };
                    _status = $"拖动调整输入框最大行数：{nextRows} 行";
                }
                return;
            }
            if (_draggingDivider != 0)
            {
                UpdateDraggedDivider(mouse.Column);
                return;
            }
            if (_pendingTranscriptPress is { } pending)
            {
                var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
                var topRow = _lastFrame?.Mouse?.TranscriptTopRow ?? 0;
                var bottomRow = _lastFrame?.Mouse?.TranscriptBottomRow ?? Math.Max(0, (_lastFrame?.Rows.Length ?? 24) - 1);
                var headRow = Math.Clamp(mouse.Row, topRow, Math.Max(topRow, bottomRow));
                var headCol = Math.Clamp(chatCol, 0, chatWidth);
                if (mouse.Row != pending.Row || headRow != pending.Row || headCol != pending.ChatCol)
                {
                    _pendingTranscriptPress = null;
                    BeginTranscriptSelection(pending.Row, pending.ChatCol, chatOffsetX, chatWidth, pending.Streak);
                    HandleTranscriptSelectionDrag(mouse.Row, chatCol, maxScroll, mouse.TimestampMs ?? _clock());
                }
                return;
            }
            if (_selectingTranscript && _transcriptSelection is not null)
            {
                HandleTranscriptSelectionDrag(mouse.Row, chatCol, maxScroll, mouse.TimestampMs ?? _clock());
                return;
            }
            if (_selectingComposer)
            {
                if (TryResolveComposerIndexAt(mouse.Row, mouse.Column, out var composerPos))
                    UpdateComposerSelectionDrag(composerPos);
                return;
            }
            if (_draggingRichViewport && VisibleRichViewport is not null)
            {
                RichViewportMouse(mouse, hit);
                return;
            }
            if (VisibleLabmem is not null)
            {
                LabmemMouse(mouse, hit);
                return;
            }
            return;
        }

        if (mouse.IsLeftRelease)
        {
            if (_draggingRichViewport)
            {
                _draggingRichViewport = false;
                return;
            }
            if (_draggingDialogSlider is not null || _draggingDialogScrollbar)
            {
                _draggingDialogSlider = null;
                _draggingDialogScrollbar = false;
                return;
            }
            if (_draggingPickerSlider is not null || _draggingPickerScrollbar)
            {
                _draggingPickerSlider = null;
                _draggingPickerScrollbar = false;
                return;
            }
            if (_draggingTranscriptScrollbar)
            {
                _draggingTranscriptScrollbar = false;
                return;
            }
            if (_draggingComposerResize)
            {
                _draggingComposerResize = false;
                var targetMax = _settings.MaxDraftRows;
                ApplySettings(_settings, null);
                _status = $"输入框最大行数：{targetMax} 行（已保存）";
                return;
            }
            if (_draggingDivider != 0)
            {
                FinishDividerDrag();
                return;
            }
            if (_pendingTranscriptPress is { } pendingRelease)
            {
                _pendingTranscriptPress = null;
                ActivateTranscriptPress(pendingRelease);
                return;
            }
            if (_selectingTranscript)
            {
                _selectingTranscript = false;
                _dragAutoScroll.Reset();
                if (_transcriptSelection is { } sel && !TranscriptSelectionHelper.IsEmpty(sel))
                {
                    if (_settings.CopyOnSelect)
                    {
                        CopyTranscriptSelection(sel);
                    }
                    else
                    {
                        var selectedText = TranscriptSelectionHelper.ExtractText(_lastFrame, sel);
                        var count = string.IsNullOrEmpty(selectedText) ? 0 : selectedText.EnumerateRunes().Count();
                        _status = count > 0
                            ? $"已选中 {count} 字符 · Ctrl+C / 右键复制 · Esc 取消"
                            : "就绪";
                    }
                }
                else
                {
                    _transcriptSelection = null;
                    _transcriptSelectionMode = SelectionGranularity.Character;
                }
                return;
            }
            if (_selectingComposer)
            {
                _selectingComposer = false;
                if (_settings.CopyOnSelect && _composer.HasSelection)
                    CopyComposerSelection();
                return;
            }
            if (VisibleLabmem is not null)
            {
                LabmemMouse(mouse, hit);
                return;
            }
            return;
        }

        // Right-click copies session ID (#xxx), active transcript/composer selection, or links.
        if (mouse.IsRightClick)
        {
            if (TryHandleSessionRightClickCopy(mouse))
                return;
            if (VisibleLabmem is not null)
            {
                LabmemMouse(mouse, hit);
                return;
            }
            if (_transcriptSelection is { } rightSel && !TranscriptSelectionHelper.IsEmpty(rightSel))
            {
                CopyTranscriptSelection(rightSel);
                _transcriptSelection = null;
                _selectingTranscript = false;
                return;
            }
            if (_composer.HasSelection)
            {
                CopyComposerSelection();
                return;
            }
            if (_lastFrame?.Mouse is { TranscriptLinks: { } rightLinks } rightRegions &&
                rightLinks.TryGetValue(mouse.Row, out var rightZones))
            {
                var chatCol = mouse.Column - rightRegions.ChatOffsetX;
                foreach (var zone in rightZones)
                {
                    if (chatCol >= zone.Start && chatCol < zone.End && !string.IsNullOrWhiteSpace(zone.Action))
                    {
                        var textToCopy = FuiFileLinks.FormatForCopy(zone.Action);
                        var copyRes = _clipboard.CopyText(textToCopy);
                        _osc52Copy?.Invoke(textToCopy);
                        var label = FuiFileLinks.IsLocalFileUri(zone.Action) ? "路径" : "链接";
                        _status = copyRes.Success || _osc52Copy is not null
                            ? $"已复制{label}：{TerminalText.Clip(textToCopy, 48)}"
                            : $"复制{label}失败：" + (copyRes.Error ?? "未知原因");
                        return;
                    }
                }
            }
            return;
        }

        if (mouse.Motion && !mouse.LeftClick && VisibleLabmem is not null)
        {
            LabmemMouse(mouse, hit);
            return;
        }

        // Middle-click opens full inspector directly from any tool row (including collapsed 1-line rows),
        // rich block, or local file link (inverting the default click action).
        if (mouse.IsMiddleClick && _approvals.Count == 0 && _dialog is null && _picker is null &&
            FullscreenRichViewport is null && VisibleLabmem is null)
        {
            if (hit.Kind == MouseHitKind.Tool && hit.Index >= 0 && hit.Index < _lines.Count &&
                _lines[hit.Index].Kind == "tool")
            {
                OpenToolInspector(hit.Index);
                return;
            }
            if (hit.Kind == MouseHitKind.ToolInspect && hit.Index >= 0 && hit.Index < _lines.Count &&
                _lines[hit.Index].Kind == "tool")
            {
                OpenToolInspector(hit.Index);
                return;
            }
            if (hit.Kind == MouseHitKind.RichBlockAction && !string.IsNullOrEmpty(hit.Action) &&
                _lastFrame?.Mouse?.RichBlockHits is { Length: > 0 } midRichHits &&
                hit.Index >= 0 && hit.Index < midRichHits.Length)
            {
                HandleRichBlockAction(hit.Action, midRichHits[hit.Index].Block);
                return;
            }
            if (hit.Kind == MouseHitKind.TranscriptLink && !string.IsNullOrWhiteSpace(hit.Action) &&
                FuiFileLinks.IsLocalFileUri(hit.Action))
            {
                if (string.Equals(_settings.FileLinkClick, "external", StringComparison.OrdinalIgnoreCase))
                    OpenFileInspector(hit.Action);
                else
                    _status = _openLink(hit.Action).Message;
                return;
            }
            return;
        }

        if (!mouse.LeftClick || mouse.Release || mouse.Motion || hit.Kind == MouseHitKind.None) return;

        // Track click streak for double-click word select & triple-click line select.
        var nowTicks = Stopwatch.GetTimestamp();
        if (_lastClickTicks != 0 &&
            Stopwatch.GetElapsedTime(_lastClickTicks, nowTicks).TotalMilliseconds <= MultiClickWindowMs &&
            mouse.Row == _lastClickRow && Math.Abs(mouse.Column - _lastClickCol) <= MultiClickColumnTolerance)
        {
            _clickStreak = Math.Min(3, _clickStreak + 1);
        }
        else
        {
            _clickStreak = 1;
        }
        _lastClickTicks = nowTicks;
        _lastClickRow = mouse.Row;
        _lastClickCol = mouse.Column;

        if (hit.Kind == MouseHitKind.HeaderAction && HandleTabBarAction(hit.Action))
            return;
        if (hit.Kind == MouseHitKind.DialogControl && _dialog?.Id == ExitDialogId &&
            _lastFrame?.Mouse?.DialogHits is { Length: > 0 } exitDlgHits &&
            hit.Index >= 0 && hit.Index < exitDlgHits.Length)
        {
            HandleDialogMouseClick(mouse, exitDlgHits[hit.Index]);
            return;
        }
        if (_approvals.FirstOrDefault() is { } approval)
        {
            // A click is not a keyboard shortcut. It may only use the exact
            // painted action hit and the same painted-approval gate as F2/F3.
            if (!hit.IsApproval || _approvalFocusChanged || _stopping ||
                _paintedApproval != approval.Id || _answeredApproval == approval.Id || _reply is not null)
                return;
            var allow = hit.Kind == MouseHitKind.ApprovalAllow;
            var forSession = hit.Kind == MouseHitKind.ApprovalSession;
            if (((allow || forSession) && !_canApprove) || (forSession && !approval.AllowSession)) return;
            _answeredApproval = approval.Id;
            _reply = forSession
                ? Invoke(() => _active.RespondForSessionAsync(approval.Id, token))
                : Invoke(() => _active.RespondAsync(approval.Id, allow, token));
            return;
        }

        if (hit.Kind == MouseHitKind.SidebarCloseLeft && _sidePanelOpen)
        {
            _transcriptSelection = null;
            CloseSidePanel(FuiSidePanelSide.Left);
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarCloseRight && _rightPanelOpen)
        {
            _transcriptSelection = null;
            CloseSidePanel(FuiSidePanelSide.Right);
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarDividerLeft && _sidePanelOpen)
        {
            _transcriptSelection = null;
            _draggingDivider = 1;
            _status = "拖动调整左侧栏宽度";
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarDividerRight && (_rightPanelOpen || DockedRichViewport is not null))
        {
            _transcriptSelection = null;
            _draggingDivider = 2;
            _status = DockedRichViewport is not null ? "拖动调整审阅窗宽度" : "拖动调整右侧栏宽度";
            return;
        }
        if (hit.Kind == MouseHitKind.TimelineToggle)
        {
            _transcriptSelection = null;
            TogglePanelTimeline(hit.Action == "timeline-r" ? FuiSidePanelSide.Right : FuiSidePanelSide.Left);
            return;
        }
        if (hit.Kind is MouseHitKind.TimelineTick or MouseHitKind.TimelinePreviewItem)
        {
            _transcriptSelection = null;
            var side = hit.Action == "r" ? FuiSidePanelSide.Right : FuiSidePanelSide.Left;
            HandleTimelineClick(side, hit.Index, hit.Extra, maxScroll);
            return;
        }
        if (hit.Kind is MouseHitKind.TimelinePagePrev or MouseHitKind.TimelinePageNext)
        {
            _transcriptSelection = null;
            var side = hit.Action == "r" ? FuiSidePanelSide.Right : FuiSidePanelSide.Left;
            ChangeTimelinePage(side, hit.Kind == MouseHitKind.TimelinePagePrev ? -1 : 1);
            return;
        }

        if (hit.Kind == MouseHitKind.SidebarTab && _sidePanelOpen)
        {
            _transcriptSelection = null;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            if (hit.Action == "prev") CycleSidePanel(-1, FuiSidePanelSide.Left);
            else if (hit.Action == "next") CycleSidePanel(1, FuiSidePanelSide.Left);
            else if (!string.IsNullOrWhiteSpace(hit.Action)) SelectSidePanelTab(hit.Action, FuiSidePanelSide.Left);
            return;
        }
        if (hit.Kind == MouseHitKind.SidebarBody && _sidePanelOpen)
        {
            _transcriptSelection = null;
            _sidePanelFocused = true;
            _rightPanelFocused = false;
            if (!string.IsNullOrWhiteSpace(hit.Action))
                ActivateSidebarBodyAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.RightSidebarTab && _rightPanelOpen)
        {
            _transcriptSelection = null;
            _rightPanelFocused = true;
            _sidePanelFocused = false;
            if (hit.Action == "prev") CycleSidePanel(-1, FuiSidePanelSide.Right);
            else if (hit.Action == "next") CycleSidePanel(1, FuiSidePanelSide.Right);
            else if (!string.IsNullOrWhiteSpace(hit.Action)) SelectSidePanelTab(hit.Action, FuiSidePanelSide.Right);
            return;
        }
        if (hit.Kind == MouseHitKind.RightSidebarBody && _rightPanelOpen)
        {
            _transcriptSelection = null;
            _rightPanelFocused = true;
            _sidePanelFocused = false;
            if (!string.IsNullOrWhiteSpace(hit.Action))
                ActivateSidebarBodyAction(hit.Action);
            return;
        }

        _sidePanelFocused = false;
        _rightPanelFocused = false;

        if (FullscreenRichViewport is not null)
        {
            RichViewportMouse(mouse, hit);
            return;
        }

        if (hit.Kind == MouseHitKind.RichViewportAction && DockedRichViewport is not null)
        {
            _richViewportFocused = true;
            RichViewportMouse(mouse, hit);
            return;
        }

        _richViewportFocused = false;

        if (hit.Kind == MouseHitKind.ToolInspect && hit.Index >= 0 && hit.Index < _lines.Count &&
            _lines[hit.Index].Kind == "tool")
        {
            OpenToolInspector(hit.Index);
            return;
        }

        if (hit.Kind == MouseHitKind.RichBlockAction && !string.IsNullOrEmpty(hit.Action) &&
            _lastFrame?.Mouse?.RichBlockHits is { Length: > 0 } richHits &&
            hit.Index >= 0 && hit.Index < richHits.Length)
        {
            HandleRichBlockAction(hit.Action, richHits[hit.Index].Block);
            return;
        }

        if (hit.Kind == MouseHitKind.LabmemAction && VisibleLabmem is not null)
        {
            _transcriptSelection = null;
            _selectingTranscript = false;
            LabmemMouse(mouse, hit);
            return;
        }

        if (hit.Kind == MouseHitKind.ChatArea)
        {
            if (VisibleLabmem is not null)
            {
                LabmemMouse(mouse, hit);
                return;
            }
            var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
            var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
            var chatCol = Math.Clamp(mouse.Column - chatOffsetX, 0, chatWidth);
            BeginTranscriptSelection(mouse.Row, chatCol, chatOffsetX, chatWidth, _clickStreak);
            return;
        }

        var priorTranscriptSelection = _transcriptSelection;
        _transcriptSelection = null;
        _selectingTranscript = false;

        if (hit.Kind == MouseHitKind.DialogControl && _dialog is not null &&
            _lastFrame?.Mouse?.DialogHits is { Length: > 0 } dlgHits &&
            hit.Index >= 0 && hit.Index < dlgHits.Length)
        {
            HandleDialogMouseClick(mouse, dlgHits[hit.Index]);
            return;
        }
        if (hit.Kind == MouseHitKind.DialogScrollbar && _dialog is not null)
        {
            _draggingDialogScrollbar = true;
            HandleDialogScrollbarClickOrDrag(mouse.Row);
            return;
        }
        if (hit.Kind == MouseHitKind.PickerControl && _picker is not null &&
            _lastFrame?.Mouse?.PickerControlHits is { Length: > 0 } ctrlHits &&
            hit.Index >= 0 && hit.Index < ctrlHits.Length)
        {
            var ctrlHit = ctrlHits[hit.Index];
            var chatCol = mouse.Column - (_lastFrame?.Mouse?.ChatOffsetX ?? 0);
            if (HandlePickerControlClick(ctrlHit, chatCol, out var startDrag, mouse.TimestampMs) && startDrag)
                _draggingPickerSlider = ctrlHit;
            return;
        }
        if (hit.Kind == MouseHitKind.PickerScrollbar && _picker is not null)
        {
            _draggingPickerScrollbar = true;
            ScrubPickerScrollbar(mouse.Row);
            return;
        }
        if (hit.Kind == MouseHitKind.TranscriptScrollbar)
        {
            _draggingTranscriptScrollbar = true;
            ScrubTranscriptScrollbar(mouse.Row, maxScroll);
            return;
        }
        if (hit.Kind == MouseHitKind.ComposerResizeHandle)
        {
            _draggingComposerResize = true;
            _composerResizeStartRow = mouse.Row;
            _composerResizeStartMaxRows = _settings.MaxDraftRows;
            _status = $"上下拖动调整输入框高度（当前 {_settings.MaxDraftRows} 行）";
            return;
        }
        if (hit.Kind == MouseHitKind.PickerOutside)
        {
            if (_picker is not null) ClosePicker();
            else if (_completion is not null) CloseCompletion();
            return;
        }
        if (hit.Kind == MouseHitKind.HeaderAction)
        {
            ActivateHeaderAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.ComposerHintAction)
        {
            ActivateComposerHintAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.DockAction)
        {
            ActivateDockAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.AttachmentHeader)
        {
            HandleAttachmentMouseAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.WelcomeAction)
        {
            ActivateWelcomeAction(hit.Action);
            return;
        }
        if (hit.Kind == MouseHitKind.PinnedPrompt)
        {
            _scroll = Math.Clamp(hit.Index, 0, Math.Max(0, maxScroll));
            if (_scroll == 0) _unseenLines = 0;
            MarkUserScrollChanged();
            return;
        }
        if (hit.Kind == MouseHitKind.JumpLatest)
        {
            JumpToLatest();
            return;
        }

        if (hit.Kind == MouseHitKind.PickerItem && _picker is not null)
        {
            if (_pickerAction == "help")
                return;
            if (hit.Index == _picker.View.Selected) AcceptPickerCurrent();
            else
            {
                SelectPicker(hit.Index);
                _pickerDetailScroll = 0;
                _pickerDetailAutoReveal = false;
                MaybePreviewSelectedSound();
            }
        }
        else if (hit.Kind == MouseHitKind.PickerItem && _completion is not null)
        {
            if (hit.Index == _completion.SelectedIndex) AcceptCompletion(executeSlash: false);
            else _completion.SelectIndex(hit.Index);
        }
        else if (hit.Kind == MouseHitKind.StatusAction)
            ActivateStatusAction(hit.Action, priorTranscriptSelection);
        else if (hit.Kind == MouseHitKind.Tool || hit.Kind == MouseHitKind.ThinkingBlock ||
                 (hit.Kind == MouseHitKind.TranscriptLink && !string.IsNullOrWhiteSpace(hit.Action)))
        {
            var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
            var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
            var chatCol = Math.Clamp(mouse.Column - chatOffsetX, 0, chatWidth);
            _pendingTranscriptPress = new(hit, mouse.Row, chatCol, mouse.Ctrl, _clickStreak, mouse.Alt);
        }
        else if (hit.Kind == MouseHitKind.Composer)
        {
            BeginComposerSelection(hit.Index, _clickStreak);
            CloseCompletion();
            Dirty = true;
        }
    }

    private void ScrubTranscriptScrollbar(int mouseRow, int maxScroll)
    {
        if (_lastFrame?.Mouse is not { TranscriptScrollbarTop: >= 0 } regions) return;
        var effectiveMax = Math.Max(maxScroll, regions.TranscriptMaxScroll);
        if (effectiveMax <= 0) return;
        var span = Math.Max(1, regions.TranscriptScrollbarBottom - regions.TranscriptScrollbarTop);
        var ratio = Math.Clamp((mouseRow - regions.TranscriptScrollbarTop) / (double)span, 0.0, 1.0);
        // Top of scrollbar == maxScroll (oldest); bottom == 0 (latest).
        _scroll = (int)Math.Round((1.0 - ratio) * effectiveMax);
        if (_scroll == 0) _unseenLines = 0;
        MarkUserScrollChanged();
        Dirty = true;
    }

    private void ScrubPickerScrollbar(int mouseRow)
    {
        if (_picker is null || _lastFrame?.Mouse is not { PickerScrollbarTop: >= 0, PickerTotalItems: > 1 } regions) return;
        var span = Math.Max(1, regions.PickerScrollbarBottom - regions.PickerScrollbarTop);
        var ratio = Math.Clamp((mouseRow - regions.PickerScrollbarTop) / (double)span, 0.0, 1.0);
        var targetIndex = (int)Math.Round(ratio * (regions.PickerTotalItems - 1));
        _picker.SelectIndex(targetIndex);
        Dirty = true;
    }
}
