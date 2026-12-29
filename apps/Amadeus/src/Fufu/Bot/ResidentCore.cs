using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;

namespace FuFuCode.Fufu.Bot;

/// <summary>FUFU 常驻实体的四类长期记忆作用域。</summary>
public enum ResidentMemoryScope
{
    Identity,
    User,
    Project,
    Agent,
}

/// <summary>一条可审计的常驻观察记录；观察阶段不触发执行。</summary>
public sealed record ResidentObservation(
    DateTimeOffset Timestamp,
    string Source,
    string Kind,
    string Subject,
    string Summary,
    string? CorrelationId = null);

/// <summary>
/// FUFU 的会话外常驻核心（第一阶段）。
/// 负责身份元数据、用户可编辑记忆和观察账本，不负责模型调用、任务执行或权限放行。
/// </summary>
public sealed class ResidentCore
{
    private static readonly IReadOnlyDictionary<string, ResidentMemoryScope> ScopeAliases =
        new Dictionary<string, ResidentMemoryScope>(StringComparer.OrdinalIgnoreCase)
        {
            ["identity"] = ResidentMemoryScope.Identity,
            ["身份"] = ResidentMemoryScope.Identity,
            ["user"] = ResidentMemoryScope.User,
            ["用户"] = ResidentMemoryScope.User,
            ["project"] = ResidentMemoryScope.Project,
            ["项目"] = ResidentMemoryScope.Project,
            ["agent"] = ResidentMemoryScope.Agent,
            ["代理"] = ResidentMemoryScope.Agent,
        };

    private const int SchemaVersion = 1;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private static readonly JsonSerializerOptions CompactJsonOptions = new(JsonSerializerDefaults.Web);

    // Instances for the same data root share a gate. This is an in-process guarantee;
    // it does not coordinate independent processes or external editors.
    private static readonly ConcurrentDictionary<string, object> RootGates = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private readonly string _root;
    private readonly string _memoryRoot;
    private readonly string _observationPath;
    private readonly object _gate;

    public ResidentCore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _root = Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot)), "resident");
        _gate = RootGates.GetOrAdd(_root, static _ => new object());
        _memoryRoot = Path.Combine(_root, "memory");
        _observationPath = Path.Combine(_root, "observations.jsonl");
        lock (_gate)
        {
            Directory.CreateDirectory(_memoryRoot);
            EnsureMemoryFiles();
        }
    }

    public string Root => _root;
    public string MemoryRoot => _memoryRoot;
    public string ObservationPath => _observationPath;

    /// <summary>常驻实体的固定身份元数据，不随聊天会话重建。</summary>
    public ResidentIdentity Identity
    {
        get { lock (_gate) return ReadJson(Path.Combine(_root, "identity.json"), ResidentIdentity.Default); }
    }

    public ResidentIdentity UpdateIdentity(Func<ResidentIdentity, ResidentIdentity> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_gate)
        {
            var next = change(Identity) with { SchemaVersion = SchemaVersion };
            WriteJson(Path.Combine(_root, "identity.json"), next);
            return next;
        }
    }

    /// <summary>读取某个作用域的 Markdown 记忆；文件不存在时返回空正文。</summary>
    public static bool TryParseScope(string value, out ResidentMemoryScope scope) =>
        ScopeAliases.TryGetValue(value.Trim(), out scope);

    public string BuildPromptSection()
    {
        var identity = Identity;
        var sections = new List<string>
        {
            "## FUFU 常驻身份",
            $"名称：{identity.Name}",
            $"描述：{identity.Description}",
            $"人格原则：{identity.Personality}",
        };
        foreach (var scope in Enum.GetValues<ResidentMemoryScope>())
        {
            var text = ReadMemory(scope).Trim();
            if (string.IsNullOrWhiteSpace(text)) continue;
            sections.Add($"\n## FUFU 记忆：{scope}\n{text}");
        }
        sections.Add("\n记忆规则：只有用户明确要求记住的内容才能写入长期记忆；不确定时先询问。长期记忆可被用户查看、修改或删除。常驻观察不会自动执行任务；用户当前明确交办的简单任务可使用已授权工具完成。不擅自建立后台循环或向外部渠道发送消息。");
        sections.Add("\n## FUFU 电脑操控\n" +
            "- 仅在用户明确要求操作桌面时使用 computer_* 工具；工具未出现表示用户尚未开启电脑操控。\n" +
            "- 点击前先用 computer_screenshot 观察界面，坐标一律使用物理屏幕像素。\n" +
            "- computer_mouse 点击需传 deliveryMode=\"foreground\"、route=\"win32\" 和 x/y；FUFU 会先爬到目标旁再执行点击。\n" +
            "- 目标窗口移动、遮挡或隐藏时工具会返回 target_stale；重新截图观察后再试，不要沿用旧坐标。\n" +
            "- 不要点击付款、删除、权限授予等敏感按钮，除非用户明确指定。");
        return string.Join("\n", sections);
    }

    public string ReadMemory(ResidentMemoryScope scope)
    {
        var path = MemoryPath(scope);
        lock (_gate) return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }

    /// <summary>由用户或受控设置界面写入可编辑 Markdown 记忆。</summary>
    public void WriteMemory(ResidentMemoryScope scope, string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        lock (_gate)
        {
            Directory.CreateDirectory(_memoryRoot);
            WriteTextAtomically(MemoryPath(scope), markdown);
        }
    }

    public void AppendMemory(ResidentMemoryScope scope, string fact)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fact);
        lock (_gate)
        {
            var current = ReadMemory(scope).TrimEnd();
            var entry = $"\n- {DateTimeOffset.UtcNow:yyyy-MM-dd}: {fact.Trim()}\n";
            WriteMemory(scope, current + entry);
        }
    }

    public bool ForgetMemory(ResidentMemoryScope scope, string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        lock (_gate)
        {
            var current = ReadMemory(scope);
            var lines = current.Split(["\r\n", "\n"], StringSplitOptions.None);
            var kept = lines.Where(line => !line.Contains(text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
            if (kept.Length == lines.Length) return false;
            WriteMemory(scope, string.Join(Environment.NewLine, kept));
            return true;
        }
    }

    /// <summary>
    /// 记录观察事件。事件只进入账本，不触发 FUMO、工具、任务或外部消息。
    /// </summary>
    public void Observe(string source, string kind, string subject, string summary, string? correlationId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentException.ThrowIfNullOrWhiteSpace(summary);
        var observation = new ResidentObservation(
            DateTimeOffset.UtcNow,
            source.Trim(),
            kind.Trim(),
            subject?.Trim() ?? string.Empty,
            summary.Trim(),
            correlationId?.Trim());
        try
        {
            var line = JsonSerializer.Serialize(observation, CompactJsonOptions);
            lock (_gate) File.AppendAllText(_observationPath, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            Integration.FufuLog.Write($"resident observation failed: {ex.GetType().Name}");
        }
    }

    /// <summary>读取最近的观察事件，结果按旧到新排列。</summary>
    public IReadOnlyList<ResidentObservation> ReadObservations(int count = 100)
    {
        if (count <= 0) return Array.Empty<ResidentObservation>();
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_observationPath)) return Array.Empty<ResidentObservation>();
                // Preserve the previous last-N-lines behavior without loading the entire log.
                var lines = new Queue<string>();
                foreach (var line in File.ReadLines(_observationPath))
                {
                    if (lines.Count == count) lines.Dequeue();
                    lines.Enqueue(line);
                }
                var result = new List<ResidentObservation>(lines.Count);
                foreach (var line in lines)
                {
                    try
                    {
                        var item = JsonSerializer.Deserialize<ResidentObservation>(line, JsonOptions);
                        if (item is not null) result.Add(item);
                    }
                    catch { }
                }
                return result;
            }
        }
        catch (Exception ex)
        {
            Integration.FufuLog.Write($"resident observation read failed: {ex.GetType().Name}");
            return Array.Empty<ResidentObservation>();
        }
    }

    private void EnsureMemoryFiles()
    {
        foreach (var scope in Enum.GetValues<ResidentMemoryScope>())
        {
            var path = MemoryPath(scope);
            CreateIfMissing(path, DefaultMemory(scope));
        }
        CreateIfMissing(Path.Combine(_root, "identity.json"), JsonSerializer.Serialize(ResidentIdentity.Default, JsonOptions));
    }

    private string MemoryPath(ResidentMemoryScope scope) => Path.Combine(_memoryRoot, scope switch
    {
        ResidentMemoryScope.Identity => "IDENTITY.md",
        ResidentMemoryScope.User => "USER.md",
        ResidentMemoryScope.Project => "PROJECT.md",
        ResidentMemoryScope.Agent => "AGENTS.md",
        _ => throw new ArgumentOutOfRangeException(nameof(scope)),
    });

    private static string DefaultMemory(ResidentMemoryScope scope) => scope switch
    {
        ResidentMemoryScope.Identity => "# FUFU Identity\n\nThis file is user-editable. Keep stable identity and behavior principles here.\n",
        ResidentMemoryScope.User => "# User Memory\n\nAdd durable user preferences and explicitly confirmed facts here.\n",
        ResidentMemoryScope.Project => "# Project Memory\n\nAdd project-specific goals and durable context here.\n",
        ResidentMemoryScope.Agent => "# Agent Memory\n\nRecord observed agent ownership, handoffs, and durable work context here.\n",
        _ => "",
    };

    private static T ReadJson<T>(string path, T fallback)
    {
        try
        {
            if (!File.Exists(path)) return fallback;
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonOptions) ?? fallback;
        }
        catch { return fallback; }
    }

    private static void WriteJson<T>(string path, T value)
    {
        WriteTextAtomically(path, JsonSerializer.Serialize(value, JsonOptions));
    }

    private static void CreateIfMissing(string path, string contents)
    {
        if (File.Exists(path)) return;
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, contents);
            try { File.Move(temp, path, overwrite: false); }
            catch (IOException) when (File.Exists(path))
            {
                // Another creator won the race; never replace its file.
            }
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static void WriteTextAtomically(string path, string contents)
    {
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, contents);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}

public sealed record ResidentIdentity(
    int SchemaVersion,
    string Name,
    string Description,
    string Personality,
    DateTimeOffset CreatedAt)
{
    public static ResidentIdentity Default { get; } = new(
        1,
        "FUFU",
        "一个独立运行的桌面 AI 玩偶和长期个人 Bot。",
        "温柔、清晰、可解释；观察先于行动，敏感操作必须获得明确授权。",
        DateTimeOffset.UtcNow);
}
