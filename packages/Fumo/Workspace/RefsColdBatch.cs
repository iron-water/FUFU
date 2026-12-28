using FuFuReFS;
using FuFuReFS.Store;

namespace Fumo;

/// <summary>
/// 面向冷树索引与全仓批量扫描的异步 <c>QD=64</c> 批读入口。
/// 仅用于多文件冷批量扫描（单文件热读继续保持同步以维持最低单次延迟）。
/// </summary>
public static class RefsColdBatch
{
    public const int DefaultQueueDepth = 64;

    /// <summary>批量读取一组物理常规文件（Windows 下走重叠 IOCP 管线，拒绝目录与重解析点）。</summary>
    public static void ReadFiles(IReadOnlyList<string> paths, Action<int, ReadOnlySpan<byte>> onFile,
        int queueDepth = DefaultQueueDepth, bool noBuffering = false, int maxBufferBytes = 1 << 20,
        CancellationToken cancellationToken = default)
    {
        ReFS.ReadFilesBatch(paths, onFile, new BatchReadOptions
        {
            QueueDepth = queueDepth,
            NoBuffering = noBuffering,
            MaxBufferBytes = maxBufferBytes
        }, cancellationToken);
    }

    /// <summary>从 Store v3 快照代批量读取并校验常规文件（覆盖小于 1 MiB 平坦 SHA-256 与 1 MiB 以上 Merkle 根）。</summary>
    public static void VisitSnapshotFiles(string storePath, string generationId, Action<TreeEntry, ReadOnlySpan<byte>> visit,
        Func<TreeEntry, bool>? include = null, int queueDepth = DefaultQueueDepth, bool verifyContents = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(storePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(generationId);
        var store = SnapshotStore.Open(WorkspaceFiles.Full(storePath));
        store.VisitFilesBatch(new GenerationId(generationId), visit, include,
            new BatchReadOptions { QueueDepth = queueDepth }, verifyContents, cancellationToken);
    }
}
