using FuFuCode.Extensions.Sdk;
using Fumo.Acp;
using Fumo.Extensions;
using Fumo.Kernel.Services;

namespace FuFuCode.Extensions.Acp;

/// <summary>
/// 统一 ACP v1 后端扩展（SDK v2）。
/// 激活时不启动子进程、不读取凭据、不做账号切换；按内置预设与 `profiles.json` 向 Collection 槽登记多个 <see cref="IExternalAgentAdapterFactory"/>。
/// 后续待语义细化后再按各 harness 独立拆出专用扩展。
/// </summary>
public sealed class AcpBackendExtension : IExtension
{
    public IReadOnlyList<ServiceSlot> ProvidedSlots =>
        [new(typeof(IExternalAgentAdapterFactory), ServiceCardinality.Collection)];

    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var loaded = AcpProfileLoader.Load(scope.Context.DataDirectory);
        foreach (var profile in loaded.Profiles.Where(p => p.Enabled))
            scope.Provide<IExternalAgentAdapterFactory>(new GenericAcpAdapterFactory(profile));

        scope.AddPanel(new ExtensionPanel(
            PanelId: "backend-acp",
            Title: "统一 ACP 后端",
            BuildSnapshot: () => BuildSnapshot(scope.Context.DataDirectory, loaded),
            Sidebar: new SidebarPanelOptions(ShowInSidebar: false, Order: 95)));
        return Task.CompletedTask;
    }

    private sealed class GenericAcpAdapterFactory(AcpProfile profile) : IExternalAgentAdapterFactory
    {
        public string BackendId => profile.Id;
        public string DisplayName => profile.DisplayName;
        public IExternalAgentAdapter Create() => new GenericAcpAdapter(profile);
    }

    private static ExtensionPanelSnapshot BuildSnapshot(string dataDirectory, AcpProfileLoader.LoadResult loaded)
    {
        var enabledCount = loaded.Profiles.Count(p => p.Enabled);
        var detectedCount = loaded.Profiles.Count(p => p.Enabled && AcpProfileLoader.FindExecutable(p) is not null);
        var metrics = new List<ExtensionPanelMetric>
        {
            new("启用配置", enabledCount.ToString()),
            new("已探测到", $"{detectedCount}/{enabledCount}"),
            new("协议", "标准 ACP v1（stdio）"),
        };

        var rows = new List<string>();
        foreach (var profile in loaded.Profiles)
        {
            var exe = profile.Enabled ? AcpProfileLoader.FindExecutable(profile) : null;
            var status = !profile.Enabled ? "已禁用" : exe ?? "未找到可执行文件";
            rows.Add($"[{profile.Id}] {profile.DisplayName}（{profile.Source}）：{status}");
        }
        foreach (var diag in loaded.Diagnostics)
            rows.Add($"配置提示：{diag}");

        rows.Add($"自定义配置路径：{Path.Combine(dataDirectory, AcpProfileLoader.ProfilesFileName)}");
        rows.Add("说明：pi 无原生 ACP/本地桥，待独立 RPC 插件；antigravity 继续由 backend.antigravity 负责（含 agy -p 兜底）。");
        rows.Add("权限边界：仅支持物理工作区与 CLI 级沙箱（不冒充 FUMO 内核逐工具锁）。");
        return new ExtensionPanelSnapshot("统一 ACP 后端", metrics, rows, []);
    }
}
