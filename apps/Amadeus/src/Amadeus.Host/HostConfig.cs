using System.Text.Json;
using System.Text.Json.Serialization;
using Amadeus.Mind;
using Amadeus.Telegram;

namespace Amadeus.Host;

public sealed record OwnerConfig
{
    public string Name { get; init; } = "他";
    public long TelegramId { get; init; }
}

public sealed record MindModelConfig
{
    public string Api { get; init; } = "anthropic-messages";
    public string BaseUrl { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string KeyEnv { get; init; } = "AMADEUS_MODEL_KEY";
}

/// <summary>支持在 telegram.groups 中直接写数字群 ID 或对象 { "id": -100..., "name": "..." }。</summary>
[JsonConverter(typeof(TelegramGroupEntryConverter))]
public sealed record TelegramGroupConfig(long Id, string? Name = null);

public sealed record TelegramHostConfig
{
    public string TokenEnv { get; init; } = "AMADEUS_TELEGRAM_TOKEN";
    public IReadOnlyList<TelegramGroupConfig> Groups { get; init; } = [];
    public string? ApiBaseUrl { get; init; }
    public string? ProxyUrl { get; init; }
}

public sealed record ProjectHandConfig
{
    public string Path { get; init; } = string.Empty;
    public string PermissionMode { get; init; } = "plan";
}

/// <summary>
/// Amadeus.Host 配置文件（amadeus.json）。密钥绝不进配置，只保存环境变量名。
/// </summary>
public sealed record HostConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public OwnerConfig Owner { get; init; } = new();
    public MindModelConfig Mind { get; init; } = new();
    public TelegramHostConfig Telegram { get; init; } = new();
    public long DailyTokenLimit { get; init; }
    public string SelfName { get; init; } = "Amadeus";
    public IReadOnlyDictionary<string, ProjectHandConfig>? Projects { get; init; }

    public static HostConfig LoadOrCreateDefault(string configPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configPath);
        if (!File.Exists(configPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(configPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var created = new HostConfig();
            var defaultJson = SerializeDefault(created);
            File.WriteAllText(configPath, defaultJson);
            return created;
        }

        var json = File.ReadAllText(configPath);
        return Parse(json);
    }

    public static HostConfig Parse(string json)
    {
        var config = JsonSerializer.Deserialize<HostConfig>(json, JsonOptions)
            ?? throw new InvalidDataException("amadeus.json 内容无效。");
        return config with
        {
            Owner = config.Owner ?? new OwnerConfig(),
            Mind = config.Mind ?? new MindModelConfig(),
            Telegram = config.Telegram ?? new TelegramHostConfig(),
            SelfName = string.IsNullOrWhiteSpace(config.SelfName) ? "Amadeus" : config.SelfName.Trim(),
        };
    }

    public static string SerializeDefault(HostConfig config)
    {
        var minimal = new
        {
            owner = new { name = config.Owner.Name, telegramId = config.Owner.TelegramId },
            mind = new { api = config.Mind.Api, baseUrl = config.Mind.BaseUrl, model = config.Mind.Model, keyEnv = config.Mind.KeyEnv },
            telegram = new { tokenEnv = config.Telegram.TokenEnv, groups = config.Telegram.Groups.Select(g => g.Id).ToArray() },
            dailyTokenLimit = config.DailyTokenLimit,
        };
        return JsonSerializer.Serialize(minimal, JsonOptions) + Environment.NewLine;
    }

    public string ResolveModelApiKey(Func<string, string?>? envReader = null)
    {
        var env = envReader ?? Environment.GetEnvironmentVariable;
        if (string.IsNullOrWhiteSpace(Mind.KeyEnv))
            throw new InvalidOperationException("配置项 mind.keyEnv 不能为空。");
        var key = env(Mind.KeyEnv);
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"缺少模型密钥环境变量：{Mind.KeyEnv}");
        TelegramRedactor.Shared.RegisterSecret(key);
        return key.Trim();
    }

    public string ResolveTelegramToken(Func<string, string?>? envReader = null)
    {
        var env = envReader ?? Environment.GetEnvironmentVariable;
        if (string.IsNullOrWhiteSpace(Telegram.TokenEnv))
            throw new InvalidOperationException("配置项 telegram.tokenEnv 不能为空。");
        var token = env(Telegram.TokenEnv);
        if (!TelegramRedactor.IsValidBotToken(token))
            throw new InvalidOperationException($"缺少或无效的 Telegram 机器人令牌环境变量：{Telegram.TokenEnv}");
        TelegramRedactor.Shared.RegisterSecret(token);
        return token!.Trim();
    }

    public ChatPlace BuildOwnerPlace() => new("owner", PlaceKind.Private, "私聊");

    public IReadOnlyList<ChatPlace> BuildConfiguredPlaces()
    {
        var list = new List<ChatPlace> { BuildOwnerPlace() };
        foreach (var group in Telegram.Groups)
        {
            if (group.Id == 0) continue;
            var name = string.IsNullOrWhiteSpace(group.Name) ? $"群{group.Id}" : group.Name.Trim();
            list.Add(new ChatPlace($"tg:{group.Id}", PlaceKind.Group, name));
        }
        return list;
    }
}

internal sealed class TelegramGroupEntryConverter : JsonConverter<TelegramGroupConfig>
{
    public override TelegramGroupConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out var id))
            return new TelegramGroupConfig(id);

        if (reader.TokenType == JsonTokenType.String &&
            long.TryParse(reader.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return new TelegramGroupConfig(parsed);

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            long objId = 0;
            string? name = null;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var prop = reader.GetString();
                reader.Read();
                if (string.Equals(prop, "id", StringComparison.OrdinalIgnoreCase) && reader.TokenType == JsonTokenType.Number)
                    objId = reader.GetInt64();
                else if (string.Equals(prop, "name", StringComparison.OrdinalIgnoreCase) && reader.TokenType == JsonTokenType.String)
                    name = reader.GetString();
                else
                    reader.Skip();
            }
            return new TelegramGroupConfig(objId, name);
        }

        throw new JsonException("telegram.groups 元素必须是数字群 ID 或包含 id/name 的对象。");
    }

    public override void Write(Utf8JsonWriter writer, TelegramGroupConfig value, JsonSerializerOptions options)
    {
        if (string.IsNullOrWhiteSpace(value.Name))
        {
            writer.WriteNumberValue(value.Id);
            return;
        }

        writer.WriteStartObject();
        writer.WriteNumber("id", value.Id);
        writer.WriteString("name", value.Name);
        writer.WriteEndObject();
    }
}
