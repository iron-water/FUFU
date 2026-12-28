namespace Amadeus.Telegram;

/// <summary>
/// Telegram IM 插件唯一配置源，启动期 fail-fast 校验。
/// 密钥绝不落进配置对象或异常信息，只存环境变量名或内存取用委托。
/// </summary>
public sealed record TelegramOptions
{
    public string TokenEnvironmentVariable { get; init; } = "AMADEUS_TELEGRAM_TOKEN";
    public Func<string?>? TokenProvider { get; init; }
    public string ApiBaseUrl { get; init; } = TelegramConstants.DefaultApiBaseUrl;
    public string? ProxyUrl { get; init; }

    public long OwnerUserId { get; init; }
    public IReadOnlySet<long> AllowedGroupIds { get; init; } = new HashSet<long>();
    public IReadOnlySet<long> AllowedPrivateUserIds { get; init; } = new HashSet<long>();
    public IReadOnlySet<long> AdminUserIds { get; init; } = new HashSet<long>();
    public bool AllowAllPrivateUsers { get; init; }
    public bool AllowBasicGroups { get; init; } = true;
    public bool AllowChannelPosts { get; init; }
    public bool AllowOtherBots { get; init; }

    public string BotDisplayName { get; init; } = "Amadeus";
    public IReadOnlyList<string> BotAliases { get; init; } = [];

    /// <summary>默认 10s 长轮询配 20s HTTP 超时，快速探测半开连接（quote-bot 经验）。</summary>
    public int PollTimeoutSeconds { get; init; } = 10;
    public TimeSpan StaleMessageExpiry { get; init; } = TimeSpan.FromMinutes(3);
    public long MaxDownloadBytes { get; init; } = TelegramConstants.MaxCloudDownloadBytes;
    public long MaxUploadBytes { get; init; } = TelegramConstants.MaxUploadBytes;
    public int MaxOutboundRetryAfterSeconds { get; init; } = 30;
    public int MaxOutboundRetries { get; init; } = 3;

    public TimeSpan MediaGroupDebounce { get; init; } = TimeSpan.FromMilliseconds(2500);
    public TimeSpan MediaGroupMaxWait { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan TypingRefreshInterval { get; init; } = TimeSpan.FromSeconds(4);
    public TimeSpan TypingMaxDuration { get; init; } = TimeSpan.FromSeconds(60);
    public int RawUpdateRetentionDays { get; init; } = 30;

    public bool AutoDeleteWebhookOnStart { get; init; }
    public bool EnableSelfHostedForkApi { get; init; }
    public bool EnableRichMessages { get; init; } = true;
    public bool EnablePrivateDraftStreaming { get; init; } = true;
    public bool EnableGroupEditStreaming { get; init; }
    public bool DisableLinkPreview { get; init; } = true;

    public IReadOnlyList<string> AllowedUpdates { get; init; } = TelegramConstants.DefaultAllowedUpdates;
    public IReadOnlyList<string> StickerSets { get; init; } = [];

    public string? FfmpegPath { get; init; }
    public string? FfprobePath { get; init; }
    public string? ArchiveDatabasePath { get; init; }

    public bool IsCustomApiRoot =>
        !string.Equals(ApiBaseUrl.TrimEnd('/'), TelegramConstants.DefaultApiBaseUrl, StringComparison.OrdinalIgnoreCase);

    public string ResolveToken()
    {
        string? token;
        if (TokenProvider is not null)
        {
            token = TokenProvider();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(TokenEnvironmentVariable))
                throw new InvalidOperationException("Telegram TokenEnvironmentVariable must not be empty.");
            try { token = Environment.GetEnvironmentVariable(TokenEnvironmentVariable); }
            catch (ArgumentException) { throw new InvalidOperationException("Telegram token environment variable name is invalid."); }
        }

        if (!TelegramRedactor.IsValidBotToken(token))
            throw new InvalidOperationException("Telegram bot token is missing or invalid.");

        TelegramRedactor.Shared.RegisterSecret(token);
        return token!;
    }

    public void Validate()
    {
        var errors = new List<string>();
        if (!Uri.TryCreate(ApiBaseUrl, UriKind.Absolute, out var apiUri) ||
            apiUri.Scheme is not ("http" or "https") ||
            !string.IsNullOrEmpty(apiUri.UserInfo) ||
            !string.IsNullOrEmpty(apiUri.Query) ||
            !string.IsNullOrEmpty(apiUri.Fragment))
        {
            errors.Add("ApiBaseUrl must be a clean http(s) URL without credentials, query, or fragment.");
        }

        if (!string.IsNullOrWhiteSpace(ProxyUrl))
        {
            if (!Uri.TryCreate(ProxyUrl, UriKind.Absolute, out var proxyUri) ||
                proxyUri.Scheme is not ("http" or "https" or "socks5" or "socks5h"))
            {
                errors.Add("ProxyUrl must use http, https, socks5, or socks5h scheme.");
            }
        }

        if (PollTimeoutSeconds is < 1 or > 50)
            errors.Add("PollTimeoutSeconds must be between 1 and 50.");
        if (MaxDownloadBytes is < 1024 or > 2L * 1024 * 1024 * 1024)
            errors.Add("MaxDownloadBytes is out of range.");
        if (MaxUploadBytes is < 1024 or > 2L * 1024 * 1024 * 1024)
            errors.Add("MaxUploadBytes is out of range.");
        if (MaxOutboundRetryAfterSeconds is < 0 or > 300)
            errors.Add("MaxOutboundRetryAfterSeconds must be between 0 and 300.");
        if (MaxOutboundRetries is < 0 or > 10)
            errors.Add("MaxOutboundRetries must be between 0 and 10.");
        if (RawUpdateRetentionDays < 1)
            errors.Add("RawUpdateRetentionDays must be >= 1.");
        if (MediaGroupDebounce <= TimeSpan.Zero || MediaGroupMaxWait < MediaGroupDebounce)
            errors.Add("MediaGroupDebounce/MaxWait must be positive with MaxWait >= Debounce.");
        if (TypingRefreshInterval <= TimeSpan.Zero || TypingMaxDuration < TypingRefreshInterval)
            errors.Add("TypingRefreshInterval/MaxDuration must be positive with MaxDuration >= RefreshInterval.");

        if (errors.Count > 0)
            throw new ArgumentException("Invalid TelegramOptions: " + string.Join(" ", errors));
    }
}
