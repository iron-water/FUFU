using Fumo.Kernel;
using Fumo.Security;
namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    /// <summary>设置主页：按 Core 的三级骨架（基础类 / 大功能 / 其他）列出分区，与桌面端同构。</summary>
    private IReadOnlyList<FuiChoice> SettingsHubChoices()
    {
        var permissions = PermissionIndex();
        var choices = new List<FuiChoice>(FuiSettingsSections.All.Count + 6);
        foreach (var tier in FuFuCode.Core.SettingsSections.TierOrder)
        {
            var sections = FuiSettingsSections.All.Where(s => s.Tier == tier).ToArray();
            if (sections.Length == 0) continue;
            var tierTitle = FuFuCode.Core.SettingsSections.TierTitle(tier);
            choices.Add(new(SettingsGroupPrefix + tierTitle, tierTitle));
            foreach (var section in sections)
            {
                var lockedCount = section.Items.Count(item => IsItemLocked(item, permissions));
                var preview = SectionPreview(section);
                if (lockedCount > 0) preview += $" · 已锁 {lockedCount} 项";
                choices.Add(new(
                    SettingsCategoryPrefix + section.Id,
                    section.Title,
                    preview,
                    SearchText: $"{section.Id} {section.Title} {string.Join(' ', section.Items.Select(i => i.Value))}"));
            }
        }
        return choices;
    }

    private IReadOnlyList<FuiChoice> SectionChoices(FuiSettingsSection section)
    {
        var permissions = PermissionIndex();
        var choices = new List<FuiChoice>(section.Items.Count + 4)
        {
            new(SettingsBackValue, "← 返回设置主页")
        };
        AppendSectionItems(choices, section, permissions);
        return choices;
    }

    /// <summary>跨分区搜索：全部分区平铺，分区名作为分组标题。</summary>
    private IReadOnlyList<FuiChoice> SettingsSearchChoices()
    {
        var permissions = PermissionIndex();
        var choices = new List<FuiChoice>(256);
        foreach (var section in FuiSettingsSections.All)
        {
            choices.Add(new(SettingsGroupPrefix + section.Title, section.Title));
            AppendSectionItems(choices, section, permissions, groupsAsSearchText: true);
        }
        return choices;
    }

    private void AppendSectionItems(List<FuiChoice> choices, FuiSettingsSection section,
        IReadOnlyDictionary<string, Fumo.Kernel.PolicyEntry> permissions, bool groupsAsSearchText = false)
    {
        string? group = null;
        foreach (var item in section.Items)
        {
            switch (item.Kind)
            {
                case FuiSectionItemKind.Group:
                    group = item.Value;
                    // 搜索视图里分区名已是分组标题，小分组只并入搜索词，避免两级标题叠在一起。
                    if (!groupsAsSearchText)
                        choices.Add(new(SettingsGroupPrefix + section.Id + ":" + item.Value, item.Value));
                    break;
                case FuiSectionItemKind.Block:
                    choices.AddRange(BuildSectionBlock(item.Value));
                    break;
                default:
                    if (BuildSectionRow(item, permissions) is { } row)
                        choices.Add(groupsAsSearchText && group is not null
                            ? row with { SearchText = $"{row.SearchText} {section.Title} {group}" }
                            : row);
                    break;
            }
        }
    }

    private FuiChoice? BuildSectionRow(FuiSectionItem item, IReadOnlyDictionary<string, Fumo.Kernel.PolicyEntry> permissions)
    {
        switch (item.Kind)
        {
            case FuiSectionItemKind.Ui when FuiSettingCatalog.Find(item.Value) is { } def:
            {
                var choice = BuildSettingChoice(def);
                var defaultValue = FuiSettingCatalog.GroupValue(new FuiSettings(), def);
                return WithPermissionMetadata(choice, entry: null, locked: false, lockable: false, defaultValue);
            }
            case FuiSectionItemKind.Fumo when FuiFumoSettingsCatalog.Find(item.Value) is { } def:
            {
                var current = CurrentFumoSettings();
                var choice = FuiFumoSettingsCatalog.BuildChoice(current, def);
                choice = choice with { Detail = choice.Detail ?? def.Detail };
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(def.Key), lockable: true,
                    def.FormatValue(new Fumo.Kernel.FumoSettings()));
            }
            case FuiSectionItemKind.Team when FuiTeamSettingsCatalog.Find(item.Value) is { } def:
            {
                var current = CurrentTeamReportSettings();
                var choice = FuiTeamSettingsCatalog.BuildChoice(current, def);
                choice = choice with { Detail = choice.Detail ?? def.Detail };
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(def.Key), lockable: true,
                    def.FormatValue(new FuFuCode.Core.TeamReportSettings()));
            }
            case FuiSectionItemKind.Security when FuiSecuritySettingsCatalog.Find(item.Value) is { } def:
            {
                var current = CurrentSecuritySettings();
                var choice = FuiSecuritySettingsCatalog.BuildChoice(current, def);
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry,
                    ResolveKeyLockResolution(def.Key), lockable: true,
                    def.FormatValue(new Fumo.Security.SecuritySettings()));
            }
            case FuiSectionItemKind.Browser when FuiBrowserSettingsCatalog.Find(item.Value) is { } def:
            {
                var doc = FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot());
                var choice = FuiBrowserSettingsCatalog.BuildChoice(doc, def);
                permissions.TryGetValue(def.Key, out var entry);
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(def.Key), lockable: true,
                    FuiBrowserSettingsCatalog.FormatDefault(def));
            }
            case FuiSectionItemKind.SurfaceControl when FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(item.Value, out var reg):
            {
                var controls = CurrentSurfaceControls();
                var val = controls.Read(reg.Key);
                var formatted = FormatSurfaceControlValue(reg.Key, controls);
                var editor = FuFuCode.Core.Backend.CapabilityRegistry.InferEditor(reg);
                FuiChoiceControl? control = editor switch
                {
                    "toggle" => new(FuiChoiceControlKind.Toggle, BoolValue: val is true, SettingKey: reg.Key),
                    "choice" => new(FuiChoiceControlKind.Choice, ValueLabel: formatted, SettingKey: reg.Key),
                    _ => null,
                };
                var editable = editor == "list" ? " ✎" : "";
                var choice = new FuiChoice(
                    reg.Key,
                    $"{reg.Title}  {formatted}{editable}",
                    reg.Description,
                    SearchText: $"{reg.Key} ui surface island sidebar {reg.Title} {formatted}")
                {
                    Control = control,
                };
                permissions.TryGetValue(reg.Key, out var entry);
                var defVal = FuFuCode.Core.Backend.CapabilityRegistry.UnwrapJsonDefault(reg.Default)?.ToString() ?? "";
                return WithPermissionMetadata(choice, entry, ResolveKeyLockResolution(reg.Key), lockable: true, defVal);
            }
            case FuiSectionItemKind.Lock:
            {
                var lockRes = ResolveKeyLockResolution(item.Value);
                permissions.TryGetValue(item.Value, out var entry);
                var reg = FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(item.Value, out var resolved) ? resolved : null;
                var title = reg?.Title ?? item.Value;
                var desc = reg?.Description ?? "会话权限锁：锁定后模型无法自行更改此项。";
                var choice = new FuiChoice(
                    item.Value,
                    $"{title}  {(lockRes.IsLocked ? "已锁" : lockRes.IsBounded ? "受限" : "未锁")}",
                    desc,
                    SearchText: $"{item.Value} {title} 锁 lock bounded")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Toggle, BoolValue: lockRes.IsLocked, SettingKey: item.Value)
                };
                return WithPermissionMetadata(choice, entry, lockRes, lockable: true, defaultValue: "未锁");
            }
            default:
                return null;
        }
    }

    private IEnumerable<FuiChoice> BuildSectionBlock(string block)
    {
        switch (block)
        {
            case FuiSettingsSections.BlockRenderPresets:
                return BuildRenderPresetChoices();
            case FuiSettingsSections.BlockRenderExtensions:
                return BuildRenderExtensionAndProbeChoices();
            case FuiSettingsSections.BlockSecurityActions:
            {
                var sec = CurrentSecuritySettings();
                var alwaysAllowCount = EffectiveDataRoot() is { Length: > 0 } r ? FuFuCode.Core.Security.ApprovalRuleStore.List(r).Count : 0;
                return
                [
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "view-audit", "查看近期权限与安全审计账本"),
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "load-presets", $"载入常用敏感路径预设  当前 {sec.FileRules.Count} 条"),
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "clear-always-allow", $"清空始终允许放行表  当前 {alwaysAllowCount} 条"),
                    new(FuiSecuritySettingsCatalog.ActionPrefix + "reset-security", "重置安全防护规则（保留授权与隔离）"),
                ];
            }
            case FuiSettingsSections.BlockConfigMeta:
                return
                [
                    new(SettingsMetaPrefix + "show", "查看全部生效配置", $"配置文件：{_settingsStore.Path}"),
                    new(SettingsMetaPrefix + "reload", "从磁盘热重载配置", "外部编辑 fui/settings.json 与 settings.json 后立即热加载"),
                    new(SettingsMetaPrefix + "export", "导出带注释的配置模板", "写出 settings.example.jsonc 并复制路径"),
                    new(SettingsMetaPrefix + "reset", "恢复 FUI 前端默认配置", "打开确认对话框，仅重置 fui/settings.json 与快捷键（不影响 FUMO/安全/浏览器/权限锁）"),
                ];
            case FuiSettingsSections.BlockExtensionsInstalled:
            {
                var summary = ExtensionCounts() is var (enabled, total)
                    ? total > 0 ? $"已启用 {enabled}/{total}" : "未发现已安装扩展"
                    : "当前会话未挂载扩展运行时";
                return [new(SettingsMetaPrefix + "ext-installed", "已安装的扩展", summary,
                    SearchText: "extensions installed 已安装的扩展 插件 扩展 启停")];
            }
            case FuiSettingsSections.BlockExtensionsMcp:
            {
                string summary;
                try
                {
                    var mcp = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
                    summary = $"{mcp.GlobalServers.Count} 个服务器 · 项目 MCP 信任 {(mcp.TrustProjectConfig ? "开" : "关")}";
                    if (mcp.Errors.Count > 0) summary += $" · 配置异常 {mcp.Errors.Count}";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    summary = $"读取失败：{ex.GetBaseException().Message}";
                }
                return [new(SettingsMetaPrefix + "ext-mcp", "MCP 服务器", summary,
                    SearchText: "mcp servers 服务器 全局配置 mcp.json 信任")];
            }
            case FuiSettingsSections.BlockExtensionsSkills:
            {
                string summary;
                try
                {
                    var skills = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadSkills(projectPath: null);
                    var broken = skills.Count(s => s.IsBrokenLink);
                    var errors = skills.Count(s => s.Status == "error");
                    summary = $"{skills.Count} 个技能"
                        + (broken > 0 ? $" · 断链 {broken}" : "")
                        + (errors > 0 ? $" · 异常 {errors}" : "");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    summary = $"读取失败：{ex.GetBaseException().Message}";
                }
                return [new(SettingsMetaPrefix + "ext-skills", "技能", summary,
                    SearchText: "skills 技能 断链 全局 兼容 内置")];
            }
            case FuiSettingsSections.BlockExtensionsScripts:
            {
                string summary;
                try
                {
                    var root = EffectiveDataRoot();
                    if (string.IsNullOrWhiteSpace(root))
                        summary = "未连接数据根";
                    else
                    {
                        var scripts = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadScripts(projectPath: null, root);
                        summary = $"{scripts.Count} 个脚本";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    summary = $"读取失败：{ex.GetBaseException().Message}";
                }
                return [new(SettingsMetaPrefix + "ext-scripts", "脚本与工具", summary,
                    SearchText: "scripts tools 脚本 工具 只读")];
            }
            case FuiSettingsSections.BlockExtensionsProject:
            {
                var projectPath = CurrentProjectPath();
                if (string.IsNullOrWhiteSpace(projectPath))
                    return [];
                string summary;
                try
                {
                    var root = EffectiveDataRoot();
                    if (string.IsNullOrWhiteSpace(root))
                        summary = "未连接数据根，无法读取项目信任与锁";
                    else
                    {
                        var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, root);
                        summary = $"{FuiStaticCapabilitiesWorkbench.TrustLabel(snap.Trust.Decision)} · MCP {snap.Mcp.ProjectServers.Count} · 技能 {snap.Skills.Count} · 脚本 {snap.Scripts.Count}";
                        if (snap.ProjectLocks.Count > 0) summary += $" · 锁 {snap.ProjectLocks.Count}";
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    summary = $"读取失败：{ex.GetBaseException().Message}";
                }
                return [new(SettingsMetaPrefix + "ext-project", "当前项目配置", summary,
                    SearchText: $"project 当前项目配置 项目 信任 锁 {projectPath}")];
            }
            default:
                return [];
        }
    }

    private (int Enabled, int Total)? ExtensionCounts()
    {
        if (_active is not IFuiExtensionSession ext) return null;
        var all = FuiExtensionsWorkbench.Statuses(ext).ToArray();
        return (all.Count(e => e.Enabled), all.Length);
    }

    private string SectionPreview(FuiSettingsSection section)
    {
        var s = _settings;
        switch (section.Id)
        {
            case FuFuCode.Core.SettingsSections.Appearance:
                return $"{s.Theme} · {FuiBorderColors.FormatLabel(s.BorderColor)} · {s.ComposerShape} · " +
                       (FuiSettingCatalog.IsRenderMaxEnabled(s) ? "渲染全开" : $"图形 {s.GraphicsMode} · 公式 {s.InlineMathMode}");
            case FuFuCode.Core.SettingsSections.Shortcuts:
                return $"{FuiKeyBindingCatalog.All.Count()} 项快捷键";
            case FuFuCode.Core.SettingsSections.Security:
            {
                var alwaysAllowCount = EffectiveDataRoot() is { Length: > 0 } r ? FuFuCode.Core.Security.ApprovalRuleStore.List(r).Count : 0;
                return FuiSecuritySettingsCatalog.SecurityCategoryPreview(CurrentSecuritySettings(), alwaysAllowCount);
            }
            case FuFuCode.Core.SettingsSections.Agent:
                return $"{FuiFumoSettingsCatalog.CategoryPreview(CurrentFumoSettings())} · {FuiSecuritySettingsCatalog.AgentGrantsPreview(CurrentSecuritySettings())}";
            case FuFuCode.Core.SettingsSections.Team:
            {
                var d = CurrentSecuritySettings().Dispatch;
                return $"派发 {(d.Enabled ? "开" : "关")} · 并发 {(d.MaxConcurrency?.ToString() ?? "不限")} · 汇报 {CurrentTeamReportSettings().EffectiveCompletionDelivery}";
            }
            case FuFuCode.Core.SettingsSections.Extensions:
            {
                var parts = new List<string>(3);
                if (ExtensionCounts() is var (enabled, total) && total > 0)
                    parts.Add($"已启用 {enabled}/{total}");
                try
                {
                    var mcp = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
                    parts.Add($"MCP {mcp.GlobalServers.Count}");
                }
                catch { }
                try
                {
                    var skills = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadSkills(projectPath: null);
                    parts.Add($"技能 {skills.Count}");
                }
                catch { }
                return parts.Count > 0 ? string.Join(" · ", parts) : "扩展、MCP、技能与脚本";
            }
            case FuFuCode.Core.SettingsSections.Browser:
                return FuiBrowserSettingsCatalog.CategoryPreview(FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot()));
            case FuFuCode.Core.SettingsSections.Terminal:
                return $"滚轮 {(s.MouseWheel ? (s.WheelLines == 0 ? "自动" : $"{s.WheelLines}行") : "关")} · 键盘 {s.KeyboardProtocol} · 状态栏 {s.StatusSegments.Count} 段";
            case FuFuCode.Core.SettingsSections.Notifications:
                return $"声音 {(s.NotificationSound ? "开" : "关")} · 完成 {FuiAudioPlayer.LabelFor(s.SoundOnComplete, _dataRoot)} · 确认 {FuiAudioPlayer.LabelFor(s.SoundOnAttention, _dataRoot)}";
            case FuFuCode.Core.SettingsSections.Background:
                return FuiSettingCatalog.Find("exit-while-running") is { } exitDef ? FuiSettingCatalog.GroupValue(s, exitDef) : "";
            case FuFuCode.Core.SettingsSections.Config:
                return _settingsStore.Path;
            case FuFuCode.Core.SettingsSections.Functions:
                return $"思考 {(s.ShowThinking ? "开" : "关")} · 工具 {s.ToolDetail} · " +
                       $"{(s.EnterScheme == FuiEnterProfiles.IdleSendId ? "Enter发送" : "Enter换行")} · 命名 {FuiSettingCatalog.AutoTitleModeLabel(s.AutoTitleMode, s.AutoTitleInterval)}";
            default:
                return $"{section.Items.Count(i => i.Kind is not (FuiSectionItemKind.Group or FuiSectionItemKind.Block))} 项";
        }
    }

    private bool IsItemLocked(FuiSectionItem item, IReadOnlyDictionary<string, Fumo.Kernel.PolicyEntry> permissions) =>
        item.Kind is FuiSectionItemKind.Fumo or FuiSectionItemKind.Team or FuiSectionItemKind.Security
            or FuiSectionItemKind.Browser or FuiSectionItemKind.SurfaceControl or FuiSectionItemKind.Lock
        && !ResolveKeyLockResolution(item.Value).IsFree;

    /// <summary>
    /// 与模型经 kernel(permissions) 看到的同一份权限投影（前哨 + 三闸门 + 后哨）。
    /// 设置页不持有运行中会话，因此以“人类视图”构造：不含会话审批与成员身份项。
    /// </summary>
    private IReadOnlyDictionary<string, Fumo.Kernel.PolicyEntry> PermissionIndex()
    {
        try
        {
            if (TryGetAppSettingsStore() is not { } app || TryGetSecurityPolicyStore() is not { } security)
                return new Dictionary<string, Fumo.Kernel.PolicyEntry>();
            var project = _active?.Project is { Length: > 0 } p ? p : Directory.GetCurrentDirectory();
            var view = new FuFuCode.Core.Backend.PermissionCatalogService(app, security, host: null, project, locks: TryGetPermissionLockStore());
            return view.ListEntries()
                .GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return new Dictionary<string, Fumo.Kernel.PolicyEntry>();
        }
    }

    /// <summary>
    /// 每一行统一附上权限模型的四个事实：模型可见性（闸门 1/2）、锁（闸门 3）、改动建议（后哨）与默认值（预填）。
    /// 纯界面偏好不对模型开放，因此只有默认值，没有锁。
    /// </summary>
    private static FuiChoice WithPermissionMetadata(FuiChoice choice, Fumo.Kernel.PolicyEntry? entry,
        FuFuCode.Core.Backend.PermissionLockResolution lockRes, bool lockable, string? defaultValue)
    {
        var locked = lockRes.IsLocked;
        var bounded = lockRes.IsBounded;
        var boundText = bounded && lockRes.Bound is { } b ? FuFuCode.Core.Backend.PermissionLockBound.Format(b) : null;

        var supportsRange = lockable &&
                            FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(choice.Value, out var regDef) &&
                            SupportsRangeLock(regDef.Schema);
        var lines = new List<string>(6);
        if (!string.IsNullOrWhiteSpace(choice.Detail)) lines.Add(choice.Detail!);
        if (entry is { ModelExposed: true })
        {
            lines.Add(entry.PromptVisible ? "模型：开放 · 首轮提示词直接告知" : "模型：开放 · 按需经 kernel(permissions) 拉取");
            if (AdvisoryLabel(entry.Advisory) is { } advisory) lines.Add($"改动建议：{advisory}");
        }
        else
        {
            lines.Add("模型：不开放（仅人类可改）");
        }
        if (!string.IsNullOrWhiteSpace(defaultValue)) lines.Add($"默认：{defaultValue}");
        lines.Add(lockable
            ? (supportsRange ? "锁型：开关锁 + 范围锁" : "锁型：仅开关锁")
            : "锁型：不可锁");
        if (lockable)
        {
            var rangeHint = supportsRange ? " · Ctrl+B 范围" : "";
            if (locked)
                lines.Add($"锁：已锁（{lockRes.Layer ?? "global"}/{lockRes.SetBy ?? "human"} · Ctrl+L 解锁 · Alt+L 项目锁{rangeHint}）");
            else if (bounded)
                lines.Add($"锁：范围 [{boundText}]（{lockRes.Layer ?? "global"}/{lockRes.SetBy ?? "human"} · Ctrl+B 改范围 · Ctrl+L 锁/解 · Alt+L 项目锁）");
            else
                lines.Add($"锁：自由（AI 可调 · Ctrl+L 锁定 · Alt+L 项目锁{rangeHint}）");
        }

        var badge = locked ? " [锁]" : bounded ? $" [界:{boundText}]" : "";
        var searchExtra = locked
            ? " 已锁 锁定 lock locked"
            : bounded
                ? $" 受限 范围锁 bounded {boundText}"
                : "";
        return choice with
        {
            Label = choice.Label + badge,
            Detail = string.Join("\n", lines),
            SearchText = string.IsNullOrEmpty(searchExtra) ? choice.SearchText : (choice.SearchText ?? choice.Label) + searchExtra,
        };
    }

    private static FuiChoice WithPermissionMetadata(FuiChoice choice, Fumo.Kernel.PolicyEntry? entry,
        bool locked, bool lockable, string? defaultValue) =>
        WithPermissionMetadata(choice, entry,
            new FuFuCode.Core.Backend.PermissionLockResolution(choice.Value,
                locked ? Fumo.Kernel.PermissionLockState.Locked : Fumo.Kernel.PermissionLockState.Free,
                null, null, null),
            lockable, defaultValue);

    private static string? AdvisoryLabel(Fumo.Kernel.PolicyAdvisory advisory) => advisory switch
    {
        Fumo.Kernel.PolicyAdvisory.Safe => "无风险",
        Fumo.Kernel.PolicyAdvisory.Risky => "有风险，改动需审慎",
        Fumo.Kernel.PolicyAdvisory.AskHuman => "建议先征求人类意见",
        Fumo.Kernel.PolicyAdvisory.ExplicitInstructionOnly => "仅在人类或项目明确要求时修改",
        _ => null
    };

    private static bool SupportsRangeLock(System.Text.Json.JsonElement? schema)
    {
        if (schema is not { ValueKind: System.Text.Json.JsonValueKind.Object } s) return false;
        if (s.TryGetProperty("enum", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Array && e.GetArrayLength() >= 2)
            return true;
        if (s.TryGetProperty("type", out var t))
        {
            if (t.ValueKind == System.Text.Json.JsonValueKind.String)
                return t.GetString() is "integer" or "number";
            if (t.ValueKind == System.Text.Json.JsonValueKind.Array)
                return t.EnumerateArray().Any(x => x.ValueKind == System.Text.Json.JsonValueKind.String && x.GetString() is "integer" or "number");
        }
        return false;
    }

    private string ResolveLockDisplayLabel(string canonicalKey) =>
        FuiFumoSettingsCatalog.Find(canonicalKey)?.Label
        ?? FuiTeamSettingsCatalog.Find(canonicalKey)?.Label
        ?? FuiSecuritySettingsCatalog.Find(canonicalKey)?.Label
        ?? FuiBrowserSettingsCatalog.Find(canonicalKey)?.Label
        ?? (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(canonicalKey, out var reg) ? reg.Title : canonicalKey);

    private void RefreshSettingsPickerInPlace()
    {
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
    }

    private FuiChoice BuildSettingChoice(FuiSettingDefinition definition)
    {
        var value = FuiSettingCatalog.GroupValue(_settings, definition);
        var editable = definition.Kind is FuiSettingKind.Number or FuiSettingKind.Text ? " ✎" : "";
        var restart = definition.RestartRequired ? " · 需新进程" : "";
        return new FuiChoice(
            definition.Key,
            $"{definition.Label}  {value}{editable}{restart}",
            FuiSettingCatalog.Description(definition),
            SearchText: $"{definition.Key} {definition.Group} {definition.Label} {value}")
        {
            Control = BuildSettingControl(_settings, definition)
        };
    }
}
