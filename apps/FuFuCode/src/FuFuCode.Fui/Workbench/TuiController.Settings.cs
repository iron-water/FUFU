using Fumo.Kernel;
using Fumo.Security;
namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private const string SettingsGroupPrefix = "settings-group:";
    private const string SettingsCategoryPrefix = "settings-cat:";
    private const string SettingsBackValue = "settings-back";
    private const string SettingsMetaPrefix = "settings-meta:";
    private const string RenderPresetPrefix = "render-preset:";
    private const string RenderExtPrefix = "render-ext:";
    private const string RenderProbeDoctorValue = "render-probe:doctor";
    private const string MissingDiagramExtensionHint =
        "未发现图表扩展。请检查 <安装目录>/ext/<扩展目录>/manifest.json 或 FUFUCODE_EXTENSION_ROOT 指定的扩展目录。";
    private string? _keyCaptureAction;
    private string? _settingsCategory;
    private FuFuCode.Core.AppSettingsStore? _lazyAppSettings;
    private Fumo.Security.SecurityPolicyStore? _lazySecurityStore;
    private FuFuCode.Core.Backend.PermissionLockStore? _lazyLockStore;
    private string? _lazyLockRoot;
    private string? _lazyLockProject;
    private Fumo.Kernel.FumoSettings _ephemeralFumoSettings = new();
    private FuFuCode.Core.TeamReportSettings _ephemeralTeamReports = new();
    private Fumo.Security.SecuritySettings _ephemeralSecuritySettings = new();
    private FuFuCode.Core.Surfaces.SurfaceControlConfig _ephemeralSurfaceControls = new();
    private readonly HashSet<string> _ephemeralLocks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, System.Text.Json.JsonElement> _ephemeralBounds = new(StringComparer.OrdinalIgnoreCase);
    private string? _boundPickerReturnQuery;
    private string? _boundPickerReturnCategory;

    private sealed record InlineEditSession(
        string Kind,
        string Title,
        string Hint,
        string? SettingKey,
        string? ReturnQuery,
        ComposerDraftState SavedDraft,
        string? ReturnCategory = null);

    private InlineEditSession? _inlineEdit;
    internal bool IsInlineEditing => _inlineEdit is not null;

    private void OpenSettings(string query = "", string? categoryId = null, string? selectedValue = null)
    {
        var section = FuiSettingsSections.Find(categoryId);
        _settingsCategory = section?.Id;
        var title = section is not null ? $"设置 › {section.Title}" : "设置";
        var choices = section is not null
            ? SectionChoices(section)
            : string.IsNullOrWhiteSpace(query) ? SettingsHubChoices() : SettingsSearchChoices();
        var footer = section is not null
            ? "←→ 微调 · Space 开关 · Ctrl+L 锁/解 · Alt+L 项目锁 · Ctrl+B 范围 · Esc 返回"
            : $"Enter 进入分区 · Ctrl+L 锁/解 · Alt+L 项目锁 · Ctrl+B 范围 · 输入搜索 · 再点{FuiGlyphs.Settings}收起";

        OpenPicker("settings", title, choices, query,
            new FuiPickerOptions(
                Detail: choice => choice.Detail,
                GroupHeader: choice => choice.Value.StartsWith(SettingsGroupPrefix, StringComparison.Ordinal),
                PreserveOrder: true,
                // 主页保持分层顺序；一旦输入关键词即跨分区按匹配度排序。
                RankQueries: section is null,
                Footer: footer),
            selectedValue: selectedValue);
        // OpenPicker 会重置 _settingsCategory；打开后补回。
        _settingsCategory = section?.Id;
    }

    private void RefreshSettingsRootChoices()
    {
        if (_picker is null || _pickerAction != "settings" || _settingsCategory is not null) return;
        var hasQuery = !string.IsNullOrWhiteSpace(_picker.View.Query);
        _picker.ReplaceChoices(hasQuery ? SettingsSearchChoices() : SettingsHubChoices());
        Dirty = true;
    }

    private IReadOnlyList<FuiChoice> CurrentSettingsChoices()
    {
        if (FuiSettingsSections.Find(_settingsCategory) is { } section)
            return SectionChoices(section);
        if (_picker is not null && !string.IsNullOrWhiteSpace(_picker.View.Query))
            return SettingsSearchChoices();
        return SettingsHubChoices();
    }

    private void SettingSelected(string key, string query, string? categoryId = null)
    {
        if (key == SettingsBackValue)
        {
            OpenSettings(selectedValue: !string.IsNullOrWhiteSpace(categoryId) ? SettingsCategoryPrefix + categoryId : null);
            return;
        }
        if (key.StartsWith(SettingsCategoryPrefix, StringComparison.Ordinal))
        {
            OpenSettings(categoryId: key[SettingsCategoryPrefix.Length..]);
            return;
        }
        if (key.StartsWith(SettingsMetaPrefix, StringComparison.Ordinal))
        {
            var meta = key[SettingsMetaPrefix.Length..];
            switch (meta)
            {
                case "ext-installed": OpenExtensionsFromSettings(); return;
                case "ext-mcp": OpenStaticMcpPicker(fromSettings: true, returnToSessionMcp: false); return;
                case "ext-skills": OpenStaticSkillsPicker(); return;
                case "ext-scripts": OpenStaticScriptsPicker(); return;
                case "ext-project": OpenProjectCapabilitiesPicker(); return;
                default: ApplyConfigChoice(meta); return;
            }
        }
        if (key.StartsWith(RenderPresetPrefix, StringComparison.Ordinal))
        {
            ApplyRenderPresetAndNotify(key[RenderPresetPrefix.Length..], reopenCategory: categoryId ?? FuFuCode.Core.SettingsSections.Appearance);
            return;
        }
        if (key.StartsWith(RenderExtPrefix, StringComparison.Ordinal))
        {
            ToggleRenderExtension(key[RenderExtPrefix.Length..], reopenCategory: categoryId ?? FuFuCode.Core.SettingsSections.Appearance);
            return;
        }
        if (key == RenderProbeDoctorValue)
        {
            Doctor();
            return;
        }
        if (key.StartsWith(FuiSecuritySettingsCatalog.ActionPrefix, StringComparison.Ordinal))
        {
            HandleSecurityAction(key[FuiSecuritySettingsCatalog.ActionPrefix.Length..], query, categoryId);
            return;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
        {
            if (fumoDef.Kind == FuiSettingKind.Number)
            {
                BeginFumoSettingEdit(fumoDef, query, categoryId);
                return;
            }
            var preview = FuiFumoSettingsCatalog.Cycle(CurrentFumoSettings(), fumoDef);
            if (ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, fumoDef.Key);
            return;
        }
        if (FuiTeamSettingsCatalog.Find(key) is { } teamDef)
        {
            var preview = FuiTeamSettingsCatalog.Cycle(CurrentTeamReportSettings(), teamDef);
            if (ApplyTeamReportSettings(_ => preview, $"{teamDef.Label}：{teamDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, teamDef.Key);
            return;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
        {
            if (secDef.Kind is FuiSettingKind.Number or FuiSettingKind.Text)
            {
                BeginSecuritySettingEdit(secDef, query, categoryId);
                return;
            }
            var preview = FuiSecuritySettingsCatalog.Cycle(CurrentSecuritySettings(), secDef);
            if (ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}"))
                OpenSettings(query, categoryId, secDef.Key);
            return;
        }
        if (FuiBrowserSettingsCatalog.Find(key) is { } browserDef)
        {
            var doc = FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot());
            var nextRaw = FuiBrowserSettingsCatalog.CycleValue(doc, browserDef, 1);
            if (ApplyBrowserSetting(browserDef, nextRaw))
                OpenSettings(query, categoryId, browserDef.Key);
            return;
        }
        if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var surfEntry) &&
            surfEntry.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
        {
            if (FuFuCode.Core.Backend.CapabilityRegistry.InferEditor(surfEntry) is "list" or "text")
            {
                ClosePicker();
                var cur = FormatSurfaceControlValue(surfEntry.Key, CurrentSurfaceControls());
                var savedDraft = _composer.ExportDraft();
                var hint = surfEntry.AllowedText ?? "逗号或分号分隔；null 清空";
                _inlineEdit = new("surface-control", surfEntry.Title, hint, surfEntry.Key, query, savedDraft, categoryId);
                _composer.Replace(cur == "无" ? "" : cur, cur == "无" ? 0 : cur.Length);
                _status = $"✎ 编辑 {surfEntry.Title}（{hint}）";
                Dirty = true;
                return;
            }
            if (AdjustSettingInline(surfEntry.Key, 1))
                OpenSettings(query, categoryId, surfEntry.Key);
            return;
        }
        if (IsSessionLockKey(key))
        {
            var nextLocked = !IsKeyLocked(key);
            if (ApplyKeyLock(key, nextLocked, ResolveLockDisplayLabel(key)))
                OpenSettings(query, categoryId, key);
            return;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        if (key == "status-tools")
        {
            OpenToolsHub();
            return;
        }
        if (key == "title-model")
        {
            OpenTitleModel("");
            return;
        }
        if (key == "border-color")
        {
            OpenBorderColor();
            return;
        }
        if (IsSoundSettingKey(key))
        {
            OpenSoundPicker(definition, categoryId ?? "notifications");
            return;
        }
        switch (definition.Kind)
        {
            case FuiSettingKind.MultiSelect:
                if (definition.Key == "side-panel-tabs") OpenSidePanelTabs();
                else OpenStatusSegments();
                return;
            case FuiSettingKind.KeyBinding when definition.KeyAction is { } action:
                BeginKeyCapture(action);
                return;
            case FuiSettingKind.Number:
            case FuiSettingKind.Text:
                BeginSettingEdit(definition, query, categoryId);
                return;
            default:
                var next = FuiSettingCatalog.Cycle(_settings, definition);
                ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                OpenSettings(query, categoryId, definition.Key);
                return;
        }
    }

    private void ToggleSetting(string key, bool preserveScroll = false, int? anchorRow = null)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        var next = FuiSettingCatalog.Cycle(_settings, definition);
        ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}",
            preserveScroll: preserveScroll || key is "expand-tools" or "show-thinking",
            anchorRow: anchorRow);
    }

    private void ToggleDetailedTools() =>
        SetSetting("expand-tools", _settings.ToolDetail == "detailed" ? "collapsed" : "detailed",
            announce: true, preserveScroll: true);

    private void ToggleCompactTools() =>
        SetSetting("expand-tools", _settings.ToolDetail == "compact" ? "collapsed" : "compact",
            announce: true, preserveScroll: true);

    private void SetSetting(string key, string value, bool announce, bool preserveScroll = false, int? anchorRow = null)
    {
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知设置：{key}");
            return;
        }
        var next = FuiSettingCatalog.Set(_settings, definition, value);
        ApplySettings(next, announce ? $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}" : null,
            preserveScroll: preserveScroll, anchorRow: anchorRow);
    }

    private void ApplySettings(FuiSettings next, string? notice, bool preserveScroll = false, int? anchorRow = null)
    {
        var result = _settingsStore.Update(_ => next);
        if (!result.Ok)
        {
            Error(result.Error ?? "设置未保存。");
            return;
        }
        SyncLiveSettingsState(_settingsStore.Current);
        if (preserveScroll)
        {
            RequestScrollAnchor(anchorRow);
            if (notice is { Length: > 0 }) _status = notice;
            return;
        }
        if (notice is { Length: > 0 }) Info(notice);
    }

    private void SyncLiveSettingsState(FuiSettings updated)
    {
        var vimChanged = _settings.VimMode != updated.VimMode;
        _settings = updated;
        var toolGlobalChanged = _expandTools != _settings.ExpandTools ||
            _detailedTools != string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _expandTools = _settings.ExpandTools;
        _detailedTools = string.Equals(_settings.ToolDetail, "detailed", StringComparison.Ordinal);
        _showThinking = _settings.ShowThinking;
        _planDockMode = _settings.PlanDockMode;
        _sidePanelOpen = _settings.SidePanelOpen;
        _sidePanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _settings.SidePanelId);
        _sidePanelRatio = _settings.SidePanelRatio;
        _sidePanelTimeline = _settings.SidePanelTimeline;
        _rightPanelOpen = _settings.RightPanelOpen;
        _rightPanelId = FuiSidePanelCatalog.NormalizeId(SidebarRegistry, _settings.RightPanelId);
        _rightPanelRatio = _settings.RightPanelRatio;
        _rightPanelTimeline = _settings.RightPanelTimeline;
        if (!_sidePanelOpen) _sidePanelFocused = false;
        if (!_rightPanelOpen) _rightPanelFocused = false;
        if (toolGlobalChanged) _toolOverrides.Clear();
        if (vimChanged)
        {
            _composer.SetVimEnabled(_settings.VimMode);
            CloseCompletion();
        }
        if (_settings.EmojiAutocomplete != "auto") CloseCompletion();
        EnsureSidebarPanelData();
        Dirty = true;
    }

    private static bool IsSessionLockKey(string key) =>
        string.Equals(key, FuFuCode.Core.Backend.CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, FuFuCode.Core.Backend.CapabilityRegistry.SessionPlan, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, FuFuCode.Core.Backend.CapabilityRegistry.SessionDirectories, StringComparison.OrdinalIgnoreCase);

}
