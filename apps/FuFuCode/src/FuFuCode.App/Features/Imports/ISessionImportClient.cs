using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Features.Imports;

/// <summary>外部 Agent 会话导入客户端抽象（由 FumoHost 单写者 RPC 提供实现，测试可注入替身）。</summary>
public interface ISessionImportClient
{
    Task<IReadOnlyList<HostImportSourceInfo>> ListSourcesAsync(CancellationToken cancellationToken = default);
    Task<HostImportScanResult> ScanAsync(HostImportScanArgs args, CancellationToken cancellationToken = default);
    Task<HostImportPreviewResult> PreviewAsync(HostImportPreviewArgs args, CancellationToken cancellationToken = default);
    Task<HostImportRunResult> RunAsync(HostImportRunArgs args, CancellationToken cancellationToken = default);
}

/// <summary>基于 <see cref="RemoteHostClient"/> 的本地 FumoHost 会话导入客户端。</summary>
public sealed class RemoteHostSessionImportClient(RemoteHostClient client) : ISessionImportClient
{
    private readonly RemoteHostClient _client = client ?? throw new ArgumentNullException(nameof(client));

    public Task<IReadOnlyList<HostImportSourceInfo>> ListSourcesAsync(CancellationToken cancellationToken = default) =>
        _client.ImportSourcesAsync(cancellationToken);

    public Task<HostImportScanResult> ScanAsync(HostImportScanArgs args, CancellationToken cancellationToken = default) =>
        _client.ImportScanAsync(args, cancellationToken);

    public Task<HostImportPreviewResult> PreviewAsync(HostImportPreviewArgs args, CancellationToken cancellationToken = default) =>
        _client.ImportPreviewAsync(args, cancellationToken);

    public Task<HostImportRunResult> RunAsync(HostImportRunArgs args, CancellationToken cancellationToken = default) =>
        _client.ImportRunAsync(args, cancellationToken);
}
