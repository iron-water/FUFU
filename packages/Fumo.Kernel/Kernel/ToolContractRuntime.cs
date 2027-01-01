using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Fumo.Kernel;

/// <summary>单个顶层 Schema 属性的编译态契约摘要（纯值/字符串，不持有委托或扩展程序集引用）。</summary>
public sealed record ToolSchemaProperty(
    string Name,
    string? Description,
    IReadOnlyList<string> Types,
    IReadOnlyList<string>? EnumValues,
    int? MinItems,
    double? Minimum,
    double? Maximum,
    string? DefaultJson,
    bool Required,
    IReadOnlySet<string>? ActionScopes)
{
    public bool HasEnum => EnumValues is { Count: > 0 };
}

/// <summary>一层嵌套对象或数组元素的属性路径索引（如 <c>tasks[].prompt</c>、<c>policy.allowedModels</c>）。</summary>
public sealed record ToolSchemaNestedProperty(
    string Path,
    string LeafName,
    string NormalizedLeaf,
    string? Description);

/// <summary>编译缓存后的工具 JSON Schema 结构契约。</summary>
public sealed record ToolSchemaContract(
    bool IsValidJson,
    bool IsObjectRoot,
    bool AdditionalPropertiesFalse,
    IReadOnlyList<string> Required,
    IReadOnlyDictionary<string, ToolSchemaProperty> Properties,
    IReadOnlyDictionary<string, string?> NormalizedLookup,
    IReadOnlyList<ToolSchemaNestedProperty> NestedProperties)
{
    public static ToolSchemaContract EmptyInvalid { get; } = new(
        IsValidJson: false,
        IsObjectRoot: false,
        AdditionalPropertiesFalse: false,
        Required: [],
        Properties: new Dictionary<string, ToolSchemaProperty>(StringComparer.Ordinal),
        NormalizedLookup: new Dictionary<string, string?>(StringComparer.Ordinal),
        NestedProperties: []);
}

/// <summary>
/// FUMO 内核统一工具契约运行时：
/// 1. 派发前安全归一（NormalizeCall）：对严格 Schema 模型常发的占位空枚举、可选非空数组空壳与无冲突大小写/蛇形驼峰别名做确定性归一；
///    绝不静默丢弃未知字段、绝不掩盖重复键、绝不破坏语义空串（如 edit_file.new_string=""）或非法数值（如 timeout_seconds=0）。
/// 2. 失败后自愈诊断（EnrichErrorResult）：成功路径 0 token，仅在参数/契约失败时基于 Schema 自动追加 1 行精准 [参数提示]
///    （含顶层与一层嵌套字段模糊纠错、枚举取值、必填缺失、action 作用域参数提示与类型/范围提示）。
/// 覆盖全部内置原语、元工具、Labmem、MCP、动态脚本、未来扩展插件与跨端宿主。
/// </summary>
public static class ToolContractRuntime
{
    private const int MaxCachedContracts = 512;
    private const int MaxHintChars = 340;
    private static readonly ConcurrentDictionary<string, ToolSchemaContract> ContractCache = new(StringComparer.Ordinal);
    private static readonly Regex ScopeTagRegex = new(@"\[([^\[\]]{1,80})\]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>解析并缓存工具参数的 JSON Schema 契约（有界缓存，无程序集/委托泄漏）。</summary>
    public static ToolSchemaContract ParseContract(string? parametersJsonSchema)
    {
        if (string.IsNullOrWhiteSpace(parametersJsonSchema))
            return ToolSchemaContract.EmptyInvalid;

        if (ContractCache.TryGetValue(parametersJsonSchema, out var cached))
            return cached;

        var parsed = BuildContract(parametersJsonSchema);
        if (ContractCache.Count >= MaxCachedContracts)
            ContractCache.Clear();
        ContractCache.TryAdd(parametersJsonSchema, parsed);
        return parsed;
    }

    /// <summary>
    /// 派发前无副作用确定性参数归一（应在安全检查、审批指纹与实际工具执行之前调用以保证一致性）。
    /// </summary>
    public static PureToolCall NormalizeCall(PureToolCall call, CapabilityDescriptor? descriptor)
    {
        if (call is null || descriptor is null || string.IsNullOrWhiteSpace(call.ArgumentsJson))
            return call!;

        var contract = ParseContract(descriptor.Definition.ParametersJsonSchema);
        if (!contract.IsValidJson || !contract.IsObjectRoot || contract.Properties.Count == 0)
            return call;

        JsonDocument doc;
        try
        {
            // 与严格解析器一致：重复原始键（如 {"action":"list","action":"summon"}）不改写，交由下游显式拒绝。
            doc = JsonDocument.Parse(call.ArgumentsJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            return call;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return call;

            // 先扫描全部原始键，检测规范名映射冲突（例如同时传 memberId 与 member_id 时绝不掩盖重复键）。
            var rawKeys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in root.EnumerateObject())
                rawKeys.Add(prop.Name);

            var aliasTargetCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var aliasMap = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rawName in rawKeys)
            {
                if (contract.Properties.ContainsKey(rawName))
                {
                    aliasTargetCounts[rawName] = aliasTargetCounts.GetValueOrDefault(rawName) + 1;
                    continue;
                }
                var norm = NormalizeKey(rawName);
                if (norm.Length > 0 &&
                    contract.NormalizedLookup.TryGetValue(norm, out var canonical) &&
                    canonical is not null)
                {
                    aliasMap[rawName] = canonical;
                    aliasTargetCounts[canonical] = aliasTargetCounts.GetValueOrDefault(canonical) + 1;
                }
            }

            var changed = false;
            var entries = new List<(string Key, JsonElement Value)>();

            foreach (var prop in root.EnumerateObject())
            {
                var targetName = prop.Name;
                if (aliasMap.TryGetValue(prop.Name, out var canonical) &&
                    aliasTargetCounts.GetValueOrDefault(canonical) == 1)
                {
                    targetName = canonical;
                    changed = true;
                }

                if (contract.Properties.TryGetValue(targetName, out var schemaProp) && !schemaProp.Required)
                {
                    // 1) 可选枚举字段的空字符串占位（严格 Schema 模型常见输出）：若 "" 不是合法枚举值则视为省略。
                    if (schemaProp.HasEnum &&
                        prop.Value.ValueKind == JsonValueKind.String &&
                        string.IsNullOrWhiteSpace(prop.Value.GetString()) &&
                        !schemaProp.EnumValues!.Contains(string.Empty, StringComparer.Ordinal))
                    {
                        changed = true;
                        continue;
                    }

                    // 2) 可选纯数组字段且 Schema 声明 minItems >= 1 时的空数组占位：视为省略。
                    if (schemaProp.MinItems is >= 1 &&
                        schemaProp.Types.Contains("array") &&
                        !schemaProp.Types.Contains("string") &&
                        prop.Value.ValueKind == JsonValueKind.Array &&
                        prop.Value.GetArrayLength() == 0)
                    {
                        changed = true;
                        continue;
                    }
                }

                entries.Add((targetName, prop.Value));
            }

            if (!changed) return call;

            var rewritten = new JsonObject();
            foreach (var (key, val) in entries)
                rewritten[key] = JsonNode.Parse(val.GetRawText());
            return call with { ArgumentsJson = rewritten.ToJsonString() };
        }
    }

    /// <summary>
    /// 失败结果自愈诊断增强：成功、取消、挂起、安全/权限/审批/超时/纯执行类错误 0 干预；
    /// 仅在参数或契约校验失败时按 Schema 补充 1 行高信噪比 <c>[参数提示]</c>。
    /// </summary>
    public static PureToolResult EnrichErrorResult(PureToolCall call, PureToolResult result, CapabilityDescriptor? descriptor)
    {
        if (result is null || result.Success || result.Cancelled || result.Suspension is not null)
            return result!;
        if (call is null || descriptor is null || string.IsNullOrWhiteSpace(result.Content))
            return result;

        var content = result.Content;
        if (content.Contains("[参数提示]", StringComparison.Ordinal) ||
            content.Contains("[Shell 提示]", StringComparison.Ordinal) ||
            ShouldSkipErrorEnrichment(content))
            return result;

        var contract = ParseContract(descriptor.Definition.ParametersJsonSchema);
        if (!contract.IsValidJson || !contract.IsObjectRoot || contract.Properties.Count == 0)
            return result;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
        }
        catch (JsonException)
        {
            return result;
        }

        using (doc)
        {
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return result;

            var hints = new List<string>(4);
            var hasSpecificSchemaFinding = false;

            // A) 未知顶层参数 -> 优先定位一层嵌套归属（如 tasks[].prompt / policy.allowedModels），其次模糊匹配顶层字段。
            var unknownProps = new List<string>();
            foreach (var prop in args.EnumerateObject())
            {
                if (contract.Properties.ContainsKey(prop.Name)) continue;
                unknownProps.Add(prop.Name);
            }

            if (unknownProps.Count > 0 && LooksLikeArgumentOrSchemaFailure(content, unknownProps))
            {
                foreach (var unknown in unknownProps.Take(2))
                {
                    var suggestion = SuggestForUnknownParameter(unknown, contract, content);
                    if (!string.IsNullOrWhiteSpace(suggestion))
                    {
                        hints.Add(suggestion);
                        hasSpecificSchemaFinding = true;
                    }
                }
                if (!hasSpecificSchemaFinding &&
                    (contract.AdditionalPropertiesFalse ||
                     content.Contains("未知参数", StringComparison.Ordinal) ||
                     content.Contains("不允许的参数", StringComparison.Ordinal) ||
                     content.Contains("unknown", StringComparison.OrdinalIgnoreCase)))
                {
                    var keys = contract.Properties.Keys.Take(12).ToArray();
                    var suffix = contract.Properties.Count > 12 ? " 等" : string.Empty;
                    hints.Add($"允许参数：{string.Join(", ", keys)}{suffix}");
                    hasSpecificSchemaFinding = true;
                }
            }

            // B) 非法枚举取值 -> 直接列出合法枚举集合。
            foreach (var prop in args.EnumerateObject())
            {
                if (!contract.Properties.TryGetValue(prop.Name, out var schemaProp) || !schemaProp.HasEnum) continue;
                if (prop.Value.ValueKind == JsonValueKind.String &&
                    prop.Value.GetString() is { Length: > 0 } rawVal &&
                    !schemaProp.EnumValues!.Contains(rawVal, StringComparer.Ordinal))
                {
                    var allMentioned = schemaProp.EnumValues!.All(v => content.Contains(v, StringComparison.Ordinal));
                    if (!allMentioned)
                    {
                        var enumPreview = FormatEnumPreview(schemaProp.EnumValues!, 12);
                        hints.Add($"'{prop.Name}' 可选值：{enumPreview}");
                        hasSpecificSchemaFinding = true;
                    }
                }
            }

            // C) 缺失顶层 required 字段。
            var missingRequired = new List<string>();
            foreach (var req in contract.Required)
            {
                if (!args.TryGetProperty(req, out var elem) ||
                    elem.ValueKind == JsonValueKind.Null ||
                    (elem.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(elem.GetString())))
                {
                    if (!content.Contains($"'{req}'", StringComparison.Ordinal) &&
                        !content.Contains($"\"{req}\"", StringComparison.Ordinal))
                        missingRequired.Add(req);
                }
            }
            if (missingRequired.Count > 0)
            {
                hints.Add($"缺少必填参数：{string.Join(", ", missingRequired)}");
                hasSpecificSchemaFinding = true;
            }

            // D) 类型不匹配或数值范围越界。
            foreach (var prop in args.EnumerateObject())
            {
                if (hints.Count >= 3) break;
                if (!contract.Properties.TryGetValue(prop.Name, out var schemaProp)) continue;
                if (prop.Value.ValueKind == JsonValueKind.Null) continue;

                if (schemaProp.Types.Count > 0 && !MatchesAnyJsonType(prop.Value, schemaProp.Types))
                {
                    hints.Add($"'{prop.Name}' 期望类型 {string.Join("/", schemaProp.Types)}");
                    hasSpecificSchemaFinding = true;
                }
                else if (prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetDouble(out var num))
                {
                    if ((schemaProp.Minimum is { } min && num < min) ||
                        (schemaProp.Maximum is { } max && num > max))
                    {
                        var range = (schemaProp.Minimum, schemaProp.Maximum) switch
                        {
                            ({ } lo, { } hi) => $"{FormatNumber(lo)}–{FormatNumber(hi)}",
                            ({ } lo, null) => $">= {FormatNumber(lo)}",
                            (null, { } hi) => $"<= {FormatNumber(hi)}",
                            _ => string.Empty
                        };
                        var defPart = schemaProp.DefaultJson is { Length: > 0 } def ? $"，默认 {def}" : string.Empty;
                        if (!string.IsNullOrEmpty(range) && !content.Contains(range, StringComparison.Ordinal))
                        {
                            hints.Add($"'{prop.Name}' 须满足 {range}{defPart}");
                            hasSpecificSchemaFinding = true;
                        }
                    }
                }
            }

            // E) 多动作工具在缺参/误参时补充当前 action 关联的参数摘要。
            if (!hasSpecificSchemaFinding &&
                LooksLikeMissingOrInvalidArgMessage(content) &&
                contract.Properties.TryGetValue("action", out var actionProp) &&
                actionProp.HasEnum &&
                args.TryGetProperty("action", out var actionElem) &&
                actionElem.ValueKind == JsonValueKind.String &&
                actionElem.GetString()?.Trim() is { Length: > 0 } actionVal &&
                actionProp.EnumValues!.Contains(actionVal, StringComparer.OrdinalIgnoreCase))
            {
                var scoped = contract.Properties.Values
                    .Where(p => p.Name != "action" && p.ActionScopes is { Count: > 0 } scopes && scopes.Contains(actionVal))
                    .Select(p => p.Name)
                    .ToArray();
                if (scoped.Length > 0)
                {
                    hints.Add($"{descriptor.Name}(action=\"{actionVal}\") 相关参数：{string.Join(", ", scoped.Take(10))}");
                }
            }

            if (hints.Count == 0)
                return result;

            var combined = string.Join("；", hints.Distinct(StringComparer.Ordinal).Take(3));
            if (combined.Length > MaxHintChars)
                combined = combined[..(MaxHintChars - 1)] + "…";

            return result with { Content = content.TrimEnd() + "\n[参数提示] " + combined };
        }
    }

    private static readonly ConcurrentBag<string> HostSkipErrorMarkers = new();

    /// <summary>允许宿主注册业务领域错误标记，避免在零依赖微内核内硬编码上层产品报错文案。</summary>
    public static void RegisterSkipErrorMarkers(params string[] markers)
    {
        if (markers is null) return;
        foreach (var marker in markers)
        {
            if (!string.IsNullOrWhiteSpace(marker))
                HostSkipErrorMarkers.Add(marker);
        }
    }

    private static bool ShouldSkipErrorEnrichment(string content)
    {
        if (content.Contains("<tool_use_error>", StringComparison.Ordinal)) return true;
        foreach (var marker in (ReadOnlySpan<string>)[
            "安全策略", "访问被拒绝", "Plan 模式", "规划模式拦截", "用户拒绝", "审批", "未获", "无权", "权限不足", "写入隔离",
            "超时", "已取消", "已中止", "timed out", "ExitCode:", "进程启动失败", "文件不存在", "路径不存在", "目录不存在",
            "目标不在团队内", "成员已结束", "没有有效的通讯连接", "消息过于频繁", "预算"])
        {
            if (content.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        foreach (var hostMarker in HostSkipErrorMarkers)
        {
            if (content.Contains(hostMarker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool LooksLikeArgumentOrSchemaFailure(string content, List<string> unknownProps)
    {
        if (LooksLikeMissingOrInvalidArgMessage(content)) return true;
        foreach (var unknown in unknownProps)
        {
            if (content.Contains(unknown, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool LooksLikeMissingOrInvalidArgMessage(string content)
    {
        foreach (var marker in (ReadOnlySpan<string>)[
            "未知参数", "不允许的参数", "缺少", "必要参数", "必需参数", "无效", "必须是", "必须为", "不能同时", "不支持",
            "重复的参数", "参数", "required", "missing", "invalid", "unknown", "unexpected", "schema", "action"])
        {
            if (content.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? SuggestForUnknownParameter(string unknown, ToolSchemaContract contract, string errorContent)
    {
        var normUnknown = NormalizeKey(unknown);
        if (normUnknown.Length == 0) return null;

        // 1) 一层嵌套字段精确命中（例如顶层误传 prompt / allowedModels / old_string -> 指出 tasks[].prompt / policy.allowedModels / edits[].old_string）。
        var nestedExact = contract.NestedProperties
            .Where(n => string.Equals(n.NormalizedLeaf, normUnknown, StringComparison.Ordinal))
            .Select(n => n.Path)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        if (nestedExact.Length > 0)
        {
            if (nestedExact.All(p => errorContent.Contains(p, StringComparison.Ordinal)))
                return null;
            return $"参数 '{unknown}' 不是顶层字段，应放在 {string.Join(" 或 ", nestedExact)} 中";
        }

        // 2) 顶层字段模糊匹配（词元交集 + 编辑距离）。
        var unknownTokens = SplitIdentifierTokens(unknown);
        string? bestName = null;
        double bestScore = 0;

        foreach (var prop in contract.Properties.Values)
        {
            var score = SimilarityScore(unknown, normUnknown, unknownTokens, prop.Name);
            if (score > bestScore)
            {
                bestScore = score;
                bestName = prop.Name;
            }
        }

        if (bestName is not null && bestScore >= 0.45)
        {
            // 若原报错已经明确给出同一目标字段提示（如 grep_search 对 case_sensitive 的专用迁移文案），不重复啰嗦。
            if (errorContent.Contains(bestName, StringComparison.Ordinal))
                return null;
            var desc = contract.Properties[bestName].Description;
            var brief = BriefClause(desc, 42);
            return string.IsNullOrEmpty(brief)
                ? $"未知参数 '{unknown}'，相近参数为 '{bestName}'"
                : $"未知参数 '{unknown}'，相近参数为 '{bestName}'（{brief}）";
        }

        // 3) 一层嵌套字段模糊匹配兜底。
        string? bestNested = null;
        double bestNestedScore = 0;
        foreach (var nested in contract.NestedProperties)
        {
            var score = SimilarityScore(unknown, normUnknown, unknownTokens, nested.LeafName);
            if (score > bestNestedScore)
            {
                bestNestedScore = score;
                bestNested = nested.Path;
            }
        }
        if (bestNested is not null && bestNestedScore >= 0.62 && !errorContent.Contains(bestNested, StringComparison.Ordinal))
            return $"未知参数 '{unknown}'，相近嵌套字段为 '{bestNested}'";

        return null;
    }

    internal static string NormalizeKey(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch is '_' or '-' or ' ') continue;
            sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    private static HashSet<string> SplitIdentifierTokens(string name)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(name)) return tokens;
        var sb = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (ch is '_' or '-' or ' ' or '.')
            {
                if (sb.Length > 0) { tokens.Add(sb.ToString()); sb.Clear(); }
                continue;
            }
            if (char.IsUpper(ch) && sb.Length > 0 && !char.IsUpper(name[i - 1]))
            {
                tokens.Add(sb.ToString());
                sb.Clear();
            }
            sb.Append(char.ToLowerInvariant(ch));
        }
        if (sb.Length > 0) tokens.Add(sb.ToString());
        return tokens;
    }

    private static double SimilarityScore(string rawA, string normA, HashSet<string> tokensA, string rawB)
    {
        var normB = NormalizeKey(rawB);
        if (normA == normB) return 1.0;
        if (normA.Length == 0 || normB.Length == 0) return 0;

        // 1) 编辑距离相似度
        var maxLen = Math.Max(normA.Length, normB.Length);
        var dist = LevenshteinDistance(normA, normB);
        var editSim = 1.0 - (double)dist / maxLen;

        // 2) 标识符词元 Jaccard + 前缀包含
        var tokensB = SplitIdentifierTokens(rawB);
        var intersection = 0;
        foreach (var t in tokensA)
        {
            if (tokensB.Contains(t)) intersection++;
        }
        var union = tokensA.Count + tokensB.Count - intersection;
        var tokenSim = union > 0 ? (double)intersection / union : 0;

        // 3) 子串包含加权（如 appending vs append）
        double containSim = 0;
        if (normA.Length >= 4 && normB.Length >= 4 &&
            (normA.Contains(normB, StringComparison.Ordinal) || normB.Contains(normA, StringComparison.Ordinal)))
        {
            containSim = (double)Math.Min(normA.Length, normB.Length) / maxLen;
        }

        return Math.Max(editSim, Math.Max(tokenSim * 0.95, containSim * 0.92));
    }

    private static int LevenshteinDistance(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;
        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (var j = 0; j <= m; j++) prev[j] = j;
        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    private static string BriefClause(string? text, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var trimmed = text.Trim();
        var stop = trimmed.IndexOfAny(['；', '。', '\n', '\r']);
        if (stop > 0 && stop < maxLen) trimmed = trimmed[..stop];
        return trimmed.Length <= maxLen ? trimmed : trimmed[..(maxLen - 1)] + "…";
    }

    private static string FormatEnumPreview(IReadOnlyList<string> values, int maxCount) =>
        values.Count <= maxCount
            ? string.Join(" | ", values)
            : string.Join(" | ", values.Take(maxCount)) + $" 等共 {values.Count} 项";

    private static string FormatNumber(double n) =>
        Math.Abs(n - Math.Truncate(n)) < 1e-9
            ? ((long)Math.Truncate(n)).ToString(CultureInfo.InvariantCulture)
            : n.ToString(CultureInfo.InvariantCulture);

    private static bool MatchesAnyJsonType(JsonElement value, IReadOnlyList<string> types)
    {
        foreach (var t in types)
        {
            var matched = t switch
            {
                "string" => value.ValueKind == JsonValueKind.String,
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "integer" => value.ValueKind == JsonValueKind.Number && IsIntegerNumber(value),
                "number" => value.ValueKind == JsonValueKind.Number,
                "array" => value.ValueKind == JsonValueKind.Array,
                "object" => value.ValueKind == JsonValueKind.Object,
                "null" => value.ValueKind == JsonValueKind.Null,
                _ => true,
            };
            if (matched) return true;
        }
        return false;
    }

    private static bool IsIntegerNumber(JsonElement value) =>
        value.TryGetInt64(out _) ||
        (value.TryGetDouble(out var d) && double.IsFinite(d) && Math.Abs(d - Math.Truncate(d)) < 1e-9);

    private static ToolSchemaContract BuildContract(string schemaJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(schemaJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ToolSchemaContract.EmptyInvalid;

            var rootTypes = ReadTypes(root);
            var isObjectRoot = rootTypes.Count == 0 || rootTypes.Contains("object");
            var additionalFalse = root.TryGetProperty("additionalProperties", out var addProp) &&
                                  addProp.ValueKind == JsonValueKind.False;

            var requiredList = new List<string>();
            var requiredSet = new HashSet<string>(StringComparer.Ordinal);
            if (root.TryGetProperty("required", out var reqElem) && reqElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in reqElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name && requiredSet.Add(name))
                        requiredList.Add(name);
                }
            }

            // 预取顶层 action 枚举集合，用于解析各属性 description 里的 [action1/action2] 作用域标签。
            HashSet<string>? knownActions = null;
            if (root.TryGetProperty("properties", out var propsElem) && propsElem.ValueKind == JsonValueKind.Object)
            {
                if (propsElem.TryGetProperty("action", out var actionElem) && actionElem.ValueKind == JsonValueKind.Object)
                {
                    var actionEnums = ReadEnumValues(actionElem);
                    if (actionEnums is { Count: > 0 })
                        knownActions = new HashSet<string>(actionEnums, StringComparer.OrdinalIgnoreCase);
                }
            }

            var props = new Dictionary<string, ToolSchemaProperty>(StringComparer.Ordinal);
            var normalizedLookup = new Dictionary<string, string?>(StringComparer.Ordinal);
            var nested = new List<ToolSchemaNestedProperty>();

            if (root.TryGetProperty("properties", out var topProps) && topProps.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in topProps.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    var desc = ReadString(prop.Value, "description");
                    var types = ReadTypes(prop.Value);
                    var enumValues = ReadEnumValues(prop.Value);
                    int? minItems = prop.Value.TryGetProperty("minItems", out var mi) && mi.ValueKind == JsonValueKind.Number && mi.TryGetInt32(out var miVal)
                        ? miVal : null;
                    double? minimum = prop.Value.TryGetProperty("minimum", out var mn) && mn.ValueKind == JsonValueKind.Number && mn.TryGetDouble(out var mnVal)
                        ? mnVal : null;
                    double? maximum = prop.Value.TryGetProperty("maximum", out var mx) && mx.ValueKind == JsonValueKind.Number && mx.TryGetDouble(out var mxVal)
                        ? mxVal : null;
                    string? defaultJson = prop.Value.TryGetProperty("default", out var defElem) && defElem.ValueKind != JsonValueKind.Undefined
                        ? defElem.GetRawText() : null;
                    var actionScopes = knownActions is not null ? ExtractActionScopes(desc, knownActions) : null;

                    props[prop.Name] = new ToolSchemaProperty(
                        prop.Name,
                        desc,
                        types,
                        enumValues,
                        minItems,
                        minimum,
                        maximum,
                        defaultJson,
                        requiredSet.Contains(prop.Name),
                        actionScopes);

                    var norm = NormalizeKey(prop.Name);
                    if (norm.Length > 0)
                    {
                        if (!normalizedLookup.TryAdd(norm, prop.Name))
                            normalizedLookup[norm] = null; // 同规范名冲突时置 null，禁止盲目别名改写。
                    }

                    // 收集一层嵌套属性（object.properties 或 array.items.properties）。
                    CollectOneLevelNested(prop.Name, prop.Value, nested);
                }
            }

            return new ToolSchemaContract(
                IsValidJson: true,
                IsObjectRoot: isObjectRoot,
                AdditionalPropertiesFalse: additionalFalse,
                Required: requiredList,
                Properties: props,
                NormalizedLookup: normalizedLookup,
                NestedProperties: nested);
        }
        catch (JsonException)
        {
            return ToolSchemaContract.EmptyInvalid;
        }
    }

    private static void CollectOneLevelNested(string parentName, JsonElement propObj, List<ToolSchemaNestedProperty> nested)
    {
        if (propObj.TryGetProperty("properties", out var objProps) && objProps.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in objProps.EnumerateObject())
            {
                if (child.Value.ValueKind != JsonValueKind.Object) continue;
                nested.Add(new ToolSchemaNestedProperty(
                    $"{parentName}.{child.Name}",
                    child.Name,
                    NormalizeKey(child.Name),
                    ReadString(child.Value, "description")));
            }
        }
        if (propObj.TryGetProperty("items", out var itemsElem) && itemsElem.ValueKind == JsonValueKind.Object &&
            itemsElem.TryGetProperty("properties", out var itemProps) && itemProps.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in itemProps.EnumerateObject())
            {
                if (child.Value.ValueKind != JsonValueKind.Object) continue;
                nested.Add(new ToolSchemaNestedProperty(
                    $"{parentName}[].{child.Name}",
                    child.Name,
                    NormalizeKey(child.Name),
                    ReadString(child.Value, "description")));
            }
        }
    }

    private static IReadOnlySet<string>? ExtractActionScopes(string? description, HashSet<string> knownActions)
    {
        if (string.IsNullOrWhiteSpace(description)) return null;
        HashSet<string>? scopes = null;
        foreach (Match m in ScopeTagRegex.Matches(description))
        {
            var inner = m.Groups[1].Value;
            var parts = inner.Split(['/', ',', '、', '|', ' ', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                if (knownActions.Contains(part))
                    (scopes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(part);
            }
        }
        return scopes;
    }

    internal static IReadOnlyList<string> ReadTypes(JsonElement obj)
    {
        if (!obj.TryGetProperty("type", out var typeElem)) return [];
        if (typeElem.ValueKind == JsonValueKind.String && typeElem.GetString() is { Length: > 0 } single)
            return [single];
        if (typeElem.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in typeElem.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                    list.Add(s);
            }
            return list;
        }
        return [];
    }

    internal static IReadOnlyList<string>? ReadEnumValues(JsonElement obj)
    {
        if (!obj.TryGetProperty("enum", out var enumElem) || enumElem.ValueKind != JsonValueKind.Array)
            return null;
        var list = new List<string>();
        foreach (var item in enumElem.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } s)
                list.Add(s);
        }
        return list;
    }

    internal static string? ReadString(JsonElement obj, string propName) =>
        obj.TryGetProperty(propName, out var elem) && elem.ValueKind == JsonValueKind.String
            ? elem.GetString()
            : null;
}

/// <summary>结构化工具契约 Lint 问题记录。</summary>
public sealed record ToolContractLintIssue(string ToolName, string RuleId, string Message);

/// <summary>结构化工具契约 Lint 校验选项。</summary>
public sealed record ToolContractLintOptions(
    int MaxToolDescriptionChars = 140,
    bool RequirePropertyDescriptions = true,
    bool RequireMultiActionScopeHints = true,
    bool CheckGuideEvaluation = true,
    int MaxGuideChars = PromptSectionBudget.DefaultGuideCeilingChars);

/// <summary>
/// 结构化工具契约守卫（供单元测试、CI 与插件自检共享）：
/// 在代码合入或插件挂载前自动拦截裸字段（无 description）、无效 required/enum/default、
/// 过长顶层描述、多动作工具缺作用域说明及损坏的 OnDemand 手册。
/// </summary>
public static class ToolContractValidator
{
    private const int MaxSchemaDepth = 4;

    public static IReadOnlyList<ToolContractLintIssue> Validate(
        CapabilityDescriptor descriptor,
        ToolContractLintOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        options ??= new ToolContractLintOptions();
        var issues = new List<ToolContractLintIssue>();
        ValidateDefinitionInto(descriptor.Definition, options, issues);

        if (options.CheckGuideEvaluation && descriptor.Prompt?.BuildGuide is { } buildGuide)
        {
            try
            {
                var text = buildGuide(new PromptGuideContext(descriptor.Name));
                if (string.IsNullOrWhiteSpace(text))
                {
                    issues.Add(new(descriptor.Name, "GUIDE_EMPTY",
                        $"工具 '{descriptor.Name}' 声明了 BuildGuide（guide:{descriptor.Prompt.GuideKey}），但求值结果为空。"));
                }
                else if (text.Length > options.MaxGuideChars)
                {
                    issues.Add(new(descriptor.Name, "GUIDE_TOO_LONG",
                        $"工具 '{descriptor.Name}' 的 OnDemand 手册长度 {text.Length} 超过上限 {options.MaxGuideChars} 字符。"));
                }
            }
            catch (Exception ex)
            {
                issues.Add(new(descriptor.Name, "GUIDE_THROW",
                    $"工具 '{descriptor.Name}' 的 BuildGuide 求值抛异常：{ex.GetType().Name}: {ex.Message}"));
            }
        }

        return issues;
    }

    public static IReadOnlyList<ToolContractLintIssue> ValidateDefinition(
        PureToolDefinition definition,
        ToolContractLintOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        options ??= new ToolContractLintOptions();
        var issues = new List<ToolContractLintIssue>();
        ValidateDefinitionInto(definition, options, issues);
        return issues;
    }

    private static void ValidateDefinitionInto(
        PureToolDefinition definition,
        ToolContractLintOptions options,
        List<ToolContractLintIssue> issues)
    {
        var toolName = string.IsNullOrWhiteSpace(definition.Name) ? "<unnamed>" : definition.Name;
        if (string.IsNullOrWhiteSpace(definition.Name))
            issues.Add(new(toolName, "TOOL_NAME_EMPTY", "工具名不能为空。"));

        if (string.IsNullOrWhiteSpace(definition.Description))
            issues.Add(new(toolName, "TOOL_DESC_EMPTY", $"工具 '{toolName}' 缺少顶层 description。"));
        else if (definition.Description.Length > options.MaxToolDescriptionChars)
            issues.Add(new(toolName, "TOOL_DESC_TOO_LONG",
                $"工具 '{toolName}' 顶层 description 长度 {definition.Description.Length} 超过上限 {options.MaxToolDescriptionChars} 字符。"));

        if (string.IsNullOrWhiteSpace(definition.ParametersJsonSchema))
        {
            issues.Add(new(toolName, "SCHEMA_EMPTY", $"工具 '{toolName}' 缺少 ParametersJsonSchema。"));
            return;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(definition.ParametersJsonSchema);
        }
        catch (JsonException ex)
        {
            issues.Add(new(toolName, "SCHEMA_INVALID_JSON", $"工具 '{toolName}' 的 ParametersJsonSchema 不是合法 JSON：{ex.Message}"));
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                issues.Add(new(toolName, "SCHEMA_NOT_OBJECT", $"工具 '{toolName}' 的顶层 Schema 必须是 JSON 对象。"));
                return;
            }

            var rootTypes = ToolContractRuntime.ReadTypes(root);
            if (!rootTypes.Contains("object"))
            {
                issues.Add(new(toolName, "SCHEMA_ROOT_TYPE", $"工具 '{toolName}' 顶层 Schema 必须声明 \"type\": \"object\"。"));
            }

            ValidateObjectSchema(toolName, root, pathPrefix: "", depth: 0, options, issues);

            // 多动作复合工具作用域检查：若顶层 action 含 >=3 个枚举且属性 >=5 个，至少应有非 action 字段在 description 中说明适用动作。
            if (options.RequireMultiActionScopeHints &&
                root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object &&
                props.TryGetProperty("action", out var actionProp) && actionProp.ValueKind == JsonValueKind.Object)
            {
                var actionEnums = ToolContractRuntime.ReadEnumValues(actionProp);
                var propCount = 0;
                var anyScoped = false;
                if (actionEnums is { Count: >= 3 })
                {
                    foreach (var p in props.EnumerateObject())
                    {
                        propCount++;
                        if (p.Name == "action") continue;
                        var desc = ToolContractRuntime.ReadString(p.Value, "description");
                        if (string.IsNullOrWhiteSpace(desc)) continue;
                        if (actionEnums.Any(a => desc.Contains(a, StringComparison.OrdinalIgnoreCase)))
                            anyScoped = true;
                    }
                    if (propCount >= 5 && !anyScoped)
                    {
                        issues.Add(new(toolName, "MULTI_ACTION_UNSCOPED",
                            $"多动作工具 '{toolName}' 含有 {actionEnums.Count} 个 action 与 {propCount} 个参数，但未在参数 description 中说明各参数适用哪些 action。"));
                    }
                }
            }
        }
    }

    private static void ValidateObjectSchema(
        string toolName,
        JsonElement obj,
        string pathPrefix,
        int depth,
        ToolContractLintOptions options,
        List<ToolContractLintIssue> issues)
    {
        if (depth > MaxSchemaDepth) return;

        var propNames = new HashSet<string>(StringComparer.Ordinal);
        if (obj.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in props.EnumerateObject())
            {
                propNames.Add(prop.Name);
                var propPath = string.IsNullOrEmpty(pathPrefix) ? prop.Name : $"{pathPrefix}.{prop.Name}";
                if (prop.Value.ValueKind != JsonValueKind.Object)
                {
                    issues.Add(new(toolName, "PROP_NOT_OBJECT", $"属性 '{propPath}' 的 Schema 定义必须是对象。"));
                    continue;
                }

                if (options.RequirePropertyDescriptions)
                {
                    var desc = ToolContractRuntime.ReadString(prop.Value, "description");
                    if (string.IsNullOrWhiteSpace(desc))
                        issues.Add(new(toolName, "BARE_PROPERTY", $"属性 '{propPath}' 缺少 description（严禁裸字段）。"));
                }

                ValidatePropertyConstraints(toolName, propPath, prop.Value, issues);

                // 递归校验嵌套 object.properties 与 array.items.properties
                if (prop.Value.TryGetProperty("properties", out _))
                    ValidateObjectSchema(toolName, prop.Value, propPath, depth + 1, options, issues);

                if (prop.Value.TryGetProperty("items", out var itemsElem) && itemsElem.ValueKind == JsonValueKind.Object &&
                    itemsElem.TryGetProperty("properties", out _))
                    ValidateObjectSchema(toolName, itemsElem, propPath + "[]", depth + 1, options, issues);
            }
        }

        if (obj.TryGetProperty("required", out var reqElem))
        {
            if (reqElem.ValueKind != JsonValueKind.Array)
            {
                issues.Add(new(toolName, "REQUIRED_NOT_ARRAY", $"'{(string.IsNullOrEmpty(pathPrefix) ? "<root>" : pathPrefix)}' 的 required 必须是数组。"));
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in reqElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { Length: > 0 } reqName)
                    {
                        issues.Add(new(toolName, "REQUIRED_INVALID_ENTRY", $"'{(string.IsNullOrEmpty(pathPrefix) ? "<root>" : pathPrefix)}' 的 required 包含非字符串或空项。"));
                        continue;
                    }
                    if (!seen.Add(reqName))
                        issues.Add(new(toolName, "REQUIRED_DUPLICATE", $"required 中存在重复项 '{reqName}'。"));
                    if (propNames.Count > 0 && !propNames.Contains(reqName))
                        issues.Add(new(toolName, "REQUIRED_UNKNOWN_PROP", $"required 引用了未在 properties 中声明的字段 '{reqName}'。"));
                }
            }
        }
    }

    private static void ValidatePropertyConstraints(
        string toolName,
        string propPath,
        JsonElement propObj,
        List<ToolContractLintIssue> issues)
    {
        var types = ToolContractRuntime.ReadTypes(propObj);

        if (propObj.TryGetProperty("enum", out var enumElem))
        {
            if (enumElem.ValueKind != JsonValueKind.Array || enumElem.GetArrayLength() == 0)
            {
                issues.Add(new(toolName, "ENUM_EMPTY", $"属性 '{propPath}' 的 enum 必须是非空数组。"));
            }
            else
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in enumElem.EnumerateArray())
                {
                    var raw = item.GetRawText();
                    if (!seen.Add(raw))
                        issues.Add(new(toolName, "ENUM_DUPLICATE", $"属性 '{propPath}' 的 enum 包含重复项 {raw}。"));
                }
            }
        }

        if (propObj.TryGetProperty("minimum", out var minElem) && minElem.ValueKind == JsonValueKind.Number && minElem.TryGetDouble(out var minVal) &&
            propObj.TryGetProperty("maximum", out var maxElem) && maxElem.ValueKind == JsonValueKind.Number && maxElem.TryGetDouble(out var maxVal) &&
            minVal > maxVal)
        {
            issues.Add(new(toolName, "RANGE_INVERTED", $"属性 '{propPath}' 的 minimum ({minVal}) 大于 maximum ({maxVal})。"));
        }

        if (propObj.TryGetProperty("default", out var defElem) && defElem.ValueKind != JsonValueKind.Undefined && defElem.ValueKind != JsonValueKind.Null)
        {
            if (types.Count > 0)
            {
                var typeOk = types.Any(t => t switch
                {
                    "string" => defElem.ValueKind == JsonValueKind.String,
                    "boolean" => defElem.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "integer" => defElem.ValueKind == JsonValueKind.Number && defElem.TryGetInt64(out _),
                    "number" => defElem.ValueKind == JsonValueKind.Number,
                    "array" => defElem.ValueKind == JsonValueKind.Array,
                    "object" => defElem.ValueKind == JsonValueKind.Object,
                    _ => true
                });
                if (!typeOk)
                    issues.Add(new(toolName, "DEFAULT_TYPE_MISMATCH", $"属性 '{propPath}' 的 default ({defElem.GetRawText()}) 与声明类型 {string.Join("/", types)} 不匹配。"));
            }
            var enums = ToolContractRuntime.ReadEnumValues(propObj);
            if (enums is { Count: > 0 } && defElem.ValueKind == JsonValueKind.String &&
                defElem.GetString() is { } defStr && !enums.Contains(defStr, StringComparer.Ordinal))
            {
                issues.Add(new(toolName, "DEFAULT_NOT_IN_ENUM", $"属性 '{propPath}' 的 default '{defStr}' 不在 enum 允许列表中。"));
            }
        }
    }
}
