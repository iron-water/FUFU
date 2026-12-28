using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Fumo.Kernel;

/// <summary>
/// 受保护的 <c>ext</c> 扩展工具集合门面：
/// - 承载按机制自动延迟的重型扩展工具组与代内热挂载/热重载的新增扩展工具，避免代内改写顶层 <c>Frame.Tools</c> 破坏 KV 缓存；
/// - <c>list</c> / <c>describe</c> 严格只读（Plan 安全）；
/// - <c>call</c> 经由完整的受检调度链（<see cref="IPureToolDispatcher"/> / <see cref="ICapabilityBus"/>）转发执行，
///   严格沿用 <see cref="ToolEffect.Unknown"/> 屏障、安全策略、审批门与检查点。
/// </summary>
public static class ExtensionGatewayCapability
{
    public const string ToolName = CapabilityNames.Ext;
    private const int MaxResultChars = 48 * 1024;

    public static PureToolDefinition Definition { get; } = new(
        ToolName,
        "查询并调用延迟/热加载的扩展工具（默认 list）：list 列扩展与工具；describe 看参数 Schema；call 执行。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","describe","call"],"description":"操作（默认 list）：list | describe | call"},"extension":{"type":"string","description":"[list/describe] 按扩展来源过滤"},"filter":{"type":"string","description":"[list] 按工具名或描述关键字过滤"},"tool":{"type":"string","description":"[describe/call] 目标扩展工具名"},"arguments":{"type":["object","string"],"description":"[call] 目标工具参数对象或 JSON 字符串"}}}""");

    public static bool IsReadOnlyCall(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("action", out var action) || action.ValueKind == JsonValueKind.Null)
                return true;
            if (action.ValueKind != JsonValueKind.String) return false;
            var raw = action.GetString();
            return string.IsNullOrWhiteSpace(raw) || raw.Trim().ToLowerInvariant() is "list" or "describe";
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static ResourceClaim BuildClaim(PureToolCall call, string _) =>
        IsReadOnlyCall(call) ? new("ext", ResourceAccess.Read) : new("*", ResourceAccess.Barrier);

    public static Capability For(
        Func<ICapabilityBus?> busProvider,
        Func<IPureToolDispatcher?>? guardedDispatcherProvider = null,
        Func<IReadOnlySet<string>>? declaredToolNamesProvider = null,
        Func<Func<PureToolCall, CancellationToken, Task<bool>>?>? approvalGateProvider = null,
        Func<PureToolResult?>? recheckModeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(busProvider);

        var descriptor = CapabilityDescriptor.Meta(Definition, ToolEffect.Unknown, TrustTier.Kernel, "gateway:ext") with
        {
            MaxResultChars = MaxResultChars,
            IsReadOnlyCall = IsReadOnlyCall,
            CustomClaim = BuildClaim,
            Prompt = new CapabilityPromptMetadata(
                Group: "gateways",
                GroupTitle: "技能、MCP 与扩展门面",
                Snippet: "扩展工具按需发现与调用",
                GuideKey: "ext",
                GuideTitle: "扩展门面（ext）",
                BuildGuide: ctx =>
                {
                    var bus = busProvider();
                    var extCaps = bus?.Catalog().Where(d => d.Source == ToolSource.Extension).ToArray() ?? [];
                    var sb = new StringBuilder();
                    sb.AppendLine("流程：`ext(action=\"list\")` 查看当前可用扩展组与工具 → `ext(action=\"describe\", tool=\"<名>\")` 读取精确参数 Schema → `ext(action=\"call\", tool=\"<名>\", arguments={...})` 调用。");
                    sb.AppendLine("要点：重型扩展组与代内热加载/热重载的新扩展工具默认收纳在 `ext` 后方以保住前缀缓存；所有调用均经完整安全审批与资源屏障校验，不绕过外部效应隔离。");
                    if (extCaps.Length == 0)
                    {
                        sb.Append("当前会话暂无已激活扩展工具。");
                    }
                    else
                    {
                        var groups = extCaps.GroupBy(PromptSectionEngine.ExtensionOriginKey, StringComparer.OrdinalIgnoreCase)
                            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                            .Select(g => $"{g.Key}({g.Count()})");
                        sb.Append("当前已挂载扩展组：").Append(string.Join("、", groups)).Append('。');
                    }
                    return sb.ToString();
                }),
        };

        return new Capability(descriptor, async (call, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            }
            catch (JsonException ex)
            {
                return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
            }

            using (doc)
            {
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return new PureToolResult(call.Id, false, "工具参数必须是 JSON 对象。");

                var action = "list";
                if (args.TryGetProperty("action", out var actionElem) && actionElem.ValueKind != JsonValueKind.Null)
                {
                    if (actionElem.ValueKind != JsonValueKind.String)
                        return new PureToolResult(call.Id, false, "参数 'action' 必须是字符串（list / describe / call）。");
                    var raw = actionElem.GetString();
                    if (!string.IsNullOrWhiteSpace(raw)) action = raw.Trim().ToLowerInvariant();
                }

                var bus = busProvider();
                if (bus is null)
                    return new PureToolResult(call.Id, false, "扩展能力总线尚未初始化。");

                var extTools = bus.Catalog()
                    .Where(d => d.Source == ToolSource.Extension)
                    .OrderBy(PromptSectionEngine.ExtensionOriginKey, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(d => d.Name, StringComparer.Ordinal)
                    .ToArray();

                switch (action)
                {
                    case "list":
                    {
                        var extFilter = TryGetString(args, "extension");
                        var keyword = TryGetString(args, "filter");
                        var declared = declaredToolNamesProvider?.Invoke();
                        var filtered = extTools.Where(d =>
                            (string.IsNullOrEmpty(extFilter) || PromptSectionEngine.ExtensionOriginKey(d).Contains(extFilter, StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrEmpty(keyword) || d.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                             d.Definition.Description.Contains(keyword, StringComparison.OrdinalIgnoreCase)))
                            .ToArray();

                        if (filtered.Length == 0)
                            return new PureToolResult(call.Id, true, extTools.Length == 0
                                ? "当前会话没有已激活的扩展工具。"
                                : "没有匹配筛选条件的扩展工具。");

                        var sb = new StringBuilder();
                        foreach (var group in filtered.GroupBy(PromptSectionEngine.ExtensionOriginKey, StringComparer.OrdinalIgnoreCase))
                        {
                            sb.Append("## ").Append(group.Key).Append(" (").Append(group.Count()).AppendLine(")");
                            foreach (var tool in group)
                            {
                                var modeTag = declared is not null && declared.Contains(tool.Name) ? "direct" : "via ext";
                                sb.Append("- `").Append(tool.Name).Append("` [").Append(modeTag).Append("]: ").AppendLine(tool.Definition.Description);
                            }
                        }
                        return new PureToolResult(call.Id, true, sb.ToString().TrimEnd());
                    }

                    case "describe":
                    {
                        var toolName = TryGetString(args, "tool") ?? TryGetString(args, "name");
                        var extFilter = TryGetString(args, "extension");
                        CapabilityDescriptor[] targets;
                        if (!string.IsNullOrEmpty(toolName))
                        {
                            var found = extTools.FirstOrDefault(d => string.Equals(d.Name, toolName, StringComparison.Ordinal));
                            if (found is null)
                                return new PureToolResult(call.Id, false, $"未找到扩展工具 '{toolName}'。请先用 ext(action=\"list\") 查看。");
                            targets = [found];
                        }
                        else if (!string.IsNullOrEmpty(extFilter))
                        {
                            targets = extTools.Where(d => PromptSectionEngine.ExtensionOriginKey(d).Contains(extFilter, StringComparison.OrdinalIgnoreCase)).ToArray();
                            if (targets.Length == 0)
                                return new PureToolResult(call.Id, false, $"未找到匹配 '{extFilter}' 的扩展组。");
                        }
                        else
                        {
                            return new PureToolResult(call.Id, false, "describe 需要提供 'tool' 或 'extension' 参数。");
                        }

                        var payload = targets.Select(t => new
                        {
                            name = t.Name,
                            extension = PromptSectionEngine.ExtensionOriginKey(t),
                            description = t.Definition.Description,
                            parameters = TryParseSchema(t.Definition.ParametersJsonSchema),
                        }).ToArray();
                        return new PureToolResult(call.Id, true, JsonSerializer.Serialize(payload));
                    }

                    case "call":
                    {
                        var toolName = TryGetString(args, "tool") ?? TryGetString(args, "name");
                        if (string.IsNullOrWhiteSpace(toolName))
                            return new PureToolResult(call.Id, false, "call 需要提供非空字符串参数 'tool'。");

                        var target = extTools.FirstOrDefault(d => string.Equals(d.Name, toolName, StringComparison.Ordinal));
                        if (target is null)
                            return new PureToolResult(call.Id, false, $"扩展工具 '{toolName}' 未激活或不存在。请先用 ext(action=\"list\") 确认。");

                        var innerArgsJson = "{}";
                        if (args.TryGetProperty("arguments", out var innerArgs) && innerArgs.ValueKind != JsonValueKind.Null)
                        {
                            innerArgsJson = innerArgs.ValueKind == JsonValueKind.String
                                ? (innerArgs.GetString() ?? "{}")
                                : innerArgs.GetRawText();
                        }

                        var innerCall = ToolContractRuntime.NormalizeCall(new PureToolCall(call.Id, target.Name, innerArgsJson), target);
                        var dispatcher = guardedDispatcherProvider?.Invoke() ?? bus;
                        PureToolResult innerResult;
                        if (dispatcher is IGuardedToolDispatcher guarded)
                        {
                            var gate = approvalGateProvider?.Invoke();
                            innerResult = await guarded.ExecuteCheckedAsync(
                                innerCall,
                                gate,
                                ordinaryApproval: gate is not null,
                                recheckModeProvider ?? (static () => null),
                                ct).ConfigureAwait(false);
                        }
                        else
                        {
                            innerResult = await dispatcher.DispatchAsync(innerCall, ct).ConfigureAwait(false);
                        }
                        innerResult = ToolContractRuntime.EnrichErrorResult(innerCall, innerResult, target);
                        return innerResult with { Id = call.Id };
                    }

                    default:
                        return new PureToolResult(call.Id, false, $"未知 action '{action}'；支持 list / describe / call。");
                }
            }
        });
    }

    private static string? TryGetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String
            ? elem.GetString()?.Trim()
            : null;

    private static JsonElement TryParseSchema(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var doc = JsonDocument.Parse("{}");
            return doc.RootElement.Clone();
        }
    }
}
