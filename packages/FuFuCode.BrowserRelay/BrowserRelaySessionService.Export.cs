using FuFuCode.Core;
using Fumo.Kernel;
using FuFuCode.Core.Backend;

namespace FuFuCode.BrowserRelay;

/// <summary>
/// 移动协议 F4：以宿主实际会话只读导出内核原始事件与已引用附件。
/// 不 Bind 内核事件日志（Bind 会触发损坏尾行修复写盘）；离线会话直接只读 parse。
/// </summary>
public sealed partial class BrowserRelaySessionService
{
    /// <summary>按游标返回内核原始事件页与当前页引用的可下载资产名。</summary>
    public Task<string> ExportEventsJsonAsync(string sessionId, long after, int limit, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            ValidateExportSessionId(sessionId);
            var target = ResolveExportTarget(sessionId);
            return Task.FromResult(SessionExport.EventsJson(_layout.SessionsDirectory, target.SessionFile,
                target.LiveLog, after, limit, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(ct);
        }
        catch (Exception error)
        {
            return Task.FromException<string>(error);
        }
    }

    /// <summary>只读读取当前会话事件已引用的资产分片，返回标准 base64 与下一偏移。</summary>
    public Task<string> ExportAssetJsonAsync(string sessionId, string name, long offset, int count, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            ValidateExportSessionId(sessionId);
            var target = ResolveExportTarget(sessionId);
            return Task.FromResult(SessionExport.AssetJson(_layout.SessionsDirectory, target.SessionFile,
                target.LiveLog, name, offset, count, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(ct);
        }
        catch (Exception error)
        {
            return Task.FromException<string>(error);
        }
    }

    private static void ValidateExportSessionId(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        if (sessionId.Length > 128 || sessionId is "." or ".." ||
            sessionId.Any(c => c is '/' or '\\' or ':' || char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("会话 ID 非法。", nameof(sessionId));
    }

    /// <summary>
    /// 以宿主实际会话 ID 定位本地会话：只读借用活的宿主会话（不触发 Resume/Bind），
    /// 否则仅从元数据索引推导受管会话文件路径。
    /// </summary>
    private (string SessionFile, KernelEventLog? LiveLog) ResolveExportTarget(string sessionId)
    {
        PersistentSession? live = null;
        if (HostSessionResolver?.Invoke(sessionId) is { } resolved)
            live = resolved;
        else if (_sessions.TryGetValue(sessionId, out var tracked))
            live = tracked.Session;

        string actualSessionId;
        string projectId;
        KernelEventLog? liveLog = null;
        if (live is not null)
        {
            actualSessionId = live.Session.Id;
            projectId = live.Project.Id;
            if (live.Chat is NativeCSharpChatSession { KernelEvents: KernelEventLog log })
                liveLog = log;
        }
        else
        {
            var record = _metadata.GetSession(sessionId);
            actualSessionId = record.Id;
            projectId = record.ProjectId;
        }

        ValidateExportSessionId(projectId);
        if (!string.Equals(actualSessionId, sessionId, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("宿主会话与请求不匹配。");

        var fumoDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
            Path.Combine(_layout.ProjectSessionsDirectory(projectId), "fumo")));
        if (!AppDataLayout.IsUnderDirectory(fumoDirectory, _layout.SessionsDirectory))
            throw new UnauthorizedAccessException("会话目录不在受管数据目录内。");
        var sessionFile = Path.GetFullPath(NativeSessionFactory.SessionFilePath(_layout, projectId, actualSessionId));
        if (!AppDataLayout.IsUnderDirectory(sessionFile, fumoDirectory) ||
            !string.Equals(Path.GetDirectoryName(sessionFile), fumoDirectory, PlatformFs.PathComparison) ||
            !string.Equals(Path.GetFileName(sessionFile), actualSessionId + ".jsonl", PlatformFs.PathComparison))
            throw new UnauthorizedAccessException("会话文件不在受管会话目录内。");
        return (sessionFile, liveLog);
    }
}
