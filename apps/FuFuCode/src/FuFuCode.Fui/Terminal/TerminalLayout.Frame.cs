using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    internal TerminalFrame Arrange(TuiView view, int width, int height, ImageCells? cell = null)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (view.Labmem is { } labmem && view.Approval is null && view.Dialog is null)
            return ArrangeLabmemWorkspace(view, labmem, width, height);
        if (view.RichViewport is { Docked: false } richViewport && view.Approval is null && view.Dialog is null && view.Overlay is null)
            return ArrangeRichViewportWorkspace(view, richViewport, width, height, cell);
        var totalColumns = width - 1; // leave the terminal's wrap-pending cell unused, even on the bottom line
        var dockedInspector = view.RichViewport is { Docked: true } drv && view.Approval is null &&
            view.Dialog is null && view.Overlay is null && totalColumns >= FuiSidePanelCatalog.MinTotalColumns
            ? drv
            : null;
        var effectiveRightPanel = dockedInspector is not null
            ? new FuiSidePanelView("inspector", view.RichViewportFocused, false,
                Math.Clamp(view.RichViewportRatio, 0.24, 0.68), 0, [], [], "", FuiSidePanelSide.Right, TimelineExpanded: false)
            : view.RightPanel;
        FuiSidePanelCatalog.ComputeWidths(totalColumns, view.SidePanel, effectiveRightPanel,
            out var sidebarWidth, out var rightSidebarWidth);
        if (dockedInspector is not null && rightSidebarWidth <= 0)
            dockedInspector = null;
        var chatOffsetX = sidebarWidth > 0 ? sidebarWidth + FuiSidePanelCatalog.DividerColumns : 0;
        var rightTotalWidth = rightSidebarWidth > 0 ? rightSidebarWidth + FuiSidePanelCatalog.DividerColumns : 0;
        var columns = Math.Max(0, totalColumns - chatOffsetX - rightTotalWidth);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        var composerShape = ComposerShape(view.ComposerShape);
        var prompt = ComposerPrompt(columns, view.EditorMode, composerShape);
        var draft = TerminalText.CleanMapped(view.Draft, view.Cursor, out var cursor, out var draftOffsetMap);
        var selectionStart = -1;
        var selectionEnd = -1;
        if (view.SelectionStart >= 0 && view.SelectionEnd > view.SelectionStart)
        {
            selectionStart = CeilingGrapheme(draft,
                draftOffsetMap[Math.Clamp(view.SelectionStart, 0, view.Draft.Length)]);
            selectionEnd = CeilingGrapheme(draft,
                draftOffsetMap[Math.Clamp(view.SelectionEnd, 0, view.Draft.Length)]);
        }
        var promptWidth = TerminalText.Width(prompt);
        var boxedComposer = composerShape == "box" && columns >= 8 && prompt.Length > 0 && prompt[0] == '│';
        var draftWidth = Math.Max(1, columns - promptWidth - (boxedComposer ? 2 : 0));
        var draftLines = new List<TerminalText.Slice>();
        TerminalText.Wrap(draft, draftWidth, 0, draftLines);
        var caretLine = draftLines.FindLastIndex(line => line.Start <= cursor);
        var caretStart = draftLines[caretLine].Start;
        var caretCell = Math.Min(draftWidth, TerminalText.Width(draft.AsSpan(caretStart, cursor - caretStart)));

        var dialog = view.Approval is null || view.Dialog?.Id == TuiController.ExitDialogId ? view.Dialog : null;
        var overlay = view.Approval is null && dialog is null ? view.Overlay : null;
        var hasModal = overlay is not null || dialog is not null;
        var showHeader = height >= (!hasModal ? 4 : 6);
        var showTabBar = showHeader && view.Tabs is { Count: > 1 } && height >= (!hasModal ? 6 : 8) && columns >= 12;
        var headerRows = (showHeader ? 1 : 0) + (showTabBar ? 1 : 0);
        var statusRows = height >= (!hasModal ? 5 : 7) ? 1 : 0;
        var composerToolbarRows = height >= 8 && columns >= 8 ? 1 : 0;
        var composerBottomRows = composerShape == "box" && columns >= 8 && height >= 9 ? 1 : 0;
        var keepTranscript = height >= 3 ? 1 : 0;

        var request = view.Approval is null ? "" : TerminalText.Clean(view.Approval).Trim();
        var requestBreak = request.IndexOf('\n');
        var approvalTitle = requestBreak >= 0 ? request[..requestBreak] : request;
        var approvalDetail = requestBreak >= 0 ? request[(requestBreak + 1)..] : "";
        var approvalTitleFits = TerminalText.Width(approvalTitle) + 16 <= columns;
        var approvalContent = approvalTitleFits ? approvalDetail : request;
        var approval = new List<TerminalText.Slice>();
        var approvalWidth = Math.Max(1, columns - (columns >= 8 ? 3 : 2));
        if (approvalContent.Length != 0) TerminalText.Wrap(approvalContent, approvalWidth, 0, approval);
        var approvalRoom = Math.Max(1, height - headerRows - statusRows - composerBottomRows - composerToolbarRows -
            keepTranscript - 1);
        var approvalRows = view.Approval is null
            ? 0
            : Math.Min(2 + approval.Count, Math.Min(Math.Max(3, height / 3), approvalRoom));
        var allowKeys = ApprovalKeys(view.ApprovalAllowsSession);
        // Native confirms put the tool name on the first line and its arguments on the following lines.
        // The title and action sit in the card rules, so a short approval still paints one detail row.
        var visibleDetails = approvalRows >= 3 && approval.Take(approvalRows - 2)
            .Any(line => !string.IsNullOrWhiteSpace(line.Text));
        var canApprove = approvalRows >= 3 && columns >= TerminalText.Width(allowKeys) && visibleDetails &&
            (requestBreak < 0 || approvalTitleFits || approvalRows - 2 >= approval.Count);
        var composerHint = ComposerHint(view, overlay);

        var attachments = view.Attachments ?? [];
        var trayEntries = CollectTrayEntries(attachments, view.ComposerAtoms, view.Draft);
        var maxTrayRoom = Math.Max(0, height - headerRows - statusRows - approvalRows - composerBottomRows - composerToolbarRows - keepTranscript - 2);
        var attachmentTray = PlanAttachmentTray(trayEntries, columns, maxTrayRoom, boxedComposer);
        var attachmentTrayRows = attachmentTray.RowCount;

        var remaining = height - headerRows - statusRows - composerBottomRows - composerToolbarRows - approvalRows - attachmentTrayRows;
        var markdownOptions = view.MarkdownOptions ?? MarkdownRenderOptions.Default;
        var maxDraftRows = Math.Clamp(view.MaxDraftRows, 2, 16);
        var composerPreviewActive = view.ComposerMarkdownPreview && string.IsNullOrWhiteSpace(view.InlineEditHint);
        List<ScreenRow>? composerPreviewRows = null;
        var composerPreviewMaxScroll = 0;
        var composerPreviewScroll = 0;
        int draftRows;
        string[]? additionalRoots = view.AdditionalDirectories is { Count: > 0 } extraDirs
            ? extraDirs.Select(d => d.Path).ToArray()
            : null;
        if (composerPreviewActive)
        {
            composerPreviewRows = BuildComposerPreviewRows(draft, draftWidth, markdownOptions, view.MarkdownPreviewKey, view.Project, additionalRoots);
            var previewCap = Math.Clamp(Math.Max(maxDraftRows, 10), 2, Math.Max(2, height / 2));
            draftRows = Math.Min(composerPreviewRows.Count, Math.Min(previewCap, Math.Max(0, remaining - keepTranscript)));
            composerPreviewMaxScroll = Math.Max(0, composerPreviewRows.Count - draftRows);
            composerPreviewScroll = Math.Clamp(view.ComposerPreviewScroll, 0, composerPreviewMaxScroll);
            if (composerHint.Length == 0)
            {
                composerHint = composerPreviewMaxScroll > 0
                    ? $"MD 预览 {composerPreviewScroll + 1}-{composerPreviewScroll + draftRows}/{composerPreviewRows.Count} · {view.MarkdownPreviewKey} 返回编辑 · ↑↓ 滚动"
                    : $"MD 预览 · {view.MarkdownPreviewKey} 返回编辑";
            }
        }
        else
        {
            draftRows = Math.Min(draftLines.Count, Math.Min(Math.Clamp(height / 3, 1, maxDraftRows), Math.Max(0, remaining - keepTranscript)));
        }
        var panelRoom = Math.Max(0, remaining - draftRows - (height >= 4 ? 1 : 0));
        var panelLimit = dialog is not null
            ? Math.Min(Math.Max(6, (height * 3) / 4), panelRoom)
            : overlay is { Kind: FuiOverlayKind.Outline or FuiOverlayKind.Transcript or FuiOverlayKind.Copy
            or FuiOverlayKind.Context or FuiOverlayKind.Capabilities or FuiOverlayKind.Extensions
            or FuiOverlayKind.Mcp or FuiOverlayKind.Jobs or FuiOverlayKind.Help or FuiOverlayKind.Imports }
            ? panelRoom
            : overlay is { Kind: FuiOverlayKind.Slash }
            ? Math.Min(Math.Max(14, (height * 2) / 3), panelRoom)
            : Math.Min(Math.Max(1, height / 2), panelRoom);
        var panelRows = dialog is not null
            ? Math.Min(FuiDialogPanel.DesiredRows(dialog, columns), panelLimit)
            : overlay is null ? 0 : Math.Min(PickerPanel.DesiredRows(overlay), panelLimit);
        var dockRoom = !hasModal && view.Approval is null && remaining - draftRows - panelRows >= 6
            ? Math.Min(Math.Max(0, (remaining - draftRows - panelRows) / 2), Math.Max(0, remaining - draftRows - panelRows - 4))
            : 0;
        var dockRowsList = FuiComposerDocks.BuildRows(view, columns, dockRoom, hasModal, out var dockActions);
        var dockRows = dockRowsList.Count;
        var bodyRows = remaining - draftRows - panelRows - dockRows;

        // Cards need enough room for a header, content, and a closing rail. Narrow or tiny terminals
        // keep the same wrapped text with a compact role rail so a resize never makes rows disappear.
        var cardLayout = view.CompactCards && columns >= 24 && bodyRows >= 4;
        var themeKey = view.Theme ?? "auto";
        if (!string.Equals(_cachedPaletteTheme, themeKey, StringComparison.Ordinal))
        {
            _cachedPalette = TuiTheme.FromEnvironment(themeKey).Palette;
            _cachedPaletteTheme = themeKey;
        }
        var palette = _cachedPalette;
        var isDark = palette switch
        {
            TuiPalette.Light => false,
            TuiPalette.Dark => true,
            _ => cell is not null ? FormulaRaster.InferIsDark(cell) : true
        };
        var baseMath = view.MathOptions ?? FormulaRenderOptions.Default;
        var mathOptions = baseMath with
        {
            IsDark = isDark,
            ColorMode = palette == TuiPalette.Mono ? "mono" : baseMath.ColorMode
        };
        var total = UpdateTranscript(view.Lines, columns, view.ExpandTools, view.DetailedTools, view.ShowThinking, view.Busy, view.Approval,
            view.Project, cell, cardLayout, view.ResolveImage, view.ImageGeneration, view.ToolOverrides, markdownOptions, mathOptions, additionalRoots,
            view.TranscriptGeneration, view.RichTextModeKeys, view.RichModeVersion);

        var allowScrollChrome = overlay is null && view.Approval is null && bodyRows >= 6;
        var selectionCoversTop = view.TranscriptSelection is { } selTop &&
            (selTop.LockTopChrome ?? Math.Min(selTop.AnchorRow, selTop.HeadRow) <= headerRows);
        var selectionCoversBottom = view.TranscriptSelection is { } selBot &&
            (selBot.LockBottomChrome ?? Math.Max(selBot.AnchorRow, selBot.HeadRow) >= headerRows + bodyRows - 1);
        var tentativeMaxScroll = Math.Max(0, total - bodyRows);
        var tentativeScroll = Math.Clamp(view.Scroll, 0, tentativeMaxScroll);
        var showJumpLatest = allowScrollChrome && tentativeScroll > 0 && !selectionCoversBottom;
        MessageBlock? pinnedPrompt = null;
        if (allowScrollChrome && tentativeScroll > 0 && !selectionCoversTop)
        {
            var probeEnd = Math.Max(0, total - tentativeScroll);
            var probeFirst = Math.Max(0, probeEnd - bodyRows);
            for (var i = _blocks.Count - 1; i >= 0; i--)
            {
                var candidate = _blocks[i];
                if (IsTimelineUserPrompt(candidate) && candidate.First < probeFirst)
                {
                    pinnedPrompt = candidate;
                    break;
                }
            }
        }
        var pinnedPromptRows = pinnedPrompt is not null ? 1 : 0;
        var jumpLatestRows = showJumpLatest ? 1 : 0;
        var transcriptRows = Math.Max(1, bodyRows - pinnedPromptRows - jumpLatestRows);

        (_total, _bodyRows) = (total, transcriptRows);
        var maxScroll = Math.Max(0, total - transcriptRows);
        var scroll = Math.Clamp(view.Scroll, 0, maxScroll);
        var end = Math.Max(0, total - scroll);
        var first = Math.Max(0, end - transcriptRows);
        _transcriptTopRow = headerRows + pinnedPromptRows;
        _viewportFirst = first;

        var headerRowIndex = -1;
        MouseZone[]? headerZones = null;
        var tabBarRowIndex = -1;
        MouseZone[]? tabBarZones = null;
        if (showHeader)
        {
            headerRowIndex = 0;
            rows[0] = HeaderRow(view, columns, out headerZones);
        }
        if (showTabBar && view.Tabs is { Count: > 1 } tabs)
        {
            tabBarRowIndex = 1;
            rows[1] = TabBarRow(tabs, columns, out tabBarZones);
        }
        var row = headerRows;
        var pinnedPromptRow = -1;
        var pinnedPromptScroll = 0;
        if (pinnedPrompt is not null && row < rows.Length)
        {
            pinnedPromptRow = row;
            pinnedPromptScroll = Math.Clamp(total - transcriptRows - (pinnedPrompt.First + pinnedPrompt.ContentRowOffset), 0, maxScroll);
            rows[row++] = PinnedPromptBar(TimelinePromptPreview(pinnedPrompt), columns);
        }

        List<int>? toolRows = null;
        Dictionary<int, int>? toolRowBlocks = null;
        Dictionary<int, (int Start, int End, int BlockIndex)>? toolInspectZones = null;
        List<int>? thinkingRows = null;
        Dictionary<int, MouseZone[]>? transcriptLinks = null;
        Dictionary<int, MouseZone[]>? welcomeRowZones = null;
        List<RichBlockHit>? richBlockHits = null;
        if (view.ShowWelcome && view.Lines.Count == 0 && transcriptRows > 0)
        {
            var welcomeStart = row;
            var welcome = WelcomeRows(view, columns, transcriptRows, out var hintLocalRow, out var hintZones);
            for (var i = 0; i < welcome.Count && i < transcriptRows; i++) rows[row++] = welcome[i];
            if (hintLocalRow >= 0 && hintLocalRow < transcriptRows && hintZones is { Length: > 0 })
                welcomeRowZones = new Dictionary<int, MouseZone[]> { [welcomeStart + hintLocalRow] = hintZones };
        }
        else
        {
            // Only materialize visible rows; jump straight to first visible block via binary search.
            var startBlock = FindBlockForRow(first);
            for (var blockIdx = startBlock; blockIdx < _blocks.Count; blockIdx++)
            {
                var block = _blocks[blockIdx];
                if (block.First >= end) break;
                var from = Math.Max(0, first - block.First);
                var to = Math.Min(block.RowCount, end - block.First);
                if (to > from && block.Kind == "tool")
                {
                    toolRows ??= [];
                    toolRowBlocks ??= [];
                    for (var i = 0; i < to - from; i++)
                    {
                        var absRow = row + i;
                        var localRow = from + i;
                        toolRows.Add(absRow);
                        toolRowBlocks[absRow] = blockIdx;
                        if (localRow == block.ToolFooterRowIndex && block.ToolInspectStart >= 0 && block.ToolInspectEnd > block.ToolInspectStart)
                        {
                            toolInspectZones ??= [];
                            toolInspectZones[absRow] = (block.ToolInspectStart, block.ToolInspectEnd, blockIdx);
                        }
                    }
                }
                else if (to > from && block.Kind == "thinking")
                {
                    thinkingRows ??= [];
                    for (var i = 0; i < to - from; i++) thinkingRows.Add(row + i);
                }
                for (var i = from; i < to; i++)
                {
                    var painted = block.Visible(i, columns);
                    var paintedRowIndex = row;
                    if (painted.Rich is { } rm)
                    {
                        var prefix = rm.BandPrefix ?? "";
                        var suffix = rm.BandSuffix ?? "";
                        var prefixW = prefix.Length == 0 ? 0 : TerminalText.Width(prefix);
                        var suffixW = suffix.Length == 0 ? 0 : TerminalText.Width(suffix);
                        var innerW = rm.FramedInnerWidth > 0
                            ? rm.FramedInnerWidth
                            : Math.Max(1, columns - (columns >= 24 ? 1 : 0) - prefixW - suffixW);
                        var panX = view.RichPanX is not null && view.RichPanX.TryGetValue(rm.Block.Key, out var px) ? px : 0;
                        if (rm.IsActionHeader)
                        {
                            var canToggle = rm.Block.SupportsImageMode && rm.Block.SupportsTextMode;
                            var headerRow = rm.Block.BuildActionHeaderRow(innerW, panX, canToggle, out var rawZones);
                            var zones = prefixW == 0
                                ? rawZones
                                : rawZones.Select(z => new MouseZone(z.Start + prefixW, z.End + prefixW, z.Action)).ToArray();
                            if (prefixW > 0 || suffixW > 0 || rm.FramedInnerWidth > 0)
                            {
                                var pad = rm.FramedInnerWidth > 0
                                    ? Math.Max(0, rm.FramedInnerWidth - TerminalText.Width(headerRow.Text))
                                    : 0;
                                var combined = new List<StyledSpan>((headerRow.Spans?.Count ?? 1) + 3);
                                if (prefix.Length > 0) combined.Add(new(prefix, rm.BandPrefixInk));
                                if (headerRow.Spans is { Count: > 0 } hs) combined.AddRange(hs);
                                else if (headerRow.Text.Length > 0) combined.Add(new(headerRow.Text, headerRow.Ink));
                                if (pad > 0) combined.Add(new(new string(' ', pad), rm.BandPrefixInk));
                                if (suffix.Length > 0) combined.Add(new(suffix, rm.BandPrefixInk));
                                var fullText = prefix + headerRow.Text + (pad > 0 ? new string(' ', pad) : "") + suffix;
                                headerRow = new(fullText, headerRow.Ink, Spans: StyledSpanList.From(combined), Rich: rm);
                            }
                            else
                            {
                                headerRow = headerRow with { Rich = rm };
                            }
                            painted = headerRow;
                            richBlockHits ??= [];
                            richBlockHits.Add(new RichBlockHit(paintedRowIndex, paintedRowIndex, rm.Block, paintedRowIndex, zones));
                        }
                        else
                        {
                            if (rm.LineIndex >= 0 && rm.Block.AllowInlinePan && rm.Block.NaturalTextWidth > innerW)
                            {
                                painted = prefixW > 0 || suffixW > 0 || rm.FramedInnerWidth > 0
                                    ? FuiRichBlock.SliceTextRowWithFrame(painted, rm.Block, rm.LineIndex, panX,
                                        innerW, prefix, rm.BandPrefixInk, suffix, rm.FramedInnerWidth)
                                    : FuiRichBlock.SliceTextRow(painted, rm.Block, rm.LineIndex, panX, innerW);
                            }
                            richBlockHits ??= [];
                            if (richBlockHits.Count > 0 &&
                                string.Equals(richBlockHits[^1].Block.Key, rm.Block.Key, StringComparison.Ordinal) &&
                                richBlockHits[^1].RowEnd == paintedRowIndex - 1)
                            {
                                richBlockHits[^1] = richBlockHits[^1] with { RowEnd = paintedRowIndex };
                            }
                            else
                            {
                                richBlockHits.Add(new RichBlockHit(paintedRowIndex, paintedRowIndex, rm.Block));
                            }
                        }
                    }
                    rows[row++] = painted;
                    if (painted.Spans is { Count: > 0 } rowSpans)
                    {
                        List<MouseZone>? rowLinkList = null;
                        var spanCol = 0;
                        foreach (var sp in rowSpans)
                        {
                            var w = TerminalText.Width(sp.Text);
                            if (sp.Link is { Length: > 0 } link && w > 0)
                            {
                                rowLinkList ??= [];
                                rowLinkList.Add(new(spanCol, spanCol + w, link));
                            }
                            spanCol += w;
                        }
                        if (rowLinkList is not null)
                        {
                            transcriptLinks ??= [];
                            transcriptLinks[paintedRowIndex] = rowLinkList.ToArray();
                        }
                    }
                }
            }
        }

        row = headerRows + pinnedPromptRows + transcriptRows;
        var transcriptTopRow = headerRows + pinnedPromptRows;
        var transcriptBottomRow = Math.Max(transcriptTopRow, row - 1);
        var jumpLatestRow = -1;
        var jumpLatestStart = -1;
        var jumpLatestEnd = -1;
        if (showJumpLatest && row < rows.Length)
        {
            jumpLatestRow = row;
            rows[row++] = JumpLatestBar(view.UnseenLines, columns, out jumpLatestStart, out jumpLatestEnd);
        }

        // Apply mouse drag / double-click selection highlight cleanly in chat-local coordinates.
        var effectiveSelection = view.TranscriptSelection is { AnchorLogicalRow: { } aLog, HeadLogicalRow: { } hLog } logSel
            ? logSel with
            {
                AnchorRow = transcriptTopRow + (aLog - first),
                HeadRow = transcriptTopRow + (hLog - first),
            }
            : view.TranscriptSelection;
        TranscriptSelectionHelper.ApplyHighlight(rows, effectiveSelection,
            transcriptTopRow, transcriptBottomRow, columns);

        // Compute sleek 1-column draggable overlay scrollbar (painted by TerminalSurface without
        // mutating transcript row text, keeping copy-selection & DECSTBM hardware scroll 100% pure).
        var transcriptScrollbarCol = -1;
        var transcriptScrollbarTop = -1;
        var transcriptScrollbarBottom = -1;
        TranscriptScrollbarSnapshot? scrollbarSnapshot = null;
        if (maxScroll > 0 && transcriptRows >= 3 && columns >= 24)
        {
            transcriptScrollbarCol = columns - 1;
            transcriptScrollbarTop = transcriptTopRow;
            transcriptScrollbarBottom = transcriptBottomRow;
            var trackHeight = transcriptBottomRow - transcriptTopRow + 1;
            var thumbSize = Math.Clamp((int)Math.Round(trackHeight * (transcriptRows / (double)Math.Max(1, total))), 1, Math.Max(1, trackHeight - 1));
            var travel = Math.Max(0, trackHeight - thumbSize);
            var ratio = 1.0 - Math.Clamp(scroll / (double)maxScroll, 0.0, 1.0);
            var thumbStart = transcriptTopRow + (int)Math.Round(ratio * travel);
            var thumbEnd = Math.Min(transcriptBottomRow, thumbStart + thumbSize - 1);
            scrollbarSnapshot = new(chatOffsetX + transcriptScrollbarCol, transcriptTopRow, transcriptBottomRow,
                thumbStart, thumbEnd, view.DraggingDivider == 3);
        }

        row = headerRows + bodyRows;
        Dictionary<int, string>? dockRowActions = null;
        for (var i = 0; i < dockRows && row < rows.Length; i++)
        {
            var dockRowIndex = row;
            rows[row++] = dockRowsList[i];
            if (i < dockActions.Count && dockActions[i] is { Length: > 0 } dockAct)
            {
                dockRowActions ??= [];
                dockRowActions[dockRowIndex] = dockAct;
            }
        }
        var statusRow = -1;
        MouseZone[] statusZones = [];
        if (statusRows > 0)
        {
            statusRow = row;
            var selectionHint = view.TranscriptSelection is { } activeSel && !TranscriptSelectionHelper.IsEmpty(activeSel)
                ? "📋 复制 · Esc 取消"
                : "";
            var leftHint = selectionHint.Length > 0
                ? selectionHint
                : composerShape == "box" && composerBottomRows == 0 ? composerHint : "";
            rows[row++] = StatusRow(view, scroll, columns, composerShape, leftHint);
            statusZones = StatusZones(rows[statusRow].Text);
        }
        var approvalRow = -1;
        var approvalAction = "";
        if (approvalRows > 0)
        {
            rows[row++] = ApprovalTopRow(approvalTitleFits ? approvalTitle : "", columns);
            if (approvalRows == 2)
                rows[row++] = ApprovalDividerRow(columns);
            else if (approvalRows >= 3)
            {
                for (var i = 0; i < approvalRows - 2; i++)
                    rows[row++] = ApprovalContentRow(approval[i].Text, columns);
                approvalRow = row;
                var actionRow = ApprovalActionRow(canApprove, view.ApprovalAllowsSession, columns);
                approvalAction = actionRow.Text;
                rows[row++] = actionRow;
            }
        }

        var pickerRows = 0;
        var pickerTop = -1;
        var pickerBottom = -1;
        var pickerStart = 0;
        var pickerVisible = 0;
        var pickerLeftColumn = 0;
        var pickerColumns = 0;
        PickerControlHit[]? pickerControlHits = null;
        var pickerScrollbarCol = -1;
        var pickerScrollbarTop = -1;
        var pickerScrollbarBottom = -1;
        var pickerTotalItems = 0;
        var pickerDetailMaxScroll = 0;
        var pickerDetailScroll = 0;
        var pickerDetailStartCol = -1;
        var pickerDetailEndCol = -1;
        var pickerDetailScrollbarCol = -1;
        var pickerDetailScrollbarTop = -1;
        var pickerDetailScrollbarBottom = -1;

        var dialogTop = -1;
        var dialogBottom = -1;
        FuiDialogHit[]? dialogHits = null;
        var dialogScrollbarCol = -1;
        var dialogScrollbarTop = -1;
        var dialogScrollbarBottom = -1;
        var dialogMaxScroll = 0;
        var dialogScroll = 0;
        var dialogCursorRow = -1;
        var dialogCursorCol = -1;

        if (dialog is not null && panelRows > 0)
        {
            dialogTop = row;
            dialogBottom = row + panelRows - 1;
            var painted = FuiDialogPanel.Paint(dialog, rows.AsSpan(row, panelRows), row, columns);
            dialogHits = painted.Hits;
            dialogScrollbarCol = painted.ScrollbarCol;
            dialogScrollbarTop = painted.ScrollbarTopRow;
            dialogScrollbarBottom = painted.ScrollbarBottomRow;
            dialogMaxScroll = painted.MaxScroll;
            dialogScroll = painted.Scroll;
            dialogCursorRow = painted.CursorRow;
            dialogCursorCol = painted.CursorCol;
            row += panelRows;
        }
        else if (overlay is not null)
        {
            pickerTop = row;
            pickerBottom = row + Math.Max(0, panelRows - 1);
            pickerTotalItems = overlay.Items.Count;
            var helpSettings = FuiSettings.Default with { EnterScheme = view.EnterScheme };
            var painted = PickerPanel.PaintDetailed(overlay, rows.AsSpan(row, panelRows), row, columns, helpSettings);
            pickerRows = painted.Visible;
            pickerControlHits = painted.ControlHits.Length > 0 ? painted.ControlHits : null;
            pickerScrollbarCol = painted.ScrollbarCol;
            pickerScrollbarTop = painted.ScrollbarTop;
            pickerScrollbarBottom = painted.ScrollbarBottom;
            pickerDetailMaxScroll = painted.DetailMaxScroll;
            pickerDetailScroll = painted.DetailScroll;
            pickerDetailStartCol = painted.DetailPaneStartCol;
            pickerDetailEndCol = painted.DetailPaneEndCol;
            pickerDetailScrollbarCol = painted.DetailScrollbarCol;
            pickerDetailScrollbarTop = painted.DetailScrollbarTop;
            pickerDetailScrollbarBottom = painted.DetailScrollbarBottom;
            if (overlay.Kind == FuiOverlayKind.Help)
            {
                (pickerStart, pickerVisible) = FuiHelpOverlay.Window(overlay, panelRows, columns);
                (pickerLeftColumn, pickerColumns) = FuiHelpOverlay.CommandHitRange(columns, Math.Max(0, panelRows - 3));
            }
            else
            {
                (pickerStart, pickerVisible) = PickerWindow(overlay, panelRows, columns);
                pickerColumns = PickerHitColumns(overlay, panelRows, columns);
            }
            row += panelRows;
        }

        var attachmentHeaderRow = -1;
        AttachmentCardHit[]? attachmentCards = null;
        if (attachmentTrayRows != 0)
        {
            var trayRowsBuilt = BuildAttachmentTray(trayEntries, attachmentTray, columns, cell, row, view.ComposerAtoms,
                view.Draft, boxedComposer, out attachmentCards);
            attachmentHeaderRow = row;
            foreach (var trayRow in trayRowsBuilt)
                rows[row++] = trayRow;
        }

        var maxComposerScroll = Math.Max(0, draftLines.Count - draftRows);
        var start = Math.Clamp(view.ComposerScroll, 0, maxComposerScroll);
        if (caretLine < start) start = caretLine;
        else if (caretLine >= start + draftRows) start = caretLine - draftRows + 1;
        start = Math.Clamp(start, 0, maxComposerScroll);
        var anyPanelFocused = view.SidePanel is { Focused: true } || view.RightPanel is { Focused: true };
        var cursorRow = dialog is not null
            ? dialogCursorRow
            : draftRows == 0 || anyPanelFocused || composerPreviewActive ? -1 : row + caretLine - start;
        var cursorColumn = dialog is not null && dialogCursorCol >= 0
            ? Math.Min(width - 1, chatOffsetX + dialogCursorCol)
            : Math.Min(width - 1, chatOffsetX + promptWidth + caretCell);
        var composerTop = draftRows == 0 ? -1 : row;
        string[]? composerLines = draftRows == 0 || composerPreviewActive ? null : new string[draftRows];
        int[]? composerStarts = draftRows == 0 || composerPreviewActive ? null : new int[draftRows];
        var inverse = InverseMap(draftOffsetMap, view.Draft.Length);
        var continuationPrefix = promptWidth > 0 && prompt.Length > 0 && prompt[0] is '│' or '▌' or '▎'
            ? prompt[0] + new string(' ', Math.Max(0, promptWidth - 1))
            : new string(' ', promptWidth);
        if (composerPreviewActive && composerPreviewRows is not null)
        {
            for (var i = 0; i < draftRows; i++)
            {
                var previewRow = composerPreviewRows[composerPreviewScroll + i];
                rows[row++] = columns == 0
                    ? new("", Ink.Composer)
                    : ComposerPreviewRow(continuationPrefix, previewRow, columns, boxedComposer);
            }
        }
        else
        {
            for (var i = 0; i < draftRows; i++)
            {
                var lineIndex = start + i;
                var line = draftLines[lineIndex];
                var prefix = lineIndex == 0 ? prompt : continuationPrefix;
                rows[row++] = composerShape != "box" && i == 0 && view.Draft.Length == 0
                    ? ComposerEmptyRow(prefix, composerHint, columns)
                    : columns == 0
                        ? new("", Ink.Composer)
                        : ComposerRow(prefix, line, lineIndex, draft, draftLines, selectionStart, selectionEnd,
                            view.ComposerAtoms, boxedComposer ? columns : 0);
                if (composerLines is not null && composerStarts is not null)
                {
                    var lineEndClean = line.Start + line.Text.Length;
                    var rawStart = inverse[Math.Clamp(line.Start, 0, inverse.Length - 1)];
                    var rawEnd = inverse[Math.Clamp(lineEndClean, 0, inverse.Length - 1)];
                    composerStarts[i] = rawStart;
                    composerLines[i] = rawStart <= rawEnd ? view.Draft[rawStart..rawEnd] : "";
                }
            }
        }
        var composerBottomRow = -1;
        MouseZone[]? composerBottomZones = null;
        if (composerBottomRows != 0 && row < rows.Length)
        {
            composerBottomRow = row;
            var bottomRow = ComposerBottomRow(columns, composerHint);
            rows[row++] = bottomRow;
            composerBottomZones = ComposerBottomZones(bottomRow.Text, !string.IsNullOrWhiteSpace(view.InlineEditHint));
        }
        var composerToolbarRow = -1;
        MouseZone[]? composerToolbarZones = null;
        if (composerToolbarRows != 0 && row < rows.Length)
        {
            composerToolbarRow = row;
            var rawSegments = view.StatusSegments is { Count: > 0 } ? string.Join(" · ", view.StatusSegments) : "";
            rows[row++] = ComposerToolbarRow(view, rawSegments, columns, out composerToolbarZones);
        }

        MouseZone[]? sidebarTabZones = null;
        var sidebarMaxScroll = 0;
        var sidebarTabRow = -1;
        MouseZone? leftTimelineToggle = null;
        MouseZone? leftCloseZone = null;
        var leftTimelineStartCol = -1;
        var leftTimelineEndCol = -1;
        IReadOnlyDictionary<int, TimelineRowTarget>? leftTimelineTicks = null;
        var leftTimelinePreviewOpen = false;
        var leftTimelinePage = 0;
        var leftTimelinePageCount = 1;
        MouseZone? leftTimelinePrevPage = null;
        MouseZone? leftTimelineNextPage = null;
        var leftTimelinePageButtonRow = -1;
        var leftTimelineStripPrevRow = -1;
        var leftTimelineStripNextRow = -1;
        IReadOnlyDictionary<int, string>? leftSidebarBodyActions = null;

        MouseZone[]? rightSidebarTabZones = null;
        var rightSidebarMaxScroll = 0;
        MouseZone? rightTimelineToggle = null;
        MouseZone? rightCloseZone = null;
        var rightTimelineStartCol = -1;
        var rightTimelineEndCol = -1;
        IReadOnlyDictionary<int, TimelineRowTarget>? rightTimelineTicks = null;
        var rightTimelinePreviewOpen = false;
        var rightTimelinePage = 0;
        var rightTimelinePageCount = 1;
        MouseZone? rightTimelinePrevPage = null;
        MouseZone? rightTimelineNextPage = null;
        var rightTimelinePageButtonRow = -1;
        var rightTimelineStripPrevRow = -1;
        var rightTimelineStripNextRow = -1;
        IReadOnlyDictionary<int, string>? rightSidebarBodyActions = null;
        IReadOnlyDictionary<int, MouseZone[]>? leftSidebarBodyZones = null;
        IReadOnlyDictionary<int, MouseZone[]>? rightSidebarBodyZones = null;

        var leftDividerCol = sidebarWidth > 0 ? sidebarWidth : -1;
        var rightDividerCol = rightSidebarWidth > 0 ? chatOffsetX + columns + (FuiSidePanelCatalog.DividerColumns - 1) : -1;
        var rightSidebarStart = rightSidebarWidth > 0 ? rightDividerCol + 1 : -1;
        var dockedRvBarRow = -1;
        MouseZone[]? dockedRvBarZones = null;
        var dockedRvTabRow = -1;
        MouseZone[]? dockedRvTabZones = null;
        var dockedRvTop = -1;
        var dockedRvBottom = -1;
        PaneColumnsSnapshot? panes = null;

        if (sidebarWidth > 0 || rightSidebarWidth > 0)
        {
            var ticks = BuildTimelineTicks(total, transcriptRows, first, end, maxScroll);
            ScreenRow[]? leftRows = null;
            ScreenRow[]? rightRows = null;
            if (sidebarWidth > 0 && view.SidePanel is { } leftPanel)
            {
                var painted = FuiSidePanelCatalog.PaintDetailed(
                    leftPanel with { Side = FuiSidePanelSide.Left, TimelineTicks = ticks },
                    sidebarWidth, height);
                leftRows = painted.Rows;
                sidebarTabZones = painted.TabZones;
                sidebarMaxScroll = painted.MaxScroll;
                leftTimelineToggle = painted.TimelineToggleZone;
                leftCloseZone = painted.CloseZone;
                leftTimelineStartCol = painted.TimelineStartCol;
                leftTimelineEndCol = painted.TimelineEndCol;
                leftTimelineTicks = painted.TimelineRowTargets;
                leftTimelinePreviewOpen = painted.TimelinePreviewOpen;
                leftTimelinePage = painted.TimelinePage;
                leftTimelinePageCount = painted.TimelinePageCount;
                leftTimelinePrevPage = painted.TimelinePrevPageZone;
                leftTimelineNextPage = painted.TimelineNextPageZone;
                leftTimelinePageButtonRow = painted.TimelinePageButtonRow;
                leftTimelineStripPrevRow = painted.TimelineStripPrevRow;
                leftTimelineStripNextRow = painted.TimelineStripNextRow;
                leftSidebarBodyActions = painted.BodyRowActions;
                leftSidebarBodyZones = painted.BodyRowZones;
                sidebarTabRow = 0;
            }
            if (rightSidebarWidth > 0 && dockedInspector is not null)
            {
                rightRows = dockedInspector.RenderRegion(rightSidebarWidth, height, isDark, cell,
                    out dockedRvBarRow, out dockedRvBarZones,
                    out dockedRvTabRow, out dockedRvTabZones,
                    out dockedRvTop, out dockedRvBottom);
            }
            else if (rightSidebarWidth > 0 && view.RightPanel is { } rightPanel)
            {
                var painted = FuiSidePanelCatalog.PaintDetailed(
                    rightPanel with { Side = FuiSidePanelSide.Right, TimelineTicks = ticks },
                    rightSidebarWidth, height);
                rightRows = painted.Rows;
                rightSidebarTabZones = painted.TabZones;
                rightSidebarMaxScroll = painted.MaxScroll;
                rightTimelineToggle = painted.TimelineToggleZone;
                rightCloseZone = painted.CloseZone;
                rightTimelineStartCol = painted.TimelineStartCol;
                rightTimelineEndCol = painted.TimelineEndCol;
                rightTimelineTicks = painted.TimelineRowTargets;
                rightTimelinePreviewOpen = painted.TimelinePreviewOpen;
                rightTimelinePage = painted.TimelinePage;
                rightTimelinePageCount = painted.TimelinePageCount;
                rightTimelinePrevPage = painted.TimelinePrevPageZone;
                rightTimelineNextPage = painted.TimelineNextPageZone;
                rightTimelinePageButtonRow = painted.TimelinePageButtonRow;
                rightTimelineStripPrevRow = painted.TimelineStripPrevRow;
                rightTimelineStripNextRow = painted.TimelineStripNextRow;
                rightSidebarBodyActions = painted.BodyRowActions;
                rightSidebarBodyZones = painted.BodyRowZones;
                sidebarTabRow = 0;
            }
            var chatRows = rows;
            var leftFocused = view.SidePanel?.Focused == true;
            var leftDragging = view.DraggingDivider == 1;
            var rightFocused = dockedInspector is not null ? view.RichViewportFocused : view.RightPanel?.Focused == true;
            var rightDragging = view.DraggingDivider == 2;
            panes = new PaneColumnsSnapshot(
                leftRows, sidebarWidth, leftFocused, leftDragging,
                chatRows, chatOffsetX, columns,
                rightRows, rightSidebarStart, rightSidebarWidth, rightFocused, rightDragging);
            rows = FuiSidePanelCatalog.ComposeSidebars(
                leftRows, sidebarWidth, leftFocused, leftDragging,
                chatRows,
                rightRows, rightSidebarWidth, rightFocused, rightDragging,
                totalColumns);
        }

        var (allowStart, allowEnd) = canApprove
            ? TextRange(approvalAction, view.ApprovalAllowsSession ? ApprovalOnceKey : "F2 允许") : (-1, -1);
        var (sessionStart, sessionEnd) = canApprove && view.ApprovalAllowsSession
            ? TextRange(approvalAction, ApprovalSessionKey) : (-1, -1);
        var (rejectStart, rejectEnd) = TextRange(approvalAction, "F3 拒绝");
        return new(width, rows, cursorRow, cursorColumn, transcriptRows, maxScroll, pickerRows, canApprove,
            new MouseRegions(pickerTop, pickerStart, pickerVisible, pickerColumns, approvalRow,
                allowStart, allowEnd, rejectStart, rejectEnd, composerTop, draftRows, promptWidth,
                composerLines, composerStarts, statusRow, statusZones, toolRows is null ? [] : toolRows.ToArray(),
                pinnedPromptRow, pinnedPromptScroll, jumpLatestRow, jumpLatestStart, jumpLatestEnd,
                pickerLeftColumn, sidebarWidth, sidebarTabRow, sidebarTabZones, sidebarMaxScroll, chatOffsetX,
                toolRowBlocks,
                leftDividerCol, rightDividerCol, rightSidebarStart, rightSidebarWidth,
                rightSidebarTabZones, rightSidebarMaxScroll,
                leftTimelineToggle, leftTimelineStartCol, leftTimelineEndCol, leftTimelineTicks,
                rightTimelineToggle, rightTimelineStartCol, rightTimelineEndCol, rightTimelineTicks,
                transcriptTopRow, transcriptBottomRow, columns, leftCloseZone, rightCloseZone,
                leftTimelinePreviewOpen, leftTimelinePage, leftTimelinePageCount,
                leftTimelinePrevPage, leftTimelineNextPage, leftTimelinePageButtonRow,
                leftTimelineStripPrevRow, leftTimelineStripNextRow,
                rightTimelinePreviewOpen, rightTimelinePage, rightTimelinePageCount,
                rightTimelinePrevPage, rightTimelineNextPage, rightTimelinePageButtonRow,
                rightTimelineStripPrevRow, rightTimelineStripNextRow,
                headerRowIndex, headerZones, composerBottomRow, composerBottomZones,
                dockRowActions, attachmentHeaderRow, welcomeRowZones,
                thinkingRows is null ? null : thinkingRows.ToArray(),
                transcriptLinks, pickerBottom, leftSidebarBodyActions, rightSidebarBodyActions,
                sessionStart, sessionEnd,
                dialogTop, dialogBottom, dialogHits, dialogScrollbarCol, dialogScrollbarTop, dialogScrollbarBottom, dialogMaxScroll,
                pickerControlHits, pickerScrollbarCol, pickerScrollbarTop, pickerScrollbarBottom, pickerTotalItems,
                transcriptScrollbarCol, transcriptScrollbarTop, transcriptScrollbarBottom, maxScroll,
                attachmentCards, composerToolbarRow, composerToolbarZones, tabBarRowIndex, tabBarZones,
                pickerDetailMaxScroll, pickerDetailStartCol, pickerDetailEndCol,
                pickerDetailScrollbarCol, pickerDetailScrollbarTop, pickerDetailScrollbarBottom,
                composerPreviewMaxScroll, leftSidebarBodyZones, rightSidebarBodyZones, pickerDetailScroll,
                ComposerDraftWidth: draftWidth,
                ComposerScroll: start,
                DialogScroll: dialogScroll,
                RichBlockHits: richBlockHits is null ? null : richBlockHits.ToArray(),
                RichViewportBarZones: dockedRvBarZones,
                RichViewportBarRow: dockedRvBarRow,
                RichViewportTop: dockedRvTop,
                RichViewportBottom: dockedRvBottom,
                TranscriptViewportFirst: first,
                TranscriptTotalRows: total,
                RichViewportDocked: dockedInspector is not null,
                RichViewportStartCol: dockedInspector is not null ? rightSidebarStart : -1,
                RichViewportWidth: dockedInspector is not null ? rightSidebarWidth : 0,
                RichViewportTabRow: dockedRvTabRow,
                RichViewportTabZones: dockedRvTabZones,
                ToolInspectZones: toolInspectZones),
            panes, scrollbarSnapshot, ReadLogicalRowText);
    }
}
