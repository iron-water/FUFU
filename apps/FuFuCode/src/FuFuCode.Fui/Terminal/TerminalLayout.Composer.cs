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
    private static ScreenRow ComposerBottomRow(int columns, string hint)
    {
        if (columns <= 0) return new("", Ink.Status);
        if (columns == 1) return new("╰", Ink.Status, Spans: StyledSpanList.From([new("╰", Ink.CodeFence)]));
        var inner = Math.Max(0, columns - 2);
        if (inner < 4 || hint.Length == 0)
        {
            var plainRule = "╰" + new string('─', inner) + "╯";
            return new(plainRule, Ink.Status, Spans: StyledSpanList.From([new(plainRule, Ink.CodeFence)]));
        }
        var cleanHint = TerminalText.SingleLine(hint);
        var maxHint = Math.Max(0, inner - 5);
        var shownHint = TerminalText.Clip(cleanHint, maxHint);
        if (shownHint.Length == 0)
        {
            var plainRule = "╰" + new string('─', inner) + "╯";
            return new(plainRule, Ink.Status, Spans: StyledSpanList.From([new(plainRule, Ink.CodeFence)]));
        }
        var lead = "╰─ ";
        var hintW = TerminalText.Width(shownHint);
        var trailDashes = Math.Max(0, columns - TerminalText.Width(lead) - hintW - 2);
        var spans = StyledSpanList.From([
            new(lead, Ink.CodeFence),
            new(shownHint, Ink.Status),
            new(" " + new string('─', trailDashes) + "╯", Ink.CodeFence)
        ]);
        return new(TerminalText.Clip(spans.Text, columns), Ink.Status, Spans: FitSpans(spans, columns));
    }

    private static string ComposerHint(TuiView view, FuiOverlay? overlay)
    {
        if (!string.IsNullOrWhiteSpace(view.InlineEditHint))
        {
            var editHint = TerminalText.SingleLine(view.InlineEditHint);
            return editHint.Contains("Enter", StringComparison.Ordinal)
                ? $"✎ {editHint}"
                : $"✎ {editHint} · Enter 保存 · Esc 取消";
        }
        return "";
    }

    private static MouseZone[] ComposerBottomZones(string row, bool inlineEditing)
    {
        if (row.Length == 0) return [];
        var zones = new List<MouseZone>(6);
        void AddToken(string label, string action)
        {
            var (s, e) = TextRange(row, label);
            if (s >= 0 && e > s) zones.Add(new(s, e, action));
        }

        if (inlineEditing)
        {
            AddToken("Enter 保存", "inline-submit");
            AddToken("Enter 发送", "inline-submit");
            AddToken("Esc 取消", "inline-cancel");
            return zones.ToArray();
        }

        AddToken("Enter 确认", "picker-accept");
        AddToken("Esc 返回", "picker-close");
        AddToken("Esc 停止", "stop");
        AddToken("Enter 插话", "busy-steer");
        AddToken("Ctrl+Enter 插队", "busy-steer");
        AddToken("Shift+Enter 排队", "busy-queue");
        AddToken("Ctrl+Enter 排队", "busy-queue");
        AddToken("Enter 换行", "toggle-enter");
        AddToken("Enter 发送", "toggle-enter");
        AddToken("Shift+Enter 换行", "toggle-enter");
        AddToken("Ctrl+Enter 提交", "submit");
        AddToken("Shift+Tab 权限", "cycle-mode");
        AddToken("@ 文件", "attach");
        AddToken(FuiGlyphs.Settings + " 设置", "settings");
        AddToken("⚙ 设置", "settings");
        AddToken("返回编辑", "toggle-markdown-preview");
        return zones.ToArray();
    }

    private static void AddComposerPrefixSpans(List<StyledSpan> spans, string prefix)
    {
        if (prefix.Length == 0) return;
        if (prefix[0] is '│' or '▌' or '▎')
        {
            spans.Add(new(prefix[..1], Ink.CodeFence));
            if (prefix.Length > 1) spans.Add(new(prefix[1..], Ink.Composer));
            return;
        }
        spans.Add(new(prefix, Ink.Composer));
    }

    private static ScreenRow ComposerEmptyRow(string prefix, string hint, int columns)
    {
        var available = Math.Max(0, columns - TerminalText.Width(prefix) - 2);
        var shown = TerminalText.Clip(hint, available);
        var spans = new List<StyledSpan>(4);
        AddComposerPrefixSpans(spans, prefix);
        if (shown.Length != 0)
        {
            spans.Add(new("  ", Ink.Quiet));
            spans.Add(new(shown, Ink.Quiet));
        }
        return new(string.Concat(spans.Select(span => span.Text)), Ink.Composer, Spans: FitSpans(spans, columns));
    }

    private static StyledSpanList? FitSpans(IReadOnlyList<StyledSpan> spans, int columns)
    {
        var remaining = Math.Max(0, columns);
        var result = new List<StyledSpan>(spans.Count);
        foreach (var span in spans)
        {
            if (remaining == 0) break;
            var text = TerminalText.Clip(span.Text, remaining);
            if (text.Length == 0) continue;
            result.Add(span with { Text = text });
            remaining -= TerminalText.Width(text);
        }
        return StyledSpanList.From(result);
    }

    private static string Spinner() => Spinner((int)(Environment.TickCount64 / 80 % 8));

    private static string Spinner(int frame) => (frame & 7) switch
    {
        0 => "⠋", 1 => "⠙", 2 => "⠹", 3 => "⠸", 4 => "⠼", 5 => "⠴", 6 => "⠦", _ => "⠧"
    };

    private List<ScreenRow> BuildComposerPreviewRows(string draft, int draftWidth,
        MarkdownRenderOptions markdownOptions, string previewKey, string? projectRoot = null, IReadOnlyList<string>? additionalRoots = null)
    {
        if (string.IsNullOrEmpty(draft))
        {
            var hint = $"Markdown 预览（输入为空 · 按 {previewKey} 返回编辑）";
            return [new(TerminalText.Clip(hint, draftWidth), Ink.Quiet)];
        }
        _composerPreviewMarkdown.Project(draft, draftWidth, markdownOptions, projectRoot, additionalRoots);
        var result = new List<ScreenRow>(Math.Max(1, _composerPreviewMarkdown.Count));
        for (var i = 0; i < _composerPreviewMarkdown.Count; i++)
        {
            var item = _composerPreviewMarkdown[i];
            var rowInk = item.Ink == Ink.Plain ? Ink.Composer : item.Ink;
            var spans = MessageBlock.RemapMarkdownSpansForUser(item, Ink.Composer);
            result.Add(new(item.Text, rowInk, Spans: spans));
        }
        if (result.Count == 0) result.Add(new("", Ink.Composer));
        return result;
    }

    private static ScreenRow ComposerPreviewRow(string prefix, ScreenRow previewRow, int columns, bool boxedComposer)
    {
        var spans = new List<StyledSpan>((previewRow.Spans?.Count ?? 1) + 4);
        AddComposerPrefixSpans(spans, prefix);
        if (previewRow.Spans is { Count: > 0 } previewSpans &&
            string.Equals(previewSpans.Text, previewRow.Text, StringComparison.Ordinal))
        {
            for (var i = 0; i < previewSpans.Count; i++)
                spans.Add(previewSpans[i]);
        }
        else if (previewRow.Text.Length > 0)
        {
            spans.Add(new(previewRow.Text, previewRow.Ink));
        }
        if (boxedComposer && columns >= 8)
        {
            var innerLimit = columns - 1;
            var fitted = FitSpans(spans, innerLimit);
            var outSpans = new List<StyledSpan>((fitted?.Count ?? 0) + 2);
            var usedWidth = 0;
            if (fitted is not null)
            {
                for (var i = 0; i < fitted.Count; i++)
                {
                    outSpans.Add(fitted[i]);
                    usedWidth += TerminalText.Width(fitted[i].Text);
                }
            }
            var pad = Math.Max(0, innerLimit - usedWidth);
            if (pad > 0) outSpans.Add(new(new string(' ', pad), Ink.Composer));
            outSpans.Add(new("│", Ink.CodeFence));
            var closed = StyledSpanList.From(outSpans);
            return new(closed.Text, previewRow.Ink, Spans: closed);
        }
        var fittedPlain = FitSpans(spans, columns);
        return new(fittedPlain?.Text ?? TerminalText.Clip(prefix + previewRow.Text, columns),
            previewRow.Ink, Spans: fittedPlain);
    }

    private static ScreenRow ComposerRow(string prefix, TerminalText.Slice line, int lineIndex, string draft,
        IReadOnlyList<TerminalText.Slice> lines, int selectionStart, int selectionEnd,
        IReadOnlyDictionary<string, ComposerAtom>? atoms = null, int boxColumns = 0)
    {
        var sourceEnd = lineIndex + 1 < lines.Count ? lines[lineIndex + 1].Start : draft.Length;
        if (sourceEnd > line.Start && draft[sourceEnd - 1] == '\n') sourceEnd--;
        var source = draft[line.Start..sourceEnd];
        var overlapsSelection = selectionStart >= 0 && selectionStart < sourceEnd && selectionEnd > line.Start;
        var lineAtoms = atoms is { Count: > 0 } ? Composer.FindAtomSpans(line.Text, atoms) : null;
        if (!overlapsSelection && lineAtoms is not { Count: > 0 })
        {
            if (boxColumns >= 8 || (prefix.Length > 0 && prefix[0] is '│' or '▌' or '▎'))
            {
                var railSpans = new List<StyledSpan>(5);
                AddComposerPrefixSpans(railSpans, prefix);
                if (line.Text.Length > 0) railSpans.Add(new(line.Text, Ink.Composer));
                return FinalizeComposerRow(railSpans, prefix + line.Text, boxColumns);
            }
            return new(prefix + line.Text, Ink.Composer);
        }

        var spans = new List<StyledSpan>(10);
        AddComposerPrefixSpans(spans, prefix);
        if (overlapsSelection && !string.Equals(source, line.Text, StringComparison.Ordinal))
        {
            spans.Add(new(line.Text, Ink.Selection));
            return FinalizeComposerRow(spans, prefix + line.Text, boxColumns);
        }

        var selectedStart = overlapsSelection ? Math.Clamp(selectionStart - line.Start, 0, line.Text.Length) : 0;
        var selectedEnd = overlapsSelection ? Math.Clamp(selectionEnd - line.Start, selectedStart, line.Text.Length) : 0;
        var pos = 0;
        var atomIdx = 0;

        while (pos < line.Text.Length)
        {
            if (overlapsSelection && pos >= selectedStart && pos < selectedEnd)
            {
                spans.Add(new(line.Text[pos..selectedEnd], Ink.Selection));
                pos = selectedEnd;
                continue;
            }
            while (lineAtoms is not null && atomIdx < lineAtoms.Count && lineAtoms[atomIdx].End <= pos)
                atomIdx++;
            if (lineAtoms is not null && atomIdx < lineAtoms.Count && pos >= lineAtoms[atomIdx].Start && pos < lineAtoms[atomIdx].End)
            {
                var (_, atomEnd, atom) = lineAtoms[atomIdx];
                var segEnd = overlapsSelection && selectedStart > pos && selectedStart < atomEnd ? selectedStart : atomEnd;
                var seg = line.Text[pos..segEnd];
                AddStyledAtomSegment(spans, seg, atom.Kind);
                pos = segEnd;
                continue;
            }

            var nextStop = line.Text.Length;
            if (overlapsSelection && selectedStart > pos && selectedStart < nextStop) nextStop = selectedStart;
            if (lineAtoms is not null && atomIdx < lineAtoms.Count && lineAtoms[atomIdx].Start > pos && lineAtoms[atomIdx].Start < nextStop)
                nextStop = lineAtoms[atomIdx].Start;
            spans.Add(new(line.Text[pos..nextStop], Ink.Composer));
            pos = nextStop;
        }
        return FinalizeComposerRow(spans, prefix + line.Text, boxColumns);

        static ScreenRow FinalizeComposerRow(List<StyledSpan> spans, string plainText, int boxCols)
        {
            if (boxCols < 8)
                return new(plainText, Ink.Composer, Spans: StyledSpanList.From(spans));
            var innerLimit = boxCols - 1;
            var fitted = FitSpans(spans, innerLimit);
            var outSpans = new List<StyledSpan>((fitted?.Count ?? 0) + 2);
            var usedWidth = 0;
            if (fitted is not null)
            {
                foreach (var s in fitted)
                {
                    outSpans.Add(s);
                    usedWidth += TerminalText.Width(s.Text);
                }
            }
            var pad = Math.Max(0, innerLimit - usedWidth);
            if (pad > 0) outSpans.Add(new(new string(' ', pad), Ink.Composer));
            outSpans.Add(new("│", Ink.CodeFence));
            var result = StyledSpanList.From(outSpans);
            return new(result.Text, Ink.Composer, Spans: result);
        }

        static void AddStyledAtomSegment(List<StyledSpan> spans, string segment, ComposerAtomKind kind)
        {
            var detailInk = kind switch
            {
                ComposerAtomKind.Image => Ink.ToolWarn,
                ComposerAtomKind.Binary => Ink.ToolPath,
                _ => Ink.ToolTitle
            };
            if (segment.Length >= 2 && segment[0] == '[' && segment[^1] == ']')
            {
                spans.Add(new("[", Ink.ToolBorder));
                var inner = segment[1..^1];
                if (kind == ComposerAtomKind.Image)
                {
                    spans.Add(new(inner, Ink.ToolWarn));
                }
                else
                {
                    var dot = inner.IndexOf(" · ", StringComparison.Ordinal);
                    if (dot > 0)
                    {
                        spans.Add(new(inner[..dot], Ink.ToolWarn));
                        spans.Add(new(inner[dot..], detailInk));
                    }
                    else
                    {
                        spans.Add(new(inner, detailInk));
                    }
                }
                spans.Add(new("]", Ink.ToolBorder));
            }
            else
            {
                spans.Add(new(segment, detailInk));
            }
        }
    }

    private static int CeilingGrapheme(string text, int position)
    {
        if (position <= 0) return 0;
        if (position >= text.Length) return text.Length;
        var starts = StringInfo.ParseCombiningCharacters(text);
        var found = Array.BinarySearch(starts, position);
        return found >= 0 ? position : ~found < starts.Length ? starts[~found] : text.Length;
    }

    private static int[] InverseMap(int[] rawToClean, int rawLength)
    {
        var cleanLength = rawLength == 0 ? 0 : rawToClean[rawLength];
        var inverse = new int[cleanLength + 1];
        Array.Fill(inverse, -1);
        for (var raw = 0; raw <= rawLength; raw++)
        {
            var clean = Math.Clamp(rawToClean[raw], 0, cleanLength);
            inverse[clean] = raw;
        }
        for (var clean = 1; clean < inverse.Length; clean++)
            if (inverse[clean] < 0) inverse[clean] = inverse[clean - 1];
        if (inverse.Length != 0 && inverse[^1] < 0) inverse[^1] = rawLength;
        return inverse;
    }

    private static string ComposerShape(string? shape) => shape?.Trim().ToLowerInvariant() switch
    {
        "band" => "band",
        "rail" => "rail",
        "borderless" => "borderless",
        _ => "box"
    };

    private static string ComposerPrompt(int columns, string? mode, string shape)
    {
        var rail = shape switch { "band" => "▌ ", "rail" => "▎ ", "borderless" => "❯ ", _ => "│ " };
        var cursor = shape == "borderless" ? "" : "› ";
        if (mode is "NORMAL")
            return columns >= 20 ? $"{rail}NORMAL {cursor}" : columns >= 10 ? $"{rail}N {cursor}" :
                columns >= 5 ? "N› " : "";
        if (mode is "INSERT")
            return columns >= 20 ? $"{rail}INSERT {cursor}" : columns >= 10 ? $"{rail}I {cursor}" :
                columns >= 5 ? "I› " : "";
        if (columns >= TerminalText.Width(rail) + cursor.Length) return rail + cursor;
        return columns >= 2 ? "› " : "";
    }
}
