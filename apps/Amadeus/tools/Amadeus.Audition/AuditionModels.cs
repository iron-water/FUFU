using System.Text.Json;
using System.Text.Json.Serialization;

namespace Amadeus.Audition;

/// <summary>试镜输入：单个测试场景（来自 scenes.jsonl）。</summary>
public sealed record AuditionScene(string Id, string Context, string Heard);

/// <summary>试镜模型配置（与 amadeus.json 里的 mind 段同构，密钥只存环境变量名）。</summary>
public sealed record AuditionModelSpec
{
    public string? Name { get; init; }
    public string Api { get; init; } = "anthropic-messages";
    public string BaseUrl { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string KeyEnv { get; init; } = "AMADEUS_MODEL_KEY";

    public string EffectiveName => !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : Model.Trim();
}

/// <summary>盲测页面里渲染的一条选项（绝不含模型名或来源标签）。</summary>
public sealed record BlindOptionView(
    string OptionId,
    string BlindGroupId,
    string Label,
    string SpokenText,
    string InnerThought,
    bool Failed);

/// <summary>盲测页面里渲染的一个场景。</summary>
public sealed record BlindSceneView(
    string SceneId,
    string Context,
    string Heard,
    IReadOnlyList<BlindOptionView> Options);

/// <summary>单独落盘到 key.json 的揭晓对照表。</summary>
public sealed record AuditionKeyGroup(
    string BlindGroupId,
    string ModelName,
    string ModelId,
    string Source);

public sealed record AuditionKeyOption(
    string SceneId,
    string OptionId,
    string Label,
    string BlindGroupId,
    string ModelName,
    string ModelId,
    string Source,
    bool Failed,
    string? Error);

public sealed record AuditionKeyDocument(
    DateTimeOffset GeneratedAt,
    bool HasAfterLog,
    IReadOnlyList<AuditionKeyGroup> Groups,
    IReadOnlyList<AuditionKeyOption> Options);

public static class AuditionFiles
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static IReadOnlyList<AuditionScene> LoadScenesJsonl(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var list = new List<AuditionScene>();
        var lineNo = 0;
        foreach (var raw in File.ReadLines(path))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"scenes.jsonl 第 {lineNo} 行必须是 JSON 对象。");
            var id = TryString(root, "id") ?? $"scene-{list.Count + 1}";
            var context = TryString(root, "context") ?? string.Empty;
            var heard = TryString(root, "heard") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(heard) && string.IsNullOrWhiteSpace(context))
                throw new InvalidDataException($"scenes.jsonl 第 {lineNo} 行缺少 heard/context。");
            list.Add(new AuditionScene(id.Trim(), context.Trim(), heard.Trim()));
        }
        if (list.Count == 0)
            throw new InvalidDataException("scenes.jsonl 里没有任何场景。");
        return list;
    }

    public static IReadOnlyList<AuditionModelSpec> LoadModelsJson(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var json = File.ReadAllText(path);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        var root = doc.RootElement;
        JsonElement array;
        if (root.ValueKind == JsonValueKind.Array)
            array = root;
        else if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Array)
            array = m;
        else
            throw new InvalidDataException("models.json 必须是模型数组或包含 models 数组的对象。");

        var list = JsonSerializer.Deserialize<List<AuditionModelSpec>>(array.GetRawText(), JsonOptions) ?? [];
        if (list.Count == 0)
            throw new InvalidDataException("models.json 里至少需要一个模型。");
        return list;
    }

    public static string SerializeKey(AuditionKeyDocument key) =>
        JsonSerializer.Serialize(key, JsonOptions) + Environment.NewLine;

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
}
