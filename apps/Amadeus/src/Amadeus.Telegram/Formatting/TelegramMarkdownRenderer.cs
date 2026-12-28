using System.Text;
using System.Text.RegularExpressions;

namespace Amadeus.Telegram;

public sealed record TelegramFormattedMessage(string Text, IReadOnlyList<TelegramEntity> Entities);

/// <summary>
/// 零依赖 Markdown → Telegram 纯文本 + UTF-16 Entities 渲染器（彻底告别 MarkdownV2 转义报错）：
/// - 支持加粗/斜体/删除线/剧透(||...||)/行内代码/围栏代码/引用/可折叠引用(```fold)/标题/列表(含任务框)/表格(CJK 等宽 pre)/链接；
/// - 剧透优先于 code/pre（防密钥泄露，Diana 经验）；
/// - CJK 邻接裸 URL 自动补 text_link（修复 TDLib 吞汉字 bug），无协议头限定常见 TLD 防误链 main.go；
/// - 非信任 @username 自动插入 U+2060（防模型随机 ping 陌生人，jingmei 经验）；
/// - 严格控制在 100 实体上限内（先预留 text_mention）；
/// - 代理对安全 + 实体边界安全的 4096 UTF-16 分片。
/// </summary>
public sealed partial class TelegramMarkdownRenderer
{
    private const char WordJoiner = '\u2060';

    private static readonly HashSet<string> CommonTlds = new(StringComparer.OrdinalIgnoreCase)
    {
        "com", "net", "org", "edu", "gov", "io", "dev", "app", "ai", "me", "co", "cn",
        "hk", "tw", "jp", "kr", "uk", "us", "de", "fr", "ru", "info", "xyz", "top",
        "tv", "gg", "im", "ly", "site", "tech", "cloud", "page", "link", "wiki",
    };

    [GeneratedRegex(@"(?i)(?<scheme>https?://)?(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+(?<tld>[a-z]{2,24})(?::[0-9]{1,5})?(?:[/?#][!-~]*)?", RegexOptions.CultureInvariant)]
    private static partial Regex BareUrlRegex();

    [GeneratedRegex(@"(?<![\w/.:@-])@(?=\w)", RegexOptions.CultureInvariant)]
    private static partial Regex BareMentionRegex();

    [GeneratedRegex(@"^[A-Za-z0-9_+-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeLangRegex();

    [GeneratedRegex(@"^\s*[-*]\s+\[(?<mark>[ xX])\]\s+(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex TaskListRegex();

    [GeneratedRegex(@"^\s*[-*]\s+(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex BulletListRegex();

    [GeneratedRegex(@"^\s*(?<num>\d+)\.\s+(?<rest>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"^(?<hashes>#{1,6})\s+(?<title>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*(?:[-*_]\s*){3,}$", RegexOptions.CultureInvariant)]
    private static partial Regex HorizontalRuleRegex();

    /// <summary>判断是否更适合走 sendRichMessage（含表格/数学公式/多标题，且不含可折叠引用或仅靠链接预览卡片的简短消息）。</summary>
    public static bool ShouldUseRichMessage(string markdown)
    {
        if (string.IsNullOrEmpty(markdown) || markdown.Length > TelegramConstants.MaxRichMarkdownChars)
            return false;
        if (markdown.Contains("```fold", StringComparison.OrdinalIgnoreCase))
            return false;

        var hasTable = markdown.Contains("\n|", StringComparison.Ordinal) && markdown.Contains("---", StringComparison.Ordinal);
        var hasMath = markdown.Contains("$$", StringComparison.Ordinal) || markdown.Contains("\\[", StringComparison.Ordinal);
        var headingCount = markdown.Split('\n').Count(l => HeadingRegex().IsMatch(l));
        return hasTable || hasMath || headingCount >= 2;
    }

    public static bool RichPrefersLinkPreviewFallback(string markdown) =>
        markdown.Length <= TelegramConstants.MaxTextUtf16Units &&
        (markdown.Contains("http://", StringComparison.OrdinalIgnoreCase) || markdown.Contains("https://", StringComparison.OrdinalIgnoreCase)) &&
        !ShouldUseRichMessage(markdown);

    public static string PrepareRichMarkdown(string markdown)
    {
        // Rich Message 下开启 skip_entity_detection=true 并把裸 URL 包成 [url](url)，防 CJK 粘连
        return BareUrlRegex().Replace(markdown, m =>
        {
            if (m.Index > 0 && markdown[m.Index - 1] is '(' or '[') return m.Value;
            var hasScheme = m.Groups["scheme"].Success;
            if (!hasScheme && !CommonTlds.Contains(m.Groups["tld"].Value)) return m.Value;
            var trimmedEnd = TrimUrlEnd(markdown, m.Index, m.Index + m.Length);
            var url = markdown[m.Index..trimmedEnd];
            var tail = markdown[trimmedEnd..(m.Index + m.Length)];
            var href = hasScheme ? url : "https://" + url;
            return $"[{url}]({href}){tail}";
        });
    }

    public static TelegramFormattedMessage Render(
        string markdown,
        bool defuseBareMentions = true,
        IReadOnlyDictionary<string, long>? trustedMentions = null)
    {
        if (string.IsNullOrEmpty(markdown))
            return new TelegramFormattedMessage(string.Empty, []);

        var output = new StringBuilder();
        var entities = new List<TelegramEntity>();
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];

            // 围栏代码块 或 ```fold 可折叠引用
            var trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith("```", StringComparison.Ordinal) || trimmedStart.StartsWith("~~~", StringComparison.Ordinal))
            {
                var fence = trimmedStart[..3];
                var langRaw = trimmedStart[3..].Trim();
                var isFold = fence == "```" && langRaw.Equals("fold", StringComparison.OrdinalIgnoreCase);
                var body = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith(fence, StringComparison.Ordinal))
                {
                    body.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++;

                if (output.Length > 0) output.Append('\n');
                var start = output.Length;
                if (isFold)
                {
                    // Bot API 折叠引用里只允许样式实体，去掉 code/pre 避免 400
                    var folded = string.Join("\n", body);
                    output.Append(folded);
                    if (output.Length > start)
                        entities.Add(new TelegramEntity("expandable_blockquote", start, output.Length - start));
                }
                else
                {
                    var code = string.Join("\n", body);
                    output.Append(code);
                    if (output.Length > start)
                    {
                        var safeLang = CodeLangRegex().IsMatch(langRaw) ? langRaw : null;
                        entities.Add(new TelegramEntity("pre", start, output.Length - start, Language: safeLang));
                    }
                }
                continue;
            }

            // Markdown 表格 → CJK 显示宽度对齐的等宽 pre 块
            if (LooksLikeTableHeader(lines, i))
            {
                var tableRows = new List<string[]>();
                tableRows.Add(SplitTableRow(line));
                i += 2; // skip header + separator
                while (i < lines.Length && lines[i].Contains('|', StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(lines[i]))
                {
                    tableRows.Add(SplitTableRow(lines[i]));
                    i++;
                }
                if (output.Length > 0) output.Append('\n');
                var start = output.Length;
                output.Append(RenderAlignedTable(tableRows));
                if (output.Length > start)
                    entities.Add(new TelegramEntity("pre", start, output.Length - start));
                continue;
            }

            // 引用块（压平：Telegram 不允许嵌套 blockquote）
            if (trimmedStart.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    var ql = lines[i].TrimStart()[1..];
                    if (ql.StartsWith(' ')) ql = ql[1..];
                    quoteLines.Add(ql);
                    i++;
                }
                if (output.Length > 0) output.Append('\n');
                var start = output.Length;
                RenderInline(string.Join("\n", quoteLines), output, entities, allowNonStyle: false, defuseBareMentions, trustedMentions);
                if (output.Length > start)
                    entities.Add(new TelegramEntity("blockquote", start, output.Length - start));
                continue;
            }

            if (output.Length > 0) output.Append('\n');

            if (HorizontalRuleRegex().IsMatch(line))
            {
                output.Append("———");
            }
            else if (HeadingRegex().Match(line) is { Success: true } hm)
            {
                var start = output.Length;
                RenderInline(hm.Groups["title"].Value.Trim(), output, entities, allowNonStyle: true, defuseBareMentions, trustedMentions);
                if (output.Length > start)
                    entities.Add(new TelegramEntity("bold", start, output.Length - start));
            }
            else if (TaskListRegex().Match(line) is { Success: true } tlm)
            {
                var check = tlm.Groups["mark"].Value is "x" or "X" ? "☑ " : "☐ ";
                output.Append(check);
                RenderInline(tlm.Groups["rest"].Value, output, entities, allowNonStyle: true, defuseBareMentions, trustedMentions);
            }
            else if (BulletListRegex().Match(line) is { Success: true } blm)
            {
                output.Append("• ");
                RenderInline(blm.Groups["rest"].Value, output, entities, allowNonStyle: true, defuseBareMentions, trustedMentions);
            }
            else if (OrderedListRegex().Match(line) is { Success: true } olm)
            {
                output.Append(olm.Groups["num"].Value).Append(". ");
                RenderInline(olm.Groups["rest"].Value, output, entities, allowNonStyle: true, defuseBareMentions, trustedMentions);
            }
            else
            {
                RenderInline(line, output, entities, allowNonStyle: true, defuseBareMentions, trustedMentions);
            }

            i++;
        }

        var finalText = output.ToString();
        AppendBareUrlEntities(finalText, entities);
        var normalized = NormalizeEntities(entities, finalText.Length);
        return new TelegramFormattedMessage(finalText, normalized);
    }

    /// <summary>代理对安全且实体边界安全的 UTF-16 分片（<= 4096）。</summary>
    public static IReadOnlyList<TelegramFormattedMessage> SplitFormatted(
        TelegramFormattedMessage message,
        int maxUtf16Units = TelegramConstants.MaxTextUtf16Units)
    {
        if (string.IsNullOrEmpty(message.Text)) return [];
        if (message.Text.Length <= maxUtf16Units && message.Entities.Count <= TelegramConstants.MaxEntitiesPerMessage)
            return [message];

        var chunks = new List<TelegramFormattedMessage>();
        var text = message.Text;
        var pos = 0;

        while (pos < text.Length)
        {
            var maxEnd = Math.Min(text.Length, pos + maxUtf16Units);
            var end = maxEnd;
            if (end < text.Length)
            {
                // 优先按段落/换行/空白断开
                var split = FindNaturalBreak(text, pos, end);
                if (split > pos) end = split;
                if (end > pos && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                    end--;

                // 不切碎任何实体（尤其是 custom_emoji / text_link / text_mention）
                foreach (var e in message.Entities)
                {
                    if (e.Offset < end && e.Offset + e.Length > end && e.Offset > pos)
                    {
                        end = e.Offset;
                        break;
                    }
                }
                if (end <= pos) end = maxEnd;
                if (end < text.Length && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                    end--;
            }

            var slice = text[pos..end];
            var chunkEntities = new List<TelegramEntity>();
            foreach (var e in message.Entities)
            {
                var eStart = e.Offset;
                var eEnd = e.Offset + e.Length;
                if (eEnd <= pos || eStart >= end) continue;
                var clippedStart = Math.Max(eStart, pos) - pos;
                var clippedEnd = Math.Min(eEnd, end) - pos;
                if (clippedEnd > clippedStart)
                    chunkEntities.Add(e with { Offset = clippedStart, Length = clippedEnd - clippedStart });
            }

            chunks.Add(new TelegramFormattedMessage(slice, NormalizeEntities(chunkEntities, slice.Length)));
            pos = end;
            while (pos < text.Length && text[pos] == '\n' && pos > 0 && text[pos - 1] == '\n')
                pos++;
        }

        return chunks;
    }

    public static IReadOnlyList<string> SplitPlain(string text, int maxUtf16Units = TelegramConstants.MaxTextUtf16Units)
    {
        if (string.IsNullOrEmpty(text)) return [];
        var list = new List<string>();
        var pos = 0;
        while (pos < text.Length)
        {
            var end = Math.Min(text.Length, pos + maxUtf16Units);
            if (end < text.Length)
            {
                var natural = FindNaturalBreak(text, pos, end);
                if (natural > pos) end = natural;
                if (end > pos && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end]))
                    end--;
            }
            list.Add(text[pos..end]);
            pos = end;
        }
        return list;
    }

    private static void RenderInline(
        string input,
        StringBuilder output,
        List<TelegramEntity> entities,
        bool allowNonStyle,
        bool defuseBareMentions,
        IReadOnlyDictionary<string, long>? trustedMentions)
    {
        var i = 0;
        while (i < input.Length)
        {
            // 行内代码 `...`
            if (input[i] == '`')
            {
                var close = input.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    var start = output.Length;
                    output.Append(input, i + 1, close - i - 1);
                    if (allowNonStyle)
                        entities.Add(new TelegramEntity("code", start, output.Length - start));
                    i = close + 1;
                    continue;
                }
            }

            // 链接 [label](url)
            if (input[i] == '[')
            {
                var mid = input.IndexOf("](", i + 1, StringComparison.Ordinal);
                if (mid > i)
                {
                    var closeParen = input.IndexOf(')', mid + 2);
                    if (closeParen > mid + 2)
                    {
                        var label = input[(i + 1)..mid];
                        var url = input[(mid + 2)..closeParen].Trim();
                        if (IsSafePublicHttpUrl(url))
                        {
                            var start = output.Length;
                            output.Append(label);
                            if (allowNonStyle && output.Length > start)
                                entities.Add(new TelegramEntity("text_link", start, output.Length - start, Url: url));
                            else if (!allowNonStyle)
                                output.Append(" (").Append(url).Append(')');
                            i = closeParen + 1;
                            continue;
                        }
                    }
                }
            }

            // 样式分隔符：** / __ / ~~ / || / * / _
            if (TryConsumeSpan(input, i, "**", "bold", output, entities, allowNonStyle, defuseBareMentions, trustedMentions, out var next)) { i = next; continue; }
            if (TryConsumeSpan(input, i, "__", "underline", output, entities, allowNonStyle, defuseBareMentions, trustedMentions, out next)) { i = next; continue; }
            if (TryConsumeSpan(input, i, "~~", "strikethrough", output, entities, allowNonStyle, defuseBareMentions, trustedMentions, out next)) { i = next; continue; }
            if (TryConsumeSpan(input, i, "||", "spoiler", output, entities, allowNonStyle, defuseBareMentions, trustedMentions, out next)) { i = next; continue; }
            if (TryConsumeSpan(input, i, "*", "italic", output, entities, allowNonStyle, defuseBareMentions, trustedMentions, out next)) { i = next; continue; }

            // 可信 @mention → text_mention（Bot API 忽略输入 mention 实体）；其余 @ 插入 U+2060 防误 ping
            if (input[i] == '@' && (i == 0 || !IsLeftMentionBlocker(input[i - 1])))
            {
                var uEnd = i + 1;
                while (uEnd < input.Length && (char.IsAsciiLetterOrDigit(input[uEnd]) || input[uEnd] == '_'))
                    uEnd++;
                if (uEnd > i + 1)
                {
                    var handle = input[(i + 1)..uEnd];
                    if (trustedMentions is not null && trustedMentions.TryGetValue(handle, out var uid) && allowNonStyle)
                    {
                        var start = output.Length;
                        output.Append('@').Append(handle);
                        entities.Add(new TelegramEntity("text_mention", start, output.Length - start, UserId: uid));
                        if (uEnd < input.Length && !char.IsWhiteSpace(input[uEnd]) && !IsPunctuationChar(input[uEnd]))
                            output.Append(' ');
                    }
                    else if (defuseBareMentions)
                    {
                        output.Append('@').Append(WordJoiner).Append(handle);
                    }
                    else
                    {
                        output.Append('@').Append(handle);
                    }
                    i = uEnd;
                    continue;
                }
            }

            output.Append(input[i]);
            i++;
        }
    }

    private static bool TryConsumeSpan(
        string input,
        int startIdx,
        string marker,
        string entityType,
        StringBuilder output,
        List<TelegramEntity> entities,
        bool allowNonStyle,
        bool defuseBareMentions,
        IReadOnlyDictionary<string, long>? trustedMentions,
        out int nextIdx)
    {
        nextIdx = startIdx;
        if (!input.AsSpan(startIdx).StartsWith(marker.AsSpan(), StringComparison.Ordinal))
            return false;
        var close = input.IndexOf(marker, startIdx + marker.Length, StringComparison.Ordinal);
        if (close <= startIdx + marker.Length) return false;
        var inner = input[(startIdx + marker.Length)..close];
        var outStart = output.Length;
        RenderInline(inner, output, entities, allowNonStyle, defuseBareMentions, trustedMentions);
        if (output.Length > outStart)
            entities.Add(new TelegramEntity(entityType, outStart, output.Length - outStart));
        nextIdx = close + marker.Length;
        return true;
    }

    private static void AppendBareUrlEntities(string text, List<TelegramEntity> entities)
    {
        foreach (Match m in BareUrlRegex().Matches(text))
        {
            var start = m.Index;
            var end = TrimUrlEnd(text, m.Index, m.Index + m.Length);
            if (end <= start) continue;
            var hasScheme = m.Groups["scheme"].Success;
            if (!hasScheme && !CommonTlds.Contains(m.Groups["tld"].Value)) continue;

            if (start > 0 && text[start - 1] < 128 && (char.IsAsciiLetterOrDigit(text[start - 1]) || ".-@/:_".Contains(text[start - 1])))
                continue;

            var beforeCjk = start > 0 && text[start - 1] >= 128 && !char.IsWhiteSpace(text[start - 1]);
            var afterCjk = end < text.Length && text[end] >= 128 && !char.IsWhiteSpace(text[end]);
            if (!beforeCjk && !afterCjk) continue;

            var length = end - start;
            if (IsUrlBlocked(entities, start, length)) continue;
            entities.Add(new TelegramEntity("text_link", start, length, Url: text[start..end]));
        }
    }

    private static bool IsUrlBlocked(List<TelegramEntity> entities, int offset, int length)
    {
        var end = offset + length;
        foreach (var e in entities)
        {
            var eEnd = e.Offset + e.Length;
            if (eEnd <= offset || e.Offset >= end) continue;
            if (e.Type is "code" or "pre" or "text_link" or "text_mention" or "mention")
                return true;
        }
        return false;
    }

    private static List<TelegramEntity> NormalizeEntities(List<TelegramEntity> raw, int textLength)
    {
        // 剧透优先于 code/pre（Diana 安全经验），禁止格式包裹在 code/pre 内（spoiler 除外）
        var filtered = new List<TelegramEntity>(raw.Count);
        var valid = raw
            .Where(e => e.Offset >= 0 && e.Length > 0 && e.Offset + e.Length <= textLength)
            .Distinct()
            .OrderBy(e => e.Offset)
            .ThenByDescending(e => e.Length)
            .ThenBy(e => e.Type == "spoiler" ? 0 : e.Type is "code" or "pre" ? 1 : 2)
            .ToArray();

        foreach (var e in valid)
        {
            if (e.Type is not "code" and not "pre" and not "spoiler" &&
                filtered.Any(x => x.Type is "code" or "pre" && Overlaps(x, e)))
                continue;

            if (e.Type is "code" or "pre")
                filtered.RemoveAll(x => x.Type is not "spoiler" and not "blockquote" and not "expandable_blockquote" && Overlaps(x, e) && x.Type is not "code" and not "pre");

            if (filtered.Any(x => PartialOverlap(x, e)))
                continue;

            // 先保留关键导航/安全实体，再截断至 Telegram 100 实体上限
            filtered.Add(e);
        }

        if (filtered.Count > TelegramConstants.MaxEntitiesPerMessage)
        {
            filtered = filtered
                .OrderByDescending(e => e.Type is "text_mention" or "spoiler" or "text_link" or "pre" or "code" ? 1 : 0)
                .ThenBy(e => e.Offset)
                .Take(TelegramConstants.MaxEntitiesPerMessage)
                .OrderBy(e => e.Offset)
                .ThenByDescending(e => e.Length)
                .ToList();
        }
        return filtered;
    }

    private static bool Overlaps(TelegramEntity a, TelegramEntity b) =>
        a.Offset < b.Offset + b.Length && b.Offset < a.Offset + a.Length;

    private static bool PartialOverlap(TelegramEntity a, TelegramEntity b)
    {
        if (!Overlaps(a, b)) return false;
        var aContainsB = a.Offset <= b.Offset && a.Offset + a.Length >= b.Offset + b.Length;
        var bContainsA = b.Offset <= a.Offset && b.Offset + b.Length >= a.Offset + a.Length;
        return !aContainsB && !bContainsA;
    }

    private static int TrimUrlEnd(string text, int start, int end)
    {
        while (end > start)
        {
            var last = text[end - 1];
            if (".:;,('?!`\"".Contains(last)) { end--; continue; }
            if (last == ')' && text[start..end].Count(c => c == '(') < text[start..end].Count(c => c == ')')) { end--; continue; }
            break;
        }
        return end;
    }

    private static bool LooksLikeTableHeader(string[] lines, int idx)
    {
        if (idx + 1 >= lines.Length) return false;
        var header = lines[idx];
        var sep = lines[idx + 1].Trim();
        return header.Contains('|', StringComparison.Ordinal) &&
               sep.Contains('-', StringComparison.Ordinal) &&
               sep.All(c => c is '|' or '-' or ':' or ' ' or '\t');
    }

    private static string[] SplitTableRow(string line)
    {
        var trimmed = line.Trim().Trim('|');
        return trimmed.Split('|').Select(c => c.Trim()).ToArray();
    }

    private static string RenderAlignedTable(List<string[]> rows)
    {
        var cols = rows.Max(r => r.Length);
        var widths = new int[cols];
        foreach (var r in rows)
        {
            for (var c = 0; c < cols; c++)
            {
                var cell = c < r.Length ? r[c] : string.Empty;
                widths[c] = Math.Max(widths[c], DisplayWidth(cell));
            }
        }

        var sb = new StringBuilder();
        for (var rIdx = 0; rIdx < rows.Count; rIdx++)
        {
            var r = rows[rIdx];
            for (var c = 0; c < cols; c++)
            {
                if (c > 0) sb.Append(" │ ");
                var cell = c < r.Length ? r[c] : string.Empty;
                sb.Append(cell);
                var pad = widths[c] - DisplayWidth(cell);
                if (pad > 0) sb.Append(' ', pad);
            }
            if (rIdx == 0 && rows.Count > 1)
            {
                sb.Append('\n');
                for (var c = 0; c < cols; c++)
                {
                    if (c > 0) sb.Append("─┼─");
                    sb.Append('─', Math.Max(1, widths[c]));
                }
            }
            if (rIdx + 1 < rows.Count) sb.Append('\n');
        }
        return sb.ToString();
    }

    private static int DisplayWidth(string s)
    {
        var w = 0;
        foreach (var rune in s.EnumerateRunes())
            w += rune.Value >= 0x1100 ? 2 : 1;
        return w;
    }

    private static int FindNaturalBreak(string text, int start, int maxEnd)
    {
        var para = text.LastIndexOf("\n\n", maxEnd - 1, maxEnd - start, StringComparison.Ordinal);
        if (para > start) return para + 2;
        var nl = text.LastIndexOf('\n', maxEnd - 1, maxEnd - start);
        if (nl > start) return nl + 1;
        for (var i = maxEnd - 1; i > start; i--)
        {
            if (text[i] is '。' or '！' or '？' or '.' or '!' or '?' or ' ')
                return i + 1;
        }
        return maxEnd;
    }

    private static bool IsSafePublicHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" &&
        string.IsNullOrEmpty(uri.UserInfo);

    private static bool IsLeftMentionBlocker(char c) =>
        c < 128 && (char.IsAsciiLetterOrDigit(c) || "/.:@-_".Contains(c));

    private static bool IsPunctuationChar(char c) => char.IsPunctuation(c);
}
