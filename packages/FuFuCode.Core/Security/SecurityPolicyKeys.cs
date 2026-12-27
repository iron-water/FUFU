using Fumo.Kernel;
using Fumo.Security;
using System.Globalization;
using System.Numerics;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core.Security;

/// <summary>
/// App、FUI 与 CLI 共享的 <see cref="SecuritySettings"/> 键值解析与修改器（单一事实源）。
/// 所有变更都写入同一个 <c>&lt;dataRoot&gt;/security.json</c>。
/// </summary>
public static class SecurityPolicyKeys
{
    public const string WriteIsolation = "fumo.write-isolation";
    public const string DisableIsolationInFull = "fumo.disable-isolation-in-full";
    public const string WritableRoots = "fumo.writable-roots";
    public const string ModelGrants = "fumo.model-grants";
    public const string DispatchEnabled = "fumo.dispatch.enabled";
    public const string DispatchWorkspaces = "fumo.dispatch.workspaces";
    public const string DispatchEffects = "fumo.dispatch.effects";
    public const string DispatchMaxConcurrency = "fumo.dispatch.max-concurrency";
    public const string DispatchMaxDepth = "fumo.dispatch.max-depth";
    public const string DispatchMaxBatchSize = "fumo.dispatch.max-batch-size";
    public const string DispatchAllowAttach = "fumo.dispatch.allow-attach";
    public const string DispatchAllowFork = "fumo.dispatch.allow-fork";
    public const string DispatchAllowModelOverride = "fumo.dispatch.allow-model-override";
    public const string DispatchDefaultModel = "fumo.dispatch.default-model";
    public const string DispatchDefaultEffort = "fumo.dispatch.default-effort";
    public const string DispatchAllowedModels = "fumo.dispatch.allowed-models";
    public const string DispatchAllowSkills = "fumo.dispatch.allow-skills";
    public const string DispatchAllowMcp = "fumo.dispatch.allow-mcp";
    public const string DispatchAllowScripts = "fumo.dispatch.allow-scripts";
    public const string DispatchAllowExtensions = "fumo.dispatch.allow-extensions";
    public const string DispatchMaxTurns = "fumo.dispatch.max-turns";

    public const string SecurityEnabled = "security.enabled";
    public const string SecurityHighRiskCommand = "security.high-risk-command";
    public const string SecurityInjectionProtection = "security.injection-protection";
    public const string SecuritySensitiveData = "security.sensitive-data";
    public const string SecurityAudit = "security.audit";
    public const string SecurityRemoteHttp = "security.remote-http";
    public const string SecurityLocalHttp = "security.local-http";
    public const string SecurityFileRules = "security.rules.files";
    public const string SecurityCommandRules = "security.rules.commands";
    public const string SecurityNetworkRules = "security.rules.network";
    public const string SecurityBlockedPrograms = "security.rules.blocked-programs";
    public const string SecuritySecretRules = "security.rules.secrets";
    public const string SecurityReviewInstructions = "security.rules.prompts";

    public static readonly IReadOnlyList<string> AllKeys =
    [
        WriteIsolation, DisableIsolationInFull, WritableRoots, ModelGrants,
        DispatchEnabled, DispatchWorkspaces, DispatchEffects, DispatchMaxConcurrency, DispatchMaxDepth,
        DispatchMaxBatchSize, DispatchAllowFork, DispatchAllowAttach,
        DispatchAllowModelOverride,
        DispatchDefaultModel, DispatchDefaultEffort, DispatchAllowedModels,
        DispatchAllowSkills, DispatchAllowMcp, DispatchAllowScripts, DispatchAllowExtensions,
        DispatchMaxTurns,
        SecurityEnabled, SecurityHighRiskCommand, SecurityInjectionProtection,
        SecuritySensitiveData, SecurityAudit, SecurityRemoteHttp, SecurityLocalHttp,
        SecurityFileRules, SecurityCommandRules, SecurityNetworkRules,
        SecurityBlockedPrograms, SecuritySecretRules, SecurityReviewInstructions
    ];

    /// <summary>仅重置安全防护规则与总开关，保留 ModelGrants、ProjectModelGrants、Dispatch、WriteIsolation、WritableRoots 与成员配置。</summary>
    public static SecuritySettings ResetSecurityRulesOnly(SecuritySettings before)
    {
        var defaults = new SecuritySettings();
        return before with
        {
            Enabled = defaults.Enabled,
            BehaviorReviewEnabled = defaults.BehaviorReviewEnabled,
            InjectionProtectionEnabled = defaults.InjectionProtectionEnabled,
            SensitiveDataProtectionEnabled = defaults.SensitiveDataProtectionEnabled,
            AuditEnabled = defaults.AuditEnabled,
            RemoteHttpAction = defaults.RemoteHttpAction,
            LocalHttpAction = defaults.LocalHttpAction,
            FileRules = defaults.FileRules,
            CommandRules = defaults.CommandRules,
            NetworkRules = defaults.NetworkRules,
            BlockedPrograms = defaults.BlockedPrograms,
            ReviewInstructions = defaults.ReviewInstructions,
            SecretRules = defaults.SecretRules,
        };
    }

    private static readonly HashSet<string> KeySet = new(AllKeys, StringComparer.OrdinalIgnoreCase);

    public static bool IsKnown(string key) => !string.IsNullOrWhiteSpace(key) &&
        (KeySet.Contains(key.Trim()) || TryParseModelGrantKey(key.Trim(), out _));

    public static bool TryParseModelGrantKey(string key, out ModelGrant flag)
    {
        flag = ModelGrant.None;
        const string prefix = "fumo.model-grant.";
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        var suffix = trimmed[prefix.Length..];
        if (Enum.TryParse<ModelGrant>(suffix, ignoreCase: true, out var parsed) &&
            parsed != ModelGrant.None && parsed != ModelGrant.All && (parsed & ~ModelGrant.All) == 0 &&
            BitOperations.PopCount((uint)parsed) == 1)
        {
            flag = parsed;
            return true;
        }
        return false;
    }

    public static string CanonicalKey(string key)
    {
        var trimmed = key.Trim();
        if (TryParseModelGrantKey(trimmed, out var flag))
            return "fumo.model-grant." + flag.ToString().ToLowerInvariant();
        return AllKeys.FirstOrDefault(k => string.Equals(k, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? trimmed.ToLowerInvariant();
    }

    public static object? Read(SecuritySettings s, string key)
    {
        if (TryParseModelGrantKey(key, out var grantFlag))
            return s.ModelGrants.HasFlag(grantFlag);
        return key.Trim().ToLowerInvariant() switch
    {
        WriteIsolation => s.WriteIsolation,
        DisableIsolationInFull => s.DisableIsolationInFullMode,
        WritableRoots => s.WritableRoots,
        ModelGrants => FormatModelGrants(s.ModelGrants),
        DispatchEnabled => s.Dispatch.Enabled,
        DispatchWorkspaces => FormatWorkspaces(s.Dispatch.AllowedWorkspaces),
        DispatchEffects => FormatEffects(s.Dispatch.AllowedEffects),
        DispatchMaxConcurrency => s.Dispatch.MaxConcurrency,
        DispatchMaxDepth => s.Dispatch.MaxDepth,
        DispatchMaxBatchSize => s.Dispatch.MaxBatchSize,
        DispatchAllowAttach => s.Dispatch.AllowAttach,
        DispatchAllowFork => s.Dispatch.AllowFork,
        DispatchAllowModelOverride => s.Dispatch.AllowModelOverride,
        DispatchDefaultModel => s.Dispatch.DefaultModel,
        DispatchDefaultEffort => s.Dispatch.DefaultEffort,
        DispatchAllowedModels => s.Dispatch.AllowedModels,
        DispatchAllowSkills => s.Dispatch.AllowSkills,
        DispatchAllowMcp => s.Dispatch.AllowMcp,
        DispatchAllowScripts => s.Dispatch.AllowScripts,
        DispatchAllowExtensions => s.Dispatch.AllowExtensions,
        DispatchMaxTurns => s.Dispatch.MaxTurnsCeiling,
        SecurityEnabled => s.Enabled,
        SecurityHighRiskCommand => s.BehaviorReviewEnabled,
        SecurityInjectionProtection => s.InjectionProtectionEnabled,
        SecuritySensitiveData => s.SensitiveDataProtectionEnabled,
        SecurityAudit => s.AuditEnabled,
        SecurityRemoteHttp => s.RemoteHttpAction.ToString().ToLowerInvariant(),
        SecurityLocalHttp => s.LocalHttpAction.ToString().ToLowerInvariant(),
        SecurityFileRules => s.FileRules.Select(r => $"{r.Pattern} ({r.Read}/{r.Write})").ToArray(),
        SecurityCommandRules => s.CommandRules.Select(r => $"{r.Action.ToString().ToLowerInvariant()}:{r.Pattern}").ToArray(),
        SecurityNetworkRules => s.NetworkRules.Select(r => $"{r.Action.ToString().ToLowerInvariant()}:{r.Pattern}").ToArray(),
        SecurityBlockedPrograms => s.BlockedPrograms,
        SecuritySecretRules => s.SecretRules.Select(r => $"{(r.Enabled ? "on" : "off")}:{r.Name}").ToArray(),
        SecurityReviewInstructions => s.ReviewInstructions,
        _ => throw new ArgumentException($"未知策略键：{key}")
    };
    }

    /// <summary>OS 写入隔离（fumo.write-isolation）当前仅支持 Windows；Linux 3.0 暂时标记不支持。</summary>
    public static bool IsWriteIsolationSupported => OperatingSystem.IsWindows();

    public static SecuritySettings Apply(SecuritySettings s, string key, string rawValue)
    {
        if (TryParseModelGrantKey(key, out var grantFlag))
        {
            var enabled = ParseBool(rawValue, key);
            var nextGrants = enabled ? (s.ModelGrants | grantFlag) : (s.ModelGrants & ~grantFlag);
            return s with { ModelGrants = nextGrants };
        }
        return key.Trim().ToLowerInvariant() switch
    {
        WriteIsolation => ApplyWriteIsolation(s, rawValue, key),
        DisableIsolationInFull => s with { DisableIsolationInFullMode = ParseBool(rawValue, key) },
        WritableRoots => s with { WritableRoots = ParseWritableRoots(rawValue) },
        ModelGrants => s with { ModelGrants = ParseModelGrants(rawValue) },
        DispatchEnabled => s with { Dispatch = s.Dispatch with { Enabled = ParseBool(rawValue, key) } },
        DispatchWorkspaces => s with { Dispatch = s.Dispatch with { AllowedWorkspaces = ParseWorkspaces(rawValue) } },
        DispatchEffects => s with { Dispatch = s.Dispatch with { AllowedEffects = ParseEffects(rawValue) } },
        DispatchMaxConcurrency => s with { Dispatch = s.Dispatch with { MaxConcurrency = ParseOptionalPositiveInt(rawValue, key) } },
        DispatchMaxDepth => s with { Dispatch = s.Dispatch with { MaxDepth = ParseOptionalNonNegativeInt(rawValue, key) } },
        DispatchMaxBatchSize => s with { Dispatch = s.Dispatch with { MaxBatchSize = ParseOptionalPositiveInt(rawValue, key) } },
        DispatchAllowAttach => s with { Dispatch = s.Dispatch with { AllowAttach = ParseBool(rawValue, key) } },
        DispatchAllowFork => s with { Dispatch = s.Dispatch with { AllowFork = ParseBool(rawValue, key) } },
        DispatchAllowModelOverride => s with { Dispatch = s.Dispatch with { AllowModelOverride = ParseBool(rawValue, key) } },
        DispatchDefaultModel => s with { Dispatch = s.Dispatch with { DefaultModel = ParseOptionalString(rawValue) } },
        DispatchDefaultEffort => s with { Dispatch = s.Dispatch with { DefaultEffort = ParseOptionalEffort(rawValue, key) } },
        DispatchAllowedModels => s with { Dispatch = s.Dispatch with { AllowedModels = ParseAllowedModels(rawValue) } },
        DispatchAllowSkills => s with { Dispatch = s.Dispatch with { AllowSkills = ParseBool(rawValue, key) } },
        DispatchAllowMcp => s with { Dispatch = s.Dispatch with { AllowMcp = ParseBool(rawValue, key) } },
        DispatchAllowScripts => s with { Dispatch = s.Dispatch with { AllowScripts = ParseBool(rawValue, key) } },
        DispatchAllowExtensions => s with { Dispatch = s.Dispatch with { AllowExtensions = ParseBool(rawValue, key) } },
        DispatchMaxTurns => s with { Dispatch = s.Dispatch with { MaxTurnsCeiling = ParseOptionalPositiveInt(rawValue, key) } },
        SecurityEnabled => s with { Enabled = ParseBool(rawValue, key) },
        SecurityHighRiskCommand => s with { BehaviorReviewEnabled = ParseBool(rawValue, key) },
        SecurityInjectionProtection => s with { InjectionProtectionEnabled = ParseBool(rawValue, key) },
        SecuritySensitiveData => s with { SensitiveDataProtectionEnabled = ParseBool(rawValue, key) },
        SecurityAudit => s with { AuditEnabled = ParseBool(rawValue, key) },
        SecurityRemoteHttp => s with { RemoteHttpAction = ParseAction(rawValue, key) },
        SecurityLocalHttp => s with { LocalHttpAction = ParseAction(rawValue, key) },
        SecurityFileRules => s with { FileRules = ApplyFileRulesPatch(s.FileRules, rawValue) },
        SecurityCommandRules => s with { CommandRules = ApplySimpleRulesPatch(s.CommandRules, rawValue) },
        SecurityNetworkRules => s with { NetworkRules = ApplySimpleRulesPatch(s.NetworkRules, rawValue) },
        SecurityBlockedPrograms => s with { BlockedPrograms = ApplyStringListPatch(s.BlockedPrograms, rawValue) },
        SecuritySecretRules => s with { SecretRules = ApplySecretRulesPatch(s.SecretRules, rawValue) },
        SecurityReviewInstructions => s with { ReviewInstructions = ApplyStringListPatch(s.ReviewInstructions, rawValue) },
        _ => throw new ArgumentException($"未知策略键：{key}")
    };
    }

    private static IReadOnlyList<FileSecurityRule> ApplyFileRulesPatch(IReadOnlyList<FileSecurityRule> current, string rawValue)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.Length == 0 || trimmed == "[]" || trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase))
            return [];
        if (trimmed.StartsWith('['))
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<FileSecurityRule>>(trimmed,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
            return parsed ?? [];
        }
        var list = current.ToList();
        foreach (var item in trimmed.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.StartsWith('-'))
            {
                var pat = item[1..].Trim();
                list.RemoveAll(r => string.Equals(r.Pattern, pat, StringComparison.OrdinalIgnoreCase));
                continue;
            }
            var body = item.StartsWith('+') ? item[1..].Trim() : item;
            var (action, pattern) = SplitRuleSpec(body, SecurityAction.Allow);
            list.RemoveAll(r => string.Equals(r.Pattern, pattern, StringComparison.OrdinalIgnoreCase));
            // 置顶插入，使本会话/显式放行规则优先匹配于较宽的已有规则。
            list.Insert(0, new FileSecurityRule(pattern, action, action, action));
        }
        return list;
    }

    private static IReadOnlyList<SecurityRule> ApplySimpleRulesPatch(IReadOnlyList<SecurityRule> current, string rawValue)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.Length == 0 || trimmed == "[]" || trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase))
            return [];
        if (trimmed.StartsWith('['))
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<SecurityRule>>(trimmed,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } });
            return parsed ?? [];
        }
        var list = current.ToList();
        foreach (var item in trimmed.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.StartsWith('-'))
            {
                var pat = item[1..].Trim();
                list.RemoveAll(r => string.Equals(r.Pattern, pat, StringComparison.OrdinalIgnoreCase));
                continue;
            }
            var body = item.StartsWith('+') ? item[1..].Trim() : item;
            var (action, pattern) = SplitRuleSpec(body, SecurityAction.Allow);
            list.RemoveAll(r => string.Equals(r.Pattern, pattern, StringComparison.OrdinalIgnoreCase));
            list.Insert(0, new SecurityRule(pattern, action));
        }
        return list;
    }

    private static IReadOnlyList<string> ApplyStringListPatch(IReadOnlyList<string> current, string rawValue)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.Length == 0 || trimmed == "[]" || trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase))
            return [];
        if (trimmed.StartsWith('['))
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(trimmed);
            return parsed?.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        }
        var list = current.ToList();
        foreach (var item in trimmed.Split([';', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.StartsWith('-'))
            {
                var pat = item[1..].Trim();
                list.RemoveAll(x => string.Equals(x, pat, StringComparison.OrdinalIgnoreCase));
            }
            else if (item.StartsWith('+'))
            {
                var pat = item[1..].Trim();
                if (pat.Length > 0 && !list.Contains(pat, StringComparer.OrdinalIgnoreCase)) list.Add(pat);
            }
            else
            {
                if (!list.Contains(item, StringComparer.OrdinalIgnoreCase)) list.Add(item);
            }
        }
        return list;
    }

    private static IReadOnlyList<SecretDetectionRule> ApplySecretRulesPatch(IReadOnlyList<SecretDetectionRule> current, string rawValue)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.Length == 0 || trimmed == "[]" || trimmed.Equals("clear", StringComparison.OrdinalIgnoreCase))
            return [];
        if (trimmed.StartsWith('['))
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<SecretDetectionRule>>(trimmed,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            return parsed ?? [];
        }
        var list = current.ToList();
        foreach (var item in trimmed.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (item.StartsWith('-'))
            {
                var name = item[1..].Trim();
                list.RemoveAll(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
            }
            else if (item.StartsWith("off:", StringComparison.OrdinalIgnoreCase) || item.StartsWith("on:", StringComparison.OrdinalIgnoreCase))
            {
                var enable = item.StartsWith("on:", StringComparison.OrdinalIgnoreCase);
                var name = item[(enable ? 3 : 4)..].Trim();
                for (var i = 0; i < list.Count; i++)
                    if (string.Equals(list[i].Name, name, StringComparison.OrdinalIgnoreCase))
                        list[i] = list[i] with { Enabled = enable };
            }
        }
        return list;
    }

    private static (SecurityAction Action, string Pattern) SplitRuleSpec(string raw, SecurityAction defaultAction)
    {
        var idx = raw.IndexOf(':');
        if (idx > 0)
        {
            var prefix = raw[..idx].Trim().ToLowerInvariant();
            if (prefix is "allow" or "ask" or "deny")
            {
                var pattern = raw[(idx + 1)..].Trim();
                if (pattern.Length > 0)
                    return (ParseAction(prefix, "rule"), pattern);
            }
        }
        return (defaultAction, raw.Trim());
    }

    private static SecuritySettings ApplyWriteIsolation(SecuritySettings s, string rawValue, string key)
    {
        var enabled = ParseBool(rawValue, key);
        if (enabled && !IsWriteIsolationSupported)
            throw new ArgumentException("Linux 3.0 暂不支持写入隔离（fumo.write-isolation 仅支持 Windows）。");
        return s with { WriteIsolation = enabled };
    }

    public static string FormatModelGrants(ModelGrant grants)
    {
        if (grants == ModelGrant.None) return "none";
        if (grants == ModelGrant.All) return "all";
        var names = ModelAuthority.Labels.Keys.Where(flag => grants.HasFlag(flag)).Select(flag => flag.ToString());
        return string.Join(',', names);
    }

    public static ModelGrant ParseModelGrants(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.None;
        if (trimmed.Equals("defaults", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.Defaults;
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase))
            return ModelGrant.All;
        var result = ModelGrant.None;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<ModelGrant>(token, ignoreCase: true, out var parsed) && (parsed & ~ModelGrant.All) == 0)
            {
                result |= parsed;
                continue;
            }
            throw new ArgumentException($"未知模型授权项：{token}。可选：none、defaults、all 或 {string.Join("、", ModelAuthority.Labels.Keys)}。");
        }
        return result;
    }

    public static string FormatWorkspaces(MemberWorkspaceFlags flags)
    {
        if (flags == MemberWorkspaceFlags.Empty) return "empty";
        if (flags == MemberWorkspaceFlags.All) return "all";
        return string.Join(',', flags.WireNames());
    }

    public static MemberWorkspaceFlags ParseWorkspaces(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return MemberWorkspaceFlags.All;
        if (trimmed.Length == 0 || trimmed.Equals("empty", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return MemberWorkspaceFlags.Empty;
        var flags = MemberWorkspaceFlags.Empty;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (MemberWorkspaceExtensions.TryParse(token) is { } parsed)
            {
                flags |= parsed.ToFlag();
                continue;
            }
            throw new ArgumentException($"未知团队成员工作区形态：{token}。可选：all、none、shared_ro、shared_rw、worktree。");
        }
        return flags;
    }

    public static readonly IReadOnlyList<(ToolEffect Flag, string Name)> OrderedEffects =
    [
        (ToolEffect.Read, "read"),
        (ToolEffect.Write, "write"),
        (ToolEffect.Execute, "execute"),
        (ToolEffect.Network, "network"),
        (ToolEffect.Device, "device"),
        (ToolEffect.Session, "session"),
        (ToolEffect.Unknown, "unknown"),
    ];

    public static string FormatEffects(ToolEffect effects)
    {
        if (effects == ToolEffect.None) return "none";
        if (effects == ToolEffect.All) return "all";
        return string.Join(',', OrderedEffects.Where(item => effects.HasFlag(item.Flag)).Select(item => item.Name));
    }

    public static ToolEffect ParseEffects(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("all", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
            return ToolEffect.All;
        if (trimmed.Length == 0 || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("empty", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase))
            return ToolEffect.None;
        var effects = ToolEffect.None;
        foreach (var token in trimmed.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Enum.TryParse<ToolEffect>(token, ignoreCase: true, out var parsed) && (parsed & ~ToolEffect.All) == 0)
            {
                effects |= parsed;
                continue;
            }
            throw new ArgumentException($"未知团队成员工具效应：{token}。可选：all、none、read、write、execute、network、device、session、unknown。");
        }
        return effects;
    }

    public static string FormatAllowedModels(IReadOnlyList<string> models) =>
        models is { Count: > 0 } ? string.Join(", ", models) : "";

    public static IReadOnlyList<string> ParseAllowedModels(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed == "不限")
            return [];
        return trimmed.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(item => item.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static IReadOnlyList<string> ParseWritableRoots(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return [];
        var list = trimmed.Split([';', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
        return list;
    }

    public static bool ParseBool(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "true" or "on" or "1" or "yes" or "开" => true,
        "false" or "off" or "0" or "no" or "关" => false,
        _ => throw new ArgumentException($"{key} 必须为 true/false（或 on/off）。")
    };

    public static SecurityAction ParseAction(string raw, string key) => raw.Trim().ToLowerInvariant() switch
    {
        "allow" or "允许" => SecurityAction.Allow,
        "ask" or "询问" => SecurityAction.Ask,
        "deny" or "拒绝" => SecurityAction.Deny,
        _ => throw new ArgumentException($"{key} 必须为 allow、ask 或 deny。")
    };

    public static int? ParseOptionalPositiveInt(string raw, string key, int? max = null)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || trimmed == "无限制")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n <= 0 || (max is { } limit && n > limit))
            throw new ArgumentException(max is { } upper ? $"{key} 必须为 1..{upper} 的正整数或 null。" : $"{key} 必须为正整数或 null。");
        return n;
    }

    public static int? ParseOptionalNonNegativeInt(string raw, string key)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("unlimited", StringComparison.OrdinalIgnoreCase) || trimmed == "无限制")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < 0)
            throw new ArgumentException($"{key} 必须为非负整数或 null。");
        return n;
    }

    public static string? ParseOptionalString(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
            return null;
        return trimmed;
    }

    public static string? ParseOptionalEffort(string raw, string key)
    {
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed.Length == 0 || trimmed is "null" or "none" or "default" or "auto" or "默认" or "跟随")
            return null;
        var normalized = ThinkingLevels.Normalize(trimmed);
        if (DispatchPolicy.ValidEfforts.Contains(normalized, StringComparer.Ordinal))
            return normalized;
        throw new ArgumentException($"{key} 必须为 {string.Join(" / ", DispatchPolicy.ValidEfforts)} 或 null。");
    }

    public static int? ParseOptionalBoundedInt(string raw, string key, int min, int max)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("null", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("default", StringComparison.OrdinalIgnoreCase) || trimmed == "默认")
            return null;
        if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) || n < min || n > max)
            throw new ArgumentException($"{key} 必须为 {min}..{max} 之间的整数或 null。");
        return n;
    }
}
