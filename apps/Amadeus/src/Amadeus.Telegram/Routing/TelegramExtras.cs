using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Amadeus.Telegram;

/// <summary>
/// 紧凑 inline keyboard callback_data 注册表（源自 AstrBot button_callbacks，修复缺失 chat/user 绑定漏洞）：
/// 生成 &lt;= 64 UTF-8 字节的短令牌，绑定 chat_id + user_id，过期令牌保留 24 小时用于友好提示。
/// </summary>
public sealed class TelegramCallbackRegistry
{
    private readonly TelegramArchiveStore _archive;
    private readonly Func<DateTimeOffset> _now;

    public TelegramCallbackRegistry(TelegramArchiveStore archive, Func<DateTimeOffset>? now = null)
    {
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public string Register(string actionId, string payloadJson, long chatId, long userId, TimeSpan? ttl = null)
    {
        var exp = ttl.HasValue ? _now() + ttl.Value : (DateTimeOffset?)null;
        var hashInput = Encoding.UTF8.GetBytes($"{actionId}|{chatId}|{userId}|{payloadJson}|{exp?.ToUnixTimeSeconds()}");
        var token = "tg:" + Convert.ToHexStringLower(SHA256.HashData(hashInput))[..24];
        _archive.SaveButtonCallback(token, actionId, payloadJson, chatId, userId, exp);
        return token;
    }

    public (string Status, string? ActionId, string? PayloadJson) Resolve(string token, long chatId, long userId)
    {
        var entry = _archive.LookupButtonCallback(token);
        if (entry is null) return ("unknown", null, null);
        if (entry.Value.ChatId != chatId || entry.Value.UserId != userId)
            return ("forbidden", null, null);
        if (entry.Value.ExpiresAtUnix is { } exp && _now().ToUnixTimeSeconds() > exp)
            return ("expired", null, null);
        return ("ok", entry.Value.ActionId, entry.Value.PayloadJson);
    }
}

/// <summary>Telegram Mini App initData HMAC-SHA256 验签器（源自 kmua-bot）。</summary>
public static class TelegramInitDataValidator
{
    public static bool Validate(string initData, string botToken, TimeSpan? maxAge = null, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(initData) || string.IsNullOrWhiteSpace(botToken))
            return false;

        var pairs = new SortedDictionary<string, string>(StringComparer.Ordinal);
        string? receivedHash = null;
        foreach (var part in initData.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) return false;
            var key = Uri.UnescapeDataString(part[..eq].Replace('+', ' '));
            var val = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            if (key == "hash") receivedHash = val;
            else if (key != "signature") pairs[key] = val;
        }

        if (string.IsNullOrEmpty(receivedHash) || !pairs.TryGetValue("auth_date", out var authDateStr) ||
            !long.TryParse(authDateStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var authDateUnix))
            return false;

        var current = (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds();
        var window = (long)(maxAge ?? TimeSpan.FromMinutes(5)).TotalSeconds;
        if (current - authDateUnix > window || authDateUnix - current > 60)
            return false;

        var dataCheckString = string.Join("\n", pairs.Select(kv => $"{kv.Key}={kv.Value}"));
        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
        var expectedHex = Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(dataCheckString)));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expectedHex),
            Encoding.ASCII.GetBytes(receivedHash.ToLowerInvariant()));
    }
}

/// <summary>
/// 群聊撤回主动探测器（源自 Diana telegram_recall_probe.go）：
/// - Bot API 不向普通群推送删除事件，利用 setMessageReaction(reaction=[]) 探测；
/// - 先探测当前触发消息本身：若触发消息失败则立即中止，防止断网/没权限把缓存批量标成已删除；
/// - 仅精确匹配 "message to react not found" 才标已删除；40ms 间隔串行探测，遇 429/403/5xx 立即冷却；
/// - 注意：reaction=[] 会清除机器人此前在该消息上的表态。
/// </summary>
public sealed class TelegramRecallProber
{
    private readonly TelegramBotClient _client;
    private readonly TelegramArchiveStore _archive;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly Func<DateTimeOffset> _now;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _cooldownUntil = DateTimeOffset.MinValue;

    public TelegramRecallProber(
        TelegramBotClient client,
        TelegramArchiveStore archive,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        Func<DateTimeOffset>? now = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _delay = delay ?? ((span, ct) => span <= TimeSpan.Zero ? Task.CompletedTask : Task.Delay(span, ct));
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    public async Task<IReadOnlyList<long>> ProbeDeletedAsync(
        long chatId,
        long triggerMessageId,
        IReadOnlyList<long> candidateMessageIds,
        CancellationToken ct = default)
    {
        if (candidateMessageIds.Count == 0) return [];
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_now() < _cooldownUntil) return [];

            // 安全护栏：先测当前触发消息，确保权限和连接正常
            try
            {
                await _client.SetMessageReactionAsync(chatId, triggerMessageId, [], ct: ct).ConfigureAwait(false);
            }
            catch (TelegramApiException ex)
            {
                ApplyCooldown(ex);
                return [];
            }

            var deleted = new List<long>();
            foreach (var mid in candidateMessageIds.Take(50))
            {
                if (mid == triggerMessageId) continue;
                await _delay(TimeSpan.FromMilliseconds(40), ct).ConfigureAwait(false);
                try
                {
                    await _client.SetMessageReactionAsync(chatId, mid, [], ct: ct).ConfigureAwait(false);
                }
                catch (TelegramApiException ex) when (ex.IsMessageToReactNotFound)
                {
                    _archive.MarkMessageDeleted(chatId, mid);
                    deleted.Add(mid);
                }
                catch (TelegramApiException ex)
                {
                    ApplyCooldown(ex);
                    break;
                }
            }
            return deleted;
        }
        finally
        {
            _gate.Release();
        }
    }

    private void ApplyCooldown(TelegramApiException ex)
    {
        var wait = ex.RetryAfterSeconds is > 0 and var sec ? TimeSpan.FromSeconds(Math.Min(sec, 300)) : TimeSpan.FromSeconds(30);
        _cooldownUntil = _now() + wait;
    }
}
