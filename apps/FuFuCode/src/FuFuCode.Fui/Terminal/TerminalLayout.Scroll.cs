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
    internal int ScrollToLine(int transcriptIndex)
    {
        if (_blocks.Count == 0) return 0;
        var index = Math.Clamp(transcriptIndex, 0, _blocks.Count - 1);
        while (index < _blocks.Count - 1 && _blocks[index].RowCount == 0) index++;
        var target = _blocks[index].First + _blocks[index].ContentRowOffset;
        return Math.Clamp(_total - _bodyRows - target, 0, Math.Max(0, _total - _bodyRows));
    }

    private int FindBlockForRow(int targetRow)
    {
        int lo = 0, hi = _blocks.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_blocks[mid].First + _blocks[mid].RowCount <= targetRow) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    internal string? ReadLogicalRowText(int logicalRow)
    {
        if (logicalRow < 0 || logicalRow >= _total || _blocks.Count == 0 || _columns <= 0)
            return null;
        var idx = FindBlockForRow(logicalRow);
        if (idx < 0 || idx >= _blocks.Count) return null;
        var block = _blocks[idx];
        var local = logicalRow - block.First;
        if (local < 0 || local >= block.RowCount) return null;
        return block.Visible(local, _columns).Text;
    }

    internal TranscriptScrollAnchor? CaptureScrollAnchor(int? preferredScreenRow = null)
    {
        if (_blocks.Count == 0 || _bodyRows <= 0) return null;
        var viewportOffset = preferredScreenRow is { } screenRow &&
                             screenRow >= _transcriptTopRow &&
                             screenRow < _transcriptTopRow + _bodyRows
            ? screenRow - _transcriptTopRow
            : 0;
        var targetLine = Math.Clamp(_viewportFirst + viewportOffset, 0, Math.Max(0, _total - 1));
        var idx = FindBlockForRow(targetLine);
        if (idx < _blocks.Count)
        {
            var block = _blocks[idx];
            if (block.RowCount > 0 && targetLine >= block.First && targetLine < block.First + block.RowCount)
                return new(idx, targetLine - block.First, viewportOffset, _transcriptTopRow);
        }
        return null;
    }

    internal int ResolveScrollAnchor(TranscriptScrollAnchor anchor)
    {
        if (_blocks.Count == 0 || _bodyRows <= 0) return 0;
        var maxScroll = Math.Max(0, _total - _bodyRows);
        var idx = Math.Clamp(anchor.BlockIndex, 0, _blocks.Count - 1);
        while (idx > 0 && _blocks[idx].RowCount == 0) idx--;
        while (idx < _blocks.Count - 1 && _blocks[idx].RowCount == 0) idx++;
        var block = _blocks[idx];
        var clampedOffset = block.RowCount > 0 ? Math.Clamp(anchor.RowOffsetInBlock, 0, block.RowCount - 1) : 0;
        var desiredLine = block.First + clampedOffset;
        var targetViewportOffset = anchor.TranscriptTopRow >= 0
            ? anchor.ViewportRowOffset + (anchor.TranscriptTopRow - _transcriptTopRow)
            : anchor.ViewportRowOffset;
        var desiredFirst = Math.Max(0, desiredLine - Math.Clamp(targetViewportOffset, 0, Math.Max(0, _bodyRows - 1)));
        var desiredEnd = desiredFirst + _bodyRows;
        return Math.Clamp(_total - desiredEnd, 0, maxScroll);
    }

    internal TerminalFrame ArrangeAnchored(TuiView view, int width, int height,
        int? preserveAnchorRow, Action<int>? applyAnchoredScroll, ImageCells? cell = null)
    {
        TranscriptScrollAnchor? anchor = applyAnchoredScroll is not null
            ? CaptureScrollAnchor(preserveAnchorRow)
            : null;
        var frame = Arrange(view, width, height, cell);
        if (anchor is { } captured && applyAnchoredScroll is not null)
        {
            var appliedScroll = view.Scroll;
            for (var pass = 0; pass < 2; pass++)
            {
                var anchoredScroll = ResolveScrollAnchor(captured);
                if (anchoredScroll == appliedScroll) break;
                appliedScroll = anchoredScroll;
                applyAnchoredScroll(anchoredScroll);
                frame = Arrange(view with { Scroll = anchoredScroll }, width, height, cell);
            }
        }
        return frame;
    }
}
