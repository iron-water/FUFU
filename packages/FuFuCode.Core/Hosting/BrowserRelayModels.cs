namespace FuFuCode.Core.Hosting;

/// <summary>已配对设备账本记录（仅存令牌 SHA-256 哈希，不存明文）。</summary>
public sealed record BrowserRelayDeviceRecord(
    string DeviceId,
    string Label,
    string? UserAgent,
    string TokenSha256,
    DateTimeOffset CreatedUtc,
    DateTimeOffset LastSeenUtc)
{
    // Version 1 only issued browser credentials. Retain its constructor and deconstruction shape.
    public string DeviceType { get; init; } = "browser";
    public string[]? Scopes { get; init; }

    internal BrowserRelayDeviceRecord Redacted() => this with
    {
        TokenSha256 = string.Empty,
        Scopes = Scopes?.ToArray(),
    };
}

/// <summary>已连接到统一浏览器网关的单个浏览器实例状态（H7 多浏览器与单代理独占）。</summary>
public sealed record BrowserRelayClientInfo(
    string BrowserId,
    string? BrowserName,
    string? BrowserVersion,
    string? ActiveUrl,
    string? LastHost,
    int TabCount,
    IReadOnlyList<string> Capabilities,
    DateTimeOffset LastSeenUtc,
    bool WebSocketConnected,
    string? ClaimedByAgent);
