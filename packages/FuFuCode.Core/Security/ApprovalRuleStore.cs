using Fumo.Kernel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Security;

/// <summary>
/// 跨端共享的「始终允许」放行表存储（<c>&lt;dataRoot&gt;/approval-rules.json</c>）。
/// 按「项目路径 + 工具名」记录用户已批准的普通工具放行规则；绝不覆盖需要安全中心确认的请求。
/// </summary>
public static partial class ApprovalRuleStore
{
    public sealed record Rule(string Project, string Tool);

    public sealed record Document(int Version = 1, IReadOnlyList<Rule>? Rules = null);

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true)]
    [JsonSerializable(typeof(Document))]
    private sealed partial class Context : JsonSerializerContext;

    private static readonly object Gate = new();
    private readonly record struct FileStamp(bool Exists, long Length, long LastWriteUtcTicks);
    private static readonly Dictionary<string, (FileStamp Stamp, HashSet<(string Project, string Tool)> Rules)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    public static string FilePathFor(string dataRoot) =>
        Path.Combine(Path.GetFullPath(dataRoot), "approval-rules.json");

    /// <summary>快速判定某项目下某工具是否在「始终允许」规则表中（供内核 ApprovalLevel.Rules 跨端统一调用）。</summary>
    public static bool IsAllowed(string dataRoot, string? projectPath, string tool)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(tool))
            return false;
        var path = FilePathFor(dataRoot);
        var proj = NormalizeProject(projectPath);
        var normTool = tool.Trim().ToLowerInvariant();
        lock (Gate)
        {
            var stamp = ReadStamp(path);
            if (!Cache.TryGetValue(path, out var entry) || entry.Stamp != stamp)
            {
                var rules = ReadUnlocked(path);
                var set = new HashSet<(string Project, string Tool)>();
                foreach (var r in rules) set.Add((r.Project, r.Tool));
                entry = (stamp, set);
                Cache[path] = entry;
            }
            return entry.Rules.Contains((proj, normTool));
        }
    }

    private static FileStamp ReadStamp(string path)
    {
        try
        {
            if (!File.Exists(path)) return default;
            var info = new FileInfo(path);
            return new FileStamp(true, info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch { return default; }
    }

    public static string NormalizeProject(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath)) return "";
        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectPath));
            return OperatingSystem.IsWindows() ? normalized.ToLowerInvariant() : normalized;
        }
        catch (Exception)
        {
            var trimmed = projectPath.Trim();
            return OperatingSystem.IsWindows() ? trimmed.ToLowerInvariant() : trimmed;
        }
    }

    public static IReadOnlyList<Rule> List(string dataRoot)
    {
        var path = FilePathFor(dataRoot);
        lock (Gate)
            return ReadUnlocked(path)
                .OrderBy(r => r.Project, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Tool, StringComparer.OrdinalIgnoreCase)
                .ToArray();
    }

    public static bool Add(string dataRoot, string projectPath, string tool)
    {
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(tool)) return false;
        var path = FilePathFor(dataRoot);
        var normalized = new Rule(NormalizeProject(projectPath), tool.Trim().ToLowerInvariant());
        lock (Gate)
        {
            var current = ReadUnlocked(path);
            if (current.Any(r => EqualsRule(r, normalized))) return true;
            current.Add(normalized);
            return TryWriteUnlocked(path, current);
        }
    }

    public static bool Remove(string dataRoot, string projectPath, string tool)
    {
        var path = FilePathFor(dataRoot);
        var target = new Rule(NormalizeProject(projectPath), tool.Trim().ToLowerInvariant());
        lock (Gate)
        {
            var current = ReadUnlocked(path);
            var removed = current.RemoveAll(r => EqualsRule(r, target));
            if (removed == 0) return true;
            return current.Count == 0 ? TryDeleteUnlocked(path) : TryWriteUnlocked(path, current);
        }
    }

    public static bool Clear(string dataRoot)
    {
        var path = FilePathFor(dataRoot);
        lock (Gate) return TryDeleteUnlocked(path);
    }

    private static bool EqualsRule(Rule a, Rule b) =>
        string.Equals(a.Project, b.Project, PlatformFs.PathComparison) &&
        string.Equals(a.Tool, b.Tool, StringComparison.OrdinalIgnoreCase);

    private static List<Rule> ReadUnlocked(string path)
    {
        try
        {
            if (!File.Exists(path)) return [];
            var document = JsonSerializer.Deserialize(File.ReadAllText(path), Context.Default.Document);
            var result = new List<Rule>();
            var seen = new HashSet<(string Project, string Tool)>();
            foreach (var rule in document?.Rules ?? [])
            {
                if (string.IsNullOrWhiteSpace(rule.Project) || string.IsNullOrWhiteSpace(rule.Tool)) continue;
                var proj = NormalizeProject(rule.Project);
                var tool = rule.Tool.Trim().ToLowerInvariant();
                if (seen.Add((proj, tool))) result.Add(new Rule(proj, tool));
            }
            return result;
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static bool TryWriteUnlocked(string path, IReadOnlyList<Rule> rules)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new Document(1, rules), Context.Default.Document));
                File.Move(temp, path, overwrite: true);
                Cache.Remove(path);
                return true;
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool TryDeleteUnlocked(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            Cache.Remove(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
