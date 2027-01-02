using FuFuCode.Imports.Sources;

namespace FuFuCode.Imports;

/// <summary>
/// 外部 Agent 会话源注册表。内置首批四大适配器（Claude Code、Codex、Kimi Code、FuFuCode 老会话），
/// 并开放 <see cref="Register"/> 插槽供未来 SDK 扩展无侵入挂载更多 Agent 导入源。
/// </summary>
public sealed class SessionImportRegistry
{
    private readonly Lock _gate = new();
    private readonly List<ISessionImportSource> _sources = [];

    public static SessionImportRegistry Default { get; } = CreateDefault();

    public static SessionImportRegistry CreateDefault()
    {
        var registry = new SessionImportRegistry();
        registry.Register(new ClaudeCodeImportSource());
        registry.Register(new CodexImportSource());
        registry.Register(new KimiCodeImportSource());
        registry.Register(new FuFuCodeLegacyImportSource());
        return registry;
    }

    public void Register(ISessionImportSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (_gate)
        {
            _sources.RemoveAll(s => string.Equals(s.SourceId, source.SourceId, StringComparison.OrdinalIgnoreCase));
            _sources.Add(source);
        }
    }

    public IReadOnlyList<ISessionImportSource> All()
    {
        lock (_gate) return _sources.ToArray();
    }

    public ISessionImportSource? Find(string idOrAlias)
    {
        if (string.IsNullOrWhiteSpace(idOrAlias)) return null;
        var key = idOrAlias.Trim();
        lock (_gate)
        {
            foreach (var source in _sources)
            {
                if (string.Equals(source.SourceId, key, StringComparison.OrdinalIgnoreCase))
                    return source;
                foreach (var alias in source.Aliases)
                {
                    if (string.Equals(alias, key, StringComparison.OrdinalIgnoreCase))
                        return source;
                }
            }
        }
        return null;
    }

    /// <summary>解析用户传入的源列表；空或含 "auto" 返回全部已注册源。</summary>
    public IReadOnlyList<ISessionImportSource> Resolve(IReadOnlyList<string>? requested)
    {
        if (requested is null || requested.Count == 0)
            return All();

        var selected = new List<ISessionImportSource>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in requested)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(token, "auto", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "all", StringComparison.OrdinalIgnoreCase))
                    return All();
                var found = Find(token) ?? throw new ArgumentException(
                    $"未知的会话导入源：{token}（当前支持：{string.Join(", ", All().Select(s => s.SourceId))}）。");
                if (seen.Add(found.SourceId)) selected.Add(found);
            }
        }
        return selected.Count > 0 ? selected : All();
    }

    /// <summary>针对显式 --from 路径自动嗅探归属的适配器集合。</summary>
    public IReadOnlyList<ISessionImportSource> SniffSourcesForPath(string path, IReadOnlyList<ISessionImportSource> candidates)
    {
        var matched = new List<ISessionImportSource>();
        foreach (var source in candidates)
        {
            try
            {
                if (source.CanSniffPath(path)) matched.Add(source);
            }
            catch { }
        }
        return matched;
    }
}
