using FuFuCode.Extensions.Sdk;
using Fumo.Extensions;
using Fumo.Kernel;
using Fumo.Kernel.Services;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Extensions;
using FuFuCode.Extensions.BrowserUse;

namespace FuFuCode.Extensions.Tests;

/// <summary>
/// Browser Use SDK v2 扩展（agent.browser-use）回归测试：
/// 验证经 ExtensionRuntime / KernelServices 按 ExternalBrowserBridge 反应式启停、
/// 经 NativeSessionFactory 挂载时严格强制 External + ToolEffect.Unknown 边界、
/// 动作别名与 snake_case 平铺参数归一化、browserId 透传与多模态截图抽取。
/// </summary>
internal static class BrowserUseExtensionTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-browser-use-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var extRoot = Directory.CreateDirectory(Path.Combine(root, "ext")).FullName;
            var pkgDir = Directory.CreateDirectory(Path.Combine(extRoot, "agent.browser-use")).FullName;
            var manifestSrc = Path.Combine(FindRepoRoot(), "extensions", "fufucode", "browser-use", "manifest.json");
            File.Copy(manifestSrc, Path.Combine(pkgDir, "manifest.json"), overwrite: true);

            var bridge = new FakeExternalBrowserBridge();
            await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
            {
                DataRoot = dataRoot,
                Face = null,
                Roots = [extRoot],
                WatchState = false,
                Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
                {
                    ["agent.browser-use"] = () => [new BrowserUseExtension()],
                },
            });
            await runtime.StartAsync(root);

            // 1) 默认随包启用，但宿主尚未提供 ExternalBrowserBridge：激活且声明 0 个工具（不伪造能力）
            checks.Check(runtime.IsActive("agent.browser-use"), "agent.browser-use 默认启用");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "宿主尚未提供 ExternalBrowserBridge 时不声明外部浏览器工具");

            // 2) 显式停用后不暴露任何浏览器工具
            await runtime.SetEnabledAsync("agent.browser-use", false);
            checks.Check(!runtime.IsActive("agent.browser-use"), "停用 agent.browser-use 后不再激活");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "停用时不向扩展工具表注册 external_browser_* 工具");

            // 2b) 重新启用（无桥接仍不声明工具）
            await runtime.SetEnabledAsync("agent.browser-use", true);
            checks.Check(runtime.IsActive("agent.browser-use"), "启用 agent.browser-use 后进入 Active");
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "启用但尚未提供 ExternalBrowserBridge 时仍不声明外部浏览器工具");

            // 3) 宿主发布 ExternalBrowserBridge：KernelServices 自动重新激活扩展并挂出 3 个工具
            var bridgeLease = await runtime.ProvideAsync<ExternalBrowserBridge>(bridge);
            var extTools = runtime.Tools.Capabilities
                .Where(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal))
                .ToArray();
            checks.Equal(3, extTools.Length, "提供 ExternalBrowserBridge 后自动注册 3 个外部浏览器工具");
            foreach (var cap in extTools)
            {
                var issues = ToolContractValidator.Validate(cap.Descriptor);
                checks.Equal(0, issues.Count,
                    $"浏览器外部工具 {cap.Descriptor.Name} 通过结构化契约守卫：" +
                    string.Join(" | ", issues.Select(i => $"{i.RuleId}: {i.Message}")));
            }
            var builtinProbeTools = new BrowserUseTools(new FakeBuiltinBrowserBridge(), bridge).Capabilities;
            foreach (var cap in builtinProbeTools)
            {
                var issues = ToolContractValidator.Validate(cap.Descriptor);
                checks.Equal(0, issues.Count,
                    $"浏览器内置工具 {cap.Descriptor.Name} 通过结构化契约守卫：" +
                    string.Join(" | ", issues.Select(i => $"{i.RuleId}: {i.Message}")));
            }
            checks.Check(runtime.ComposePrompt() is null, "Browser Use 扩展不向系统提示词注入易变实时 URL");
            checks.Check(runtime.Panels.For("agent.browser-use").Count == 1 &&
                         !runtime.Panels.For("agent.browser-use")[0].IsSidebarPanel,
                "Browser Use 面板仅作详情页声明式面板，不泄漏到侧边栏");

            // 4) 经 NativeSessionFactory 接入 FUMO 核心：严格守住 External + ToolEffect.Unknown + ToolSource.Extension 边界
            var settings = new AppSettingsStore(new AppDataLayout(dataRoot));
            var binding = runtime.Bind(new KernelHost("test-session", root)
            {
                Agent = new AgentIdentity("test-session"),
            });
            using var native = (NativeCSharpChatSession)NativeSessionFactory.Create(
                settings,
                sessionId: "test-session",
                workspaceRoot: root,
                extensionTools: binding.Tools,
                extensionPrompt: binding.Prompt,
                host: binding.Host);
            var actionDesc = native.CapabilityBus!.Find(BrowserUseTools.ExternalActionTool);
            checks.Check(actionDesc is
            {
                Effects: ToolEffect.Unknown,
                Trust: TrustTier.External,
                Source: ToolSource.Extension,
                Origin: BrowserUseTools.ExtensionOrigin,
                IsReadOnlyCall: null,
            }, "经 NativeSessionFactory 挂载的工具强制保持 ToolEffect.Unknown / TrustTier.External / ToolSource.Extension");

            // 5) 动作别名 + snake_case 平铺参数 + browser_id 透传 + 多模态截图抽取
            var navResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c1",
                BrowserUseTools.ExternalActionTool,
                """{"action":"open_url","url":"https://docs.example/next","wait_until":"domcontentloaded","browser_id":"edge-1"}"""));
            checks.Check(navResult.Success && bridge.LastAction == "navigate" && bridge.LastBrowserId == "edge-1" &&
                         bridge.LastObservedAgentId == "test-session",
                "动作别名、browser_id 与 CapabilityBus.CurrentAgentId 全部准确透传");
            using (var argDoc = JsonDocument.Parse(bridge.LastArgumentsJson!))
            {
                checks.Check(argDoc.RootElement.GetProperty("url").GetString() == "https://docs.example/next" &&
                             argDoc.RootElement.GetProperty("waitUntil").GetString() == "domcontentloaded" &&
                             !argDoc.RootElement.TryGetProperty("browserId", out _),
                    "平铺参数与 snake_case 字段正确归一化，browserId 不泄入扩展载荷");
            }

            bridge.NextResult = """{"ok":true,"url":"https://docs.example/next","image":"data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="}""";
            var shotResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c2",
                BrowserUseTools.ExternalActionTool,
                """{"action":"screenshot","full_page":true,"tab_id":5}"""));
            checks.Check(shotResult.Success && shotResult.Images is { Count: 1 } &&
                         shotResult.Images[0].MimeType == "image/png" &&
                         !shotResult.Content.Contains("iVBORw0KGgo", StringComparison.Ordinal),
                "screenshot 自动抽取多模态 PureToolResult.Images 并清理 JSON 中大段 Base64");

            bridge.NextResult = """{"ok":true,"scope":"selection","content":"selected text"}""";
            var context = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "context", BrowserUseTools.ExternalActionTool,
                """{"action":"collect","browserId":"edge-1","arguments":{"scope":"selection","tab_id":42}}"""));
            using (var args = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(context.Success && context.Content.Contains("selected text", StringComparison.Ordinal) &&
                             bridge.LastAction == ExternalBrowserActions.Collect && bridge.LastObservedAgentId == "test-session" &&
                             bridge.LastBrowserId == "edge-1" && args.RootElement.GetProperty("tabId").GetInt32() == 42 &&
                             args.RootElement.GetProperty("scope").GetString() == "selection",
                    "FUMO 直接通过 browser-use 获取选区，使用同一浏览器、标签与会话，无需 WEB 客户端");

            bridge.NextResult = """{"ok":false,"error":"element not found"}""";
            var failResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c3",
                BrowserUseTools.ExternalActionTool,
                """{"action":"click","selector":"#missing"}"""));
            checks.Check(!failResult.Success, "扩展返回 ok=false 时工具结果正确标记为失败");

            bridge.NextResult = """{"ok":true,"result":{}}""";
            var cdpResult = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c4",
                BrowserUseTools.ExternalCdpTool,
                """{"method":"Page.captureScreenshot","timeout_ms":35000,"tab_id":9}"""));
            using (var cdpArgs = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(cdpResult.Success &&
                             cdpArgs.RootElement.GetProperty("timeoutMs").GetInt32() == 35000 &&
                             cdpArgs.RootElement.GetProperty("tabId").GetInt32() == 9,
                    "external_browser_cdp 正确归一化 timeout_ms 与 tab_id");

            bridge.NextResult = """{"ok":true,"framework":{"kind":"react","componentName":"SubmitButton"}}""";
            var inspectRes = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c5",
                BrowserUseTools.ExternalActionTool,
                """{"action":"inspect","selector":"#go","document_id":"doc-1"}"""));
            using (var inspectArgs = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(inspectRes.Success &&
                             bridge.LastAction == ExternalBrowserActions.Inspect &&
                             inspectArgs.RootElement.GetProperty("documentId").GetString() == "doc-1",
                    "inspect 动作与 document_id 正确归一化透传");

            bridge.NextResult = """{"ok":true,"body":"{}"}""";
            var netRes = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c6",
                BrowserUseTools.ExternalActionTool,
                """{"action":"network","op":"body","request_id":"r-42","max_chars":4096}"""));
            using (var netArgs = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(netRes.Success &&
                             netArgs.RootElement.GetProperty("requestId").GetString() == "r-42" &&
                             netArgs.RootElement.GetProperty("maxChars").GetInt32() == 4096,
                    "network(op=body) 的 request_id 与 max_chars 正确归一化透传");

            bridge.NextResult = """{"ok":true,"completedCount":2,"totalCount":2}""";
            var batchRes = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c7",
                BrowserUseTools.ExternalActionTool,
                """{"action":"batch","stop_on_error":true,"actions":[{"action":"fill","selector":"#q","text":"hi"},{"action":"click","selector":"#go"}]}"""));
            using (var batchArgs = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(batchRes.Success &&
                             bridge.LastAction == ExternalBrowserActions.Batch &&
                             batchArgs.RootElement.GetProperty("stopOnError").GetBoolean(),
                    "batch 动作与 stop_on_error 参数正确归一化透传");

            bridge.NextResult = """{"ok":true,"totalMatches":1,"matches":[{"ref":"f1"}]}""";
            var findRes = await native.CapabilityBus.DispatchAsync(new PureToolCall(
                "c8",
                BrowserUseTools.ExternalActionTool,
                """{"action":"find","query":"Submit","visible_only":true}"""));
            using (var findArgs = JsonDocument.Parse(bridge.LastArgumentsJson!))
                checks.Check(findRes.Success &&
                             bridge.LastAction == ExternalBrowserActions.Find &&
                             findArgs.RootElement.GetProperty("visibleOnly").GetBoolean(),
                    "find 动作与 visible_only 参数正确归一化透传");

            // 6) 撤回桥或停用扩展时工具可逆卸载
            await bridgeLease.DisposeAsync();
            checks.Check(!runtime.Tools.Capabilities.Any(c => c.Descriptor.Name.StartsWith("external_browser_", StringComparison.Ordinal)),
                "撤回 ExternalBrowserBridge 后扩展自动重新激活并撤回外部浏览器工具");

            await runtime.SetEnabledAsync("agent.browser-use", false);
            checks.Check(!runtime.IsActive("agent.browser-use"), "停用 agent.browser-use 成功");
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                // 仓库根标记：新布局 Fufu.slnx，兼容旧布局 FuFuCode.sln。
                if (File.Exists(Path.Combine(dir.FullName, "Fufu.slnx")) ||
                    File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return dir.FullName;
        throw new DirectoryNotFoundException("未找到 Fufu.slnx 仓库根目录。");
    }

    private sealed class FakeBuiltinBrowserBridge : BrowserUseBridge
    {
        public override Task<string?> CallCdpAsync(string method, string parametersJson, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("{}");
        public override Task<string?> EvaluateAsync(string javaScript, CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>("null");
        public override Task<bool> NavigateAsync(string url, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class FakeExternalBrowserBridge : ExternalBrowserBridge
    {
        public override bool IsConnected => true;
        public override string? LastPageHost => "docs.example";

        public string? LastAction { get; private set; }
        public string? LastArgumentsJson { get; private set; }
        public string? LastBrowserId { get; private set; }
        public string? LastObservedAgentId { get; private set; }
        public string NextResult { get; set; } = """{"ok":true}""";

        public override Task<string> ExecuteAsync(string action, string argumentsJson, CancellationToken cancellationToken = default) =>
            ExecuteAsync(action, argumentsJson, null, null, cancellationToken);

        public override Task<string> ExecuteAsync(string action, string argumentsJson,
            string? browserId, string? agentId = null, CancellationToken cancellationToken = default)
        {
            LastAction = action;
            LastArgumentsJson = argumentsJson;
            LastBrowserId = browserId;
            LastObservedAgentId = agentId ?? CapabilityBus.CurrentAgentId;
            return Task.FromResult(NextResult);
        }
    }
}
