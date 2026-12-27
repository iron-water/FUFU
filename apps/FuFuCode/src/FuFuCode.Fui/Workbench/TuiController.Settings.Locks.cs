using Fumo.Kernel;
namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private bool ToggleSettingLockInline(string key, bool projectScope = false)
    {
        FuFuCode.Core.Backend.RegistryEntry def;
        if (TryGetPermissionLockStore() is { } locks)
        {
            try { def = locks.RequireLockable(key); }
            catch (ArgumentException) { return false; }
        }
        else if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var resolved) || !resolved.Lockable)
        {
            return false;
        }
        else
        {
            def = resolved;
        }
        var res = ResolveKeyLockResolution(def.Key);
        Fumo.Kernel.PermissionLockState nextState;
        bool effectiveProjectScope;
        if (projectScope)
        {
            var hasProjectLock = !res.IsFree && string.Equals(res.Layer, "project", StringComparison.OrdinalIgnoreCase);
            nextState = hasProjectLock ? Fumo.Kernel.PermissionLockState.Free : Fumo.Kernel.PermissionLockState.Locked;
            effectiveProjectScope = true;
        }
        else
        {
            nextState = res.IsFree
                ? Fumo.Kernel.PermissionLockState.Locked
                : Fumo.Kernel.PermissionLockState.Free;
            effectiveProjectScope = nextState == Fumo.Kernel.PermissionLockState.Free &&
                                    string.Equals(res.Layer, "project", StringComparison.OrdinalIgnoreCase) &&
                                    !string.IsNullOrWhiteSpace(TryGetPermissionLockStore()?.ProjectFilePath);
        }
        if (!ApplyKeyLockSpec(def.Key, nextState, bound: null, ResolveLockDisplayLabel(def.Key), statusOnly: true, projectScope: effectiveProjectScope))
            return false;
        RefreshSettingsPickerInPlace();
        return true;
    }

    private bool BeginSettingBoundEdit(string key, string returnQuery, string? returnCategory)
    {
        if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var def) || !def.Lockable)
        {
            _status = "当前条目不支持设置范围锁。";
            Dirty = true;
            return false;
        }
        if (!SupportsRangeLock(def.Schema))
        {
            _status = $"「{ResolveLockDisplayLabel(def.Key)}」仅支持开关锁（Ctrl+L），不支持范围锁。";
            Dirty = true;
            return false;
        }
        var label = ResolveLockDisplayLabel(def.Key);
        if (def.Schema is { ValueKind: System.Text.Json.JsonValueKind.Object } schema &&
            schema.TryGetProperty("enum", out var enumArr) && enumArr.ValueKind == System.Text.Json.JsonValueKind.Array &&
            enumArr.GetArrayLength() >= 2)
        {
            _boundPickerReturnQuery = returnQuery;
            _boundPickerReturnCategory = returnCategory;
            OpenBoundEnumPicker(def, label);
            return true;
        }

        ClosePicker();
        var currentRes = ResolveKeyLockResolution(def.Key);
        var initial = currentRes.IsLocked ? "locked"
            : currentRes.IsBounded && currentRes.Bound is { } b ? FuFuCode.Core.Backend.PermissionLockBound.Format(b)
            : "";
        var savedDraft = _composer.ExportDraft();
        var hint = "输入范围：min..max / >=min / <=max / enum:a,b / locked / null（Enter 保存 · Esc 取消）";
        _inlineEdit = new("setting-bound", $"{label} · 范围锁", hint, def.Key, returnQuery, savedDraft, returnCategory);
        _composer.Replace(initial, initial.Length);
        _status = $"✎ 设置 {label} 范围锁（{hint}）";
        Dirty = true;
        return true;
    }

    private void OpenBoundEnumPicker(FuFuCode.Core.Backend.RegistryEntry def, string label)
    {
        OpenPicker("bound-enum:" + def.Key, $"范围锁 › {label}", BuildBoundEnumChoices(def),
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "Space/←→ 切换允许值（全选即自动解锁）· Enter 执行动作 · Esc 返回设置"));
    }

    private IReadOnlyList<FuiChoice> BuildBoundEnumChoices(FuFuCode.Core.Backend.RegistryEntry def)
    {
        var res = ResolveKeyLockResolution(def.Key);
        var allowed = res.IsBounded && res.Bound is { ValueKind: System.Text.Json.JsonValueKind.Object } rb &&
                      rb.TryGetProperty("enum", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : null;
        var list = new List<FuiChoice>
        {
            new("back", "← 返回设置"),
            new("free", "恢复完全自由 (Free)", "清除所有锁定与范围限制"),
            new("locked", "完全锁定 (Locked)", "完全禁止模型改动，仅人类可解锁"),
        };
        if (def.Schema is { ValueKind: System.Text.Json.JsonValueKind.Object } schema &&
            schema.TryGetProperty("enum", out var enumArr) && enumArr.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            foreach (var item in enumArr.EnumerateArray())
            {
                if (item.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                var val = item.GetString()!;
                var checkedVal = !res.IsLocked && (allowed is null || allowed.Contains(val));
                var display = def.Ui?.ChoiceItems?.FirstOrDefault(c => string.Equals(c.Value, val, StringComparison.OrdinalIgnoreCase))?.Label ?? val;
                list.Add(new("opt:" + val, display, $"允许模型选择 {display} ({val})")
                {
                    Control = new FuiChoiceControl(FuiChoiceControlKind.Checkbox, BoolValue: checkedVal, SettingKey: val)
                });
            }
        }
        return list;
    }

    private void ApplyBoundEnumChoice(string key, string actionValue)
    {
        if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var def)) return;
        var label = ResolveLockDisplayLabel(def.Key);
        if (actionValue == "back")
        {
            OpenSettings(_boundPickerReturnQuery ?? "", _boundPickerReturnCategory, def.Key);
            return;
        }
        if (actionValue == "free")
        {
            ApplyKeyLockSpec(def.Key, Fumo.Kernel.PermissionLockState.Free, null, label, statusOnly: true);
            OpenBoundEnumPicker(def, label);
            return;
        }
        if (actionValue == "locked")
        {
            ApplyKeyLockSpec(def.Key, Fumo.Kernel.PermissionLockState.Locked, null, label, statusOnly: true);
            OpenBoundEnumPicker(def, label);
            return;
        }
        if (actionValue.StartsWith("opt:", StringComparison.Ordinal))
        {
            ToggleBoundEnumOption(def, actionValue["opt:".Length..]);
            OpenBoundEnumPicker(def, label);
        }
    }

    private bool ToggleBoundEnumOption(FuFuCode.Core.Backend.RegistryEntry def, string optionValue)
    {
        if (def.Schema is not { ValueKind: System.Text.Json.JsonValueKind.Object } schema ||
            !schema.TryGetProperty("enum", out var enumArr) || enumArr.ValueKind != System.Text.Json.JsonValueKind.Array)
            return false;
        var all = enumArr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).ToArray();
        var res = ResolveKeyLockResolution(def.Key);
        var current = res.IsLocked ? [] : res.IsBounded && res.Bound is { ValueKind: System.Text.Json.JsonValueKind.Object } rb &&
                      rb.TryGetProperty("enum", out var arr) && arr.ValueKind == System.Text.Json.JsonValueKind.Array
            ? arr.EnumerateArray().Where(e => e.ValueKind == System.Text.Json.JsonValueKind.String).Select(e => e.GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : all.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (!current.Remove(optionValue)) current.Add(optionValue);
        var ordered = all.Where(a => current.Contains(a)).ToArray();
        var label = ResolveLockDisplayLabel(def.Key);
        if (ordered.Length == 0)
            ApplyKeyLockSpec(def.Key, Fumo.Kernel.PermissionLockState.Locked, null, label, statusOnly: true);
        else if (ordered.Length == all.Length)
            ApplyKeyLockSpec(def.Key, Fumo.Kernel.PermissionLockState.Free, null, label, statusOnly: true);
        else
            ApplyKeyLockSpec(def.Key, Fumo.Kernel.PermissionLockState.Bounded,
                System.Text.Json.JsonSerializer.SerializeToElement(new { @enum = ordered }), label, statusOnly: true);
        _picker?.ReplaceChoices(BuildBoundEnumChoices(def));
        Dirty = true;
        return true;
    }

    private bool TrySetSettingBound(string key, string rawValue, bool projectScope = false)
    {
        try
        {
            var def = TryGetPermissionLockStore() is { } locks
                ? locks.RequireLockable(key)
                : FuFuCode.Core.Backend.CapabilityRegistry.RequireLockable(key);
            if (!FuFuCode.Core.Backend.PermissionLockBound.TryParseHumanSpecForEntry(rawValue, def, out var state, out var bound, out var err))
            {
                Error(err);
                return true;
            }
            ApplyKeyLockSpec(def.Key, state, bound, ResolveLockDisplayLabel(def.Key), projectScope: projectScope);
            return true;
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return true;
        }
    }

    private bool TrySetSettingLock(string key, string rawValue, bool projectScope = false)
    {
        FuFuCode.Core.Backend.RegistryEntry def;
        bool locked;
        try
        {
            def = TryGetPermissionLockStore() is { } locks
                ? locks.RequireLockable(key)
                : FuFuCode.Core.Backend.CapabilityRegistry.RequireLockable(key);
            locked = FuFuCode.Core.Security.SecurityPolicyKeys.ParseBool(rawValue, def.Key + ".locked");
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
            return true;
        }
        ApplyKeyLock(def.Key, locked, ResolveLockDisplayLabel(def.Key), projectScope: projectScope);
        return true;
    }
}
