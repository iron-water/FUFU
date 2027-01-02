using Fumo.Kernel;
using Fumo.Security;
namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private bool ApplyBrowserSetting(FuiBrowserSettingDefinition def, string rawValue, bool statusOnly = false)
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            Error("未连接数据根，无法写入 browser-settings.json。");
            return false;
        }
        try
        {
            var beforeRaw = FuiBrowserSettingsCatalog.ReadRawValue(FuiBrowserSettingsCatalog.ReadDocument(root), def);
            var formatted = FuiBrowserSettingsCatalog.WriteValue(root, def, rawValue);
            var afterRaw = FuiBrowserSettingsCatalog.ReadRawValue(FuiBrowserSettingsCatalog.ReadDocument(root), def);
            if (TryGetPermissionLockStore() is { } lockStore)
                FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, def.Key, beforeRaw, afterRaw);
            var msg = $"{def.Label}：{formatted}";
            if (statusOnly) _status = msg;
            else Info(msg);
            Dirty = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
    }

    private static FuiChoiceControl? BuildSettingControl(FuiSettings settings, FuiSettingDefinition definition) =>
        definition.Kind switch
        {
            FuiSettingKind.Toggle => new(FuiChoiceControlKind.Toggle,
                BoolValue: string.Equals(definition.Read(settings), "true", StringComparison.Ordinal),
                SettingKey: definition.Key),
            FuiSettingKind.Choice => new(FuiChoiceControlKind.Choice,
                ValueLabel: definition.Options.FirstOrDefault(o => o.Value == definition.Read(settings))?.Label
                    ?? definition.Read(settings),
                SettingKey: definition.Key),
            FuiSettingKind.Number => definition.Key switch
            {
                "wheel-lines" => new(FuiChoiceControlKind.Slider, NumericValue: settings.WheelLines,
                    Min: 0, Max: 20, Step: 1, CoarseStep: 5,
                    ValueLabel: settings.WheelLines == 0 ? "自动" : $"{settings.WheelLines}行",
                    SettingKey: definition.Key),
                "auto-title-interval" => new(FuiChoiceControlKind.Slider, NumericValue: settings.AutoTitleInterval,
                    Min: 1, Max: 20, Step: 1, CoarseStep: 2,
                    ValueLabel: settings.AutoTitleInterval == 1 ? "每轮" : $"每{settings.AutoTitleInterval}轮",
                    SettingKey: definition.Key),
                "timeline-page-size" => new(FuiChoiceControlKind.Slider, NumericValue: settings.TimelinePageSize,
                    Min: 6, Max: 40, Step: 1, CoarseStep: 4,
                    ValueLabel: $"{settings.TimelinePageSize}轮",
                    SettingKey: definition.Key),
                "large-paste-lines" => new(FuiChoiceControlKind.Slider, NumericValue: settings.LargePasteLines,
                    Min: 20, Max: 2000, Step: 10, CoarseStep: 100,
                    ValueLabel: $"{settings.LargePasteLines}",
                    SettingKey: definition.Key),
                "max-draft-rows" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MaxDraftRows,
                    Min: 2, Max: 16, Step: 1, CoarseStep: 2,
                    ValueLabel: $"{settings.MaxDraftRows}行",
                    SettingKey: definition.Key),
                "left-panel-ratio" => new(FuiChoiceControlKind.Slider, NumericValue: Math.Round(settings.SidePanelRatio * 100),
                    Min: 16, Max: 55, Step: 1, CoarseStep: 5,
                    ValueLabel: $"{Math.Round(settings.SidePanelRatio * 100):0}%",
                    SettingKey: definition.Key),
                "right-panel-ratio" => new(FuiChoiceControlKind.Slider, NumericValue: Math.Round(settings.RightPanelRatio * 100),
                    Min: 16, Max: 55, Step: 1, CoarseStep: 5,
                    ValueLabel: $"{Math.Round(settings.RightPanelRatio * 100):0}%",
                    SettingKey: definition.Key),
                "math-scale" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MathScale,
                    Min: 0.4, Max: 2.5, Step: 0.05, CoarseStep: 0.2,
                    ValueLabel: $"{settings.MathScale:0.##}×",
                    SettingKey: definition.Key),
                "math-brightness" => new(FuiChoiceControlKind.Slider, NumericValue: settings.MathBrightness,
                    Min: 0.8, Max: 1.6, Step: 0.05, CoarseStep: 0.15,
                    ValueLabel: $"{settings.MathBrightness:0.##}",
                    SettingKey: definition.Key),
                _ => null
            },
            _ => null
        };

    private bool AdjustSettingInline(string key, int direction, bool coarse = false, double? sliderRatio = null)
    {
        if (_pickerAction is { Length: > 0 } boundAct &&
            boundAct.StartsWith("bound-enum:", StringComparison.Ordinal) &&
            FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(boundAct["bound-enum:".Length..], out var boundDef))
        {
            return ToggleBoundEnumOption(boundDef, key);
        }
        if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var surfEntry) &&
            surfEntry.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
        {
            var controls = CurrentSurfaceControls();
            var editor = FuFuCode.Core.Backend.CapabilityRegistry.InferEditor(surfEntry);
            string nextRaw;
            if (editor == "toggle")
            {
                var cur = controls.Read(surfEntry.Key) is true;
                var nextBool = direction == 0 ? !cur : direction > 0;
                nextRaw = nextBool ? "true" : "false";
            }
            else if (editor == "choice" && surfEntry.Ui?.ChoiceItems is { Count: > 0 } choices)
            {
                var cur = controls.Read(surfEntry.Key)?.ToString() ?? "";
                var idx = 0;
                for (var i = 0; i < choices.Count; i++)
                {
                    if (string.Equals(choices[i].Value, cur, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                }
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                nextRaw = choices[(idx + delta + choices.Count) % choices.Count].Value;
            }
            else
            {
                return false;
            }
            if (!ApplySurfaceControl(surfEntry.Key, nextRaw, surfEntry.Title, statusOnly: true))
                return false;
            RefreshSettingsPickerInPlace();
            return true;
        }
        if (_pickerAction == "extension-detail")
            return AdjustExtensionSettingInline(key, direction);
        if (_pickerAction == "status-segments")
        {
            ApplySettings(FuiStatusSegmentCatalog.Toggle(_settings, key), null);
            _picker?.ReplaceChoices(StatusSegmentChoices());
            _status = "已更新状态栏分段";
            Dirty = true;
            return true;
        }
        if (_pickerAction == "side-panel-tabs")
        {
            var nextTabs = FuiSidePanelCatalog.ToggleVisibleTab(_settings, SidebarRegistry, key);
            if (ReferenceEquals(nextTabs, _settings))
            {
                _status = "侧栏至少需保留 1 个可见页签";
                Dirty = true;
                return true;
            }
            ApplySettings(nextTabs, null);
            _picker?.ReplaceChoices(SidePanelTabChoices());
            _status = "已更新侧栏可见页签";
            Dirty = true;
            return true;
        }
        if (key.StartsWith(RenderExtPrefix, StringComparison.Ordinal))
        {
            ToggleRenderExtension(key[RenderExtPrefix.Length..], reopenCategory: _settingsCategory);
            return true;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
            return AdjustFumoSettingInline(fumoDef, direction, coarse, sliderRatio);
        if (FuiTeamSettingsCatalog.Find(key) is { } teamDef)
        {
            var nextTeam = FuiTeamSettingsCatalog.Cycle(CurrentTeamReportSettings(), teamDef, direction);
            if (!ApplyTeamReportSettings(_ => nextTeam, $"{teamDef.Label}：{teamDef.FormatValue(nextTeam)}", statusOnly: true))
                return false;
            if (_picker is not null && _pickerAction == "settings")
                _picker.ReplaceChoices(CurrentSettingsChoices());
            Dirty = true;
            return true;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
            return AdjustSecuritySettingInline(secDef, direction);
        if (FuiBrowserSettingsCatalog.Find(key) is { } browserDef)
        {
            var doc = FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot());
            var nextRaw = FuiBrowserSettingsCatalog.CycleValue(doc, browserDef, direction);
            if (!ApplyBrowserSetting(browserDef, nextRaw, statusOnly: true))
                return false;
            RefreshSettingsPickerInPlace();
            return true;
        }
        if (IsSessionLockKey(key))
        {
            var currentLocked = IsKeyLocked(key);
            var targetLocked = direction == 0 ? !currentLocked : direction > 0;
            if (targetLocked == currentLocked && direction != 0) return true;
            if (!ApplyKeyLock(key, targetLocked, ResolveLockDisplayLabel(key), statusOnly: true))
                return false;
            RefreshSettingsPickerInPlace();
            return true;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition || definition.Apply is null)
            return false;

        FuiSettings next;
        switch (definition.Kind)
        {
            case FuiSettingKind.Toggle:
                var currentBool = string.Equals(definition.Read(_settings), "true", StringComparison.Ordinal);
                var targetBool = direction == 0 ? !currentBool : direction > 0;
                if (targetBool == currentBool && direction != 0) return true;
                next = definition.Apply(_settings, targetBool ? "true" : "false");
                break;

            case FuiSettingKind.Choice when FuiSettingCatalog.OptionsFor(definition, _dataRoot) is { Count: > 0 } choiceOptions:
                var curVal = definition.Read(_settings);
                var idx = choiceOptions.FindIndex(o => string.Equals(o.Value, curVal, StringComparison.OrdinalIgnoreCase));
                if (idx < 0) idx = 0;
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + choiceOptions.Count) % choiceOptions.Count;
                next = definition.Apply(_settings, choiceOptions[nextIdx].Value);
                break;

            case FuiSettingKind.Number when BuildSettingControl(_settings, definition) is { Kind: FuiChoiceControlKind.Slider } slider:
                double raw;
                if (sliderRatio is { } ratio)
                {
                    raw = slider.Min + (slider.Max - slider.Min) * Math.Clamp(ratio, 0.0, 1.0);
                }
                else
                {
                    var step = coarse ? slider.CoarseStep : slider.Step;
                    raw = slider.NumericValue + step * Math.Sign(direction == 0 ? 1 : direction);
                }
                var snapped = Math.Clamp(slider.Min + Math.Round((Math.Clamp(raw, slider.Min, slider.Max) - slider.Min) / slider.Step) * slider.Step,
                    slider.Min, slider.Max);
                var formatted = definition.Key is "left-panel-ratio" or "right-panel-ratio"
                    ? $"{Math.Round(snapped):0}%"
                    : slider.Step < 1.0
                        ? Math.Round(snapped, 2).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
                        : Math.Round(snapped).ToString(System.Globalization.CultureInfo.InvariantCulture);
                next = FuiSettingCatalog.Set(_settings, definition, formatted);
                break;

            default:
                return false;
        }

        ApplySettings(next, null);
        _status = $"{definition.Label}：{FuiSettingCatalog.GroupValue(_settings, definition)}";
        if (IsSoundSettingKey(definition.Key))
            PreviewSound(definition.Read(_settings));
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private bool AdjustFumoSettingInline(FuiFumoSettingDefinition def, int direction, bool coarse, double? sliderRatio)
    {
        var current = CurrentFumoSettings();
        Fumo.Kernel.FumoSettings next;
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var currentBool = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                var targetBool = direction == 0 ? !currentBool : direction > 0;
                if (targetBool == currentBool && direction != 0) return true;
                next = def.Apply(current, targetBool ? "true" : "false");
                break;

            case FuiSettingKind.Choice:
                var options = def.OptionsFor(current);
                if (options.Count == 0) return false;
                var curVal = def.Read(current);
                var idx = 0;
                for (var i = 0; i < options.Count; i++)
                {
                    if (string.Equals(options[i].Value, curVal, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                var delta = direction == 0 ? 1 : Math.Sign(direction);
                var nextIdx = (idx + delta + options.Count) % options.Count;
                next = def.Apply(current, options[nextIdx].Value);
                break;

            case FuiSettingKind.Number when FuiFumoSettingsCatalog.BuildControl(current, def) is { Kind: FuiChoiceControlKind.Slider } slider:
                double raw;
                if (sliderRatio is { } ratio)
                    raw = slider.Min + (slider.Max - slider.Min) * Math.Clamp(ratio, 0.0, 1.0);
                else
                    raw = slider.NumericValue + (coarse ? slider.CoarseStep : slider.Step) * Math.Sign(direction == 0 ? 1 : direction);
                var snapped = Math.Clamp(
                    slider.Min + Math.Round((Math.Clamp(raw, slider.Min, slider.Max) - slider.Min) / slider.Step) * slider.Step,
                    slider.Min, slider.Max);
                next = def.Apply(current, Math.Round(snapped).ToString(System.Globalization.CultureInfo.InvariantCulture));
                break;

            default:
                return false;
        }

        if (!ApplyFumoSettings(_ => next, $"{def.Label}：{def.FormatValue(next)}", statusOnly: true))
            return false;
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private bool AdjustSecuritySettingInline(FuiSecuritySettingDefinition def, int direction)
    {
        var current = CurrentSecuritySettings();
        Fumo.Security.SecuritySettings next;
        switch (def.Kind)
        {
            case FuiSettingKind.Toggle:
                var curBool = string.Equals(def.Read(current), "true", StringComparison.Ordinal);
                var target = direction == 0 ? !curBool : direction > 0;
                if (target == curBool) return false;
                next = def.Apply(current, target ? "true" : "false");
                break;
            case FuiSettingKind.Choice when def.Options.Count > 0:
                var curVal = def.Read(current);
                var idx = 0;
                for (var i = 0; i < def.Options.Count; i++)
                {
                    if (string.Equals(def.Options[i].Value, curVal, StringComparison.OrdinalIgnoreCase))
                    {
                        idx = i;
                        break;
                    }
                }
                var step = direction == 0 ? 1 : direction > 0 ? 1 : -1;
                var nextIdx = (idx + step + def.Options.Count) % def.Options.Count;
                next = def.Apply(current, def.Options[nextIdx].Value);
                break;
            default:
                return false;
        }
        if (!ApplySecuritySettings(_ => next, $"{def.Label}：{def.FormatValue(next)}", statusOnly: true))
            return false;
        if (_picker is not null && _pickerAction == "settings")
            _picker.ReplaceChoices(CurrentSettingsChoices());
        Dirty = true;
        return true;
    }

    private void HandleSecurityAction(string action, string query, string? categoryId)
    {
        switch (action)
        {
            case "view-audit":
                OpenSecurityAuditPicker(query, categoryId);
                return;
            case "load-presets":
                ApplySecuritySettings(s =>
                {
                    var existing = new HashSet<string>(s.FileRules.Select(r => r.Pattern), StringComparer.OrdinalIgnoreCase);
                    var added = Fumo.Security.SecuritySettings.SensitiveFileRulePresets
                        .Where(r => !existing.Contains(r.Pattern)).ToArray();
                    return added.Length == 0 ? s : s with { FileRules = s.FileRules.Concat(added).ToArray() };
                }, "已载入常用敏感路径预设");
                break;
            case "clear-always-allow":
                if (EffectiveDataRoot() is { Length: > 0 } root)
                {
                    FuFuCode.Core.Security.ApprovalRuleStore.Clear(root);
                    Info("已清空始终允许放行表");
                }
                break;
            case "reset-security":
                ApplySecuritySettings(FuFuCode.Core.Security.SecurityPolicyKeys.ResetSecurityRulesOnly, "已重置安全防护规则（保留授权与隔离）");
                break;
            default:
                return;
        }
        OpenSettings(query, categoryId);
    }

    private bool HandlePickerControlClick(PickerControlHit hit, int chatCol, out bool startSliderDrag, double? timestampMs = null)
    {
        startSliderDrag = false;
        if (_picker is null) return false;
        _picker.SelectIndex(hit.ItemIndex);
        switch (hit.Kind)
        {
            case PickerControlHitKind.Toggle:
            case PickerControlHitKind.Checkbox:
                return AdjustSettingInline(hit.SettingKey, 0);
            case PickerControlHitKind.ChoicePrev:
            case PickerControlHitKind.SliderMinus:
                return AdjustSettingInline(hit.SettingKey, -1);
            case PickerControlHitKind.ChoiceNext:
            case PickerControlHitKind.SliderPlus:
                return AdjustSettingInline(hit.SettingKey, 1);
            case PickerControlHitKind.SliderTrack:
                startSliderDrag = true;
                var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
                var ratio = (chatCol - hit.StartCol) / (double)span;
                return AdjustSettingInline(hit.SettingKey, 0, sliderRatio: ratio);
            case PickerControlHitKind.DetailOption when hit.SettingKey.StartsWith("effort:", StringComparison.Ordinal):
                return HandleModelEffortDetailClick(hit.SettingKey["effort:".Length..], timestampMs);
            case PickerControlHitKind.DetailOption when hit.SettingKey.StartsWith("tool-badge:", StringComparison.Ordinal):
                return HandleToolsHubDetailClick(hit.SettingKey["tool-badge:".Length..]);
            default:
                return false;
        }
    }

    private void HandlePickerSliderDrag(PickerControlHit hit, int chatCol)
    {
        if (hit.Kind != PickerControlHitKind.SliderTrack) return;
        var span = Math.Max(1, hit.EndCol - hit.StartCol - 1);
        var ratio = (chatCol - hit.StartCol) / (double)span;
        AdjustSettingInline(hit.SettingKey, 0, sliderRatio: ratio);
    }
}
