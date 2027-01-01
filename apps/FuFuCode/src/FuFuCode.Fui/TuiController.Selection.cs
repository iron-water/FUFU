using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private int CurrentTranscriptMaxScroll() =>
        Math.Max(_lastFrame?.MaxScroll ?? 0, _lastFrame?.Mouse?.TranscriptMaxScroll ?? 0);

    private bool CanTranscriptAutoScrollInDirection(int direction) => direction switch
    {
        < 0 => _scroll > 0,
        > 0 => _scroll < CurrentTranscriptMaxScroll(),
        _ => false
    };

    private bool TryGetTranscriptScrollGeometry(
        out int topRow,
        out int bottomRow,
        out int viewportFirst,
        out int totalRows,
        out int maxScroll)
    {
        if (_lastFrame?.Mouse is { TranscriptTopRow: >= 0, TranscriptBottomRow: >= 0 } regions &&
            regions.TranscriptTotalRows > 0)
        {
            topRow = regions.TranscriptTopRow;
            bottomRow = Math.Max(topRow, regions.TranscriptBottomRow);
            totalRows = regions.TranscriptTotalRows;
            maxScroll = Math.Max(_lastFrame.MaxScroll, regions.TranscriptMaxScroll);
            var clampedScroll = Math.Clamp(_scroll, 0, Math.Max(0, maxScroll));
            viewportFirst = Math.Max(0, maxScroll - clampedScroll);
            return true;
        }
        topRow = _lastFrame?.Mouse?.TranscriptTopRow ?? 0;
        bottomRow = Math.Max(topRow, _lastFrame?.Mouse?.TranscriptBottomRow ?? Math.Max(0, (_lastFrame?.Rows.Length ?? 24) - 1));
        viewportFirst = 0;
        totalRows = 0;
        maxScroll = CurrentTranscriptMaxScroll();
        return false;
    }

    private void BeginTranscriptSelection(int row, int chatCol, int chatOffsetX, int chatWidth, int streak)
    {
        _dragAutoScroll.Reset();
        _transcriptAnchorRow = row;
        var hasGeo = TryGetTranscriptScrollGeometry(out var topRow, out _, out var viewportFirst, out _, out _);
        _transcriptAnchorLogicalRow = hasGeo ? viewportFirst + (row - topRow) : null;
        if (_lastFrame?.Mouse is { } regions)
        {
            _transcriptSelectionLockTopChrome = regions.PinnedPromptRow < 0;
            _transcriptSelectionLockBottomChrome = regions.JumpLatestRow < 0;
        }
        else
        {
            _transcriptSelectionLockTopChrome = null;
            _transcriptSelectionLockBottomChrome = null;
        }

        if (streak >= 3)
        {
            _transcriptSelectionMode = SelectionGranularity.Line;
            _transcriptAnchorStartCol = 0;
            _transcriptAnchorEndCol = chatWidth;
        }
        else if (streak == 2 && _lastFrame is not null && row >= 0 && row < _lastFrame.Rows.Length)
        {
            var chatSlice = TranscriptSelectionHelper.SliceByDisplayColumns(
                _lastFrame.Rows[row].Text, chatOffsetX, chatOffsetX + chatWidth);
            var (wordStart, wordEnd) = TranscriptSelectionHelper.WordBoundsAt(chatSlice, chatCol);
            _transcriptSelectionMode = SelectionGranularity.Word;
            _transcriptAnchorStartCol = Math.Clamp(wordStart, 0, chatWidth);
            _transcriptAnchorEndCol = Math.Clamp(wordEnd, 0, chatWidth);
        }
        else
        {
            _transcriptSelectionMode = SelectionGranularity.Character;
            _transcriptAnchorStartCol = chatCol;
            _transcriptAnchorEndCol = chatCol;
        }
        _transcriptSelection = new(row, _transcriptAnchorStartCol, row, _transcriptAnchorEndCol,
            _transcriptAnchorLogicalRow, _transcriptAnchorLogicalRow,
            _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome);
        _selectingTranscript = true;
    }

    private void HandleTranscriptSelectionDrag(int rawMouseRow, int chatCol, int maxScrollHint, double nowMs)
    {
        var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
        var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
        var topRow = _lastFrame?.Mouse?.TranscriptTopRow ?? 0;
        var bottomRow = Math.Max(topRow, _lastFrame?.Mouse?.TranscriptBottomRow ?? Math.Max(0, (_lastFrame?.Rows.Length ?? 24) - 1));
        var frameHeight = Math.Max(bottomRow + 1, _lastFrame?.Rows.Length ?? (bottomRow + 1));

        var overshootDir = 0;
        var depth = 0;
        var margin = 1;
        if (rawMouseRow > bottomRow)
        {
            overshootDir = -1;
            depth = rawMouseRow - bottomRow;
            margin = Math.Max(1, (frameHeight - 1) - bottomRow);
        }
        else if (rawMouseRow < topRow)
        {
            overshootDir = 1;
            depth = topRow - rawMouseRow;
            margin = Math.Max(1, topRow);
        }

        if (overshootDir != 0)
        {
            _dragAutoScroll.UpdateOvershoot(overshootDir, depth, margin, nowMs);
            StepTranscriptDragAutoScroll(nowMs, maxScrollHint);
        }
        else
        {
            _dragAutoScroll.Reset();
        }

        var headRow = Math.Clamp(rawMouseRow, topRow, bottomRow);
        var headCol = overshootDir < 0 ? chatWidth : overshootDir > 0 ? 0 : Math.Clamp(chatCol, 0, chatWidth);
        UpdateTranscriptSelectionDrag(headRow, headCol, chatOffsetX, chatWidth, overshootDir);
    }

    private void TickTranscriptDragAutoScroll()
    {
        if (!_selectingTranscript || _transcriptSelection is null ||
            VisibleLabmem is not null || FullscreenRichViewport is not null)
        {
            _dragAutoScroll.Reset();
            return;
        }
        if (!_dragAutoScroll.IsActive) return;
        if (!StepTranscriptDragAutoScroll(_clock(), CurrentTranscriptMaxScroll())) return;

        var chatOffsetX = _lastFrame?.Mouse?.ChatOffsetX ?? 0;
        var chatWidth = _lastFrame?.Mouse?.ChatWidth ?? Math.Max(1, (_lastFrame?.Width ?? 80) - chatOffsetX);
        var topRow = _lastFrame?.Mouse?.TranscriptTopRow ?? 0;
        var bottomRow = Math.Max(topRow, _lastFrame?.Mouse?.TranscriptBottomRow ?? Math.Max(0, (_lastFrame?.Rows.Length ?? 24) - 1));
        var dir = _dragAutoScroll.Direction;
        var headRow = dir < 0 ? bottomRow : topRow;
        var headCol = dir < 0 ? chatWidth : 0;
        UpdateTranscriptSelectionDrag(headRow, headCol, chatOffsetX, chatWidth, dir);
    }

    private bool StepTranscriptDragAutoScroll(double nowMs, int maxScrollHint)
    {
        if (!_dragAutoScroll.IsActive) return false;
        var maxScroll = Math.Max(maxScrollHint, CurrentTranscriptMaxScroll());
        var dir = _dragAutoScroll.Direction;
        if ((dir < 0 && _scroll <= 0) || (dir > 0 && _scroll >= maxScroll))
        {
            _dragAutoScroll.SyncBoundary(nowMs);
            return false;
        }
        var lines = _dragAutoScroll.Step(nowMs);
        if (lines <= 0) return false;
        var nextScroll = Math.Clamp(_scroll + dir * lines, 0, Math.Max(0, maxScroll));
        if (nextScroll == _scroll)
        {
            _dragAutoScroll.SyncBoundary(nowMs);
            return false;
        }
        _scroll = nextScroll;
        if (_scroll == 0)
        {
            _unseenLines = 0;
            if (_selectingTranscript) _transcriptSelectionLockBottomChrome = true;
        }
        MarkUserScrollChanged();
        Dirty = true;
        return true;
    }

    private void SyncTranscriptSelectionScreenRows(TerminalFrame frame)
    {
        if (_transcriptSelection is { AnchorLogicalRow: { } aLog, HeadLogicalRow: { } hLog } logSel &&
            frame.Mouse is { TranscriptTopRow: >= 0, TranscriptTotalRows: > 0 } selRegions)
        {
            var nextAnchorRow = selRegions.TranscriptTopRow + (aLog - selRegions.TranscriptViewportFirst);
            var nextHeadRow = selRegions.TranscriptTopRow + (hLog - selRegions.TranscriptViewportFirst);
            if (nextAnchorRow != logSel.AnchorRow || nextHeadRow != logSel.HeadRow)
            {
                _transcriptSelection = logSel with { AnchorRow = nextAnchorRow, HeadRow = nextHeadRow };
                _transcriptAnchorRow = nextAnchorRow;
            }
        }
    }

    private void UpdateTranscriptSelectionDrag(int headRow, int headCol, int chatOffsetX, int chatWidth, int overshootDir = 0)
    {
        var hasGeo = TryGetTranscriptScrollGeometry(out var topRow, out _, out var viewportFirst, out _, out _);
        int? headLogical = hasGeo ? viewportFirst + (headRow - topRow) : null;
        var anchorScreenRow = hasGeo && _transcriptAnchorLogicalRow is { } aLog
            ? topRow + (aLog - viewportFirst)
            : _transcriptAnchorRow;
        var anchorCompare = _transcriptAnchorLogicalRow ?? _transcriptAnchorRow;
        var headCompare = headLogical ?? headRow;

        if (_transcriptSelectionMode == SelectionGranularity.Line)
        {
            _transcriptSelection = headCompare >= anchorCompare
                ? new(anchorScreenRow, 0, headRow, chatWidth,
                    _transcriptAnchorLogicalRow, headLogical,
                    _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome)
                : new(anchorScreenRow, chatWidth, headRow, 0,
                    _transcriptAnchorLogicalRow, headLogical,
                    _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome);
            return;
        }
        if (_transcriptSelectionMode == SelectionGranularity.Word &&
            (overshootDir != 0 || (_lastFrame is not null && headRow >= 0 && headRow < _lastFrame.Rows.Length)))
        {
            int hwStart;
            int hwEnd;
            if (overshootDir != 0)
            {
                hwStart = 0;
                hwEnd = chatWidth;
            }
            else
            {
                var chatSlice = TranscriptSelectionHelper.SliceByDisplayColumns(
                    _lastFrame!.Rows[headRow].Text, chatOffsetX, chatOffsetX + chatWidth);
                var (hwStartRaw, hwEndRaw) = TranscriptSelectionHelper.WordBoundsAt(chatSlice, headCol);
                hwStart = Math.Clamp(hwStartRaw, 0, chatWidth);
                hwEnd = Math.Clamp(hwEndRaw, 0, chatWidth);
            }
            if (headCompare > anchorCompare ||
                (headCompare == anchorCompare && hwEnd > _transcriptAnchorEndCol))
            {
                _transcriptSelection = new(anchorScreenRow, _transcriptAnchorStartCol, headRow, hwEnd,
                    _transcriptAnchorLogicalRow, headLogical,
                    _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome);
            }
            else if (headCompare < anchorCompare ||
                (headCompare == anchorCompare && hwStart < _transcriptAnchorStartCol))
            {
                _transcriptSelection = new(anchorScreenRow, _transcriptAnchorEndCol, headRow, hwStart,
                    _transcriptAnchorLogicalRow, headLogical,
                    _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome);
            }
            else
            {
                _transcriptSelection = new(anchorScreenRow, _transcriptAnchorStartCol,
                    anchorScreenRow, _transcriptAnchorEndCol,
                    _transcriptAnchorLogicalRow, _transcriptAnchorLogicalRow,
                    _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome);
            }
            return;
        }
        var effectiveHeadCol = overshootDir < 0 ? chatWidth : overshootDir > 0 ? 0 : headCol;
        _transcriptSelection = new(anchorScreenRow, _transcriptAnchorStartCol, headRow, effectiveHeadCol,
            _transcriptAnchorLogicalRow, headLogical,
            _transcriptSelectionLockTopChrome, _transcriptSelectionLockBottomChrome);
    }

    private void ActivateTranscriptPress(PendingTranscriptPress pending)
    {
        var hit = pending.Hit;
        if (hit.Kind == MouseHitKind.Tool)
        {
            if (_job is null)
            {
                if (hit.Index >= 0 && hit.Index < _lines.Count && _lines[hit.Index].Kind == "tool")
                {
                    if (pending.Alt)
                        OpenToolInspector(hit.Index);
                    else
                        ToggleSingleToolCard(hit.Index, pending.Row);
                }
                else
                {
                    ToggleSetting("expand-tools", preserveScroll: true, anchorRow: pending.Row);
                }
            }
        }
        else if (hit.Kind == MouseHitKind.ThinkingBlock)
        {
            if (_job is null)
                ToggleSetting("show-thinking", preserveScroll: true, anchorRow: pending.Row);
        }
        else if (hit.Kind == MouseHitKind.TranscriptLink && !string.IsNullOrWhiteSpace(hit.Action))
        {
            if (FuiFileLinks.IsLocalFileUri(hit.Action))
            {
                var preferExternal = string.Equals(_settings.FileLinkClick, "external", StringComparison.OrdinalIgnoreCase);
                var openExternal = pending.Ctrl || (preferExternal ? !pending.Alt : pending.Alt);
                if (openExternal)
                {
                    var opened = _openLink(hit.Action);
                    _status = opened.Message;
                }
                else
                {
                    OpenFileInspector(hit.Action);
                }
            }
            else if (pending.Ctrl && TuiHyperlinkPolicy.IsSafeUrl(hit.Action))
            {
                var opened = _openLink(hit.Action);
                _status = opened.Message;
            }
            else
            {
                var result = _clipboard.CopyText(hit.Action);
                _osc52Copy?.Invoke(hit.Action);
                _status = result.Success || _osc52Copy is not null
                    ? $"已复制链接：{TerminalText.Clip(hit.Action, 48)}"
                    : "复制链接失败：" + (result.Error ?? "未知原因");
            }
        }
    }

    private void BeginComposerSelection(int index, int streak)
    {
        var text = _composer.Text;
        if (streak >= 3)
        {
            var (start, end) = TranscriptSelectionHelper.LineBoundsAtIndex(text, index);
            _composerSelectionMode = SelectionGranularity.Line;
            _composerAnchorStart = start;
            _composerAnchorEnd = end;
            _composer.SetCursor(start);
            _composer.SetCursor(end, extend: true);
        }
        else if (streak == 2)
        {
            var (start, end) = TranscriptSelectionHelper.WordBoundsAtIndex(text, index);
            _composerSelectionMode = SelectionGranularity.Word;
            _composerAnchorStart = start;
            _composerAnchorEnd = end;
            _composer.SetCursor(start);
            _composer.SetCursor(end, extend: true);
        }
        else
        {
            _composerSelectionMode = SelectionGranularity.Character;
            _composerAnchorStart = index;
            _composerAnchorEnd = index;
            _composer.SetCursor(index);
        }
        _selectingComposer = true;
    }

    private void UpdateComposerSelectionDrag(int index)
    {
        var text = _composer.Text;
        if (_composerSelectionMode == SelectionGranularity.Line)
        {
            var (hlStart, hlEnd) = TranscriptSelectionHelper.LineBoundsAtIndex(text, index);
            if (hlEnd > _composerAnchorEnd)
            {
                _composer.SetCursor(_composerAnchorStart);
                _composer.SetCursor(hlEnd, extend: true);
            }
            else if (hlStart < _composerAnchorStart)
            {
                _composer.SetCursor(_composerAnchorEnd);
                _composer.SetCursor(hlStart, extend: true);
            }
            else
            {
                _composer.SetCursor(_composerAnchorStart);
                _composer.SetCursor(_composerAnchorEnd, extend: true);
            }
            return;
        }
        if (_composerSelectionMode == SelectionGranularity.Word)
        {
            var (hwStart, hwEnd) = TranscriptSelectionHelper.WordBoundsAtIndex(text, index);
            if (hwEnd > _composerAnchorEnd)
            {
                _composer.SetCursor(_composerAnchorStart);
                _composer.SetCursor(hwEnd, extend: true);
            }
            else if (hwStart < _composerAnchorStart)
            {
                _composer.SetCursor(_composerAnchorEnd);
                _composer.SetCursor(hwStart, extend: true);
            }
            else
            {
                _composer.SetCursor(_composerAnchorStart);
                _composer.SetCursor(_composerAnchorEnd, extend: true);
            }
            return;
        }
        _composer.SetCursor(_composerAnchorStart);
        _composer.SetCursor(index, extend: true);
    }

    private bool TryResolveComposerIndexAt(int row, int column, out int index)
    {
        index = 0;
        if (_lastFrame?.Mouse is not { ComposerTop: >= 0, ComposerRows: > 0, ComposerLines: { } lines, ComposerStarts: { } starts } regions)
            return false;
        var clampedRow = Math.Clamp(row, regions.ComposerTop, regions.ComposerTop + regions.ComposerRows - 1);
        var line = clampedRow - regions.ComposerTop;
        if (line < 0 || line >= lines.Length || line >= starts.Length) return false;
        var chatCol = column - regions.ChatOffsetX - regions.ComposerPromptWidth;
        var offset = chatCol <= 0 ? 0 : TerminalText.IndexAtColumn(lines[line], chatCol);
        index = Math.Clamp(starts[line] + offset, 0, _composer.Text.Length);
        return true;
    }
}
