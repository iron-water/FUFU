using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Amadeus.Telegram.Tests;

internal sealed class FakeTelegramHandler(
    Func<HttpRequestMessage, string, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
{
    public List<(string Method, string Url, string Body)> Calls { get; } = [];
    private readonly Lock _gate = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.ToString() ?? string.Empty;
        var method = request.RequestUri?.Segments.LastOrDefault() ?? string.Empty;
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate) Calls.Add((method, url, body));
        return await handler(request, body, cancellationToken);
    }

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Ok(string resultJson = "{}") =>
        Json($"{{\"ok\":true,\"result\":{resultJson}}}");

    public static HttpResponseMessage Error(int code, string description, double? retryAfter = null)
    {
        var parameters = retryAfter.HasValue ? $",\"parameters\":{{\"retry_after\":{retryAfter.Value}}}" : string.Empty;
        return Json($"{{\"ok\":false,\"error_code\":{code},\"description\":{JsonSerializer.Serialize(description)}{parameters}}}", (HttpStatusCode)code);
    }
}

internal static class TestTokens
{
    public const string Sample = "123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefg";
    public static TelegramOptions DefaultOptions(string? archivePath = null, bool customRoot = false) => new()
    {
        TokenProvider = () => Sample,
        ApiBaseUrl = customRoot ? "http://127.0.0.1:8081" : TelegramConstants.DefaultApiBaseUrl,
        OwnerUserId = 42,
        AllowedGroupIds = new HashSet<long> { -1001234567890 },
        AdminUserIds = new HashSet<long> { 99 },
        BotDisplayName = "Amadeus",
        BotAliases = ["红莉栖"],
        ArchiveDatabasePath = archivePath,
        EnableSelfHostedForkApi = customRoot,
    };
}
