using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Amadeus.Telegram;

/// <summary>
/// 归档消息渲染器（源自 pi-extension-telegram-agent serialize.ts）：
/// 格式：[HH:mm:ss] #id 名字 (@username|uN · bot · tag:x) ↪ #rid @who "快照" quote="...": 正文 [媒体] (edited)
/// 自动排除控制命令消息，并按天插入 --- YYYY-MM-DD --- 分隔线。
/// </summary>
public static class TelegramMessageRenderer
{
    public static string Render(
        TelegramArchiveStore archive,
        IReadOnlyList<ArchivedMessageRow> rows,
        int maxCharsPerLine = 2000,
        TimeZoneInfo? timeZone = null)
    {
        ArgumentNullException.ThrowIfNull(archive);
        if (rows.Count == 0) return string.Empty;

        var tz = timeZone ?? TimeZoneInfo.Local;
        var seen = new HashSet<long>();
        var lastDay = string.Empty;
        var lines = new List<string>(rows.Count);

        foreach (var m in rows)
        {
            if (archive.IsControlMessage(m.ChatId, m.MessageId)) continue;
            var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(m.DateUnix), tz);
            var day = local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var time = local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

            var name = !string.IsNullOrWhiteSpace(m.DisplayName)
                ? m.DisplayName!
                : m.SenderId?.ToString(CultureInfo.InvariantCulture) ?? "?";
            var handle = !string.IsNullOrWhiteSpace(m.Username)
                ? "@" + m.Username
                : m.SenderId is { } sid ? archive.GetOrCreateAlias(m.ChatId, sid) : string.Empty;

            var metaParts = new List<string>();
            if (handle.Length > 0) metaParts.Add(handle);
            if (m.IsBot) metaParts.Add("bot");
            if (!string.IsNullOrWhiteSpace(m.SenderTag)) metaParts.Add("tag:" + m.SenderTag);
            var who = metaParts.Count > 0 ? $"{name} ({string.Join(" · ", metaParts)})" : name;

            var bodyParts = new List<string>();
            var text = !string.IsNullOrEmpty(m.Text) ? m.Text : m.Caption;
            if (!string.IsNullOrEmpty(text)) bodyParts.Add(text);
            if (!string.IsNullOrEmpty(m.MediaJson)) bodyParts.Add(FormatMediaJson(m.MediaJson));
            if (m.EditDateUnix.HasValue) bodyParts.Add("(edited)");

            var replyPart = FormatReplyPart(archive, m, seen);
            var sb = new StringBuilder();
            if (day != lastDay)
            {
                sb.Append("--- ").Append(day).Append(" ---\n");
                lastDay = day;
            }
            sb.Append('[').Append(time).Append("] #").Append(m.MessageId).Append(' ').Append(who).Append(replyPart).Append(':');
            var body = BoundUtf16(string.Join(" ", bodyParts), Math.Max(64, maxCharsPerLine - sb.Length));
            if (body.Length > 0) sb.Append(' ').Append(body);
            lines.Add(sb.ToString());
            seen.Add(m.MessageId);
        }

        return string.Join("\n", lines);
    }

    private static string FormatReplyPart(TelegramArchiveStore archive, ArchivedMessageRow m, HashSet<long> seen)
    {
        if (m.ReplyToMessageId is not { } rid) return string.Empty;
        var anchor = $" ↪ #{rid}";
        if (archive.IsControlMessage(m.ChatId, rid)) return anchor;

        var sb = new StringBuilder(anchor);
        if (!seen.Contains(rid))
        {
            if (!string.IsNullOrEmpty(m.ReplySnapshotJson))
            {
                try
                {
                    var snap = JsonSerializer.Deserialize<TelegramReplySnapshot>(m.ReplySnapshotJson);
                    if (snap is not null)
                    {
                        var label = !string.IsNullOrEmpty(snap.Username) ? "@" + snap.Username : snap.DisplayName ?? "?";
                        sb.Append(' ').Append(label);
                        if (!string.IsNullOrWhiteSpace(snap.Text))
                            sb.Append(" \"").Append(BoundUtf16(Flatten(snap.Text), 100)).Append('"');
                        else if (snap.Media is not null)
                            sb.Append(' ').Append(snap.Media.FormatTag());
                    }
                }
                catch { }
            }
            else if (archive.GetMessage(m.ChatId, rid) is { } parent)
            {
                var label = !string.IsNullOrEmpty(parent.Username) ? "@" + parent.Username : parent.DisplayName ?? "?";
                sb.Append(' ').Append(label);
                var pt = parent.Text ?? parent.Caption;
                if (!string.IsNullOrWhiteSpace(pt))
                    sb.Append(" \"").Append(BoundUtf16(Flatten(pt), 100)).Append('"');
                else if (!string.IsNullOrEmpty(parent.MediaJson))
                    sb.Append(' ').Append(FormatMediaJson(parent.MediaJson));
            }
            else
            {
                sb.Append(" (原消息不可见)");
            }
        }

        if (!string.IsNullOrEmpty(m.QuoteJson))
        {
            try
            {
                using var qdoc = JsonDocument.Parse(m.QuoteJson);
                var qt = TelegramRichProjector.ProjectQuoteText(qdoc.RootElement);
                if (!string.IsNullOrWhiteSpace(qt))
                    sb.Append(" quote=\"").Append(BoundUtf16(Flatten(qt), 120)).Append('"');
            }
            catch { }
        }
        return sb.ToString();
    }

    private static string FormatMediaJson(string rawJson)
    {
        try
        {
            var desc = JsonSerializer.Deserialize<TelegramMediaDescriptor>(rawJson);
            return desc?.FormatTag() ?? "[media]";
        }
        catch
        {
            return "[media]";
        }
    }

    private static string Flatten(string value) =>
        value.Replace('\r', ' ').Replace('\n', ' ').Trim();

    public static string BoundUtf16(string value, int maxUnits)
    {
        if (value.Length <= maxUnits) return value;
        if (maxUnits <= 12) return TrimSurrogateSafe(value, maxUnits);
        return TrimSurrogateSafe(value, maxUnits - 12) + "\n[truncated]";
    }

    private static string TrimSurrogateSafe(string value, int maxUnits)
    {
        var end = Math.Clamp(maxUnits, 0, value.Length);
        if (end > 0 && end < value.Length && char.IsHighSurrogate(value[end - 1]) && char.IsLowSurrogate(value[end]))
            end--;
        return value[..end];
    }
}
