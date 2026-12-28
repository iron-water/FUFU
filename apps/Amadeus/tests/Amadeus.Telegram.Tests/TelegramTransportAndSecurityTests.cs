using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Amadeus.Telegram.Tests;

public sealed class TelegramTransportAndSecurityTests
{
    [Fact]
    public void Redactor_MasksTokensUrlsAndPaths_WithoutMaskingShortNumericIds()
    {
        var r = new TelegramRedactor();
        r.RegisterSecret(TestTokens.Sample);
        r.RegisterSecret("42");

        var text = $"FAIL https://api.telegram.org/bot{TestTokens.Sample}/sendMessage /bot987654321:abcdefghijklmnop chat=42 C:\\Users\\alice\\secret.txt /home/alice/x.db";
        var cleaned = r.Redact(text);
        Assert.DoesNotContain(TestTokens.Sample, cleaned);
        Assert.DoesNotContain("abcdefghijklmnop", cleaned);
        Assert.DoesNotContain("https://", cleaned);
        Assert.DoesNotContain("C:\\Users\\alice", cleaned);
        Assert.DoesNotContain("/home/alice", cleaned);
        Assert.Contains("chat=42", cleaned);
    }

    [Fact]
    public void WhitelistLog_StripsFreeformTextAndSecrets()
    {
        var lines = new List<string>();
        var log = new TelegramLog(lines.Add);
        log.Info("telegram_poller", "received", new Dictionary<string, object?>
        {
            ["category"] = "updates",
            ["update_id"] = 7,
            ["token"] = TestTokens.Sample,
            ["text"] = "secret chat body",
            ["reason"] = "unapproved_free_text",
        });

        var line = Assert.Single(lines);
        Assert.Contains("\"category\":\"updates\"", line);
        Assert.Contains("\"update_id\":7", line);
        Assert.DoesNotContain(TestTokens.Sample, line);
        Assert.DoesNotContain("secret chat body", line);
        Assert.DoesNotContain("unapproved_free_text", line);
    }

    [Fact]
    public void OptionsValidation_RejectsBadUrlsAndProxySchemes()
    {
        Assert.Throws<ArgumentException>(() => new TelegramOptions { ApiBaseUrl = "https://user:pass@api.telegram.org" }.Validate());
        Assert.Throws<ArgumentException>(() => new TelegramOptions { ApiBaseUrl = "https://api.telegram.org?x=1" }.Validate());
        Assert.Throws<ArgumentException>(() => new TelegramOptions { ProxyUrl = "ftp://proxy:1080" }.Validate());
        Assert.Throws<ArgumentException>(() => new TelegramOptions { PollTimeoutSeconds = 0 }.Validate());
        new TelegramOptions { ProxyUrl = "socks5://127.0.0.1:1080", TokenProvider = () => TestTokens.Sample }.Validate();
    }

    [Fact]
    public void FilePathGuard_BlocksLocalBotApiTraversal()
    {
        Assert.True(TelegramBotClient.IsSafeTelegramFilePath("photos/file_0.jpg"));
        Assert.False(TelegramBotClient.IsSafeTelegramFilePath("/etc/passwd"));
        Assert.False(TelegramBotClient.IsSafeTelegramFilePath("../secret"));
        Assert.False(TelegramBotClient.IsSafeTelegramFilePath("photos/../secret"));
        Assert.False(TelegramBotClient.IsSafeTelegramFilePath("photos\\file_0.jpg"));
        Assert.False(TelegramBotClient.IsSafeTelegramFilePath("C:/Windows/win.ini"));
    }

    [Fact]
    public async Task Client_Retries429_DoesNotRetrySendOnTimeout_RetriesSendOnNeverSent_AndSanitizesErrors()
    {
        var calls = 0;
        var delays = new List<TimeSpan>();
        var handler = new FakeTelegramHandler((_, _, _) =>
        {
            calls++;
            return Task.FromResult(calls == 1
                ? FakeTelegramHandler.Error(429, $"Too Many Requests bot{TestTokens.Sample}", retryAfter: 2)
                : FakeTelegramHandler.Ok("""{"message_id":10,"chat":{"id":42},"date":100}"""));
        });
        using var client = new TelegramBotClient(TestTokens.DefaultOptions(), new HttpClient(handler), delay: (d, _) => { delays.Add(d); return Task.CompletedTask; });
        var res = await client.SendMessageAsync(42, "hello");
        Assert.Equal(10, res.MessageId);
        Assert.Equal(2, calls);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(delays));

        // 非幂等 sendMessage 在读取超时后绝不重试
        var timeoutCalls = 0;
        using var timeoutClient = new TelegramBotClient(
            TestTokens.DefaultOptions(),
            new HttpClient(new FakeTelegramHandler((_, _, _) => { timeoutCalls++; throw new IOException($"https://api.telegram.org/bot{TestTokens.Sample}/sendMessage"); })));
        var ex = await Assert.ThrowsAsync<TelegramApiException>(() => timeoutClient.SendMessageAsync(42, "once"));
        Assert.Equal(1, timeoutCalls);
        Assert.DoesNotContain(TestTokens.Sample, ex.ToString());
        Assert.Null(ex.InnerException);

        // 非幂等 sendMessage 在 ECONNREFUSED (NeverSent) 时允许重试
        var refusedCalls = 0;
        using var refusedClient = new TelegramBotClient(
            TestTokens.DefaultOptions(),
            new HttpClient(new FakeTelegramHandler((_, _, _) =>
            {
                refusedCalls++;
                if (refusedCalls == 1)
                    throw new HttpRequestException("refused", new SocketException((int)SocketError.ConnectionRefused));
                return Task.FromResult(FakeTelegramHandler.Ok("""{"message_id":11,"chat":{"id":42},"date":101}"""));
            })),
            delay: (_, _) => Task.CompletedTask);
        var res2 = await refusedClient.SendMessageAsync(42, "retry-safe");
        Assert.Equal(11, res2.MessageId);
        Assert.Equal(2, refusedCalls);

        // 403 永久错误绝不重试
        var permCalls = 0;
        using var permClient = new TelegramBotClient(
            TestTokens.DefaultOptions(),
            new HttpClient(new FakeTelegramHandler((_, _, _) => { permCalls++; return Task.FromResult(FakeTelegramHandler.Error(403, "Forbidden: bot was blocked by the user")); })));
        var permEx = await Assert.ThrowsAsync<TelegramApiException>(() => permClient.SendMessageAsync(42, "blocked"));
        Assert.True(permEx.IsPermanentSendError);
        Assert.Equal(1, permCalls);
    }

    [Fact]
    public async Task Client_PollGuard_FiresFatalAfter3LoggedOut_AndMetricsDetectDrySpell()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var metrics = new TelegramMetrics(() => now);
        var fatalFired = false;
        using var client = new TelegramBotClient(
            TestTokens.DefaultOptions(),
            new HttpClient(new FakeTelegramHandler((_, _, _) => Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: Logged out")))),
            metrics: metrics,
            now: () => now);
        client.FatalLoggedOutDetected += () => fatalFired = true;

        for (var i = 0; i < 2; i++)
        {
            await Assert.ThrowsAsync<TelegramApiException>(() => client.GetUpdatesAsync(0));
            Assert.False(fatalFired);
        }
        await Assert.ThrowsAsync<TelegramApiException>(() => client.GetUpdatesAsync(0));
        Assert.True(fatalFired);

        // DrySpell 检测：5 分钟内全部 200 空包
        now = now.AddMinutes(6);
        Assert.True(metrics.RecordPollSuccess(0));
        Assert.False(metrics.RecordPollSuccess(0));
        Assert.True(metrics.IsPollFresh);
    }

    [Fact]
    public async Task Client_StripsThreadIdForNonTopic_AndHandlesCloudForkFallback()
    {
        var handler = new FakeTelegramHandler((_, _, _) => Task.FromResult(FakeTelegramHandler.Ok("""{"message_id":20,"chat":{"id":-1001234567890},"date":1}""")));
        using var client = new TelegramBotClient(TestTokens.DefaultOptions(customRoot: false), new HttpClient(handler));
        await client.SendMessageAsync(-1001234567890, "hi", messageThreadId: 77, isTopicMessage: false);
        Assert.DoesNotContain("message_thread_id", handler.Calls[0].Body);

        await client.SendMessageAsync(-1001234567890, "hi", messageThreadId: 77, isTopicMessage: true);
        Assert.Contains("\"message_thread_id\":77", handler.Calls[1].Body);

        // 云端模式下 Fork API 直接优雅降级返回空结果，不发请求
        Assert.Empty(await client.GetMessagesForkAsync(-1001234567890, [1, 2, 3]));
        Assert.Null(await client.GetUserInfoForkAsync(42));
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public void Reactions_Cover73Official_StripVariationAndSkinTone_AndAliasCommonEmojis()
    {
        Assert.Equal(73, TelegramReactions.OfficialEmojis.Count);
        Assert.Equal("❤", TelegramReactions.Normalize("❤️"));
        Assert.Equal("🤣", TelegramReactions.Normalize("😂"));
        Assert.Equal("👍", TelegramReactions.Normalize("👍🏽"));
        Assert.Equal("👍", TelegramReactions.Normalize("✅"));
        Assert.Equal("👎", TelegramReactions.Normalize("❌"));
        Assert.Equal("🤷\u200d♂", TelegramReactions.Normalize("🤷‍♂️"));
        var restricted = new HashSet<string>(StringComparer.Ordinal) { "👍" };
        Assert.Null(TelegramReactions.Normalize("🔥", restricted));
        Assert.Equal("👍", TelegramReactions.Normalize("✅", restricted));
    }

    [Fact]
    public void InitDataValidator_AcceptsValidHmac_RejectsTamperedOrExpired()
    {
        var now = new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);
        var authDate = now.AddSeconds(-30).ToUnixTimeSeconds();
        var dataCheck = $"auth_date={authDate}\nuser={{\"id\":42}}";
        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(TestTokens.Sample));
        var hash = Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(dataCheck)));
        var query = $"auth_date={authDate}&user={Uri.EscapeDataString("{\"id\":42}")}&hash={hash}";

        Assert.True(TelegramInitDataValidator.Validate(query, TestTokens.Sample, now: now));
        Assert.False(TelegramInitDataValidator.Validate(query.Replace("42", "99"), TestTokens.Sample, now: now));
        Assert.False(TelegramInitDataValidator.Validate(query, TestTokens.Sample, maxAge: TimeSpan.FromSeconds(10), now: now));
    }
}
