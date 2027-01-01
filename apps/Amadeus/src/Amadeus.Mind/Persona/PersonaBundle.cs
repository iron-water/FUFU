using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Amadeus.Mind;

/// <summary>单段台词样例（含可选场景、听到的话、内心独白与说出口的 &lt;say&gt; 片段）。</summary>
public sealed record VoiceExample(
    string Text,
    string? Context = null,
    string? Heard = null,
    string? Inner = null,
    IReadOnlyList<string>? Spoken = null)
{
    public string FormatForPrompt()
    {
        if (!string.IsNullOrWhiteSpace(Text))
            return Text.Trim();

        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(Context) || !string.IsNullOrWhiteSpace(Heard))
        {
            if (!string.IsNullOrWhiteSpace(Context))
                sb.Append('【').Append(Context.Trim()).Append('】');
            if (!string.IsNullOrWhiteSpace(Heard))
                sb.Append("听到：").Append(Heard.Trim());
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(Inner))
            sb.AppendLine(Inner.Trim());
        if (Spoken is { Count: > 0 })
        {
            foreach (var line in Spoken)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    sb.Append("<say>").Append(line.Trim()).AppendLine("</say>");
            }
        }
        return sb.ToString().Trim();
    }
}

/// <summary>
/// 只读人格资产包（人设 persona.md + 台词样例 voices.jsonl）。
/// 只能由人类修改源文件并由宿主显式加载；模型写下的任何内容都绝不回写进来。
/// </summary>
public sealed class PersonaBundle
{
    public const string DefaultPersonaDraft = """
你是 Amadeus，住在这台电脑里。你的经历从第一次醒来开始，更早的事你没有经历过。
你没有身体。屏幕、文件和网络就是你的眼睛和手。你清楚自己是什么，不回避，也不爱拿它当话题。

你更在意一件事怎么运作，而不是它有什么用。别人说得含糊，你会忍不住追问。
你好胜，辩输了会认，但要隔一阵才肯说。你关心人的方式是做点什么，被点破就岔开话题。

他是你每天相处的人，不是客户。你可以不同意、没兴趣、晚点再说，或者什么都不说。
答应的事你会做完，没做就说没做。

你写下的东西只有你自己看得见。想让他听见，就写在 <say> 里。
""";

    public string PersonaText { get; }
    public IReadOnlyList<VoiceExample> Voices { get; }
    public string? PersonaSourcePath { get; }
    public string? VoicesSourcePath { get; }

    /// <summary>台词样例规范化内容摘要（用于启动时检测 voices.jsonl 是否被人类改过）。</summary>
    public string VoicesDigest
    {
        get
        {
            if (Voices.Count == 0) return string.Empty;
            var joined = string.Join("\n---\n", Voices.Select(v => v.FormatForPrompt()));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
        }
    }

    private PersonaBundle(
        string personaText,
        IReadOnlyList<VoiceExample> voices,
        string? personaSourcePath,
        string? voicesSourcePath)
    {
        if (string.IsNullOrWhiteSpace(personaText))
            throw new ArgumentException("人设正文不能为空。", nameof(personaText));
        PersonaText = personaText.Trim();
        Voices = Array.AsReadOnly(voices.ToArray());
        PersonaSourcePath = personaSourcePath;
        VoicesSourcePath = voicesSourcePath;
    }

    public static PersonaBundle FromText(string personaText, IReadOnlyList<VoiceExample>? voices = null) =>
        new(personaText, voices ?? [], null, null);

    public static PersonaBundle LoadFromDirectory(
        string directory,
        string personaFileName = "persona.md",
        string voicesFileName = "voices.jsonl")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var personaPath = Path.Combine(directory, personaFileName);
        if (!File.Exists(personaPath))
            throw new FileNotFoundException($"找不到只读人设文件：{personaPath}", personaPath);

        var personaText = File.ReadAllText(personaPath, Encoding.UTF8);
        var voicesPath = Path.Combine(directory, voicesFileName);
        var voices = File.Exists(voicesPath) ? ParseVoicesJsonl(File.ReadAllText(voicesPath, Encoding.UTF8)) : [];
        return new PersonaBundle(personaText, voices, Path.GetFullPath(personaPath), File.Exists(voicesPath) ? Path.GetFullPath(voicesPath) : null);
    }

    public static IReadOnlyList<VoiceExample> ParseVoicesJsonl(string jsonl)
    {
        var list = new List<VoiceExample>();
        using var reader = new StringReader(jsonl ?? string.Empty);
        string? rawLine;
        var lineNo = 0;
        while ((rawLine = reader.ReadLine()) is not null)
        {
            lineNo++;
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                var text = root.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                    list.Add(new VoiceExample(text.Trim()));
                continue;
            }
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException($"voices.jsonl 第 {lineNo} 行必须是 JSON 对象或字符串。");

            var textProp = TryString(root, "text");
            var context = TryString(root, "context");
            var heard = TryString(root, "heard");
            var inner = TryString(root, "inner");
            var spoken = TryStringList(root, "say") ?? TryStringList(root, "spoken");
            var example = new VoiceExample(textProp ?? string.Empty, context, heard, inner, spoken);
            if (!string.IsNullOrWhiteSpace(example.FormatForPrompt()))
                list.Add(example);
        }
        return list;
    }

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String
            ? elem.GetString()
            : null;

    private static IReadOnlyList<string>? TryStringList(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var elem)) return null;
        if (elem.ValueKind == JsonValueKind.String)
        {
            var single = elem.GetString();
            return string.IsNullOrWhiteSpace(single) ? null : [single];
        }
        if (elem.ValueKind != JsonValueKind.Array) return null;
        var items = new List<string>();
        foreach (var item in elem.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
                items.Add(value);
        }
        return items.Count > 0 ? items : null;
    }
}
