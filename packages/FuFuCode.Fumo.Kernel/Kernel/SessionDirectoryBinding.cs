using System.Text.Json.Serialization;

namespace FuFuCode.Core;

/// <summary>附加目录在当前会话中的访问级别：默认可读写（<see cref="ReadWrite"/>），可显式降为只读（<see cref="ReadOnly"/>）。</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum SessionDirectoryAccess
{
    ReadWrite = 0,
    ReadOnly = 1,
}

/// <summary>
/// 绑定到单个会话的附加目录项（主目录之外）。
/// 规格字符串格式：<c>[ro:|rw:][alias=]path</c>，例如 <c>C:\repoB</c>、<c>ro:C:\docs</c>、<c>ro:ref=C:\specs</c>。
/// </summary>
public sealed record SessionDirectoryBinding(
    string Path,
    SessionDirectoryAccess Access = SessionDirectoryAccess.ReadWrite,
    string? Alias = null)
{
    public const int MaxAliasLength = 64;

    [JsonIgnore]
    public string AccessCode => Access == SessionDirectoryAccess.ReadOnly ? "ro" : "rw";

    [JsonIgnore]
    public bool IsReadOnly => Access == SessionDirectoryAccess.ReadOnly;

    [JsonIgnore]
    public string DisplayName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Alias)) return Alias.Trim();
            var trimmed = PlatformFs.TrimEndSeparators(Path);
            var name = System.IO.Path.GetFileName(trimmed);
            return string.IsNullOrWhiteSpace(name) ? trimmed : name;
        }
    }

    public string FormatSpec()
    {
        var prefix = Access == SessionDirectoryAccess.ReadOnly ? "ro:" : string.Empty;
        var aliasPart = string.IsNullOrWhiteSpace(Alias) ? string.Empty : Alias.Trim() + "=";
        return prefix + aliasPart + Path;
    }

    public static bool TryParseAccess(string? raw, out SessionDirectoryAccess access)
    {
        access = SessionDirectoryAccess.ReadWrite;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        switch (raw.Trim().ToLowerInvariant())
        {
            case "rw":
            case "readwrite":
            case "read-write":
            case "read_write":
            case "write":
                access = SessionDirectoryAccess.ReadWrite;
                return true;
            case "ro":
            case "readonly":
            case "read-only":
            case "read_only":
            case "read":
                access = SessionDirectoryAccess.ReadOnly;
                return true;
            default:
                return false;
        }
    }

    public static SessionDirectoryAccess ParseAccess(string? raw) =>
        TryParseAccess(raw, out var access)
            ? access
            : throw new ArgumentException($"不支持的目录访问级别：'{raw}'（仅支持 rw / ro）。", nameof(raw));

    public static bool IsValidAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) return false;
        var trimmed = alias.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxAliasLength || trimmed is "." or "..")
            return false;
        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) return false;
            if (ch is '/' or '\\' or ':' or '=' or '*' or '?' or '"' or '<' or '>' or '|') return false;
        }
        return true;
    }

    public static string NormalizePath(string rawPath, string? baseDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rawPath);
        var expanded = ExpandHome(rawPath.Trim());
        var combined = System.IO.Path.IsPathRooted(expanded) || string.IsNullOrWhiteSpace(baseDirectory)
            ? System.IO.Path.GetFullPath(expanded)
            : System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDirectory, expanded));
        return PlatformFs.TrimEndSeparators(combined);
    }

    /// <summary>
    /// 解析目录规格字符串：<c>[ro:|rw:][alias=]path</c>。
    /// 相对路径基于 <paramref name="baseDirectory"/> 解析；默认要求目标目录真实存在。
    /// </summary>
    public static bool TryParseSpec(
        string? spec,
        string baseDirectory,
        out SessionDirectoryBinding? binding,
        out string error,
        bool requireExists = true)
    {
        binding = null;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "目录路径不能为空。";
            return false;
        }

        var remaining = spec.Trim();
        var access = SessionDirectoryAccess.ReadWrite;
        if (remaining.StartsWith("ro:", StringComparison.OrdinalIgnoreCase))
        {
            access = SessionDirectoryAccess.ReadOnly;
            remaining = remaining[3..].Trim();
        }
        else if (remaining.StartsWith("rw:", StringComparison.OrdinalIgnoreCase))
        {
            access = SessionDirectoryAccess.ReadWrite;
            remaining = remaining[3..].Trim();
        }

        if (string.IsNullOrWhiteSpace(remaining))
        {
            error = "目录路径不能为空。";
            return false;
        }

        string? alias = null;
        var rawPath = remaining;
        var eq = remaining.IndexOf('=');
        if (eq > 0 && eq < remaining.Length - 1)
        {
            var left = remaining[..eq].Trim();
            var right = remaining[(eq + 1)..].Trim();
            if (IsValidAlias(left) && !string.IsNullOrWhiteSpace(right))
            {
                // 如果整串本身就是一个已存在的字面目录名（极端情况目录名含 '='），保留原路径。
                var literalExists = TryNormalizeSafe(remaining, baseDirectory, out var literalFull) && Directory.Exists(literalFull);
                var rightExists = TryNormalizeSafe(right, baseDirectory, out var rightFull) && Directory.Exists(rightFull);
                if (!literalExists || rightExists)
                {
                    alias = left;
                    rawPath = right;
                }
            }
        }

        if (!TryNormalizeSafe(rawPath, baseDirectory, out var normalized))
        {
            error = $"无效的目录路径：{rawPath}";
            return false;
        }

        if (requireExists && !Directory.Exists(normalized))
        {
            error = $"目录不存在：{normalized}";
            return false;
        }

        binding = new SessionDirectoryBinding(normalized, access, alias);
        return true;
    }

    private static bool TryNormalizeSafe(string rawPath, string baseDirectory, out string normalized)
    {
        normalized = string.Empty;
        try
        {
            normalized = NormalizePath(rawPath, baseDirectory);
            return !string.IsNullOrWhiteSpace(normalized);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string ExpandHome(string path)
    {
        if (path == "~")
            return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
                return System.IO.Path.Combine(home, path[2..]);
        }
        return path;
    }
}

/// <summary>
/// 单个会话的运行时目录集合（1 主目录 + N 有序附加目录，线程安全，支持热增删与订阅广播）。
/// 路径匹配统一使用最长前缀规则，避免嵌套绑定（例如把父目录绑为 ro 或子目录绑为 ro）产生歧义。
/// </summary>
public sealed class SessionDirectorySet
{
    public const int MaxAdditionalDirectories = 32;

    private readonly Lock _gate = new();
    private readonly List<SessionDirectoryBinding> _additional = [];
    private readonly string _primaryRealRoot;

    public SessionDirectorySet(string primaryRoot, IEnumerable<SessionDirectoryBinding>? initial = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(primaryRoot);
        PrimaryRoot = PlatformFs.TrimEndSeparators(Path.GetFullPath(primaryRoot));
        _primaryRealRoot = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(PrimaryRoot));
        if (initial is not null)
            LoadInitial(initial);
    }

    public string PrimaryRoot { get; }

    /// <summary>附加目录集合发生实际变更后触发（传递变更后的不可变快照）。</summary>
    public event Action<IReadOnlyList<SessionDirectoryBinding>>? Changed;

    public IReadOnlyList<SessionDirectoryBinding> Snapshot()
    {
        lock (_gate) return _additional.ToArray();
    }

    public IReadOnlyList<string> AllRoots()
    {
        lock (_gate)
        {
            var result = new string[_additional.Count + 1];
            result[0] = PrimaryRoot;
            for (var i = 0; i < _additional.Count; i++)
                result[i + 1] = _additional[i].Path;
            return result;
        }
    }

    public IReadOnlyList<string> WritableAdditionalRoots()
    {
        lock (_gate)
        {
            var result = new List<string>(_additional.Count);
            foreach (var item in _additional)
            {
                if (!item.IsReadOnly)
                    result.Add(item.Path);
            }
            return result;
        }
    }

    public IReadOnlyList<string> AdditionalPaths()
    {
        lock (_gate)
        {
            if (_additional.Count == 0) return [];
            var result = new string[_additional.Count];
            for (var i = 0; i < _additional.Count; i++)
                result[i] = _additional[i].Path;
            return result;
        }
    }

    /// <summary>
    /// 按最长前缀查找包含 <paramref name="fullPath"/> 的绑定目录（含主目录与全部附加目录，同时核对真实路径）。
    /// </summary>
    public bool TryFindContaining(string fullPath, out SessionDirectoryBinding? binding, out bool isPrimary)
    {
        binding = null;
        isPrimary = false;
        if (string.IsNullOrWhiteSpace(fullPath)) return false;

        string normPath;
        string realPath;
        try
        {
            normPath = PlatformFs.TrimEndSeparators(Path.GetFullPath(fullPath));
            realPath = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(normPath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var bestLength = -1;
        var matchedPrimary = false;
        SessionDirectoryBinding? matchedAdditional = null;

        void Consider(string root, string realRoot, bool primary, SessionDirectoryBinding? candidate)
        {
            var len = MatchRootLength(normPath, realPath, root, realRoot);
            if (len < 0) return;
            // 同长度优先主目录，避免同一真实目录被重复误判。
            if (len > bestLength || (len == bestLength && primary && !matchedPrimary))
            {
                bestLength = len;
                matchedPrimary = primary;
                matchedAdditional = candidate;
            }
        }

        Consider(PrimaryRoot, _primaryRealRoot, primary: true, candidate: null);

        SessionDirectoryBinding[] snapshot;
        lock (_gate) snapshot = _additional.ToArray();

        foreach (var item in snapshot)
        {
            var realRoot = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(item.Path));
            Consider(item.Path, realRoot, primary: false, candidate: item);
        }

        if (bestLength < 0) return false;
        isPrimary = matchedPrimary;
        binding = matchedAdditional;
        return true;
    }

    public bool IsExplicitlyReadOnly(string fullPath) =>
        TryFindContaining(fullPath, out var binding, out var isPrimary) &&
        !isPrimary &&
        binding is { IsReadOnly: true };

    public SessionDirectoryBinding AddOrUpdate(
        string rawPath,
        SessionDirectoryAccess access = SessionDirectoryAccess.ReadWrite,
        string? alias = null,
        bool requireExists = true)
    {
        var normalized = SessionDirectoryBinding.NormalizePath(rawPath, PrimaryRoot);
        if (requireExists && !Directory.Exists(normalized))
            throw new DirectoryNotFoundException($"目录不存在：{normalized}");
        if (!string.IsNullOrWhiteSpace(alias) && !SessionDirectoryBinding.IsValidAlias(alias))
            throw new ArgumentException($"无效的目录别名：'{alias}'。", nameof(alias));

        var cleanAlias = string.IsNullOrWhiteSpace(alias) ? null : alias.Trim();
        var item = new SessionDirectoryBinding(normalized, access, cleanAlias);
        var realTarget = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(normalized));

        IReadOnlyList<SessionDirectoryBinding>? notify = null;
        lock (_gate)
        {
            if (string.Equals(normalized, PrimaryRoot, PlatformFs.PathComparison) ||
                string.Equals(realTarget, _primaryRealRoot, PlatformFs.PathComparison))
                throw new ArgumentException($"目录已是当前会话的主目录，无需重复绑定：{normalized}");

            var existingIndex = FindIndexByPathLocked(normalized, realTarget);
            if (cleanAlias is not null)
            {
                var conflict = FindIndexByAliasLocked(cleanAlias);
                if (conflict >= 0 && conflict != existingIndex)
                    throw new ArgumentException($"目录别名 '{cleanAlias}' 已被 {_additional[conflict].Path} 使用。");
            }

            if (existingIndex >= 0)
            {
                var updated = cleanAlias is null && _additional[existingIndex].Alias is { } prevAlias
                    ? item with { Alias = prevAlias }
                    : item;
                if (_additional[existingIndex] != updated)
                {
                    _additional[existingIndex] = updated;
                    notify = _additional.ToArray();
                }
                item = updated;
            }
            else
            {
                if (_additional.Count >= MaxAdditionalDirectories)
                    throw new InvalidOperationException($"单个会话最多绑定 {MaxAdditionalDirectories} 个附加目录。");
                _additional.Add(item);
                notify = _additional.ToArray();
            }
        }

        if (notify is not null)
            Changed?.Invoke(notify);
        return item;
    }

    public bool Remove(string pathOrAlias, out SessionDirectoryBinding? removed)
    {
        removed = null;
        if (string.IsNullOrWhiteSpace(pathOrAlias)) return false;
        var trimmed = pathOrAlias.Trim();

        string? normalized = null;
        string? realTarget = null;
        try
        {
            normalized = SessionDirectoryBinding.NormalizePath(trimmed, PrimaryRoot);
            realTarget = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(normalized));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }

        IReadOnlyList<SessionDirectoryBinding>? notify = null;
        lock (_gate)
        {
            var index = FindIndexByAliasLocked(trimmed);
            if (index < 0 && normalized is not null)
                index = FindIndexByPathLocked(normalized, realTarget!);
            if (index < 0)
            {
                // 也允许按 DisplayName（目录末段名）在无歧义时移除。
                var byName = new List<int>();
                for (var i = 0; i < _additional.Count; i++)
                {
                    if (string.Equals(_additional[i].DisplayName, trimmed, PlatformFs.PathComparison))
                        byName.Add(i);
                }
                if (byName.Count == 1) index = byName[0];
            }
            if (index < 0) return false;

            removed = _additional[index];
            _additional.RemoveAt(index);
            notify = _additional.ToArray();
        }

        Changed?.Invoke(notify);
        return true;
    }

    public IReadOnlyList<SessionDirectoryBinding> ReplaceAll(
        IEnumerable<SessionDirectoryBinding> bindings,
        bool requireExists = true,
        bool allowPrimarySkip = false)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var next = new List<SessionDirectoryBinding>();
        var seenPaths = new HashSet<string>(PlatformFs.PathComparer);
        var seenRealPaths = new HashSet<string>(PlatformFs.PathComparer);
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in bindings)
        {
            var normalized = SessionDirectoryBinding.NormalizePath(raw.Path, PrimaryRoot);
            if (requireExists && !Directory.Exists(normalized))
                throw new DirectoryNotFoundException($"目录不存在：{normalized}");
            if (!string.IsNullOrWhiteSpace(raw.Alias) && !SessionDirectoryBinding.IsValidAlias(raw.Alias))
                throw new ArgumentException($"无效的目录别名：'{raw.Alias}'。");
            var realTarget = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(normalized));
            if (string.Equals(normalized, PrimaryRoot, PlatformFs.PathComparison) ||
                string.Equals(realTarget, _primaryRealRoot, PlatformFs.PathComparison))
            {
                if (allowPrimarySkip) continue;
                throw new ArgumentException($"目录已是当前会话的主目录，无需重复绑定：{normalized}");
            }
            if (!seenPaths.Add(normalized) || !seenRealPaths.Add(realTarget))
                continue;
            var cleanAlias = string.IsNullOrWhiteSpace(raw.Alias) ? null : raw.Alias.Trim();
            if (cleanAlias is not null && !seenAliases.Add(cleanAlias))
                throw new ArgumentException($"目录别名重复：'{cleanAlias}'。");
            if (next.Count >= MaxAdditionalDirectories)
                throw new InvalidOperationException($"单个会话最多绑定 {MaxAdditionalDirectories} 个附加目录。");
            next.Add(new SessionDirectoryBinding(normalized, raw.Access, cleanAlias));
        }

        IReadOnlyList<SessionDirectoryBinding>? notify = null;
        IReadOnlyList<SessionDirectoryBinding> snapshot;
        lock (_gate)
        {
            if (!_additional.SequenceEqual(next))
            {
                _additional.Clear();
                _additional.AddRange(next);
                notify = _additional.ToArray();
            }
            snapshot = _additional.ToArray();
        }

        if (notify is not null)
            Changed?.Invoke(notify);
        return snapshot;
    }

    private void LoadInitial(IEnumerable<SessionDirectoryBinding> initial)
    {
        var seenPaths = new HashSet<string>(PlatformFs.PathComparer);
        var seenAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in initial)
        {
            if (string.IsNullOrWhiteSpace(raw.Path)) continue;
            string normalized;
            try { normalized = SessionDirectoryBinding.NormalizePath(raw.Path, PrimaryRoot); }
            catch { continue; }
            if (string.Equals(normalized, PrimaryRoot, PlatformFs.PathComparison)) continue;
            if (!seenPaths.Add(normalized)) continue;
            var alias = string.IsNullOrWhiteSpace(raw.Alias) ? null : raw.Alias.Trim();
            if (alias is not null && (!SessionDirectoryBinding.IsValidAlias(alias) || !seenAliases.Add(alias)))
                alias = null;
            _additional.Add(new SessionDirectoryBinding(normalized, raw.Access, alias));
            if (_additional.Count >= MaxAdditionalDirectories) break;
        }
    }

    private int FindIndexByPathLocked(string normalized, string realTarget)
    {
        for (var i = 0; i < _additional.Count; i++)
        {
            var cur = _additional[i];
            if (string.Equals(cur.Path, normalized, PlatformFs.PathComparison))
                return i;
            var curReal = PlatformFs.TrimEndSeparators(PlatformFs.ResolveRealPath(cur.Path));
            if (string.Equals(curReal, realTarget, PlatformFs.PathComparison))
                return i;
        }
        return -1;
    }

    private int FindIndexByAliasLocked(string alias)
    {
        for (var i = 0; i < _additional.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(_additional[i].Alias) &&
                string.Equals(_additional[i].Alias, alias, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return -1;
    }

    private static int MatchRootLength(string normPath, string realPath, string root, string realRoot)
    {
        var best = -1;
        if (PlatformFs.IsSubPathOf(normPath, root))
            best = Math.Max(best, root.Length);
        if (PlatformFs.IsSubPathOf(realPath, realRoot))
            best = Math.Max(best, realRoot.Length);
        return best;
    }
}
