using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using FuFuReFS;
using FuFuReFS.Client;
using FuFuReFS.Store;

namespace Fumo;

/// <summary>由 <see cref="RefsDaemonAdapter"/> 颁发的托管工作区租约。</summary>
public sealed record RefsDaemonLease(string Id, string Root, bool Warm);

/// <summary>工作区检查点摘要（来自常驻 Daemon 或进程内纯库回退）。</summary>
public sealed record RefsDaemonCheckpoint(string Id, int ChangedPaths, bool Incremental, int JournalRecords, string? FallbackReason);

/// <summary>异步回收队列回执。</summary>
public sealed record RefsDaemonReclaim(bool Queued, string? Reason, long LogicalBytes);

/// <summary>FuFuReFS 常驻服务或本地纯库回退会话的运行态快照。</summary>
public sealed record RefsDaemonStatus(
    int ActiveLeases,
    int ReadyWorkspaces,
    long Adopted,
    long Recycled,
    int Restored,
    int PendingReclaims,
    bool LocalFallback,
    int DrainErrors,
    long ColdRents,
    long Evicted,
    long JournalPolls,
    long JournalInvalidations,
    bool JournalHasNames);

/// <summary>
/// 可选的本地 <c>FuFuReFS.Daemon</c> + <see cref="DaemonClient"/> 托管适配器：
/// <list type="bullet">
///   <item>按显式参数 &gt; 环境变量 <c>FUFUCODE_REFS_DAEMON_PIPE</c> &gt; 项目 <c>.fumo/workspace.json</c> 的
///         <c>refsDaemonPipe</c> 解析可选命名管道；</item>
///   <item>在 Windows 且配置了管道名时连接同权限本地 <c>FuFuReFS.Daemon</c>（保活长连接 + 预热/跨重启复用池）；</item>
///   <item>未配置管道、Daemon 未启动、低权限环境无法连接或非 Windows 平台时，通过 <c>fallbackStore</c> 或直连
///         <see cref="SnapshotStore"/> 透明降级为纯库无服务模式，不强依赖任何后台守护进程。</item>
/// </list>
/// </summary>
public sealed class RefsDaemonAdapter : IDisposable
{
    public const string PipeEnvironmentVariable = "FUFUCODE_REFS_DAEMON_PIPE";
    public const string TimeoutEnvironmentVariable = "FUFUCODE_REFS_DAEMON_TIMEOUT_MS";
    public const int DefaultConnectTimeoutMs = 2000;

    private readonly ITransport _transport;
    private bool _disposed;

    private RefsDaemonAdapter(string storePath, string branch, string? configuredPipeName, ITransport transport)
    {
        StorePath = storePath;
        Branch = branch;
        ConfiguredPipeName = configuredPipeName;
        _transport = transport;
    }

    public string StorePath { get; }
    public string Branch { get; }
    public string? ConfiguredPipeName { get; }
    public bool IsDaemonConfigured => !string.IsNullOrWhiteSpace(ConfiguredPipeName);

    /// <summary>解析可选管道名：显式参数 &gt; 环境变量 <c>FUFUCODE_REFS_DAEMON_PIPE</c> &gt; 项目配置 <c>refsDaemonPipe</c>。</summary>
    public static string? ResolvePipeName(string? explicitPipe = null, string? projectRoot = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPipe)) return explicitPipe.Trim();
        var env = Environment.GetEnvironmentVariable(PipeEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            try
            {
                var cfg = WorkspaceConfiguration.Load(projectRoot);
                if (!string.IsNullOrWhiteSpace(cfg.RefsDaemonPipe)) return cfg.RefsDaemonPipe.Trim();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
                // 项目配置不可读时不阻断默认纯库路径。
            }
        }
        return null;
    }

    /// <summary>解析可选连接超时（毫秒）：显式参数 &gt; 环境变量 <c>FUFUCODE_REFS_DAEMON_TIMEOUT_MS</c> &gt; 项目配置 &gt; 2000。</summary>
    public static int ResolveConnectTimeoutMs(int? explicitTimeoutMs = null, string? projectRoot = null)
    {
        if (explicitTimeoutMs is { } explicitValue)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(explicitValue, nameof(explicitTimeoutMs));
            return explicitValue;
        }
        var env = Environment.GetEnvironmentVariable(TimeoutEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(env) && int.TryParse(env.Trim(), out var parsed) && parsed >= 0)
            return parsed;
        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            try
            {
                var cfg = WorkspaceConfiguration.Load(projectRoot);
                if (cfg.RefsDaemonTimeoutMs is >= 0 and var configured) return configured;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            {
            }
        }
        return DefaultConnectTimeoutMs;
    }

    /// <summary>
    /// 打开 Store v3 会话适配器：Windows 且存在配置管道时优先连本地 <c>FuFuReFS.Daemon</c> 并带
    /// <c>fallbackStore</c> 透明回退；否则直接走无服务的纯库 <see cref="SnapshotStore"/>。
    /// </summary>
    public static RefsDaemonAdapter Open(string storePath, string branch = "main",
        string? pipeName = null, int? connectTimeoutMs = null, string? projectRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(branch);
        var fullStore = WorkspaceFiles.Full(storePath);
        WorkspaceFiles.NoLinks(fullStore);
        var effectivePipe = ResolvePipeName(pipeName, projectRoot);
        var timeoutMs = ResolveConnectTimeoutMs(connectTimeoutMs, projectRoot);

        ITransport transport = OperatingSystem.IsWindows() && !string.IsNullOrWhiteSpace(effectivePipe)
            ? OpenWindowsDaemonTransport(effectivePipe, timeoutMs, fullStore, branch)
            : new DirectStoreTransport(fullStore, branch);
        return new RefsDaemonAdapter(fullStore, branch, effectivePipe, transport);
    }

    // 隔离 Windows 专属类型，避免非 Windows 平台提前 JIT FuFuReFS.Client.DaemonClient。
    [MethodImpl(MethodImplOptions.NoInlining)]
    [SupportedOSPlatform("windows")]
    private static ITransport OpenWindowsDaemonTransport(string pipeName, int timeoutMs, string storePath, string branch) =>
        new WindowsDaemonTransport(pipeName, timeoutMs, storePath, branch);

    public byte[] ReadFile(string relativePath)
    {
        CheckOpen();
        return _transport.ReadFile(relativePath);
    }

    public byte[][] ReadFiles(string[] relativePaths)
    {
        CheckOpen();
        return _transport.ReadFiles(relativePaths);
    }

    public TreeEntry? Stat(string relativePath)
    {
        CheckOpen();
        return _transport.Stat(relativePath);
    }

    public IReadOnlyList<TreeEntry> List(string relativePath = "")
    {
        CheckOpen();
        return _transport.List(relativePath);
    }

    public RefsDaemonLease Fork()
    {
        CheckOpen();
        return _transport.Fork();
    }

    public RefsDaemonCheckpoint Checkpoint(string leaseId)
    {
        CheckOpen();
        return _transport.Checkpoint(leaseId);
    }

    public bool Return(string leaseId)
    {
        CheckOpen();
        return _transport.Return(leaseId);
    }

    public RefsDaemonReclaim Destroy(string leaseId)
    {
        CheckOpen();
        return _transport.Destroy(leaseId);
    }

    public RefsDaemonStatus Status()
    {
        CheckOpen();
        return _transport.Status();
    }

    /// <summary>向远端常驻 Daemon 发送优雅关闭指令（仅当实际连接远端且无活跃租约时生效）；本地直连模式为无操作。</summary>
    public void ShutdownDaemon()
    {
        CheckOpen();
        _transport.ShutdownDaemon();
    }

    private void CheckOpen() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _transport.Dispose();
    }

    private interface ITransport : IDisposable
    {
        byte[] ReadFile(string relativePath);
        byte[][] ReadFiles(string[] relativePaths);
        TreeEntry? Stat(string relativePath);
        IReadOnlyList<TreeEntry> List(string relativePath);
        RefsDaemonLease Fork();
        RefsDaemonCheckpoint Checkpoint(string leaseId);
        bool Return(string leaseId);
        RefsDaemonReclaim Destroy(string leaseId);
        RefsDaemonStatus Status();
        void ShutdownDaemon();
    }

    [SupportedOSPlatform("windows")]
    private sealed class WindowsDaemonTransport(string pipeName, int timeoutMs, string storePath, string branch) : ITransport
    {
        private readonly DaemonClient _client = new(pipeName, timeoutMs, fallbackStore: storePath, branch: branch);

        public byte[] ReadFile(string relativePath) => _client.ReadFile(relativePath);
        public byte[][] ReadFiles(string[] relativePaths) => _client.ReadFiles(relativePaths);
        public TreeEntry? Stat(string relativePath) => _client.Stat(relativePath);
        public IReadOnlyList<TreeEntry> List(string relativePath) => _client.List(relativePath);

        public RefsDaemonLease Fork()
        {
            var lease = _client.Fork();
            return new RefsDaemonLease(lease.Id, lease.Root, lease.Warm);
        }

        public RefsDaemonCheckpoint Checkpoint(string leaseId)
        {
            var cp = _client.Checkpoint(leaseId);
            return new RefsDaemonCheckpoint(cp.Id.Value, cp.ChangedPaths, cp.Incremental, cp.JournalRecords, cp.FallbackReason);
        }

        public bool Return(string leaseId) => _client.Return(leaseId);

        public RefsDaemonReclaim Destroy(string leaseId)
        {
            var receipt = _client.Destroy(leaseId);
            return new RefsDaemonReclaim(receipt.Queued, receipt.Reason, receipt.LogicalBytes);
        }

        public RefsDaemonStatus Status()
        {
            var s = _client.Status();
            return new RefsDaemonStatus(
                s.Active, s.Ready, s.Adopted, s.Recycled, s.Restored, s.PendingReclaims,
                s.IsLocal, s.DrainErrors, s.ColdRents, s.Evicted,
                s.Journal.Polls, s.Journal.Invalidations, s.Journal.HasNames);
        }

        public void ShutdownDaemon()
        {
            if (!_client.Status().IsLocal)
                _client.Shutdown();
        }

        public void Dispose() => _client.Dispose();
    }

    private sealed class DirectStoreTransport : ITransport
    {
        private readonly SnapshotStore _store;
        private readonly string _branch;
        private readonly string _workRoot;
        private readonly Dictionary<string, Workspace> _leases = new(StringComparer.Ordinal);
        private long _coldRents;

        public DirectStoreTransport(string storePath, string branch)
        {
            _store = SnapshotStore.Open(storePath);
            _branch = branch;
            _ = _store.Head(branch);
            _workRoot = storePath + ".direct-work";
        }

        public byte[] ReadFile(string relativePath)
        {
            using var view = _store.OpenLogicalWorkspace(_branch);
            var entry = view.Stat(relativePath) ?? throw new FileNotFoundException("Snapshot file not found.", relativePath);
            if (entry.Kind != EntryKind.File) throw new FileNotFoundException("Not a regular file.", relativePath);
            using var stream = view.OpenRead(relativePath);
            var data = GC.AllocateUninitializedArray<byte>(checked((int)entry.Length));
            stream.ReadExactly(data);
            return data;
        }

        public byte[][] ReadFiles(string[] relativePaths)
        {
            ArgumentNullException.ThrowIfNull(relativePaths);
            if (relativePaths.Length == 0) throw new ArgumentOutOfRangeException(nameof(relativePaths));
            using var view = _store.OpenLogicalWorkspace(_branch);
            var results = new byte[relativePaths.Length][];
            for (var i = 0; i < relativePaths.Length; i++)
            {
                var path = relativePaths[i];
                var entry = view.Stat(path) ?? throw new FileNotFoundException("Snapshot file not found.", path);
                if (entry.Kind != EntryKind.File) throw new FileNotFoundException("Not a regular file.", path);
                using var stream = view.OpenRead(path);
                var data = GC.AllocateUninitializedArray<byte>(checked((int)entry.Length));
                stream.ReadExactly(data);
                results[i] = data;
            }
            return results;
        }

        public TreeEntry? Stat(string relativePath)
        {
            using var view = _store.OpenLogicalWorkspace(_branch);
            return view.Stat(relativePath);
        }

        public IReadOnlyList<TreeEntry> List(string relativePath)
        {
            using var view = _store.OpenLogicalWorkspace(_branch);
            return view.ListDirectory(relativePath);
        }

        public RefsDaemonLease Fork()
        {
            WorkspaceFiles.NoLinks(_workRoot);
            Directory.CreateDirectory(_workRoot);
            var id = Guid.NewGuid().ToString("N");
            var root = Path.Combine(_workRoot, id);
            var ws = _store.Fork(_branch, root);
            _leases.Add(id, ws);
            _coldRents++;
            return new RefsDaemonLease(id, root, Warm: false);
        }

        public RefsDaemonCheckpoint Checkpoint(string leaseId)
        {
            var ws = RequireLease(leaseId);
            var cp = ws.Checkpoint();
            return new RefsDaemonCheckpoint(cp.Id.Value, cp.ChangedPaths, cp.Incremental, cp.JournalRecords, cp.FallbackReason);
        }

        public bool Return(string leaseId)
        {
            var ws = RequireLease(leaseId);
            ws.Destroy();
            _leases.Remove(leaseId);
            return false;
        }

        public RefsDaemonReclaim Destroy(string leaseId)
        {
            var ws = RequireLease(leaseId);
            var receipt = ws.TryDestroyDeferred();
            if (receipt.Queued) _leases.Remove(leaseId);
            return new RefsDaemonReclaim(receipt.Queued, receipt.Reason, receipt.LogicalBytes);
        }

        public RefsDaemonStatus Status() =>
            new(_leases.Count, ReadyWorkspaces: 0, Adopted: 0, Recycled: 0, Restored: 0, PendingReclaims: 0,
                LocalFallback: true, DrainErrors: 0, ColdRents: _coldRents, Evicted: 0,
                JournalPolls: 0, JournalInvalidations: 0, JournalHasNames: false);

        public void ShutdownDaemon() { }

        public void Dispose()
        {
            foreach (var ws in _leases.Values) ws.Dispose();
            _leases.Clear();
        }

        private Workspace RequireLease(string leaseId) =>
            _leases.TryGetValue(leaseId, out var ws) ? ws : throw new IOException("未知的工作区租约：" + leaseId);
    }
}
