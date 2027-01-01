using System.Text.Json.Serialization;

namespace Fumo.Kernel;

/// <summary>
/// 用户声明的自定义命令解释器后端（<c>settings.json → fumo.customShells</c>）：
/// 通过声明式规格挂载任意外部 Shell（如 shirobako/srbk、nushell、fish、zsh、elvish 等），
/// 无需修改内核代码即可被 <c>run_command</c>、<c>fumo.shell</c>、CLI、FUI 与 App 统一发现和调用。
/// </summary>
public sealed record CustomShellSpec(
    string Id,
    string Executable,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayName = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Aliases = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Family = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CommandArgs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? FileArgs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? ProfileArgs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? NoProfileArgs = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ScriptExtension = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ScriptBom = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AlwaysUseTempFile = false,
    int MaxInlineChars = CustomShellSpec.DefaultMaxInlineChars,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PromptHint = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? Environment = null)
{
    public const int DefaultMaxInlineChars = 8_000;
    public const int MaxAllowedInlineChars = 32_000;
    public const int MaxPromptHintChars = 2_000;
    public const string CommandPlaceholder = "{command}";
    public const string ScriptPlaceholder = "{script}";

    public const string FamilyCustom = "custom";
    public const string FamilyPowerShell = "powershell";
    public const string FamilyPosix = "posix";
    public const string FamilyCmd = "cmd";

    public static IReadOnlyList<string> ValidFamilies { get; } =
        [FamilyCustom, FamilyPowerShell, FamilyPosix, FamilyCmd];

    [JsonIgnore]
    public string EffectiveDisplayName => string.IsNullOrWhiteSpace(DisplayName) ? Id : DisplayName.Trim();

    [JsonIgnore]
    public string EffectiveFamily => NormalizeFamilyOrDefault(Family);

    public static bool IsValidShellToken(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.Length is >= 1 and <= 32 &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static string NormalizeFamily(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return FamilyCustom;
        var norm = value.Trim().ToLowerInvariant();
        if (norm is "pwsh" or "ps") norm = FamilyPowerShell;
        if (norm is "sh" or "bash") norm = FamilyPosix;
        if (!ValidFamilies.Contains(norm))
            throw new ArgumentException($"不支持的 shell 语法家族 '{value}'。可选：{string.Join("、", ValidFamilies)}。");
        return norm;
    }

    private static string NormalizeFamilyOrDefault(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return FamilyCustom;
        var norm = value.Trim().ToLowerInvariant();
        if (norm is "pwsh" or "ps") return FamilyPowerShell;
        if (norm is "sh" or "bash") return FamilyPosix;
        return ValidFamilies.Contains(norm) ? norm : FamilyCustom;
    }

    public static string? NormalizeScriptExtension(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        var body = trimmed.StartsWith('.') ? trimmed[1..] : trimmed;
        if (body.Length is < 1 or > 16 || !body.All(char.IsAsciiLetterOrDigit))
            throw new ArgumentException($"无效的脚本扩展名 '{value}'（应为 1–16 位 ASCII 字母或数字，如 .sb 或 .ps1）。");
        return "." + body.ToLowerInvariant();
    }

    /// <summary>校验并规范化自定义 Shell 清单；空清单返回 null。</summary>
    public static IReadOnlyList<CustomShellSpec>? ValidateAndNormalize(
        IEnumerable<CustomShellSpec>? specs,
        IReadOnlySet<string>? reservedIds = null)
    {
        if (specs is null) return null;
        var normalized = new List<CustomShellSpec>();
        var claimed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "auto" };
        if (reservedIds is not null)
        {
            foreach (var r in reservedIds) claimed.Add(r);
        }

        foreach (var raw in specs)
        {
            if (raw is null) throw new ArgumentException("自定义 shell 条目不能为空。");

            var id = raw.Id?.Trim() ?? string.Empty;
            if (!IsValidShellToken(id))
                throw new ArgumentException($"无效的自定义 shell ID '{raw.Id}'（仅允许 1–32 位 ASCII 字母、数字、-、_）。");
            if (!claimed.Add(id))
                throw new ArgumentException($"自定义 shell ID '{id}' 与内建 shell、保留词或其它条目冲突。");

            var exe = raw.Executable?.Trim() ?? string.Empty;
            if (exe.Length == 0 || exe.IndexOfAny(['\0', '\r', '\n']) >= 0)
                throw new ArgumentException($"自定义 shell '{id}' 的可执行文件路径不能为空或包含控制字符。");

            var display = string.IsNullOrWhiteSpace(raw.DisplayName) ? null : raw.DisplayName.Trim();
            if (display is { Length: > 64 })
                throw new ArgumentException($"自定义 shell '{id}' 的显示名称不能超过 64 字符。");

            string[]? aliases = null;
            if (raw.Aliases is { Count: > 0 })
            {
                var aliasList = new List<string>(raw.Aliases.Count);
                foreach (var a in raw.Aliases)
                {
                    var trimmed = a?.Trim() ?? string.Empty;
                    if (!IsValidShellToken(trimmed))
                        throw new ArgumentException($"自定义 shell '{id}' 包含无效别名 '{a}'。");
                    if (!claimed.Add(trimmed))
                        throw new ArgumentException($"自定义 shell '{id}' 的别名 '{trimmed}' 与内建 shell、自身 ID 或其它条目冲突。");
                    aliasList.Add(trimmed);
                }
                if (aliasList.Count > 0) aliases = aliasList.ToArray();
            }

            var family = NormalizeFamily(raw.Family);
            var cmdArgs = ValidateArgTemplate(raw.CommandArgs, id, "commandArgs", CommandPlaceholder);
            var fileArgs = ValidateArgTemplate(raw.FileArgs, id, "fileArgs", ScriptPlaceholder);
            var profileArgs = ValidatePlainArgs(raw.ProfileArgs, id, "profileArgs");
            var noProfileArgs = ValidatePlainArgs(raw.NoProfileArgs, id, "noProfileArgs");

            if (raw.AlwaysUseTempFile && fileArgs is null)
                throw new ArgumentException($"自定义 shell '{id}' 启用了 alwaysUseTempFile，必须同时提供包含 {ScriptPlaceholder} 的 fileArgs。");

            var maxInline = raw.MaxInlineChars == 0 ? DefaultMaxInlineChars : raw.MaxInlineChars;
            if (maxInline is < 1 or > MaxAllowedInlineChars)
                throw new ArgumentException($"自定义 shell '{id}' 的 maxInlineChars 必须在 1–{MaxAllowedInlineChars} 之间。");

            var ext = NormalizeScriptExtension(raw.ScriptExtension);

            string? hint = null;
            if (!string.IsNullOrWhiteSpace(raw.PromptHint))
            {
                hint = raw.PromptHint.Trim();
                if (hint.Length > MaxPromptHintChars)
                    throw new ArgumentException($"自定义 shell '{id}' 的 promptHint 长度不能超过 {MaxPromptHintChars} 字符。");
            }

            Dictionary<string, string>? env = null;
            if (raw.Environment is { Count: > 0 })
            {
                env = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (k, v) in raw.Environment)
                {
                    var key = k?.Trim() ?? string.Empty;
                    if (key.Length == 0 || key.IndexOfAny(['\0', '=', '\r', '\n']) >= 0)
                        throw new ArgumentException($"自定义 shell '{id}' 包含无效环境变量名 '{k}'。");
                    if (v is null || v.Contains('\0'))
                        throw new ArgumentException($"自定义 shell '{id}' 的环境变量 '{key}' 值无效。");
                    env[key] = v;
                }
            }

            normalized.Add(new CustomShellSpec(
                Id: id,
                Executable: exe,
                DisplayName: display,
                Aliases: aliases,
                Family: family == FamilyCustom ? null : family,
                CommandArgs: cmdArgs,
                FileArgs: fileArgs,
                ProfileArgs: profileArgs,
                NoProfileArgs: noProfileArgs,
                ScriptExtension: ext,
                ScriptBom: raw.ScriptBom,
                AlwaysUseTempFile: raw.AlwaysUseTempFile,
                MaxInlineChars: maxInline,
                PromptHint: hint,
                Environment: env));
        }

        return normalized.Count == 0 ? null : normalized.ToArray();
    }

    private static string[]? ValidateArgTemplate(IReadOnlyList<string>? args, string id, string field, string placeholder)
    {
        if (args is null || args.Count == 0) return null;
        var list = new string[args.Count];
        var hasPlaceholder = false;
        for (var i = 0; i < args.Count; i++)
        {
            var item = args[i] ?? throw new ArgumentException($"自定义 shell '{id}' 的 {field} 不能包含 null。");
            if (item.Contains('\0'))
                throw new ArgumentException($"自定义 shell '{id}' 的 {field} 不能包含 NUL 字符。");
            if (item.Contains(placeholder, StringComparison.Ordinal)) hasPlaceholder = true;
            list[i] = item;
        }
        if (!hasPlaceholder)
            throw new ArgumentException($"自定义 shell '{id}' 的 {field} 必须至少有一项包含占位符 {placeholder}。");
        return list;
    }

    private static string[]? ValidatePlainArgs(IReadOnlyList<string>? args, string id, string field)
    {
        if (args is null || args.Count == 0) return null;
        var list = new string[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            var item = args[i] ?? throw new ArgumentException($"自定义 shell '{id}' 的 {field} 不能包含 null。");
            if (item.Contains('\0'))
                throw new ArgumentException($"自定义 shell '{id}' 的 {field} 不能包含 NUL 字符。");
            list[i] = item;
        }
        return list;
    }

    public bool Equals(CustomShellSpec? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return string.Equals(Id, other.Id, StringComparison.Ordinal) &&
               string.Equals(Executable, other.Executable, StringComparison.Ordinal) &&
               string.Equals(DisplayName, other.DisplayName, StringComparison.Ordinal) &&
               SequenceEqual(Aliases, other.Aliases) &&
               string.Equals(Family, other.Family, StringComparison.Ordinal) &&
               SequenceEqual(CommandArgs, other.CommandArgs) &&
               SequenceEqual(FileArgs, other.FileArgs) &&
               SequenceEqual(ProfileArgs, other.ProfileArgs) &&
               SequenceEqual(NoProfileArgs, other.NoProfileArgs) &&
               string.Equals(ScriptExtension, other.ScriptExtension, StringComparison.Ordinal) &&
               ScriptBom == other.ScriptBom &&
               AlwaysUseTempFile == other.AlwaysUseTempFile &&
               MaxInlineChars == other.MaxInlineChars &&
               string.Equals(PromptHint, other.PromptHint, StringComparison.Ordinal) &&
               DictEqual(Environment, other.Environment);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Id, StringComparer.Ordinal);
        hc.Add(Executable, StringComparer.Ordinal);
        hc.Add(DisplayName, StringComparer.Ordinal);
        hc.Add(Family, StringComparer.Ordinal);
        hc.Add(ScriptExtension, StringComparer.Ordinal);
        hc.Add(ScriptBom);
        hc.Add(AlwaysUseTempFile);
        hc.Add(MaxInlineChars);
        hc.Add(PromptHint, StringComparer.Ordinal);
        if (Aliases is { Count: > 0 }) foreach (var a in Aliases) hc.Add(a, StringComparer.Ordinal);
        if (CommandArgs is { Count: > 0 }) foreach (var a in CommandArgs) hc.Add(a, StringComparer.Ordinal);
        if (FileArgs is { Count: > 0 }) foreach (var a in FileArgs) hc.Add(a, StringComparer.Ordinal);
        if (ProfileArgs is { Count: > 0 }) foreach (var a in ProfileArgs) hc.Add(a, StringComparer.Ordinal);
        if (NoProfileArgs is { Count: > 0 }) foreach (var a in NoProfileArgs) hc.Add(a, StringComparer.Ordinal);
        if (Environment is { Count: > 0 })
        {
            foreach (var (k, v) in Environment.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                hc.Add(k, StringComparer.Ordinal);
                hc.Add(v, StringComparer.Ordinal);
            }
        }
        return hc.ToHashCode();
    }

    internal static bool SequenceEqual(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        var aEmpty = a is null || a.Count == 0;
        var bEmpty = b is null || b.Count == 0;
        if (aEmpty && bEmpty) return true;
        if (aEmpty || bEmpty || a!.Count != b!.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
        return true;
    }

    internal static bool DictEqual(IReadOnlyDictionary<string, string>? a, IReadOnlyDictionary<string, string>? b)
    {
        var aEmpty = a is null || a.Count == 0;
        var bEmpty = b is null || b.Count == 0;
        if (aEmpty && bEmpty) return true;
        if (aEmpty || bEmpty || a!.Count != b!.Count) return false;
        foreach (var (k, v) in a)
            if (!b.TryGetValue(k, out var bv) || !string.Equals(v, bv, StringComparison.Ordinal)) return false;
        return true;
    }
}

/// <summary>
/// FUMO 内核的高级设置（设置 → 高级）。
/// Shell 为空时按 PowerShell 7 → Windows PowerShell → cmd 取第一个存在的；显式设置时只用该解释器。
/// </summary>
public sealed record FumoSettings(
    string? Shell = null,
    // 是否加载解释器的用户配置（PowerShell $PROFILE、cmd AutoRun、bash --login）；默认关闭，命令可复现且启动快。
    bool LoadShellProfile = false,
    // run_command 未指定 timeout_seconds 时的超时（秒）。
    int CommandTimeoutSeconds = FumoSettings.DefaultCommandTimeoutSeconds,
    // 允许模型通过线协议使用自身服务端联网搜索（不新增内核工具，不支持时自动降级）。
    bool NativeWebSearch = true,
    // 工作区检查点模式：auto（默认，自动护栏与规模熔断）| on（开启，绕过默认规模熔断）| off（关闭）。
    string Checkpoints = FumoSettings.CheckpointsAuto,
    // 项目约定（AGENTS.md / CLAUDE.md / GEMINI.md 及祖先链）注入系统提示的总字符预算；项目 .fumo/kernel.json 可覆盖。
    int ProjectDocMaxChars = FumoSettings.DefaultProjectDocMaxChars,
    // RULES.md 恒定生效规则正文的总字符预算；项目 .fumo/kernel.json 可覆盖。
    int RulesMaxChars = FumoSettings.DefaultRulesMaxChars,
    // 允许模型在 run_command 中显式传入 timeout_seconds 覆写单次命令超时；关闭后从工具 schema 移除并在运行时拒绝。
    bool AllowCommandTimeoutOverride = true,
    // 自动加载已绑定附加目录中的 AGENTS.md / CLAUDE.md / GEMINI.md 与 .fumo/rules/*.md（作为尾注差量注入，不破坏主前缀缓存）。
    bool LoadAdditionalDirectoryInstructions = true,
    // 新会话默认审批档位（Full / Automatic / Rules / Human）；受 locks.json 对 session.approval 的范围锁约束。
    string DefaultApproval = FumoSettings.DefaultApprovalFull,
    // 用户声明的自定义命令解释器后端清单（如 shirobako/srbk、nushell、fish 等）；null 表示仅使用内建解释器。
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CustomShellSpec>? CustomShells = null)
{
    public const string DefaultApprovalFull = "Full";
    public const int DefaultCommandTimeoutSeconds = 300;
    public const int MaxCommandTimeoutSeconds = 3600;
    public const int DefaultProjectDocMaxChars = 32_000;
    public const int MaxProjectDocMaxChars = 200_000;
    public const int DefaultRulesMaxChars = 8_000;
    public const int MaxRulesMaxChars = 100_000;
    public const string CheckpointsAuto = "auto";
    public const string CheckpointsOn = "on";
    public const string CheckpointsOff = "off";

    public static IReadOnlyList<string> CheckpointsModes { get; } =
        [CheckpointsAuto, CheckpointsOn, CheckpointsOff];

    public string EffectiveCheckpoints =>
        string.IsNullOrWhiteSpace(Checkpoints) ? CheckpointsAuto : Checkpoints;

    public ApprovalLevel EffectiveDefaultApproval =>
        Enum.TryParse<ApprovalLevel>(DefaultApproval?.Trim(), ignoreCase: true, out var lv) && Enum.IsDefined(lv)
            ? lv
            : ApprovalLevel.Full;

    public static string NormalizeDefaultApproval(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return DefaultApprovalFull;
        if (Enum.TryParse<ApprovalLevel>(value.Trim(), ignoreCase: true, out var lv) && Enum.IsDefined(lv))
            return lv.ToString();
        throw new ArgumentException($"不支持的默认审批档位：{value}。可选：Full、Automatic、Rules、Human。");
    }

    public static bool IsValidCheckpointsMode(string? value) =>
        value is CheckpointsAuto or CheckpointsOn or CheckpointsOff;

    public static string NormalizeCheckpointsMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return CheckpointsAuto;
        var normalized = value.Trim().ToLowerInvariant();
        if (!IsValidCheckpointsMode(normalized))
            throw new ArgumentException($"不支持的工作区检查点模式：{value}。可选：auto、on、off。");
        return normalized;
    }

    public bool Equals(FumoSettings? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null) return false;
        return string.Equals(Shell, other.Shell, StringComparison.Ordinal) &&
               LoadShellProfile == other.LoadShellProfile &&
               CommandTimeoutSeconds == other.CommandTimeoutSeconds &&
               NativeWebSearch == other.NativeWebSearch &&
               string.Equals(Checkpoints, other.Checkpoints, StringComparison.Ordinal) &&
               ProjectDocMaxChars == other.ProjectDocMaxChars &&
               RulesMaxChars == other.RulesMaxChars &&
               AllowCommandTimeoutOverride == other.AllowCommandTimeoutOverride &&
               LoadAdditionalDirectoryInstructions == other.LoadAdditionalDirectoryInstructions &&
               string.Equals(DefaultApproval, other.DefaultApproval, StringComparison.Ordinal) &&
               CustomShellsEqual(CustomShells, other.CustomShells);
    }

    public override int GetHashCode()
    {
        var hc = new HashCode();
        hc.Add(Shell, StringComparer.Ordinal);
        hc.Add(LoadShellProfile);
        hc.Add(CommandTimeoutSeconds);
        hc.Add(NativeWebSearch);
        hc.Add(Checkpoints, StringComparer.Ordinal);
        hc.Add(ProjectDocMaxChars);
        hc.Add(RulesMaxChars);
        hc.Add(AllowCommandTimeoutOverride);
        hc.Add(LoadAdditionalDirectoryInstructions);
        hc.Add(DefaultApproval, StringComparer.Ordinal);
        if (CustomShells is { Count: > 0 })
            foreach (var spec in CustomShells) hc.Add(spec);
        return hc.ToHashCode();
    }

    private static bool CustomShellsEqual(IReadOnlyList<CustomShellSpec>? a, IReadOnlyList<CustomShellSpec>? b)
    {
        var aEmpty = a is null || a.Count == 0;
        var bEmpty = b is null || b.Count == 0;
        if (aEmpty && bEmpty) return true;
        if (aEmpty || bEmpty || a!.Count != b!.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!EqualityComparer<CustomShellSpec>.Default.Equals(a[i], b[i])) return false;
        return true;
    }
}
