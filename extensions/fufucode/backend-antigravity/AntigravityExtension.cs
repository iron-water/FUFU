using FuFuCode.Extensions.Sdk;
using Fumo.Extensions;

namespace FuFuCode.Extensions.Antigravity;

/// <summary>
/// Antigravity CLI（`agy acp --stdio`）后端扩展（SDK v2）。
/// 激活时不启动子进程、不读取 OAuth 凭据、不做账号切换；仅注册状态面板与适配器探测。
/// </summary>
public sealed class AntigravityExtension : IExtension
{
    public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        var adapter = new AntigravityAcpAdapter();
        scope.Add(adapter);

        scope.AddPanel(new ExtensionPanel(
            PanelId: "backend-antigravity",
            Title: "Antigravity CLI",
            BuildSnapshot: BuildSnapshot,
            Sidebar: new SidebarPanelOptions(ShowInSidebar: false, Order: 96)));
        return Task.CompletedTask;
    }

    private static ExtensionPanelSnapshot BuildSnapshot()
    {
        var exe = AntigravityLocator.FindExecutable();
        var metrics = new List<ExtensionPanelMetric>
        {
            new("状态", exe is not null ? "已探测到 agy" : "未找到 agy"),
            new("协议", "ACP stdio / print-json 兜底"),
            new("账号切换", "未启用（仅用本机 agy 自身登录态）"),
        };
        var rows = new List<string>
        {
            exe is not null
                ? $"可执行文件：{exe}"
                : $"请安装官方 Antigravity CLI 或设置环境变量 {AntigravityLocator.ExecutableEnvVar}。",
            "认证方式：若 ACP 提示需要认证，请用户在终端交互执行 `agy acp --login`。",
            "权限边界：仅支持物理工作区与 CLI 级沙箱（不冒充 FUMO 内核逐工具锁）。",
        };
        return new ExtensionPanelSnapshot("Antigravity CLI 后端", metrics, rows, []);
    }
}
