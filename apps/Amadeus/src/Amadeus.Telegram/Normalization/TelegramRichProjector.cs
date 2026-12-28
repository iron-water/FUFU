using System.Text;
using System.Text.Json;

namespace Amadeus.Telegram;

/// <summary>
/// Bot API 10.1–10.5 Rich Message 有界确定性纯文本投影器（源自 pi-extension-telegram-agent ingest.ts + quote-bot）：
/// - 硬上限：32,768 码点、500 块、4,096 节点、深度 16、原始 JSON 256 KiB；
/// - 覆盖 paragraph/heading/pre/footer/thinking/divider/mathematical_expression/list(含复选框)/blockquote/pullquote/table/details/buttons/媒体块；
/// - 同时支持 Bot API 10.5 quote.rich_texts[]（当 quote.text 为空时）。
/// </summary>
public static class TelegramRichProjector
{
    public const int MaxChars = 32_768;
    public const int MaxBlocks = 500;
    public const int MaxNodes = 4_096;
    public const int MaxDepth = 16;
    public const int MaxRawJsonBytes = 256 * 1024;
    public const string TruncatedMarker = "[rich message truncated]";
    public const string UnavailableMarker = "[rich message unavailable]";

    private static readonly HashSet<string> MediaBlocks = new(StringComparer.Ordinal)
    {
        "animation", "audio", "document", "photo", "video", "voice_note", "map",
    };

    private static readonly string[] UnknownKeys =
    [
        "text", "expression", "summary", "title", "description", "alternative_text",
        "caption", "credit", "label", "content", "children", "blocks", "items",
        "cells", "button", "buttons",
    ];

    private sealed class State
    {
        public int Nodes;
        public int Blocks;
        public bool Truncated;
    }

    public static string Project(JsonElement richMessage)
    {
        var st = new State();
        var text = string.Empty;
        if (richMessage.ValueKind == JsonValueKind.Object &&
            richMessage.TryGetProperty("blocks", out var blocks) &&
            blocks.ValueKind == JsonValueKind.Array)
        {
            if (Enter(0, st, isBlock: false))
                text = RenderBlocks(blocks, 1, st);
        }
        else if (richMessage.ValueKind == JsonValueKind.Object)
        {
            if (Enter(0, st, isBlock: false))
                text = RenderUnknown(richMessage, 1, st, "\n");
        }

        text = text.Trim('\n');
        if (text.Length == 0 && !st.Truncated) text = UnavailableMarker;
        if (st.Truncated)
        {
            var sep = text.Length > 0 ? "\n" : string.Empty;
            var lim = Math.Max(0, MaxChars - sep.Length - TruncatedMarker.Length);
            text = TakeCodePoints(text, lim, out _) + sep + TruncatedMarker;
        }
        return text;
    }

    /// <summary>提取 quote 文本：优先 quote.text，为空时回退 Bot API 10.5 quote.rich_texts[]。</summary>
    public static string? ProjectQuoteText(JsonElement quote)
    {
        if (quote.ValueKind != JsonValueKind.Object) return null;
        if (quote.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
        {
            var str = t.GetString();
            if (!string.IsNullOrEmpty(str)) return str;
        }

        if (quote.TryGetProperty("rich_texts", out var richTexts) && richTexts.ValueKind == JsonValueKind.Array)
        {
            var st = new State();
            var parts = new List<string>();
            foreach (var item in richTexts.EnumerateArray())
            {
                if (st.Truncated) break;
                var rendered = RenderInline(item, 1, st);
                if (!string.IsNullOrEmpty(rendered)) parts.Add(rendered);
            }
            var joined = string.Join("\n", parts).Trim();
            if (joined.Length > 0) return joined;
        }

        return null;
    }

    public static string BoundRawJson(JsonElement element)
    {
        var raw = element.GetRawText();
        var bytes = Encoding.UTF8.GetByteCount(raw);
        if (bytes > MaxRawJsonBytes)
            return JsonSerializer.Serialize(new { truncated = true, reason = "raw_bytes", raw_bytes = bytes });
        return raw;
    }

    private static bool Enter(int depth, State st, bool isBlock)
    {
        if (depth > MaxDepth || ++st.Nodes > MaxNodes || (isBlock && ++st.Blocks > MaxBlocks))
        {
            st.Truncated = true;
            return false;
        }
        return true;
    }

    private static string RenderInline(JsonElement v, int depth, State st)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.String:
                return BoundString(v.GetString() ?? string.Empty, st);
            case JsonValueKind.Array:
            {
                if (!Enter(depth, st, false)) return string.Empty;
                var parts = new List<string>();
                foreach (var item in v.EnumerateArray())
                {
                    if (st.Truncated) break;
                    parts.Add(RenderInline(item, depth + 1, st));
                }
                return JoinLimited(parts, string.Empty, st);
            }
            case JsonValueKind.Object:
            {
                if (!Enter(depth, st, false)) return string.Empty;
                var type = GetString(v, "type");
                if (type == "anchor") return string.Empty;
                if (v.TryGetProperty("text", out var text))
                    return RenderInline(text, depth + 1, st);
                if (type == "button" && v.TryGetProperty("button", out var btn) && btn.ValueKind == JsonValueKind.Object && btn.TryGetProperty("text", out var btnText))
                    return RenderInline(btnText, depth + 1, st);
                if (GetString(v, "expression") is { } expr)
                    return BoundString(expr, st);
                if (GetString(v, "alternative_text") is { } alt)
                    return BoundString(alt, st);
                return RenderUnknown(v, depth + 1, st, string.Empty);
            }
            default:
                return string.Empty;
        }
    }

    private static string RenderCaption(JsonElement v, int depth, State st)
    {
        if (v.ValueKind != JsonValueKind.Object) return RenderInline(v, depth, st);
        if (!Enter(depth, st, false)) return string.Empty;
        var t = v.TryGetProperty("text", out var te) ? RenderInline(te, depth + 1, st) : string.Empty;
        var c = v.TryGetProperty("credit", out var ce) ? RenderInline(ce, depth + 1, st) : string.Empty;
        return JoinLimited([t, c], " — ", st);
    }

    private static string RenderBlocks(JsonElement v, int depth, State st)
    {
        if (v.ValueKind != JsonValueKind.Array) return RenderBlock(v, depth, st);
        if (!Enter(depth, st, false)) return string.Empty;
        var parts = new List<string>();
        foreach (var item in v.EnumerateArray())
        {
            if (st.Truncated) break;
            parts.Add(RenderBlock(item, depth + 1, st));
        }
        return JoinLimited(parts, "\n", st);
    }

    private static string RenderListItem(JsonElement v, int depth, State st)
    {
        if (v.ValueKind != JsonValueKind.Object || !Enter(depth, st, false)) return string.Empty;
        var body = v.TryGetProperty("blocks", out var b) ? RenderBlocks(b, depth + 1, st) : string.Empty;
        var rawLabel = GetString(v, "label");
        var label = string.IsNullOrWhiteSpace(rawLabel) ? "-" : rawLabel.Trim();
        var lr = TakeCodePoints(label, 64, out var labelDone);
        if (!labelDone) st.Truncated = true;
        var hasCheckbox = v.TryGetProperty("has_checkbox", out var hc) && hc.ValueKind == JsonValueKind.True;
        var isChecked = v.TryGetProperty("is_checked", out var ic) && ic.ValueKind == JsonValueKind.True;
        var box = hasCheckbox ? (isChecked ? "[x] " : "[ ] ") : string.Empty;
        var prefix = $"{lr} {box}";
        if (body.Length == 0) return prefix.TrimEnd();
        var lines = body.Split('\n').Select((line, idx) => idx == 0 ? prefix + line : "  " + line);
        return JoinLimited(lines, "\n", st);
    }

    private static string RenderBlock(JsonElement v, int depth, State st)
    {
        if (v.ValueKind is JsonValueKind.String or JsonValueKind.Array)
            return RenderInline(v, depth, st);
        if (v.ValueKind != JsonValueKind.Object || !Enter(depth, st, true))
            return string.Empty;

        var type = GetString(v, "type") ?? string.Empty;
        switch (type)
        {
            case "paragraph":
            case "heading":
            case "pre":
            case "footer":
            case "thinking":
                return v.TryGetProperty("text", out var t) ? RenderInline(t, depth + 1, st) : string.Empty;
            case "divider":
                return "---";
            case "mathematical_expression":
                return GetString(v, "expression") is { } expr ? BoundString(expr, st) : string.Empty;
            case "anchor":
                return string.Empty;
            case "list":
            {
                if (!v.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) return string.Empty;
                var listParts = new List<string>();
                foreach (var item in items.EnumerateArray())
                {
                    if (st.Truncated) break;
                    listParts.Add(RenderListItem(item, depth + 1, st));
                }
                return JoinLimited(listParts, "\n", st);
            }
            case "blockquote":
            case "expandable_blockquote":
            {
                var q = v.TryGetProperty("blocks", out var b) ? RenderBlocks(b, depth + 1, st) : string.Empty;
                var c = v.TryGetProperty("credit", out var cr) ? RenderInline(cr, depth + 1, st) : string.Empty;
                return JoinLimited([q.Length > 0 ? PrefixLines(q, "> ") : string.Empty, c.Length > 0 ? "— " + c : string.Empty], "\n", st);
            }
            case "pullquote":
            {
                var q = v.TryGetProperty("text", out var qt) ? RenderInline(qt, depth + 1, st) : string.Empty;
                var c = v.TryGetProperty("credit", out var cr) ? RenderInline(cr, depth + 1, st) : string.Empty;
                return JoinLimited([q.Length > 0 ? PrefixLines(q, "> ") : string.Empty, c.Length > 0 ? "— " + c : string.Empty], "\n", st);
            }
            case "collage":
            case "slideshow":
            {
                var body = v.TryGetProperty("blocks", out var b) ? RenderBlocks(b, depth + 1, st) : string.Empty;
                var cap = v.TryGetProperty("caption", out var c) ? RenderCaption(c, depth + 1, st) : string.Empty;
                return JoinLimited([body, cap], "\n", st);
            }
            case "table":
                return RenderTable(v, depth + 1, st);
            case "details":
            {
                var sum = v.TryGetProperty("summary", out var s) ? RenderInline(s, depth + 1, st) : string.Empty;
                var body = v.TryGetProperty("blocks", out var b) ? RenderBlocks(b, depth + 1, st) : string.Empty;
                return JoinLimited([sum, body], "\n", st);
            }
            case "buttons":
            {
                if (!v.TryGetProperty("buttons", out var btns) || btns.ValueKind != JsonValueKind.Array) return string.Empty;
                var labels = new List<string>();
                foreach (var b in btns.EnumerateArray())
                {
                    if (st.Truncated) break;
                    if (b.ValueKind == JsonValueKind.Object && Enter(depth + 1, st, false) && b.TryGetProperty("text", out var bt))
                        labels.Add(RenderInline(bt, depth + 2, st));
                }
                return JoinLimited(labels, " | ", st);
            }
            default:
                if (MediaBlocks.Contains(type))
                {
                    var cap = v.TryGetProperty("caption", out var c) ? RenderCaption(c, depth + 1, st) : string.Empty;
                    return cap.Length > 0 ? cap : $"[{type}]";
                }
                return RenderUnknown(v, depth + 1, st, "\n");
        }
    }

    private static string RenderTable(JsonElement v, int depth, State st)
    {
        var parts = new List<string>();
        if (v.TryGetProperty("caption", out var cap))
            parts.Add(RenderInline(cap, depth, st));
        if (v.TryGetProperty("cells", out var cells) && cells.ValueKind == JsonValueKind.Array && Enter(depth, st, false))
        {
            foreach (var row in cells.EnumerateArray())
            {
                if (st.Truncated) break;
                if (row.ValueKind != JsonValueKind.Array || !Enter(depth + 1, st, false)) continue;
                var cols = new List<string>();
                foreach (var cell in row.EnumerateArray())
                {
                    if (st.Truncated) break;
                    if (cell.ValueKind == JsonValueKind.Object && Enter(depth + 2, st, false) && cell.TryGetProperty("text", out var ct))
                        cols.Add(RenderInline(ct, depth + 3, st).Replace("\n", " ", StringComparison.Ordinal).Trim());
                    else
                        cols.Add(string.Empty);
                }
                parts.Add(JoinLimited(cols, " | ", st));
            }
        }
        return JoinLimited(parts, "\n", st);
    }

    private static string RenderUnknown(JsonElement v, int depth, State st, string sep)
    {
        var parts = new List<string>();
        foreach (var key in UnknownKeys)
        {
            if (st.Truncated) break;
            if (!v.TryGetProperty(key, out var val)) continue;
            parts.Add(key switch
            {
                "caption" => RenderCaption(val, depth + 1, st),
                "blocks" => RenderBlocks(val, depth + 1, st),
                _ => RenderInline(val, depth + 1, st),
            });
        }
        return JoinLimited(parts, sep, st);
    }

    private static string BoundString(string value, State st)
    {
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var res = TakeCodePoints(normalized, MaxChars, out var done);
        if (!done) st.Truncated = true;
        return res;
    }

    private static string JoinLimited(IEnumerable<string> values, string sep, State st)
    {
        var sb = new StringBuilder();
        var count = 0;
        foreach (var val in values)
        {
            if (string.IsNullOrEmpty(val)) continue;
            foreach (var part in new[] { count > 0 ? sep : string.Empty, val })
            {
                if (part.Length == 0) continue;
                var taken = TakeCodePoints(part, MaxChars - count, out var done);
                sb.Append(taken);
                count += CountCodePoints(taken);
                if (!done)
                {
                    st.Truncated = true;
                    return sb.ToString();
                }
            }
        }
        return sb.ToString();
    }

    private static string PrefixLines(string value, string prefix) =>
        string.Join("\n", value.Split('\n').Select(line => prefix + line));

    private static string TakeCodePoints(string value, int limit, out bool complete)
    {
        if (limit <= 0)
        {
            complete = value.Length == 0;
            return string.Empty;
        }
        var cp = 0;
        var utf16 = 0;
        while (utf16 < value.Length)
        {
            if (cp >= limit)
            {
                complete = false;
                return value[..utf16];
            }
            var step = char.IsHighSurrogate(value[utf16]) && utf16 + 1 < value.Length && char.IsLowSurrogate(value[utf16 + 1]) ? 2 : 1;
            utf16 += step;
            cp++;
        }
        complete = true;
        return value;
    }

    private static int CountCodePoints(string value)
    {
        var cp = 0;
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                i++;
            cp++;
        }
        return cp;
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
}
