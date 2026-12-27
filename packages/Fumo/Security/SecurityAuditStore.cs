using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fumo.Security;

/// <summary>
/// 第一层统一权限与安全审计账本条目（零 Token、结构化、按体积滚动归档）。
/// </summary>
public sealed record SecurityAuditEntry(
    DateTimeOffset At,
    string Category,
    string Action,
    string Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tool = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Key = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Actor = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Mode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? BypassedByFull = null);

public sealed class SecurityAuditStore
{
    private const long MaxSegmentBytes = 4 * 1024 * 1024;
    private const int MaxArchivedSegments = 2; // active + .1 + .2 = 3 segments (12 MiB rolling window)

    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly JsonSerializerOptions EntryJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _path;
    private readonly object _gate;

    public SecurityAuditStore(string dataRoot)
    {
        _path = Path.Combine(Path.GetFullPath(dataRoot), "security-audit.jsonl");
        _gate = Gates.GetOrAdd(_path, _ => new object());
    }

    public string FilePath => _path;

    private string ArchivePath(int index)
    {
        var dir = Path.GetDirectoryName(_path)!;
        var stem = Path.GetFileNameWithoutExtension(_path);
        var ext = Path.GetExtension(_path);
        return Path.Combine(dir, $"{stem}.{index}{ext}");
    }

    public IReadOnlyList<SecurityAuditEntry> ReadRecent(int limit = 100)
    {
        var cap = Math.Clamp(limit, 1, 10000);
        lock (_gate)
        {
            var files = new List<string>(MaxArchivedSegments + 1);
            for (var i = MaxArchivedSegments; i >= 1; i--)
            {
                var archived = ArchivePath(i);
                if (File.Exists(archived)) files.Add(archived);
            }
            if (File.Exists(_path)) files.Add(_path);
            if (files.Count == 0) return [];

            var entries = new Queue<SecurityAuditEntry>();
            foreach (var file in files)
            {
                try
                {
                    foreach (var line in File.ReadLines(file))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            if (JsonSerializer.Deserialize<SecurityAuditEntry>(line, EntryJson) is not { } entry) continue;
                            entries.Enqueue(entry with
                            {
                                Summary = SecurityContentScanner.Redact(entry.Summary),
                                Target = entry.Target is null ? null : SecurityContentScanner.Redact(entry.Target)
                            });
                            while (entries.Count > cap) entries.Dequeue();
                        }
                        catch (JsonException) { }
                    }
                }
                catch (IOException) { }
            }
            return entries.Reverse().ToArray();
        }
    }

    public void Export(string path)
    {
        var entries = ReadRecent(10000);
        File.WriteAllText(path, JsonSerializer.Serialize(entries, SecurityPolicyStore.Json));
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (File.Exists(_path)) File.Delete(_path);
            for (var i = 1; i <= MaxArchivedSegments; i++)
            {
                var archived = ArchivePath(i);
                if (File.Exists(archived)) File.Delete(archived);
            }
        }
    }

    /// <summary>记录统一权限与安全事件（权限提权、锁变更、模式切换、Plan 拦截、安全规则命中与 Full 自动放行）。</summary>
    public void RecordEvent(
        string category,
        string action,
        string summary,
        SecuritySettings? settings = null,
        string? sessionId = null,
        string? tool = null,
        string? target = null,
        string? key = null,
        string? scope = null,
        string? actor = null,
        string? mode = null,
        bool? bypassedByFull = null,
        bool forceRecord = false)
    {
        if (!forceRecord && settings?.AuditEnabled != true) return;
        lock (_gate)
        {
            PlatformFs.EnsurePrivateDirectory(Path.GetDirectoryName(_path)!);
            RotateIfNeededLocked();
            var safeSummary = SanitizeText(summary, settings, 600);
            var safeTarget = target is null ? null : SanitizeText(target, settings, 300);
            var entry = new SecurityAuditEntry(
                DateTimeOffset.UtcNow,
                category,
                action,
                safeSummary,
                SessionId: string.IsNullOrWhiteSpace(sessionId) ? null : sessionId,
                Tool: string.IsNullOrWhiteSpace(tool) ? null : tool,
                Target: safeTarget,
                Key: string.IsNullOrWhiteSpace(key) ? null : key,
                Scope: string.IsNullOrWhiteSpace(scope) ? null : scope,
                Actor: string.IsNullOrWhiteSpace(actor) ? null : actor,
                Mode: string.IsNullOrWhiteSpace(mode) ? null : mode,
                BypassedByFull: bypassedByFull);
            var line = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry, EntryJson) + Environment.NewLine);
            var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = PlatformFs.PrivateFileMode;
            using var stream = new FileStream(_path, options);
            stream.Write(line);
        }
    }

    internal void Record(
        string category,
        SecurityAction action,
        string summary,
        SecuritySettings settings,
        string? sessionId = null,
        string? tool = null,
        string? target = null,
        string? mode = null,
        bool? bypassedByFull = null) =>
        RecordEvent(
            category,
            action.ToString(),
            summary,
            settings,
            sessionId: sessionId,
            tool: tool,
            target: target,
            mode: mode,
            bypassedByFull: bypassedByFull);

    private void RotateIfNeededLocked()
    {
        if (!File.Exists(_path)) return;
        try
        {
            if (new FileInfo(_path).Length <= MaxSegmentBytes) return;
            var oldest = ArchivePath(MaxArchivedSegments);
            if (File.Exists(oldest)) File.Delete(oldest);
            for (var i = MaxArchivedSegments - 1; i >= 1; i--)
            {
                var src = ArchivePath(i);
                if (File.Exists(src)) File.Move(src, ArchivePath(i + 1), overwrite: true);
            }
            File.Move(_path, ArchivePath(1), overwrite: true);
        }
        catch (IOException) { }
    }

    private static string SanitizeText(string text, SecuritySettings? settings, int maxLen)
    {
        var redacted = SecurityContentScanner.Redact(
            settings is null ? text : SecurityContentScanner.Redact(text, settings));
        return redacted.Length <= maxLen ? redacted : redacted[..maxLen] + "…";
    }
}
