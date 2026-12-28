using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Fumo;
using Fumo.Kernel;
using Fumo.Shell;
using System.Text.Json;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// FUMO 工具契约运行时（ToolContractRuntime）与结构化契约守卫（ToolContractValidator）专项测试：
/// 1) 内核/元工具/原语/动态脚本/MCP/技能/Surface 全量 Schema 零裸字段与 OnDemand 手册 Lint 守卫；
/// 2) 派发前安全归一（空枚举/非空数组空壳/无冲突别名），严格保留重复键、语义空串、非法数值与未知字段；
/// 3) 失败后自愈诊断（顶层/一层嵌套模糊纠错、枚举取值、必填缺失、多动作作用域提示），且对第三方插件/ext(call) 零改造自动继承；
/// 4) run_command 动态默认超时 Schema + 短超时自愈提示，以及 read_file / edit_file / grep_search 契约自愈回归。
/// </summary>
internal static class ToolContractLintTests
{
    public static async Task RunAsync(Checks checks)
    {
        await LintAllBuiltinAndCoreToolsAsync(checks);
        TestValidatorCatchesBrokenSchemas(checks);
        TestPreDispatchNormalization(checks);
        await TestPostErrorEnrichmentAndPluginInheritanceAsync(checks);
        await TestCommandTimeoutAndFileDiagnosticsAsync(checks);
    }

    private static async Task LintAllBuiltinAndCoreToolsAsync(Checks checks)
    {
        var root = TestTemp.Create("tool-contract-lint");
        try
        {
            var dataRoot = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var emptyHome = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
            var settings = new AppSettingsStore(new AppDataLayout(dataRoot));
            var host = new KernelHost("lint-session", root) { Agent = new AgentIdentity("lint-session") };
            await using var session = (NativeCSharpChatSession)NativeSessionFactory.CreateBound(
                settings,
                sessionId: "lint-session",
                workspaceRoot: root,
                logicalLeaseFactory: null,
                skills: SkillRegistry.Discover(root, userHome: emptyHome),
                mcp: McpManager.Load(root, userHome: emptyHome),
                host: host,
                projectTrusted: () => true);

            var descriptors = new Dictionary<string, CapabilityDescriptor>(StringComparer.Ordinal);
            foreach (var d in session.CapabilityBus!.Catalog())
                descriptors[d.Name] = d;

            // 显式补齐条件门面（如未配置 MCP 服务器/技能时的标准定义），确保全套内核工具定义始终受守卫保护。
            descriptors.TryAdd(McpGatewayDispatcher.ToolName,
                CapabilityDescriptor.External(McpGatewayDispatcher.Definition, ToolSource.Meta, "gateway:mcp") with
                {
                    Prompt = McpGatewayDispatcher.PromptMetadata,
                });
            descriptors.TryAdd(SkillRegistry.ToolName,
                CapabilityDescriptor.External(SkillRegistry.Definition, ToolSource.Meta, "gateway:skill") with
                {
                    Prompt = SkillRegistry.PromptMetadata,
                });

            checks.Check(descriptors.Count >= 14,
                $"Lint 覆盖全部核心工具目录（实际 {descriptors.Count} 个：{string.Join(", ", descriptors.Keys.OrderBy(k => k))}）");

            var allIssues = new List<ToolContractLintIssue>();
            foreach (var desc in descriptors.Values.OrderBy(d => d.Name, StringComparer.Ordinal))
                allIssues.AddRange(ToolContractValidator.Validate(desc));

            checks.Equal(0, allIssues.Count,
                "所有核心/内置/元工具 Schema 必须零裸字段且通过结构化契约守卫：" +
                string.Join(" | ", allIssues.Select(i => $"{i.ToolName}[{i.RuleId}]: {i.Message}")));
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestValidatorCatchesBrokenSchemas(Checks checks)
    {
        var bare = new PureToolDefinition("bad_bare", "测试裸字段", """{"type":"object","properties":{"foo":{"type":"string"}}}""");
        checks.Check(ToolContractValidator.ValidateDefinition(bare).Any(i => i.RuleId == "BARE_PROPERTY"),
            "ToolContractValidator 拦截缺少 description 的裸字段");

        var badRequired = new PureToolDefinition("bad_req", "测试 required 拼写错误",
            """{"type":"object","properties":{"path":{"type":"string","description":"路径"}},"required":["pth"]}""");
        checks.Check(ToolContractValidator.ValidateDefinition(badRequired).Any(i => i.RuleId == "REQUIRED_UNKNOWN_PROP"),
            "ToolContractValidator 拦截 required 中未声明的字段");

        var badDefault = new PureToolDefinition("bad_def", "测试默认值类型冲突",
            """{"type":"object","properties":{"mode":{"type":"string","enum":["a","b"],"default":"c","description":"模式"}}}""");
        checks.Check(ToolContractValidator.ValidateDefinition(badDefault).Any(i => i.RuleId == "DEFAULT_NOT_IN_ENUM"),
            "ToolContractValidator 拦截不在 enum 列表中的 default");

        var unscopedMulti = new PureToolDefinition("bad_multi", "测试无作用域说明的多动作工具",
            """
            {
              "type": "object",
              "properties": {
                "action": { "type": "string", "enum": ["list", "get", "set"], "description": "操作" },
                "a": { "type": "string", "description": "字段一" },
                "b": { "type": "string", "description": "字段二" },
                "c": { "type": "string", "description": "字段三" },
                "d": { "type": "string", "description": "字段四" }
              }
            }
            """);
        checks.Check(ToolContractValidator.ValidateDefinition(unscopedMulti).Any(i => i.RuleId == "MULTI_ACTION_UNSCOPED"),
            "ToolContractValidator 拦截未标注动作适用范围的多动作工具");

        var throwingGuideDesc = CapabilityDescriptor.External(new PureToolDefinition(
            "bad_guide", "测试坏手册", """{"type":"object","properties":{"x":{"type":"string","description":"参数"}}}""")) with
        {
            Prompt = new CapabilityPromptMetadata(
                GuideKey: "bad_guide",
                GuideTitle: "坏手册",
                BuildGuide: static _ => throw new InvalidOperationException("broken guide"))
        };
        checks.Check(ToolContractValidator.Validate(throwingGuideDesc).Any(i => i.RuleId == "GUIDE_THROW"),
            "ToolContractValidator 拦截抛异常的 OnDemand BuildGuide");
    }

    private static void TestPreDispatchNormalization(Checks checks)
    {
        var schema = """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "action": { "type": "string", "enum": ["send", "list"], "description": "动作" },
            "memberId": { "type": "string", "description": "[send] 成员 ID" },
            "new_string": { "type": "string", "description": "新文本，可为空串删除" },
            "mode": { "type": "string", "enum": ["fast", "safe"], "description": "可选模式" },
            "items": { "type": "array", "minItems": 1, "items": { "type": "string" }, "description": "可选非空数组" },
            "timeout_seconds": { "type": "integer", "minimum": 1, "description": "超时秒数" }
          },
          "required": ["action"]
        }
        """;
        var desc = CapabilityDescriptor.External(new PureToolDefinition("demo_tool", "演示工具", schema));

        // 1) 安全归一：snake_case 唯一别名、空枚举占位、可选 minItems>=1 空数组占位
        var normalized = ToolContractRuntime.NormalizeCall(
            new PureToolCall("c1", "demo_tool", """{"action":"send","member_id":"m1","mode":"","items":[],"new_string":""}"""),
            desc);
        using (var doc = JsonDocument.Parse(normalized.ArgumentsJson))
        {
            var r = doc.RootElement;
            checks.Equal("m1", r.GetProperty("memberId").GetString(), "NormalizeCall 自动将无冲突 snake_case 别名 member_id 归一为 memberId");
            checks.Check(!r.TryGetProperty("member_id", out _), "NormalizeCall 移除原别名键");
            checks.Check(!r.TryGetProperty("mode", out _), "NormalizeCall 移除可选枚举的空字符串占位");
            checks.Check(!r.TryGetProperty("items", out _), "NormalizeCall 移除可选 minItems>=1 数组的空数组占位");
            checks.Check(r.TryGetProperty("new_string", out var ns) && ns.GetString() == "",
                "NormalizeCall 绝不误删非枚举语义空串（如 new_string=\"\"）");
        }

        // 2) 安全守卫：重复规范键 / 重复原始键 / timeout_seconds=0 / 未知字段均严禁篡改或静默吞掉
        var dupAlias = new PureToolCall("c2", "demo_tool", """{"action":"send","memberId":"a","member_id":"b"}""");
        checks.Equal(dupAlias.ArgumentsJson, ToolContractRuntime.NormalizeCall(dupAlias, desc).ArgumentsJson,
            "NormalizeCall 同时存在规范键与别名键时绝不掩盖重复键冲突");

        var dupRaw = new PureToolCall("c3", "demo_tool", """{"action":"send","action":"list"}""");
        checks.Equal(dupRaw.ArgumentsJson, ToolContractRuntime.NormalizeCall(dupRaw, desc).ArgumentsJson,
            "NormalizeCall 遇到重复原始键时原样保留交由下游拒绝");

        var zeroTimeout = new PureToolCall("c4", "demo_tool", """{"action":"list","timeout_seconds":0,"forged":"x"}""");
        checks.Equal(zeroTimeout.ArgumentsJson, ToolContractRuntime.NormalizeCall(zeroTimeout, desc).ArgumentsJson,
            "NormalizeCall 绝不吞掉 timeout_seconds=0 或未知/伪造字段");
    }

    private static async Task TestPostErrorEnrichmentAndPluginInheritanceAsync(Checks checks)
    {
        var pluginSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "action": { "type": "string", "enum": ["deploy", "status", "policy"], "description": "操作类型" },
            "targetEnv": { "type": "string", "enum": ["staging", "prod"], "description": "[deploy] 目标环境" },
            "tasks": {
              "type": "array",
              "minItems": 1,
              "description": "[deploy] 发布任务列表",
              "items": {
                "type": "object",
                "properties": {
                  "prompt": { "type": "string", "description": "任务说明" },
                  "model": { "type": "string", "description": "模型名" }
                },
                "required": ["prompt"]
              }
            },
            "policy": {
              "type": "object",
              "description": "[policy] 策略补丁",
              "properties": {
                "allowedModels": { "type": "array", "items": { "type": "string" }, "description": "允许模型白名单" }
              }
            }
          },
          "required": ["action"]
        }
        """;
        var pluginDesc = CapabilityDescriptor.External(
            new PureToolDefinition("custom_plugin", "第三方插件工具", pluginSchema),
            ToolSource.Extension,
            origin: "ext.demo");

        // 模拟第三方插件只返回最粗糙的报错文案，完全不写自定义诊断逻辑。
        var pluginCap = new Capability(pluginDesc, (call, ct) =>
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("action", out var act) || act.ValueKind != JsonValueKind.String)
                return Task.FromResult(new PureToolResult(call.Id, false, "参数缺失"));
            foreach (var p in root.EnumerateObject())
            {
                if (p.Name is not ("action" or "targetEnv" or "tasks" or "policy"))
                    return Task.FromResult(new PureToolResult(call.Id, false, $"不允许的参数 {p.Name}"));
            }
            var action = act.GetString();
            if (action is not ("deploy" or "status" or "policy"))
                return Task.FromResult(new PureToolResult(call.Id, false, "不支持此动作"));
            if (action == "deploy" && !root.TryGetProperty("targetEnv", out _))
                return Task.FromResult(new PureToolResult(call.Id, false, "缺少必要参数"));
            if (root.TryGetProperty("targetEnv", out var env) && env.GetString() is not ("staging" or "prod"))
                return Task.FromResult(new PureToolResult(call.Id, false, "环境无效"));
            return Task.FromResult(new PureToolResult(call.Id, true, "ok:" + root.GetRawText()));
        });

        var pluginRoot = TestTemp.Create("tool-contract-plugin");
        var host = new KernelHost("plugin-inherit", pluginRoot)
        {
            Agent = new AgentIdentity("plugin-inherit")
        };
        try
        {
            CapabilityBus? bus = null;
            var extCap = ExtensionGatewayCapability.For(() => bus);
            bus = new CapabilityBus(() => [pluginCap, extCap], host);

            // 1) 直接通过 CapabilityBus 调第三方插件：snake_case 别名 + 空数组占位自动归一后一次成功
            var okRes = await bus.DispatchAsync(new PureToolCall("p1", "custom_plugin",
                """{"action":"deploy","target_env":"staging","tasks":[]}"""));
            checks.Check(okRes.Success && okRes.Content.Contains("\"targetEnv\":\"staging\""),
                "第三方插件零代码改动自动继承 NormalizeCall（target_env -> targetEnv，空 tasks[] 归一）：" + okRes.Content);

            // 2) 顶层误传嵌套字段 prompt / allowedModels -> 自动提示正确嵌套路径
            var nestedErr = await bus.DispatchAsync(new PureToolCall("p2", "custom_plugin",
                """{"action":"deploy","prompt":"run"}"""));
            checks.Check(!nestedErr.Success &&
                         nestedErr.Content.Contains("[参数提示]") &&
                         nestedErr.Content.Contains("tasks[].prompt"),
                "顶层误传嵌套字段 prompt 自动提示应放在 tasks[].prompt：" + nestedErr.Content);

            var policyErr = await bus.DispatchAsync(new PureToolCall("p3", "custom_plugin",
                """{"action":"policy","allowedModels":["gpt-5"]}"""));
            checks.Check(!policyErr.Success &&
                         policyErr.Content.Contains("[参数提示]") &&
                         policyErr.Content.Contains("policy.allowedModels"),
                "顶层误传嵌套字段 allowedModels 自动提示应放在 policy.allowedModels：" + policyErr.Content);

            // 3) 非法枚举值 -> 自动列出枚举可选值
            var enumErr = await bus.DispatchAsync(new PureToolCall("p4", "custom_plugin",
                """{"action":"deploy","targetEnv":"dev"}"""));
            checks.Check(!enumErr.Success &&
                         enumErr.Content.Contains("[参数提示]") &&
                         enumErr.Content.Contains("staging") &&
                         enumErr.Content.Contains("prod"),
                "非法枚举值自动提示合法取值列表：" + enumErr.Content);

            // 4) 多动作缺参 -> 自动基于 [action] 标签提示该动作相关参数
            var scopedErr = await bus.DispatchAsync(new PureToolCall("p5", "custom_plugin",
                """{"action":"deploy"}"""));
            checks.Check(!scopedErr.Success &&
                         scopedErr.Content.Contains("[参数提示]") &&
                         scopedErr.Content.Contains("targetEnv") &&
                         scopedErr.Content.Contains("tasks"),
                "多动作缺参自动补充该 action 作用域参数摘要：" + scopedErr.Content);

            // 5) 经由 ext(action="call") 转发调用延迟扩展工具同样自动继承归一与自愈提示
            var extOk = await bus.DispatchAsync(new PureToolCall("p6", CapabilityNames.Ext,
                """{"action":"call","tool":"custom_plugin","arguments":{"action":"deploy","target_env":"prod"}}"""));
            checks.Check(extOk.Success && extOk.Content.Contains("\"targetEnv\":\"prod\""),
                "经 ext(call) 调用延迟扩展同样继承 NormalizeCall：" + extOk.Content);

            var extErr = await bus.DispatchAsync(new PureToolCall("p7", CapabilityNames.Ext,
                """{"action":"call","tool":"custom_plugin","arguments":{"action":"deploy","prompt":"hi"}}"""));
            checks.Check(!extErr.Success && extErr.Content.Contains("tasks[].prompt"),
                "经 ext(call) 调用失败同样继承 [参数提示]：" + extErr.Content);

            // 6) 安全/超时/取消类错误绝不附带误导性 [参数提示]
            var secRes = ToolContractRuntime.EnrichErrorResult(
                new PureToolCall("p8", "custom_plugin", """{"action":"deploy"}"""),
                new PureToolResult("p8", false, "访问被拒绝：安全策略禁止执行。"),
                pluginDesc);
            checks.Check(!secRes.Content.Contains("[参数提示]"), "安全策略拒绝错误不附加参数提示");
        }
        finally { TestTemp.Delete(pluginRoot); }
    }

    private static async Task TestCommandTimeoutAndFileDiagnosticsAsync(Checks checks)
    {
        var root = TestTemp.Create("tool-contract-diag");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "sample.txt"), "line1\nline2\nline3\n");
            await File.WriteAllTextAsync(Path.Combine(root, "Directory.Build.targets"), "<Project>TARGET_TOKEN</Project>\n");
            var dispatcher = new ProductionToolDispatcher(root)
            {
                FumoSettingsProvider = () => new FumoSettings(CommandTimeoutSeconds: 180)
            };

            // 1) run_command Schema 动态反映实时默认超时
            var rcDesc = dispatcher.DescribeTool("run_command")!;
            checks.Check(rcDesc.Definition.ParametersJsonSchema.Contains("\"default\": 180", StringComparison.Ordinal) &&
                         rcDesc.Definition.ParametersJsonSchema.Contains("默认已为 180 秒", StringComparison.Ordinal),
                "run_command Schema 动态注入当前 FumoSettings.CommandTimeoutSeconds 默认值");

            // 2) 显式指定低于默认值的短 timeout_seconds 超时后，给出明确自愈提示
            var sleepCmd = OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Cmd) is not null
                ? JsonSerializer.Serialize(new { command = "ping -n 6 127.0.0.1 >nul", shell = CommandShells.Cmd, timeout_seconds = 1 })
                : JsonSerializer.Serialize(new { command = "sleep 5", shell = CommandShells.Sh, timeout_seconds = 1 });
            var shortTimeoutRes = await dispatcher.DispatchAsync(new PureToolCall("rc-short", "run_command", sleepCmd));
            checks.Check(!shortTimeoutRes.Success &&
                         shortTimeoutRes.Content.Contains("超过 1 秒") &&
                         shortTimeoutRes.Content.Contains("省略 timeout_seconds 时默认即为 180 秒"),
                "显式短 timeout_seconds 触发超时时给出默认超时自愈提示：" + shortTimeoutRes.Content);

            // 3) read_file end_line < start_line 自愈提示
            var badRead = await dispatcher.DispatchAsync(new PureToolCall("rf-1", "read_file",
                """{"path":"sample.txt","start_line":2,"end_line":1}"""));
            checks.Check(!badRead.Success &&
                         badRead.Content.Contains("绝对行号") &&
                         badRead.Content.Contains("offset: 2, limit: 1"),
                "read_file 当 end_line < start_line 时提示改用 offset/limit 或绝对 end_line：" + badRead.Content);

            // 4) edit_file start_line 超出总行数时提示改用 write_file(append=true)
            var badEdit = await dispatcher.DispatchAsync(new PureToolCall("ef-1", "edit_file",
                """{"path":"sample.txt","start_line":10,"end_line":12,"new_string":"appended"}"""));
            checks.Check(!badEdit.Success &&
                         badEdit.Content.Contains("write_file") &&
                         badEdit.Content.Contains("append=true"),
                "edit_file 行号超出文件总行数时提示用 write_file(append=true) 追加：" + badEdit.Content);

            // 5) grep_search 常见幻觉参数 max_output_tokens 提示 + targets 类型别名
            var badGrep = await dispatcher.DispatchAsync(new PureToolCall("gs-1", "grep_search",
                """{"pattern":"line","max_output_tokens":500}"""));
            checks.Check(!badGrep.Success &&
                         badGrep.Content.Contains("max_matches") &&
                         badGrep.Content.Contains("output_mode"),
                "grep_search 对 max_output_tokens 给出 max_matches / output_mode 迁移提示：" + badGrep.Content);

            var targetsGrep = await dispatcher.DispatchAsync(new PureToolCall("gs-2", "grep_search",
                """{"pattern":"TARGET_TOKEN","type":"targets"}"""));
            checks.Check(targetsGrep.Success && targetsGrep.Content.Contains("Directory.Build.targets"),
                "grep_search 支持 type=\"targets\" 类型别名：" + targetsGrep.Content);
        }
        finally { TestTemp.Delete(root); }
    }
}
