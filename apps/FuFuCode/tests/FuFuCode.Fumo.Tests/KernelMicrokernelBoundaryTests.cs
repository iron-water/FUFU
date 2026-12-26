using global::Fumo;
using global::Fumo.Coding;
using global::Fumo.Kernel;
using global::Fumo.Protocols;
using global::Fumo.Scripting;
using System.Reflection;
using System.Text.Json;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// MIT 公理设计（独立性公理 + 信息量最小公理）微内核边界与 SDK 独立可用性守卫：
/// 1. Fumo.Kernel 零工程引用、零第三方依赖（仅依赖 .NET BCL）；
/// 2. Fumo.Protocols / Fumo.Coding / Fumo.Scripting 均只单向依赖 Fumo.Kernel，彼此对角正交
///    （Scripting 额外只允许 Jint / LuaCSharp / Roslyn 三个脚本引擎依赖）；
/// 3. Fumo 工作区只使用 Kernel / Coding / Scripting，协议由会话宿主选择，
///    桌面 FuFuCode.Core 单向依赖 Fumo；
/// 4. 类型归属：每层公开类型只在自身程序集与自身命名空间根下定义（Fumo.Kernel / Fumo.Protocols /
///    Fumo.Coding / Fumo.Scripting / Fumo），工作区聚合程序集不重复定义下层类型
///    （类型身份由定义程序集唯一确定，不再要求 TypeForwardedTo 门面转发）；
/// 5. 桌面专属后端仍保留在 FuFuCode.Core.Backend（不随 SDK 下沉）；
/// 6. 纯 Fumo.Kernel 单包可作为独立通用 Agent SDK 完成多轮自定义工具调用、状态巡检与审批收紧。
/// </summary>
internal static class KernelMicrokernelBoundaryTests
{
    public static async Task RunAsync(Checks checks)
    {
        var kernelAsm = typeof(PureCSharpAgentEngine).Assembly;
        var protocolsAsm = typeof(OpenAiCompatibleModelClient).Assembly;
        var scriptingAsm = typeof(ScriptCatalog).Assembly;
        var codingAsm = typeof(global::Fumo.Coding.CodingToolDispatcher).Assembly;
        var workspaceAsm = typeof(ProductionToolDispatcher).Assembly;
        var desktopAsm = typeof(global::FuFuCode.Core.Backend.CapabilityRegistry).Assembly;

        checks.Equal("Fumo.Kernel", kernelAsm.GetName().Name, "引擎与核心机制归属 Fumo.Kernel");
        checks.Equal("Fumo.Protocols", protocolsAsm.GetName().Name, "线协议客户端归属 Fumo.Protocols");
        checks.Equal("Fumo.Scripting", scriptingAsm.GetName().Name, "动态脚本与 Roslyn 方言归属 Fumo.Scripting");
        checks.Equal("Fumo.Coding", codingAsm.GetName().Name, "编码工具归属 Fumo.Coding");
        checks.Equal("Fumo", workspaceAsm.GetName().Name, "工作区原语与标准编码底座归属 Fumo");

        // 1. 独立性公理：Fumo.Kernel 零外部依赖
        var kernelRefs = Refs(kernelAsm);
        checks.Check(kernelRefs.All(IsBclAssembly),
            $"Fumo.Kernel 仅引用 .NET BCL（实际：{string.Join(", ", kernelRefs)}）");

        // 2. 独立性公理：Protocols 仅依赖 Kernel + BCL（无编译器/解释器/ReFS/工作区依赖）
        var protocolRefs = Refs(protocolsAsm);
        checks.Check(protocolRefs.Contains("Fumo.Kernel") && protocolRefs.All(n => n == "Fumo.Kernel" || IsBclAssembly(n)),
            $"Fumo.Protocols 仅依赖 Fumo.Kernel + BCL（实际：{string.Join(", ", protocolRefs)}）");

        // 3. 独立性公理：Coding 仅依赖 Kernel + BCL
        var codingRefs = Refs(codingAsm);
        checks.Check(codingRefs.Contains("Fumo.Kernel") && codingRefs.All(n => n == "Fumo.Kernel" || IsBclAssembly(n)),
            $"Fumo.Coding 只依赖 Fumo.Kernel 和 BCL（实际：{string.Join(", ", codingRefs)}）");

        // 4. 独立性公理：Scripting 仅依赖 Kernel + BCL + 脚本引擎，与 Protocols / Coding / 工作区 / FuFuReFS 正交
        var scriptingRefs = Refs(scriptingAsm);
        checks.Check(scriptingRefs.Contains("Fumo.Kernel") &&
                     scriptingRefs.All(n => n == "Fumo.Kernel" || IsBclAssembly(n) || IsScriptingEngineAssembly(n)),
            $"Fumo.Scripting 只依赖 Fumo.Kernel + BCL + 脚本引擎，与 Protocols / Coding / Fumo / FuFuReFS 正交（实际：{string.Join(", ", scriptingRefs)}）");

        // 5. 去掉类型转发后，模型协议只由会话宿主使用。检查程序集实际依赖。
        var workspaceRefs = Refs(workspaceAsm);
        checks.Check(new[] { "Fumo.Kernel", "Fumo.Coding", "Fumo.Scripting" }.All(workspaceRefs.Contains) &&
                     !workspaceRefs.Contains("Fumo.Protocols") &&
                     !workspaceRefs.Any(n => n.StartsWith("FuFuCode", StringComparison.Ordinal)),
            $"Fumo 工作区使用 Kernel / Coding / Scripting，无模型协议和桌面依赖（实际：{string.Join(", ", workspaceRefs)}）");
        var desktopRefs = Refs(desktopAsm);
        checks.Check(desktopRefs.Contains("Fumo") && desktopRefs.Contains("Fumo.Protocols") &&
                     !desktopRefs.Any(n => n is "FuFuCode.BrowserRelay" or "FuFuCode.Imports" or "FuFuCode.Updates" or "FuFuCode.Rendering"),
            $"桌面 {desktopAsm.GetName().Name} 组合工作区和协议，独立功能不回流（实际：{string.Join(", ", desktopRefs)}）");
        var extensionRefs = Refs(typeof(global::Fumo.Extensions.IExtension).Assembly);
        var sdkRefs = Refs(typeof(global::FuFuCode.Extensions.Sdk.ExtensionPanel).Assembly);
        checks.Check(extensionRefs.All(n => IsBclAssembly(n) || n == "Fumo.Kernel") &&
                     sdkRefs.All(n => IsBclAssembly(n) || n is "Fumo.Kernel" or "Fumo.Extensions"),
            "扩展契约与产品 SDK 只使用内核及标准库");

        // 6. 类型归属：每层公开类型只归自己的程序集与命名空间根
        foreach (var (asm, nsRoot) in new[]
                 {
                     (kernelAsm, "Fumo.Kernel"), (protocolsAsm, "Fumo.Protocols"), (codingAsm, "Fumo.Coding"),
                     (scriptingAsm, "Fumo.Scripting"), (workspaceAsm, "Fumo")
                 })
        {
            var stray = asm.GetExportedTypes()
                .Where(t => !t.IsNested)
                .Where(t => t.Namespace is null || (t.Namespace != nsRoot && !t.Namespace.StartsWith(nsRoot + ".", StringComparison.Ordinal)))
                .Select(t => t.FullName)
                .ToArray();
            checks.Check(stray.Length == 0,
                stray.Length == 0
                    ? $"{asm.GetName().Name} 的公开类型全部归属命名空间 {nsRoot}"
                    : $"{asm.GetName().Name} 存在越界命名空间的公开类型：{string.Join(", ", stray)}");
        }

        // 7. 类型归属：工作区聚合程序集不得再定义下层的同名类型（旧 TypeForwardedTo 门面已撤除，再定义一份即双份类型身份）
        var shadowed = new List<string>();
        foreach (var layer in new[] { kernelAsm, protocolsAsm, codingAsm, scriptingAsm })
        {
            foreach (var exported in layer.GetExportedTypes())
            {
                if (exported.IsNested) continue;
                var resolved = workspaceAsm.GetType(exported.FullName!, throwOnError: false);
                if (resolved is not null && !ReferenceEquals(resolved, exported))
                    shadowed.Add($"{workspaceAsm.GetName().Name}:{exported.FullName}");
            }
        }
        checks.Check(shadowed.Count == 0,
            shadowed.Count == 0
                ? "工作区聚合程序集不重复定义下层的任何公开类型（类型身份唯一归属定义程序集）"
                : $"工作区聚合程序集与下层重复定义同名类型：{string.Join(", ", shadowed)}");

        // 8. 桌面保留 FuFuCode.Core.Backend：桌面专属后端类型仍归桌面程序集定义
        var capabilityRegistry = typeof(global::FuFuCode.Core.Backend.CapabilityRegistry);
        checks.Check(capabilityRegistry.Assembly == desktopAsm && capabilityRegistry.Namespace == "FuFuCode.Core.Backend",
            "桌面专属后端类型仍归属 FuFuCode.Core.Backend（不随 SDK 下沉）");

        // 9. 纯 Fumo.Kernel 独立 SDK 端到端闭环（不借助 Protocols / Scripting / 工作区）
        var log = new KernelEventLog();
        var host = new KernelHost("sdk-embed", Environment.CurrentDirectory, ToolEffect.Read | ToolEffect.Session);
        var authority = new ModelAuthority(() => ModelGrant.Defaults, host.GrantCeiling);
        PureCSharpAgentEngine? sdkEngine = null;
        var customTool = new Capability(
            new CapabilityDescriptor(
                new PureToolDefinition("lookup_order", "Query order status", """{"type":"object","properties":{"id":{"type":"string"}}}"""),
                ToolEffect.Read)
            {
                Source = ToolSource.Extension,
                Origin = "sdk:order"
            },
            (call, _) =>
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                var id = doc.RootElement.GetProperty("id").GetString();
                return Task.FromResult(new PureToolResult(call.Id, true, $"ORDER:{id}:SHIPPED"));
            });
        var kernelMeta = KernelCapability.For(log, host.Permissions, authority, () => sdkEngine!);
        var bus = new CapabilityBus(() => [kernelMeta, customTool], host) { Observe = e => log.Append(e) };
        var model = new SdkMockModelClient();
        sdkEngine = new PureCSharpAgentEngine(bus, model, maxIterations: 4)
        {
            Host = host,
            Bus = bus,
            Events = log,
        };

        var catalog = bus.Catalog();
        var turn = await sdkEngine.RunTurnAsync(new PureModelRequest(
            [new PureAgentMessage(PureAgentRole.System, "You are an order bot."), new PureAgentMessage(PureAgentRole.User, "Where is A-42?")],
            catalog.Select(d => d.Name).ToArray(),
            "sdk-model",
            catalog.Select(d => d.Definition).ToArray()));

        checks.Check(turn.Status == PureAgentTurnStatus.Completed &&
                     turn.Response.Text == "Order A-42 is SHIPPED." &&
                     turn.ToolResults.Count == 1 &&
                     turn.ToolResults[0].Content == "ORDER:A-42:SHIPPED",
            "纯 Fumo.Kernel 独立 SDK 完成自定义工具调度与多轮对话闭环");

        var inspectRes = await bus.DispatchAsync(new PureToolCall("k1", "kernel", """{"action":"inspect"}"""));
        var tightenRes = await bus.DispatchAsync(new PureToolCall("k2", "kernel", """{"action":"tighten_approval","level":"Rules"}"""));
        checks.Check(inspectRes.Success && inspectRes.Content.Contains("\"generation\":", StringComparison.Ordinal) &&
                     tightenRes.Success && host.Permissions.Level == ApprovalLevel.Rules,
            "纯 Fumo.Kernel 在无 ScriptCatalog 挂载时正常执行 kernel(inspect/tighten_approval)");
    }

    private static string[] Refs(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name ?? "").ToArray();

    private static bool IsBclAssembly(string name) =>
        name.StartsWith("System", StringComparison.Ordinal) ||
        name.StartsWith("Microsoft.Win32", StringComparison.Ordinal) ||
        name is "netstandard" or "mscorlib";

    // Jint = JS 引擎、LuaCSharp 的运行时程序集名是 Lua、Microsoft.CodeAnalysis* = Roslyn 编译器。
    private static bool IsScriptingEngineAssembly(string name) =>
        name is "Jint" or "Lua" or "Microsoft.CodeAnalysis" or "Microsoft.CodeAnalysis.CSharp";

    private sealed class SdkMockModelClient : IPureModelClient
    {
        private int _calls;

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            _calls++;
            if (_calls == 1)
            {
                return Task.FromResult(new PureModelResponse(
                    null,
                    [new PureToolCall("c_1", "lookup_order", """{"id":"A-42"}""")],
                    "tool_calls",
                    new PureUsage(20, 8, 28)));
            }
            var toolOutput = request.Messages.Last(m => m.Role == PureAgentRole.Tool).Content;
            var status = toolOutput.Split(':')[^1];
            return Task.FromResult(new PureModelResponse(
                $"Order A-42 is {status}.",
                [],
                "stop",
                new PureUsage(35, 10, 45)));
        }
    }
}
