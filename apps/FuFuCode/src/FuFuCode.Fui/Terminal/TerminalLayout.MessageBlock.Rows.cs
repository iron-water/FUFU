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
    private sealed partial class MessageBlock
    {
        private void AddPieces(List<ScreenRow> scratchRows, bool card, bool band, bool rail, bool compactLabel, string label)
        {
            scratchRows.Clear();
            if (scratchRows.Capacity < Pieces.Count) scratchRows.Capacity = Pieces.Count;
            for (var i = 0; i < Pieces.Count; i++)
            {
                var rowText = Pieces[i].Text;
                var spans = _kind is "user" or "assistant" ? StyleTranscriptChips(rowText, _roleInk) : null;
                scratchRows.Add(new(rowText, _roleInk, Spans: spans));
            }
            AddRows(scratchRows, card, band, rail, compactLabel, label);
            scratchRows.Clear();
        }

        private static StyledSpanList? RemapScreenRowSpansForUser(ScreenRow row, Ink baseInk)
        {
            if (row.Spans is not { Count: > 0 } spans)
                return row.Ink == Ink.Plain || row.Ink == baseInk ? StyleTranscriptChips(row.Text, baseInk) : null;
            var remapped = new List<StyledSpan>(spans.Count + 4);
            var changed = false;
            for (var i = 0; i < spans.Count; i++)
            {
                var sp = spans[i];
                if ((sp.Ink == Ink.Plain || sp.Ink == baseInk) && sp.Link is null && sp.FgRgb is null && sp.BgRgb is null)
                {
                    if (StyleTranscriptChips(sp.Text, baseInk) is { Count: > 0 } chips)
                    {
                        for (var j = 0; j < chips.Count; j++) remapped.Add(chips[j]);
                        changed = true;
                    }
                    else if (sp.Ink != baseInk)
                    {
                        remapped.Add(sp with { Ink = baseInk });
                        changed = true;
                    }
                    else
                    {
                        remapped.Add(sp);
                    }
                }
                else
                {
                    remapped.Add(sp);
                }
            }
            return changed ? StyledSpanList.From(remapped) : spans;
        }

        internal static StyledSpanList? RemapMarkdownSpansForUser(MarkdownLines.Row item, Ink baseInk)
        {
            if (item.Spans is not { Count: > 0 } spans)
                return item.Ink == Ink.Plain ? StyleTranscriptChips(item.Text, baseInk) : null;
            var remapped = new List<StyledSpan>(spans.Count + 4);
            var changed = false;
            for (var i = 0; i < spans.Count; i++)
            {
                var sp = spans[i];
                if (sp.Ink == Ink.Plain && sp.Link is null && sp.FgRgb is null && sp.BgRgb is null)
                {
                    if (StyleTranscriptChips(sp.Text, baseInk) is { Count: > 0 } chips)
                    {
                        for (var j = 0; j < chips.Count; j++) remapped.Add(chips[j]);
                    }
                    else
                    {
                        remapped.Add(sp with { Ink = baseInk });
                    }
                    changed = true;
                }
                else
                {
                    remapped.Add(sp);
                }
            }
            return changed ? StyledSpanList.From(remapped) : spans;
        }

        private static StyledSpanList? StyleTranscriptChips(string text, Ink baseInk)
        {
            if (text.Length < 4 || (!text.Contains('[') && !text.Contains("$$", StringComparison.Ordinal)))
                return null;
            List<StyledSpan>? spans = null;
            var pos = 0;
            var i = 0;
            while (i < text.Length)
            {
                if (text[i] == '[')
                {
                    var close = text.IndexOf(']', i + 2);
                    if (close > i + 2 && close - i <= 48)
                    {
                        var inner = text[(i + 1)..close];
                        var chipInk = ClassifyTranscriptChip(inner);
                        if (chipInk is { } ink)
                        {
                            spans ??= [];
                            if (i > pos) spans.Add(new(text[pos..i], baseInk));
                            spans.Add(new("[", Ink.ToolBorder));
                            spans.Add(new(inner, ink));
                            spans.Add(new("]", Ink.ToolBorder));
                            pos = i = close + 1;
                            continue;
                        }
                    }
                }
                else if (text[i] == '$' && i + 6 < text.Length && text[i + 1] == '$' &&
                         (text.AsSpan(i + 2).StartsWith("IMG", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("ATT", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("VID", StringComparison.Ordinal) ||
                          text.AsSpan(i + 2).StartsWith("MDL", StringComparison.Ordinal)))
                {
                    var end = i + 5;
                    while (end < text.Length && char.IsAsciiDigit(text[end]) && end - i < 12) end++;
                    if (end > i + 5 && end + 1 < text.Length && text[end] == '$' && text[end + 1] == '$')
                    {
                        var isImg = text[i + 2] == 'I';
                        spans ??= [];
                        if (i > pos) spans.Add(new(text[pos..i], baseInk));
                        spans.Add(new(text[i..(end + 2)], isImg ? Ink.ToolWarn : Ink.ToolTitle));
                        pos = i = end + 2;
                        continue;
                    }
                }
                i++;
            }
            if (spans is null) return null;
            if (pos < text.Length) spans.Add(new(text[pos..], baseInk));
            return StyledSpanList.From(spans);

            static Ink? ClassifyTranscriptChip(string inner)
            {
                if (inner.StartsWith("📷 #", StringComparison.Ordinal) || inner.StartsWith("图片 × ", StringComparison.Ordinal))
                    return Ink.ToolWarn;
                if (inner.StartsWith("📄 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📑 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📁 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📦 ", StringComparison.Ordinal) ||
                    inner.StartsWith("📋 #", StringComparison.Ordinal) ||
                    inner.StartsWith("🔗 #", StringComparison.Ordinal) ||
                    inner.StartsWith("± #", StringComparison.Ordinal))
                    return Ink.ToolTitle;
                if (inner.StartsWith("⚙ ", StringComparison.Ordinal))
                    return Ink.ToolPath;
                return null;
            }
        }

        private void AddRows(IReadOnlyList<ScreenRow> rows, bool card, bool band, bool rail,
            bool compactLabel, string label)
        {
            var safeCols = _columns >= 24 ? _columns - 1 : _columns;
            if (card)
            {
                var title = RoleTitle(_kind);
                if (safeCols <= 1)
                {
                    _rows.Add(new(CardTop(title, safeCols), _roleInk,
                        Spans: safeCols == 1 ? StyledSpanList.From([new("╭", Ink.ToolBorder)]) : null));
                }
                else
                {
                    var shown = TerminalText.Clip(title, Math.Max(0, safeCols - 4));
                    var fill = Math.Max(0, safeCols - TerminalText.Width("╭─ " + shown + " ") - 1);
                    var topSpans = StyledSpanList.From([
                        new("╭─ ", Ink.ToolBorder),
                        new(shown, _roleInk),
                        new(" " + new string('─', fill) + "╮", Ink.ToolBorder)
                    ]);
                    _rows.Add(new(TerminalText.Clip(topSpans.Text, safeCols), _roleInk, Spans: topSpans));
                }
                foreach (var row in rows)
                {
                    var inner = Math.Max(1, safeCols - 4);
                    var ink = row.Ink == Ink.Plain ? _roleInk : row.Ink;
                    _rows.Add(row with
                    {
                        Text = "│ " + Pad(row.Text, inner) + " │",
                        Ink = ink,
                        ImageIndent = row.ImageIndent + 2,
                        Spans = FrameSpans(row, "│ ", " │", inner, Ink.ToolBorder, ink),
                        Rich = row.Rich is { } rm
                            ? rm with { BandPrefix = "│ ", BandPrefixInk = Ink.ToolBorder, BandSuffix = " │", FramedInnerWidth = inner }
                            : null
                    });
                }
                var bottomText = CardBottom(safeCols);
                _rows.Add(new(bottomText, _roleInk,
                    Spans: bottomText.Length > 0 ? StyledSpanList.From([new(bottomText, Ink.ToolBorder)]) : null));
                return;
            }
            if (band)
            {
                var hasPrefix = _kind == "user" || _showAssistantRail;
                var bandPrefix = _kind == "user" ? "▌ " : _showAssistantRail ? "│ " : "";
                var railInk = _kind == "user" ? Ink.BorderActive : Ink.ToolBorder;
                if (_kind != "user")
                {
                    if (_showRoleHeader)
                    {
                        var bandLabel = _live ? "◆ FUMO · 生成中" : "◆ FUMO";
                        _rows.Add(new(TerminalText.Clip(bandLabel, safeCols), _roleInk));
                    }
                }
                else if (rows.Count == 0)
                {
                    var clipped = TerminalText.Clip(bandPrefix, safeCols);
                    _rows.Add(new(clipped, _roleInk,
                        Spans: clipped.Length > 0 ? StyledSpanList.From([new(clipped, railInk)]) : null));
                    return;
                }
                foreach (var row in rows)
                {
                    var bodyInk = row.Ink == Ink.Plain ? _roleInk : row.Ink;
                    if (!hasPrefix)
                    {
                        _rows.Add(row with { Ink = bodyInk });
                        continue;
                    }
                    _rows.Add(row with
                    {
                        Text = bandPrefix + row.Text,
                        Ink = bodyInk,
                        ImageIndent = row.ImageIndent + TerminalText.Width(bandPrefix),
                        Spans = FrameSpans(row, bandPrefix, "", -1, railInk, bodyInk),
                        Rich = row.Rich is { } rm ? rm with { BandPrefix = bandPrefix, BandPrefixInk = railInk } : null
                    });
                }
                return;
            }
            if (rail)
            {
                foreach (var row in rows)
                    _rows.Add(row with
                    {
                        Text = "┆ " + row.Text,
                        Ink = Ink.Thinking,
                        ImageIndent = row.ImageIndent + 2,
                        Spans = FrameSpans(row, "┆ ", "", -1, Ink.Thinking),
                        Rich = row.Rich is { } rm ? rm with { BandPrefix = "┆ ", BandPrefixInk = Ink.Thinking } : null
                    });
                return;
            }
            var prefix = compactLabel ? (_showRoleHeader ? label : new string(' ', TerminalText.Width(label))) : "";
            var indent = new string(' ', TerminalText.Width(prefix));
            foreach (var row in rows)
            {
                var rowInk = row.Ink == Ink.Plain ? _roleInk : row.Ink;
                _rows.Add(row with
                {
                    Text = prefix + row.Text,
                    Ink = rowInk,
                    ImageIndent = row.ImageIndent + TerminalText.Width(prefix),
                    Spans = FrameSpans(row, prefix, "", -1, rowInk),
                    Rich = row.Rich is { } rm && prefix.Length > 0
                        ? rm with { BandPrefix = prefix, BandPrefixInk = rowInk }
                        : row.Rich
                });
                prefix = indent;
            }
        }

        private static StyledSpanList? FrameSpans(ScreenRow row, string prefix, string suffix,
            int contentWidth, Ink frameInk, Ink? fallbackBodyInk = null)
        {
            if (row.Spans is null || !string.Equals(row.Spans.Text, row.Text, StringComparison.Ordinal))
            {
                if (fallbackBodyInk is not { } bodyInk || bodyInk == frameInk)
                    return null;
                var plain = new List<StyledSpan>(4);
                if (prefix.Length != 0) plain.Add(new(prefix, frameInk));
                if (row.Text.Length != 0) plain.Add(new(row.Text, bodyInk));
                if (contentWidth >= 0)
                {
                    var pad = Math.Max(0, contentWidth - TerminalText.Width(row.Text));
                    if (pad > 0) plain.Add(new(new string(' ', pad), frameInk));
                }
                if (suffix.Length != 0) plain.Add(new(suffix, frameInk));
                return plain.Count == 0 ? null : StyledSpanList.From(plain);
            }
            var spans = new List<StyledSpan>(row.Spans.Count + 3);
            Add(prefix, frameInk, null, null, null);
            foreach (var span in row.Spans) Add(span.Text, span.Ink, span.Link, span.FgRgb, span.BgRgb);
            if (contentWidth >= 0)
                Add(new string(' ', Math.Max(0, contentWidth - TerminalText.Width(row.Text))), frameInk, null, null, null);
            Add(suffix, frameInk, null, null, null);
            return StyledSpanList.From(spans);

            void Add(string text, Ink ink, string? link, int? fgRgb, int? bgRgb)
            {
                if (text.Length == 0) return;
                if (spans.Count != 0 && spans[^1].Ink == ink && spans[^1].Link == link &&
                    spans[^1].FgRgb == fgRgb && spans[^1].BgRgb == bgRgb)
                    spans[^1] = spans[^1] with { Text = spans[^1].Text + text };
                else spans.Add(new(text, ink, link, fgRgb, bgRgb));
            }
        }
    }
}
