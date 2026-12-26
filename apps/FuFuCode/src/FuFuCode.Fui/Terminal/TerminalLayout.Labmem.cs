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
    private TerminalFrame ArrangeLabmemWorkspace(TuiView view, LabmemView labmem, int width, int height)
    {
        var totalColumns = width - 1;
        FuiSidePanelCatalog.ComputeWidths(totalColumns, view.SidePanel, view.RightPanel,
            out var sidebarWidth, out var rightSidebarWidth);
        var chatOffsetX = sidebarWidth > 0 ? sidebarWidth + FuiSidePanelCatalog.DividerColumns : 0;
        var rightTotalWidth = rightSidebarWidth > 0 ? rightSidebarWidth + FuiSidePanelCatalog.DividerColumns : 0;
        var columns = Math.Max(0, totalColumns - chatOffsetX - rightTotalWidth);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        var showHeader = height >= 4 && columns >= 12;
        var showTabBar = showHeader && view.Tabs is { Count: > 1 } && height >= 6 && columns >= 12;
        var headerRowIndex = -1;
        MouseZone[]? headerZones = null;
        var tabBarRowIndex = -1;
        MouseZone[]? tabBarZones = null;
        var row = 0;
        if (showHeader)
        {
            headerRowIndex = row;
            rows[row++] = HeaderRow(view, columns, out headerZones);
            if (showTabBar && view.Tabs is { Count: > 1 } tabs)
            {
                tabBarRowIndex = row;
                rows[row++] = TabBarRow(tabs, columns, out tabBarZones);
            }
        }
        var headerRows = row;

        // Inline edit (N summon / S send / T steer) docks cleanly at the bottom of the Labmem viewport.
        var inlineEditActive = !string.IsNullOrWhiteSpace(view.InlineEditHint);
        var overlay = inlineEditActive ? null : view.Overlay;
        var composerShape = ComposerShape(view.ComposerShape);
        var prompt = ComposerPrompt(columns, view.EditorMode, composerShape);
        var promptWidth = TerminalText.Width(prompt);
        var boxedComposer = composerShape == "box" && columns >= 8 && prompt.Length > 0 && prompt[0] == '│';
        var draftWidth = Math.Max(1, columns - promptWidth - (boxedComposer ? 2 : 0));

        var cursor = 0;
        int[] draftOffsetMap = [0];
        var draft = inlineEditActive ? TerminalText.CleanMapped(view.Draft, view.Cursor, out cursor, out draftOffsetMap) : "";
        var draftLines = new List<TerminalText.Slice>();
        if (inlineEditActive) TerminalText.Wrap(draft, draftWidth, 0, draftLines);
        var caretLine = inlineEditActive ? draftLines.FindLastIndex(line => line.Start <= cursor) : 0;
        var caretStart = inlineEditActive && caretLine >= 0 ? draftLines[caretLine].Start : 0;
        var caretCell = inlineEditActive ? Math.Min(draftWidth, TerminalText.Width(draft.AsSpan(caretStart, cursor - caretStart))) : 0;

        var inlineTopRuleRows = inlineEditActive && height - headerRows >= 4 ? 1 : 0;
        var inlineBottomRows = inlineEditActive && boxedComposer && height - headerRows >= 5 ? 1 : 0;
        var draftRows = inlineEditActive
            ? Math.Min(draftLines.Count, Math.Clamp(height - headerRows - inlineTopRuleRows - inlineBottomRows - 1, 1, 3))
            : 0;
        var inlineTotalRows = inlineTopRuleRows + draftRows + inlineBottomRows;

        var panelRoom = Math.Max(0, height - headerRows - inlineTotalRows - 1);
        var panelRows = overlay is not null && panelRoom >= 4
            ? Math.Min(PickerPanel.DesiredRows(overlay), Math.Min(Math.Max(6, height / 2), panelRoom))
            : 0;

        var labmemTop = headerRows;
        var labmemHeight = Math.Max(1, height - headerRows - inlineTotalRows - panelRows);
        var labmemRows = labmem.RenderRegion(columns, labmemHeight, labmemTop, chatOffsetX, view.Session, out var labmemHits);
        for (var i = 0; i < labmemRows.Length && labmemTop + i < rows.Length; i++)
            rows[labmemTop + i] = labmemRows[i];
        row = Math.Min(rows.Length, labmemTop + labmemHeight);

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

        if (overlay is not null && panelRows > 0 && row + panelRows <= rows.Length)
        {
            pickerTop = row;
            pickerBottom = row + panelRows - 1;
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
            (pickerStart, pickerVisible) = PickerWindow(overlay, panelRows, columns);
            pickerColumns = PickerHitColumns(overlay, panelRows, columns);
            row += panelRows;
        }

        var cursorRow = -1;
        var cursorColumn = 0;
        var composerTop = -1;
        string[]? composerLines = null;
        int[]? composerStarts = null;
        var composerBottomRow = -1;
        MouseZone[]? composerBottomZones = null;
        var composerScroll = 0;
        if (inlineEditActive && draftRows > 0 && row < rows.Length)
        {
            if (inlineTopRuleRows > 0 && row < rows.Length)
                rows[row++] = StatusRow(view, 0, columns, composerShape, view.InlineEditHint ?? "");

            var maxInlineScroll = Math.Max(0, draftLines.Count - draftRows);
            var start = Math.Clamp(view.ComposerScroll, 0, maxInlineScroll);
            if (caretLine < start) start = caretLine;
            else if (caretLine >= start + draftRows) start = caretLine - draftRows + 1;
            start = Math.Clamp(start, 0, maxInlineScroll);
            composerScroll = start;
            var anyPanelFocused = view.SidePanel is { Focused: true } || view.RightPanel is { Focused: true };
            cursorRow = anyPanelFocused ? -1 : row + caretLine - start;
            cursorColumn = Math.Min(width - 1, chatOffsetX + promptWidth + caretCell);
            composerTop = row;
            composerLines = new string[draftRows];
            composerStarts = new int[draftRows];
            var inverse = InverseMap(draftOffsetMap, view.Draft.Length);
            var continuationPrefix = promptWidth > 0 && prompt.Length > 0 && prompt[0] is '│' or '▌' or '▎'
                ? prompt[0] + new string(' ', Math.Max(0, promptWidth - 1))
                : new string(' ', promptWidth);
            var hintText = view.InlineEditHint ?? "";
            for (var i = 0; i < draftRows && row < rows.Length; i++)
            {
                var lineIndex = start + i;
                var line = draftLines[lineIndex];
                var prefix = lineIndex == 0 ? prompt : continuationPrefix;
                rows[row++] = composerShape != "box" && i == 0 && view.Draft.Length == 0
                    ? ComposerEmptyRow(prefix, hintText, columns)
                    : columns == 0
                        ? new("", Ink.Composer)
                        : ComposerRow(prefix, line, lineIndex, draft, draftLines, -1, -1,
                            view.ComposerAtoms, boxedComposer ? columns : 0);
                var lineEndClean = line.Start + line.Text.Length;
                var rawStart = inverse[Math.Clamp(line.Start, 0, inverse.Length - 1)];
                var rawEnd = inverse[Math.Clamp(lineEndClean, 0, inverse.Length - 1)];
                composerStarts[i] = rawStart;
                composerLines[i] = rawStart <= rawEnd ? view.Draft[rawStart..rawEnd] : "";
            }
            if (inlineBottomRows > 0 && row < rows.Length)
            {
                composerBottomRow = row;
                var bottomRow = ComposerBottomRow(columns, ComposerHint(view, null));
                rows[row++] = bottomRow;
                composerBottomZones = ComposerBottomZones(bottomRow.Text, true);
            }
        }

        // Compose Left and Right Sidebars identically to Chat workspace.
        MouseZone[]? sidebarTabZones = null;
        var sidebarMaxScroll = 0;
        var sidebarTabRow = -1;
        MouseZone? leftCloseZone = null;
        IReadOnlyDictionary<int, string>? leftSidebarBodyActions = null;
        IReadOnlyDictionary<int, MouseZone[]>? leftSidebarBodyZones = null;
        MouseZone[]? rightSidebarTabZones = null;
        var rightSidebarMaxScroll = 0;
        MouseZone? rightCloseZone = null;
        IReadOnlyDictionary<int, string>? rightSidebarBodyActions = null;
        IReadOnlyDictionary<int, MouseZone[]>? rightSidebarBodyZones = null;

        var leftDividerCol = sidebarWidth > 0 ? sidebarWidth : -1;
        var rightDividerCol = rightSidebarWidth > 0 ? chatOffsetX + columns + (FuiSidePanelCatalog.DividerColumns - 1) : -1;
        var rightSidebarStart = rightSidebarWidth > 0 ? rightDividerCol + 1 : -1;
        PaneColumnsSnapshot? panes = null;

        if (sidebarWidth > 0 || rightSidebarWidth > 0)
        {
            ScreenRow[]? leftRows = null;
            ScreenRow[]? rightRows = null;
            if (sidebarWidth > 0 && view.SidePanel is { } leftPanel)
            {
                var painted = FuiSidePanelCatalog.PaintDetailed(
                    leftPanel with { Side = FuiSidePanelSide.Left, TimelineTicks = null },
                    sidebarWidth, height);
                leftRows = painted.Rows;
                sidebarTabZones = painted.TabZones;
                sidebarMaxScroll = painted.MaxScroll;
                leftCloseZone = painted.CloseZone;
                leftSidebarBodyActions = painted.BodyRowActions;
                leftSidebarBodyZones = painted.BodyRowZones;
                sidebarTabRow = 0;
            }
            if (rightSidebarWidth > 0 && view.RightPanel is { } rightPanel)
            {
                var painted = FuiSidePanelCatalog.PaintDetailed(
                    rightPanel with { Side = FuiSidePanelSide.Right, TimelineTicks = null },
                    rightSidebarWidth, height);
                rightRows = painted.Rows;
                rightSidebarTabZones = painted.TabZones;
                rightSidebarMaxScroll = painted.MaxScroll;
                rightCloseZone = painted.CloseZone;
                rightSidebarBodyActions = painted.BodyRowActions;
                rightSidebarBodyZones = painted.BodyRowZones;
                sidebarTabRow = 0;
            }
            var chatRows = rows;
            var leftFocused = view.SidePanel?.Focused == true;
            var leftDragging = view.DraggingDivider == 1;
            var rightFocused = view.RightPanel?.Focused == true;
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

        return new(width, rows, cursorRow, cursorColumn, labmemHeight, 0, pickerRows, false,
            new MouseRegions(
                PickerTop: pickerTop,
                PickerStart: pickerStart,
                PickerVisible: pickerVisible,
                PickerColumns: pickerColumns,
                ComposerTop: composerTop,
                ComposerRows: draftRows,
                ComposerPromptWidth: promptWidth,
                ComposerLines: composerLines,
                ComposerStarts: composerStarts,
                PickerLeftColumn: pickerLeftColumn,
                SidebarWidth: sidebarWidth,
                SidebarTabRow: sidebarTabRow,
                SidebarTabZones: sidebarTabZones,
                SidebarMaxScroll: sidebarMaxScroll,
                ChatOffsetX: chatOffsetX,
                LeftDividerColumn: leftDividerCol,
                RightDividerColumn: rightDividerCol,
                RightSidebarStart: rightSidebarStart,
                RightSidebarWidth: rightSidebarWidth,
                RightSidebarTabZones: rightSidebarTabZones,
                RightSidebarMaxScroll: rightSidebarMaxScroll,
                TranscriptTopRow: labmemTop,
                TranscriptBottomRow: labmemTop + labmemHeight - 1,
                ChatWidth: columns,
                LeftCloseZone: leftCloseZone,
                RightCloseZone: rightCloseZone,
                HeaderRow: headerRowIndex,
                HeaderZones: headerZones,
                ComposerBottomRow: composerBottomRow,
                ComposerBottomZones: composerBottomZones,
                PickerBottom: pickerBottom,
                LeftSidebarBodyActions: leftSidebarBodyActions,
                RightSidebarBodyActions: rightSidebarBodyActions,
                PickerControlHits: pickerControlHits,
                PickerScrollbarCol: pickerScrollbarCol,
                PickerScrollbarTop: pickerScrollbarTop,
                PickerScrollbarBottom: pickerScrollbarBottom,
                PickerTotalItems: pickerTotalItems,
                TabBarRow: tabBarRowIndex,
                TabBarZones: tabBarZones,
                PickerDetailMaxScroll: pickerDetailMaxScroll,
                PickerDetailStartCol: pickerDetailStartCol,
                PickerDetailEndCol: pickerDetailEndCol,
                PickerDetailScrollbarCol: pickerDetailScrollbarCol,
                PickerDetailScrollbarTop: pickerDetailScrollbarTop,
                PickerDetailScrollbarBottom: pickerDetailScrollbarBottom,
                LeftSidebarBodyZones: leftSidebarBodyZones,
                RightSidebarBodyZones: rightSidebarBodyZones,
                PickerDetailScroll: pickerDetailScroll,
                LabmemHits: labmemHits,
                ComposerDraftWidth: draftWidth,
                ComposerScroll: composerScroll),
            panes);
    }
}
