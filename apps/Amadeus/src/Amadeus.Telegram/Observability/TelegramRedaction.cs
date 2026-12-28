using System.Text.RegularExpressions;

namespace Amadeus.Telegram;

/// <summary>
/// Telegram Bot 令牌与敏感路径脱敏器：
/// - 模式层屏蔽 (bot)?数字:密钥 形式（修复 jingmei 原正则漏掉 /bot12345: 边界的问题）；
/// - 已知值层记住旧/新令牌及其 URL 转义形态（跳过长度不足 16 的纯数字，避免误遮 chat/user ID）；
/// - 屏蔽 URL 与 Windows/POSIX 本机路径。
/// </summary>
public sealed partial class TelegramRedactor
{
    public static TelegramRedactor Shared { get; } = new();

    private readonly Lock _gate = new();
    private readonly List<string> _knownSecrets = [];

    [GeneratedRegex(@"(?i)(?:(?<prefix>/bot|/file/bot)|\b)\d{5,15}:[A-Za-z0-9_-]{10,}", RegexOptions.CultureInvariant)]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?:[A-Za-z]:\\(?:[^\\/:*?""<>|\r\n]+\\?)+|/(?:home|Users|var|etc|tmp|opt|run)/[^\s""'<>]+)", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();

    public void RegisterSecret(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var trimmed = value.Trim();
        // 避免误脱敏短数字 ID
        if (trimmed.Length < 16 && trimmed.All(char.IsAsciiDigit)) return;

        lock (_gate)
        {
            AddUnique(trimmed);
            AddUnique(Uri.EscapeDataString(trimmed));
        }
    }

    public string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        var result = input;

        string[] secrets;
        lock (_gate) secrets = _knownSecrets.Count > 0 ? [.. _knownSecrets] : [];
        foreach (var secret in secrets)
        {
            if (result.Contains(secret, StringComparison.Ordinal))
                result = result.Replace(secret, "<redacted>", StringComparison.Ordinal);
        }

        result = TokenRegex().Replace(result, m => m.Groups["prefix"].Success ? m.Groups["prefix"].Value + "<redacted>" : "<redacted>");
        result = UrlRegex().Replace(result, "<url>");
        result = PathRegex().Replace(result, "<path>");
        return result;
    }

    public static string SanitizeExceptionType(Exception? error) =>
        error is null ? "Unknown" : error.GetType().Name;

    public static bool IsValidBotToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var colon = token.IndexOf(':');
        if (colon <= 0 || colon == token.Length - 1) return false;
        for (var i = 0; i < colon; i++)
        {
            if (!char.IsAsciiDigit(token[i])) return false;
        }
        for (var i = colon + 1; i < token.Length; i++)
        {
            var c = token[i];
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) return false;
        }
        return true;
    }

    public static long? ExtractBotId(string? token)
    {
        if (!IsValidBotToken(token)) return null;
        var colon = token!.IndexOf(':');
        return long.TryParse(token.AsSpan(0, colon), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;
    }

    private void AddUnique(string candidate)
    {
        if (candidate.Length == 0 || _knownSecrets.Contains(candidate, StringComparer.Ordinal)) return;
        _knownSecrets.Add(candidate);
        _knownSecrets.Sort((a, b) => b.Length.CompareTo(a.Length));
    }
}
