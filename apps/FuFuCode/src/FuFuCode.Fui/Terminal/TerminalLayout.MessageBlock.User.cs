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
        internal sealed record UserAttachmentCard(
            string Icon,
            Ink AccentInk,
            string RawPath,
            string Title,
            string MetaLine,
            string CompactTag);

        internal static string FormatUserTranscriptText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var prose = ExtractUserAttachments(text, out var cards);
            if (cards.Count == 0) return prose;
            var badges = string.Join(' ', cards.Select(c => c.CompactTag));
            if (prose.Length == 0 || IsRedundantAttachmentOnlyText(prose, cards))
                return badges;
            return prose + " " + badges;
        }

        internal static string ExtractUserAttachments(string text, out List<UserAttachmentCard> cards)
        {
            cards = [];
            if (string.IsNullOrEmpty(text)) return text;
            var compacted = CompactPastedContentTags(text);
            if (!MayContainAttachmentEnvelope(compacted)) return compacted;

            var normalized = compacted.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
            var lines = normalized.Split('\n');
            var kept = new List<string>(lines.Length);
            var matchedAny = false;

            for (var i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (!TryMatchEnvelopeHeader(trimmed, out var env, out var headerInner))
                {
                    kept.Add(lines[i]);
                    continue;
                }

                var depth = 1;
                var closeIdx = -1;
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var candidate = lines[j].Trim();
                    if (string.Equals(candidate, env.CloseTag, StringComparison.Ordinal))
                    {
                        depth--;
                        if (depth == 0)
                        {
                            closeIdx = j;
                            break;
                        }
                        continue;
                    }
                    if (TryMatchEnvelopeHeader(candidate, out var nested, out _) &&
                        string.Equals(nested.CloseTag, env.CloseTag, StringComparison.Ordinal))
                    {
                        depth++;
                    }
                }

                if (closeIdx < 0)
                {
                    kept.Add(lines[i]);
                    continue;
                }

                matchedAny = true;
                var body = closeIdx > i + 1
                    ? string.Join('\n', lines[(i + 1)..closeIdx])
                    : string.Empty;
                cards.Add(BuildUserAttachmentCard(env.Category, env.Icon, env.AccentInk, headerInner, body));
                i = closeIdx;
            }

            if (!matchedAny) return compacted;
            return string.Join('\n', kept).Trim();
        }

        private static bool MayContainAttachmentEnvelope(string text) =>
            text.Contains("[项目文件：", StringComparison.Ordinal) ||
            text.Contains("[外部文件：", StringComparison.Ordinal) ||
            text.Contains("[文档附件：", StringComparison.Ordinal) ||
            text.Contains("[项目目录：", StringComparison.Ordinal) ||
            text.Contains("[外部目录：", StringComparison.Ordinal) ||
            text.Contains("[压缩包：", StringComparison.Ordinal) ||
            text.Contains("[二进制文件：", StringComparison.Ordinal);

        private static bool TryMatchEnvelopeHeader(string trimmedLine,
            out (string Prefix, string CloseTag, string Icon, Ink AccentInk, string Category) envelope,
            out string inner)
        {
            foreach (var env in AttachmentEnvelopes)
            {
                if (trimmedLine.StartsWith(env.Prefix, StringComparison.Ordinal) &&
                    trimmedLine.EndsWith(']') &&
                    trimmedLine.Length > env.Prefix.Length + 1)
                {
                    envelope = env;
                    inner = trimmedLine[env.Prefix.Length..^1].Trim();
                    return inner.Length > 0;
                }
            }
            envelope = default;
            inner = "";
            return false;
        }

        private static UserAttachmentCard BuildUserAttachmentCard(
            string category, string icon, Ink accentInk, string headerInner, string body)
        {
            var bodyLines = body.Length == 0 ? 0 : body.Count(c => c == '\n') + 1;
            var byteCount = Encoding.UTF8.GetByteCount(body);
            var sizeText = byteCount > 0 ? FormatByteSize(byteCount) : "";

            string rawPath;
            var metaParts = new List<string>(4);
            string compactSuffix;

            if (category == "文件")
            {
                var truncatedHint = (string?)null;
                var truncMarker = headerInner.IndexOf("（截断预览 · ", StringComparison.Ordinal);
                if (truncMarker > 0 && headerInner.EndsWith('）'))
                {
                    rawPath = headerInner[..truncMarker].Trim();
                    truncatedHint = headerInner[(truncMarker + 1)..^1].Trim();
                }
                else
                {
                    rawPath = headerInner;
                }

                var pathWithoutSelector = StripLineSelectorForExt(rawPath);
                var fmt = DetectExtensionLabel(pathWithoutSelector);
                metaParts.Add(fmt);
                if (truncatedHint is not null)
                {
                    metaParts.Add(truncatedHint);
                }
                else
                {
                    metaParts.Add(bodyLines > 0 ? $"{bodyLines} 行" : "空文件");
                }
                if (sizeText.Length > 0) metaParts.Add(sizeText);
                compactSuffix = bodyLines > 0 ? $" · {bodyLines}行" : "";
            }
            else
            {
                var segments = headerInner.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                rawPath = segments.Length > 0 ? segments[0] : headerInner;
                for (var s = 1; s < segments.Length; s++)
                    metaParts.Add(segments[s]);

                if (category == "文档")
                {
                    if (bodyLines > 0) metaParts.Add($"{bodyLines} 行");
                    if (sizeText.Length > 0) metaParts.Add(sizeText);
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : "";
                }
                else if (category == "目录")
                {
                    if (metaParts.Count == 0) metaParts.Add(bodyLines > 0 ? $"{bodyLines} 项" : "目录");
                    else metaParts.Insert(0, "目录");
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : "";
                }
                else if (category == "压缩包")
                {
                    if (metaParts.Count == 0) metaParts.Add(bodyLines > 0 ? $"{bodyLines} 项" : "压缩包");
                    else metaParts.Insert(0, "压缩包");
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : "";
                }
                else // 二进制
                {
                    if (metaParts.Count == 0) metaParts.Add("二进制");
                    else metaParts.Add("二进制");
                    compactSuffix = segments.Length > 1 ? $" · {segments[1]}" : " · 二进制";
                }
            }

            var cleanPath = TerminalText.SingleLine(rawPath).Trim();
            var title = category == "目录" && !cleanPath.EndsWith('/') && !cleanPath.EndsWith('\\')
                ? cleanPath + "/"
                : cleanPath;
            var shortName = TerminalText.SingleLine(Path.GetFileName(cleanPath.TrimEnd('/', '\\')));
            if (shortName.Length == 0) shortName = title;
            else if (category == "目录" && !shortName.EndsWith('/')) shortName += "/";

            var metaLine = string.Join(" · ", metaParts);
            var compactTag = $"[{icon} {shortName}{compactSuffix}]";
            return new(icon, accentInk, cleanPath, title, metaLine, compactTag);
        }

        private static string StripLineSelectorForExt(string path)
        {
            var lastSlash = path.LastIndexOfAny(['/', '\\']);
            var colon = path.LastIndexOf(':');
            if (colon > lastSlash && colon > 1)
                return path[..colon];
            var q = path.IndexOf('?', Math.Max(0, lastSlash + 1));
            if (q > 0) return path[..q];
            return path;
        }

        private static bool IsRedundantAttachmentOnlyText(string prose, IReadOnlyList<UserAttachmentCard> cards)
        {
            var trimmed = prose.Trim();
            if (trimmed.Length == 0) return true;
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            static bool MatchesCard(string tok, UserAttachmentCard card, StringComparison comparison)
            {
                var clean = tok.Trim().Trim('"', '\'');
                if (clean.StartsWith('@')) clean = clean[1..].Trim('"', '\'');
                var cardPath = card.RawPath.TrimEnd('/', '\\');
                var cardTitle = card.Title.TrimEnd('/', '\\');
                var cardLeaf = Path.GetFileName(cardPath);
                var tokNorm = clean.TrimEnd('/', '\\');
                return string.Equals(tokNorm, cardPath, comparison) ||
                       string.Equals(tokNorm, cardTitle, comparison) ||
                       (cardLeaf.Length > 0 && string.Equals(tokNorm, cardLeaf, comparison));
            }

            // Whole trimmed prose may itself be one external path containing spaces (e.g. C:\My Docs\Kubai).
            foreach (var card in cards)
                if (MatchesCard(trimmed, card, cmp))
                    return true;

            var tokens = trimmed.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0 || tokens.Length > cards.Count) return false;
            foreach (var rawTok in tokens)
            {
                var matched = false;
                foreach (var card in cards)
                {
                    if (MatchesCard(rawTok, card, cmp))
                    {
                        matched = true;
                        break;
                    }
                }
                if (!matched) return false;
            }
            return true;
        }

        private static void AppendUserAttachmentCards(List<ScreenRow> rows, IReadOnlyList<UserAttachmentCard> cards, int contentWidth, string? projectRoot = null, IReadOnlyList<string>? additionalRoots = null)
        {
            if (cards.Count == 0 || contentWidth <= 0) return;
            if (contentWidth < 18)
            {
                foreach (var card in cards)
                {
                    var text = TerminalText.Clip(card.CompactTag, contentWidth);
                    var cardLink = FuiFileLinks.TryResolveExisting(card.RawPath, projectRoot, out var uri, additionalRoots) ? uri : null;
                    rows.Add(new(text, card.AccentInk, Spans: StyledSpanList.From([new(text, card.AccentInk, cardLink)])));
                }
                return;
            }

            var maxSingleW = Math.Min(56, contentWidth);
            var minCardW = Math.Min(24, contentWidth);
            var cardWidths = new int[cards.Count];
            for (var i = 0; i < cards.Count; i++)
            {
                var c = cards[i];
                var topNeeded = 3 + TerminalText.Width(c.Icon) + 1 + TerminalText.Width(c.Title) + 3;
                var midNeeded = 4 + TerminalText.Width(c.MetaLine);
                var ideal = Math.Max(topNeeded, midNeeded);
                cardWidths[i] = Math.Clamp(ideal, minCardW, maxSingleW);
            }

            var idx = 0;
            while (idx < cards.Count)
            {
                var groupStart = idx;
                var used = cardWidths[idx];
                idx++;
                while (idx < cards.Count && used + 1 + cardWidths[idx] <= contentWidth)
                {
                    used += 1 + cardWidths[idx];
                    idx++;
                }

                var row0 = new List<StyledSpan>((idx - groupStart) * 6);
                var row1 = new List<StyledSpan>((idx - groupStart) * 4);
                var row2 = new List<StyledSpan>((idx - groupStart) * 2);

                for (var k = groupStart; k < idx; k++)
                {
                    if (k > groupStart)
                    {
                        row0.Add(new(" ", Ink.Plain));
                        row1.Add(new(" ", Ink.Plain));
                        row2.Add(new(" ", Ink.Plain));
                    }

                    var c = cards[k];
                    var w = cardWidths[k];
                    var innerW = Math.Max(2, w - 2);
                    var textW = Math.Max(1, w - 4);
                    var cardLink = FuiFileLinks.TryResolveExisting(c.RawPath, projectRoot, out var cardUri, additionalRoots) ? cardUri : null;

                    // Top border: ╭─ 📄 title ──╮ (exact display width == w)
                    row0.Add(new("╭─ ", Ink.ToolBorder));
                    var usedTop = 3;
                    var iconPart = c.Icon + " ";
                    var iconW = TerminalText.Width(iconPart);
                    if (usedTop + iconW + 2 <= w)
                    {
                        row0.Add(new(iconPart, c.AccentInk, cardLink));
                        usedTop += iconW;
                    }
                    var titleBudget = Math.Max(1, w - usedTop - 2);
                    var shownTitle = ClipMiddle(c.Title, titleBudget);
                    row0.Add(new(shownTitle, Ink.ToolTarget, cardLink));
                    usedTop += TerminalText.Width(shownTitle);
                    var remTop = Math.Max(1, w - usedTop);
                    if (remTop == 1)
                        row0.Add(new("╮", Ink.ToolBorder));
                    else if (remTop == 2)
                        row0.Add(new("─╮", Ink.ToolBorder));
                    else
                        row0.Add(new(" " + new string('─', remTop - 2) + "╮", Ink.ToolBorder));

                    // Middle body: │ meta │ (exact display width == w)
                    var shownMeta = Pad(TerminalText.Clip(c.MetaLine, textW), textW);
                    row1.Add(new("│ ", Ink.ToolBorder));
                    row1.Add(new(shownMeta, Ink.ToolPath, cardLink));
                    row1.Add(new(" │", Ink.ToolBorder));

                    // Bottom border: ╰───╯ (exact display width == w)
                    row2.Add(new("╰" + new string('─', innerW) + "╯", Ink.ToolBorder));
                }

                var s0 = StyledSpanList.From(row0);
                var s1 = StyledSpanList.From(row1);
                var s2 = StyledSpanList.From(row2);
                rows.Add(new(s0.Text, Ink.ToolBorder, Spans: s0));
                rows.Add(new(s1.Text, Ink.ToolPath, Spans: s1));
                rows.Add(new(s2.Text, Ink.ToolBorder, Spans: s2));
            }
        }

        private static string CompactPastedContentTags(string text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("<pasted_content ", StringComparison.Ordinal))
                return text;
            var sb = new StringBuilder(text.Length);
            var cursor = 0;
            while (cursor < text.Length)
            {
                var open = text.IndexOf("<pasted_content ", cursor, StringComparison.Ordinal);
                if (open < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                var openEnd = text.IndexOf('>', open + 16);
                if (openEnd < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                var close = text.IndexOf("</pasted_content", openEnd + 1, StringComparison.Ordinal);
                if (close < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                var closeEnd = text.IndexOf('>', close + 16);
                if (closeEnd < 0)
                {
                    sb.Append(text, cursor, text.Length - cursor);
                    break;
                }
                sb.Append(text, cursor, open - cursor);
                var attrs = text[(open + 16)..openEnd];
                var body = text[(openEnd + 1)..close].Trim('\r', '\n');
                var lines = body.Length == 0 ? 0 : body.Count(c => c == '\n') + 1;
                var id = ExtractXmlAttr(attrs, "id") ?? "paste";
                var fmt = ExtractXmlAttr(attrs, "format");
                var fmtLabel = !string.IsNullOrEmpty(fmt) ? $" · {fmt}" : "";
                sb.Append($"[📋 #{id} · {lines}行{fmtLabel}]");
                cursor = closeEnd + 1;
            }
            return sb.ToString();

            static string? ExtractXmlAttr(string attrs, string name)
            {
                var key = name + "=\"";
                var idx = attrs.IndexOf(key, StringComparison.OrdinalIgnoreCase);
                if (idx < 0) return null;
                var start = idx + key.Length;
                var end = attrs.IndexOf('"', start);
                return end > start ? attrs[start..end] : null;
            }
        }
    }
}
