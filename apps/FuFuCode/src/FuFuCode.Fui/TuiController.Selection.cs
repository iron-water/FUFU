using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void BeginTranscriptSelection(int row, int chatCol, int chatOffsetX, int chatWidth, int streak)
    {
        _transcriptAnchorRow = row;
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
        _transcriptSelection = new(row, _transcriptAnchorStartCol, row, _transcriptAnchorEndCol);
        _selectingTranscript = true;
    }

    private void UpdateTranscriptSelectionDrag(int headRow, int headCol, int chatOffsetX, int chatWidth)
    {
        if (_transcriptSelectionMode == SelectionGranularity.Line)
        {
            _transcriptSelection = headRow >= _transcriptAnchorRow
                ? new(_transcriptAnchorRow, 0, headRow, chatWidth)
                : new(_transcriptAnchorRow, chatWidth, headRow, 0);
            return;
        }
        if (_transcriptSelectionMode == SelectionGranularity.Word &&
            _lastFrame is not null && headRow >= 0 && headRow < _lastFrame.Rows.Length)
        {
            var chatSlice = TranscriptSelectionHelper.SliceByDisplayColumns(
                _lastFrame.Rows[headRow].Text, chatOffsetX, chatOffsetX + chatWidth);
            var (hwStartRaw, hwEndRaw) = TranscriptSelectionHelper.WordBoundsAt(chatSlice, headCol);
            var hwStart = Math.Clamp(hwStartRaw, 0, chatWidth);
            var hwEnd = Math.Clamp(hwEndRaw, 0, chatWidth);
            if (headRow > _transcriptAnchorRow ||
                (headRow == _transcriptAnchorRow && hwEnd > _transcriptAnchorEndCol))
            {
                _transcriptSelection = new(_transcriptAnchorRow, _transcriptAnchorStartCol, headRow, hwEnd);
            }
            else if (headRow < _transcriptAnchorRow ||
                (headRow == _transcriptAnchorRow && hwStart < _transcriptAnchorStartCol))
            {
                _transcriptSelection = new(_transcriptAnchorRow, _transcriptAnchorEndCol, headRow, hwStart);
            }
            else
            {
                _transcriptSelection = new(_transcriptAnchorRow, _transcriptAnchorStartCol,
                    _transcriptAnchorRow, _transcriptAnchorEndCol);
            }
            return;
        }
        _transcriptSelection = new(_transcriptAnchorRow, _transcriptAnchorStartCol, headRow, headCol);
    }

    private void ActivateTranscriptPress(PendingTranscriptPress pending)
    {
        var hit = pending.Hit;
        if (hit.Kind == MouseHitKind.Tool)
        {
            if (_job is null)
            {
                if (hit.Index >= 0 && hit.Index < _lines.Count && _lines[hit.Index].Kind == "tool")
                    ToggleSingleToolCard(hit.Index, pending.Row);
                else
                    ToggleSetting("expand-tools", preserveScroll: true, anchorRow: pending.Row);
            }
        }
        else if (hit.Kind == MouseHitKind.ThinkingBlock)
        {
            if (_job is null)
                ToggleSetting("show-thinking", preserveScroll: true, anchorRow: pending.Row);
        }
        else if (hit.Kind == MouseHitKind.TranscriptLink && !string.IsNullOrWhiteSpace(hit.Action))
        {
            if (FuiFileLinks.IsLocalFileUri(hit.Action) || (pending.Ctrl && TuiHyperlinkPolicy.IsSafeUrl(hit.Action)))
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
