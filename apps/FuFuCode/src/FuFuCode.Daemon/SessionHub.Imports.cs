using FuFuCode.Core.Hosting;
using FuFuCode.Imports;

namespace FuFuCode.Daemon;

internal sealed partial class SessionHub
{
    private readonly SessionImportService _importService = new();

    public IReadOnlyList<HostImportSourceInfo> ListImportSources(CancellationToken cancellationToken) =>
        _importService.ListSources(services.Manager.Layout, cancellationToken);

    public Task<HostImportScanResult> ScanImportsAsync(HostImportScanArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Task.Run(
            () => _importService.Scan(services.Manager.Layout, services.Manager.Metadata, args, cancellationToken),
            cancellationToken);
    }

    public Task<HostImportPreviewResult> PreviewImportAsync(HostImportPreviewArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        return Task.Run(
            () => _importService.Preview(services.Manager.Layout, services.Manager.Metadata, args, cancellationToken),
            cancellationToken);
    }

    /// <summary>
    /// 在 FumoHost 单写者屏障下执行外部会话历史导入与增量更新：
    /// 若目标会话正处于运行态、排队态、活跃 Labmem 团队或存在前端/浏览器订阅，拒绝原地覆盖并安全跳过该条。
    /// </summary>
    public async Task<HostImportRunResult> RunImportsAsync(HostImportRunArgs args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.DryRun)
        {
            return await Task.Run(
                () => _importService.Run(services.Manager.Layout, services.Manager.Metadata, args, cancellationToken: cancellationToken),
                cancellationToken).ConfigureAwait(false);
        }

        using (await _barrier.EnterSharedAsync(cancellationToken).ConfigureAwait(false))
        {
            var mutated = false;
            var result = await Task.Run(() => _importService.Run(
                services.Manager.Layout,
                services.Manager.Metadata,
                args,
                canOverwriteSession: CanOverwriteForImportUpdate,
                onSessionMutated: _ => mutated = true,
                cancellationToken: cancellationToken), cancellationToken).ConfigureAwait(false);

            if (mutated)
                services.Surfaces?.NotifyChanged();

            return result;
        }
    }

    private bool CanOverwriteForImportUpdate(string sessionId)
    {
        if (Teams.FindTeamForMember(sessionId) is { } team &&
            team.Members.Any(m => string.Equals(m.Id, sessionId, StringComparison.Ordinal) && m.State is "running" or "waiting"))
            return false;

        HubSession? idleToUnload = null;
        lock (_live)
        {
            if (!_live.TryGetValue(sessionId, out var live)) return true;
            if (live.Busy || live.SubscriberCount > 0 || live.HasBrowserSubscribers ||
                live.State.QueuedCount > 0 || live.State.BackgroundCommands.Count > 0)
                return false;
            _live.Remove(sessionId);
            idleToUnload = live;
        }

        // 零订阅且空闲的已缓存会话：先卸载再允许原子覆盖，避免磁盘与内存状态分裂。
        services.Launches.Unload(idleToUnload.Info.Id);
        idleToUnload.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return true;
    }
}
