using Fumo.Kernel;
using System.Collections.Frozen;

namespace Fumo.Coding;

/// <summary>Shared physical file operations and command protocol. The host owns authorization and execution.</summary>
public abstract partial class CodingToolSet
{
    internal readonly string _workspaceRoot;
    private readonly string _workspacePrefix;
    internal static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    // 默认检索与遍历时忽略的噪音文件夹（FrozenSet 支持 ReadOnlySpan<char> 零分配查找）
    internal static readonly FrozenSet<string> ExcludedDirectories = FrozenSet.ToFrozenSet(
        [
            ".git", ".claude", "bin", "obj", "node_modules", "out", "artifacts", ".vs", ".idea", ".workbuddy",
            "dist", "target", "coverage", "venv", ".venv", ".next", ".gradle", "__pycache__", ".dart_tool",
            ".pytest_cache", ".mypy_cache", ".terraform", "Pods", "DerivedData", ".next-cache"
        ],
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal CodingToolSet(string workspaceRoot)
    {
        _workspaceRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(workspaceRoot));
        // 驱动器根（"C:\"）本身已带分隔符，不能再补一个；其余路径统一补一个，
        // 避免根目录带尾分隔符时所有子路径被误判为越界。
        _workspacePrefix = Path.EndsInDirectorySeparator(_workspaceRoot)
            ? _workspaceRoot
            : _workspaceRoot + Path.DirectorySeparatorChar;
    }

    public string WorkspaceRoot => _workspaceRoot;

    internal abstract bool SecurityReadable(string path);
    /// <summary>为一次目录遍历或列目录构造策略快照谓词，避免并行热循环逐文件重算动态安全策略。</summary>
    internal virtual Func<string, bool> CreateTraversalReadFilter() => SecurityReadable;
    internal abstract bool DeniesWrite(string target, string writeTarget, bool committing = false);
    internal abstract string? ResolveWritablePath(string path, out string error);
    internal abstract string? ResolveReadablePath(string path, string root, out bool transformed, out string error);
    internal string? ResolveReadablePath(string path, string root, out string error) =>
        ResolveReadablePath(path, root, out _, out error);

    // Host boundary for implicit paths (repository discovery, ignore files and atomic writes).
    internal virtual Func<string, bool>? WorkspaceGuard => null;

    /// <summary>可选冷树批量读钩子（仅用于多文件冷批量扫描；单文件热读不走此路径）。</summary>
    internal virtual bool SupportsColdBatchRead => false;
    internal virtual void ReadFilesBatch(IReadOnlyList<string> paths, Action<int, ReadOnlySpan<byte>> onFile, CancellationToken ct) =>
        throw new NotSupportedException();

    internal string Relative(string fullPath) =>
        Path.GetRelativePath(_workspaceRoot, fullPath).Replace('\\', '/');

    /// <summary>
    /// 为一次检索建立独立上下文：检索根、展示基准与从仓库根到检索根的 .gitignore 分层。
    /// 工作区根只用来决定展示路径，不参与检索坐标。
    /// </summary>
    internal SearchScope CreateSearchScope(string targetDirectory, bool includeIgnored) =>
        SearchScope.Create(_workspaceRoot, targetDirectory, includeIgnored, NestedIgnoreRules, WorkspaceGuard);

    private volatile PermissionMode _mode = PermissionMode.Default;

    /// <summary>当前会话的权限模式（默认 Default）。Plan 模式下禁止修改文件与执行系统命令。</summary>
    public PermissionMode Mode
    {
        get => _mode;
        set => _mode = value;
    }

    internal bool IsWithinWorkspace(string path) =>
        path.Equals(_workspaceRoot, PathComparison) ||
        path.StartsWith(_workspacePrefix, PathComparison);

    /// <summary>
    /// 逐级解析符号链接/目录联接。只解析叶子或最近的已存在祖先前不够：
    /// 工作区内若存在 link -&gt; C:\outside，已存在的 link\victim.txt 会绕过检查。
    /// </summary>
    internal static string ResolveRealPath(string path) => KernelPathResolver.ResolveRealPath(path);

    internal static int SafeSliceLength(string text, int length)
    {
        if (length <= 0) return 0;
        if (length >= text.Length) return text.Length;
        // 不要劈开代理对。
        return char.IsHighSurrogate(text[length - 1]) ? length - 1 : length;
    }

    internal sealed record CodingPrimitive(CapabilityDescriptor Descriptor,
        Func<CodingToolSet, PureToolCall, CancellationToken, Task<PureToolResult>> Execute);

    // Delay collection until every field in all partial class files has been initialized.
    private static readonly Lazy<IReadOnlyDictionary<string, CodingPrimitive>> Registry = new(BuildCodingRegistry);
    private static IReadOnlyDictionary<string, CodingPrimitive> BuildCodingRegistry() =>
        new[] { ReadFile, WriteFile, EditFile, ListDir, GrepSearch, GlobFiles, RunCommand }
            .Select(item => item with { Descriptor = item.Descriptor with { Source = ToolSource.Primitive, Origin = "kernel" } })
            .ToDictionary(item => item.Descriptor.Name, StringComparer.Ordinal);
    internal static IReadOnlyDictionary<string, CodingPrimitive> CodingPrimitives => Registry.Value;
}
