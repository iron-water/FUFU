using System.Text.Json;

namespace FuFuCode.Fufu.Im;

public sealed class ImSettings
{
    public Dictionary<string, ImChannelOptions> Channels { get; set; } = new(StringComparer.Ordinal)
    {
        ["telegram"] = new(), ["slack"] = new(), ["feishu"] = new(),
        ["qq"] = new(), ["wechat"] = new(),
    };
}

/// <summary>Startup-only configuration. Invalid or missing configuration never enables a channel.</summary>
public static class ImSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static ImSettings Load(string dataRoot, Action<string>? log = null)
    {
        var path = Path.Combine(dataRoot, "im-settings.json");
        try
        {
            if (!File.Exists(path)) return new ImSettings();
            if (new FileInfo(path).Length > 256 * 1024)
                throw new InvalidDataException("IM settings exceed size limit");
            var settings = JsonSerializer.Deserialize<ImSettings>(File.ReadAllText(path), JsonOptions)
                ?? throw new JsonException();
            if (settings.Channels is null) throw new JsonException();
            foreach (var channel in settings.Channels.Values)
            {
                if (channel is null || channel.Settings is null || channel.AllowedSenders is null)
                    throw new JsonException();
            }
            return settings;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            // Do not log exception messages: malformed JSON can include credentials.
            log?.Invoke($"IM configuration rejected ({ex.GetType().Name}); all channels disabled");
            return new ImSettings();
        }
    }
}
