using System.Text.Json;

namespace Amadeus.Telegram;

/// <summary>
/// 白名单结构化 JSONL 日志（源自 pi-extension-telegram-agent）：
/// 只允许有限数值或预设的 category/reason/outcome 字符串进入日志字段，从类型与规则上杜绝正文、提示词、URL 与令牌泄漏。
/// </summary>
public sealed class TelegramLog
{
    private const long MaxLogFileBytes = 8 * 1024 * 1024;
    private static readonly HashSet<string> AllowedCategories = new(StringComparer.Ordinal)
    {
        "timeout", "network", "error", "ssl", "rate_limit", "auth", "conflict", "logged_out",
        "bad_payload", "permanent", "unsupported", "parse", "forbidden", "missing_ffmpeg",
        "webhook_set", "privacy_mode", "stale", "updates", "empty", "ok", "dry_spell",
        "private", "group", "supergroup", "forum", "channel", "command", "callback",
        "mention", "reply", "name", "probability", "nobody", "bot_suppressed", "unlisted",
    };

    private static readonly HashSet<string> AllowedStringKeys = new(StringComparer.Ordinal)
    {
        "category", "reason", "outcome", "kind", "scope", "method", "mode",
    };

    private readonly Action<string> _sink;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Lock _gate = new();

    public TelegramLog(Action<string>? sink = null, Func<DateTimeOffset>? clock = null)
    {
        _sink = sink ?? (_ => { });
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public static TelegramLog CreateRotatingFile(string filePath, Func<DateTimeOffset>? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var fileLock = new Lock();
        return new TelegramLog(line =>
        {
            lock (fileLock)
            {
                try
                {
                    if (File.Exists(full) && new FileInfo(full).Length >= MaxLogFileBytes)
                    {
                        var backup = full + ".1";
                        File.Move(full, backup, overwrite: true);
                    }
                    File.AppendAllText(full, line);
                }
                catch
                {
                    // 日志写失败不能打断 IM 收发循环
                }
            }
        }, clock);
    }

    public void Info(string component, string evt, IReadOnlyDictionary<string, object?>? fields = null) =>
        Write("info", component, evt, fields);

    public void Warn(string component, string evt, IReadOnlyDictionary<string, object?>? fields = null) =>
        Write("warn", component, evt, fields);

    public void Error(string component, string evt, IReadOnlyDictionary<string, object?>? fields = null) =>
        Write("error", component, evt, fields);

    private void Write(string level, string component, string evt, IReadOnlyDictionary<string, object?>? rawFields)
    {
        try
        {
            var safeFields = new Dictionary<string, object>(StringComparer.Ordinal);
            if (rawFields is not null)
            {
                foreach (var (key, value) in rawFields)
                {
                    if (safeFields.Count >= 24) break;
                    if (value is null) continue;
                    switch (value)
                    {
                        case bool b:
                            safeFields[key] = b;
                            break;
                        case int i:
                            safeFields[key] = i;
                            break;
                        case long l:
                            safeFields[key] = l;
                            break;
                        case double d when double.IsFinite(d):
                            safeFields[key] = d;
                            break;
                        case float f when float.IsFinite(f):
                            safeFields[key] = f;
                            break;
                        case string s when AllowedStringKeys.Contains(key) && AllowedCategories.Contains(s):
                            safeFields[key] = s;
                            break;
                    }
                }
            }

            var line = JsonSerializer.Serialize(new
            {
                schema = 1,
                ts = _clock().UtcDateTime.ToString("O"),
                level,
                component,
                @event = evt,
                fields = safeFields,
            }) + "\n";

            lock (_gate) _sink(line);
        }
        catch
        {
            // 诊断日志绝不破坏业务主链路
        }
    }
}
