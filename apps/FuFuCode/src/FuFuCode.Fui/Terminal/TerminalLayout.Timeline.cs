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
    private IReadOnlyList<FuiSidePanelTimelineTick> BuildTimelineTicks(int total, int transcriptRows,
        int viewFirst, int viewEnd, int maxScroll)
    {
        if (_blocks.Count == 0 || total <= 0) return [];
        var userIndices = _timelineUserIndices;
        userIndices.Clear();
        for (var i = 0; i < _blocks.Count; i++)
        {
            if (IsTimelineUserPrompt(_blocks[i]))
                userIndices.Add(i);
        }
        if (userIndices.Count == 0) return [];

        var activeTurn = 0;
        for (var t = 0; t < userIndices.Count; t++)
        {
            var block = _blocks[userIndices[t]];
            if (block.First < viewEnd) activeTurn = t;
            else break;
        }

        var ticks = new FuiSidePanelTimelineTick[userIndices.Count];
        for (var t = 0; t < userIndices.Count; t++)
        {
            var startBlock = _blocks[userIndices[t]];
            var nextStart = t + 1 < userIndices.Count ? _blocks[userIndices[t + 1]].First : total;
            var spanRows = Math.Max(1, nextStart - startBlock.First);
            var targetLine = startBlock.First + startBlock.ContentRowOffset;
            var targetScroll = Math.Clamp(total - transcriptRows - targetLine, 0, maxScroll);
            var pos = userIndices.Count == 1
                ? 0.0
                : Math.Clamp((double)startBlock.First / Math.Max(1, total - 1), 0.0, 1.0);
            var weight = spanRows >= 12 ? 2 : 1;
            var preview = TimelinePromptPreview(startBlock);
            ticks[t] = new(t, targetScroll, pos, t == activeTurn, weight, preview);
        }
        return ticks;
    }

    private static bool IsTimelineUserPrompt(MessageBlock block) =>
        block.RowCount > 0 && IsTimelineUserPrompt(block.Kind, block.SourceText, block.HasImages);

    internal static bool IsTimelineUserPrompt(string kind, string? sourceText, bool hasImages = false)
    {
        if (!string.Equals(kind, "user", StringComparison.Ordinal))
            return false;
        var remainder = StripLeadingSyntheticXml((sourceText ?? "").AsSpan().Trim());
        if (remainder.IsEmpty)
            return hasImages;
        if (remainder.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
            remainder.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal) ||
            remainder.StartsWith("[Request interrupted", StringComparison.OrdinalIgnoreCase) ||
            remainder.StartsWith("[任务已中断]", StringComparison.Ordinal))
            return false;
        return true;
    }

    private static string TimelinePromptPreview(MessageBlock block)
    {
        var stripped = StripLeadingSyntheticXml(block.SourceText.AsSpan().Trim()).ToString();
        var formatted = MessageBlock.FormatUserTranscriptText(stripped);
        var preview = TerminalText.SingleLine(formatted).Trim();
        return preview.Length == 0 && block.HasImages ? "[图片附件]" : preview;
    }

    private static ReadOnlySpan<char> StripLeadingSyntheticXml(ReadOnlySpan<char> span)
    {
        ReadOnlySpan<string> syntheticTags =
        [
            "shell_output",
            "system-reminder",
            "local-command-stdout",
            "local-command-stderr",
            "command-name",
            "task-notification"
        ];

        while (!span.IsEmpty && span[0] == '<')
        {
            var matched = false;
            foreach (var tag in syntheticTags)
            {
                if (!StartsWithOpenTag(span, tag)) continue;
                var openEnd = span.IndexOf('>');
                if (openEnd < 0) return ReadOnlySpan<char>.Empty;
                var closeMarker = $"</{tag}>";
                var closeIdx = span[(openEnd + 1)..].IndexOf(closeMarker.AsSpan(), StringComparison.OrdinalIgnoreCase);
                if (closeIdx < 0) return ReadOnlySpan<char>.Empty;
                span = span[(openEnd + 1 + closeIdx + closeMarker.Length)..].TrimStart();
                matched = true;
                break;
            }
            if (!matched) break;
        }
        return span;

        static bool StartsWithOpenTag(ReadOnlySpan<char> text, string tag)
        {
            if (text.Length < tag.Length + 2 || text[0] != '<') return false;
            if (!text.Slice(1, tag.Length).Equals(tag.AsSpan(), StringComparison.OrdinalIgnoreCase)) return false;
            var next = text[1 + tag.Length];
            return next is '>' or ' ' or '\t' or '\r' or '\n' or '/';
        }
    }
}
