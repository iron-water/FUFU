namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void BeginSettingEdit(FuiSettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Key == "title-model"
            ? _settings.TitleModel
            : definition.Read(_settings);
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginFumoSettingEdit(FuiFumoSettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Read(CurrentFumoSettings());
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "fumo-setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginSecuritySettingEdit(FuiSecuritySettingDefinition definition, string returnQuery, string? returnCategory = null)
    {
        ClosePicker();
        var rawCurrent = definition.Read(CurrentSecuritySettings());
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new(
            "security-setting",
            definition.Label,
            definition.InputHint ?? "输入新值后按 Enter 保存，Esc 取消",
            definition.Key,
            returnQuery,
            savedDraft,
            returnCategory);
        _composer.Replace(rawCurrent, rawCurrent.Length);
        _status = $"✎ 编辑 {definition.Label}（{definition.InputHint ?? "Enter 保存 · Esc 取消"}）";
        Dirty = true;
    }

    private void BeginRenameEdit()
    {
        if (_active is not IFuiWorkbenchSession)
        {
            Error("当前会话不支持重命名。");
            return;
        }
        if (_busy || _job is not null)
        {
            Error("请在回合结束后再重命名会话。");
            return;
        }
        ClosePicker();
        var current = CurrentSessionTitle ?? "";
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new("rename", "重命名会话", "输入新名称后按 Enter 保存，Esc 取消", null, null, savedDraft);
        _composer.Replace(current, current.Length);
        _status = "✎ 重命名会话（Enter 保存 · Esc 取消）";
        Dirty = true;
    }

    private void BeginSteerEdit()
    {
        if (!_busy)
        {
            Error("仅能向运行中的回合插话。");
            return;
        }
        ClosePicker();
        var savedDraft = _composer.ExportDraft();
        _inlineEdit = new("steer", "插话内容", "输入插话内容后按 Enter 发送，Esc 取消", null, null, savedDraft);
        _composer.Clear();
        _status = "✎ 输入插话内容（Enter 发送 · Esc 取消）";
        Dirty = true;
    }

    private bool HandleInlineEditKey(ConsoleKeyInfo key, int viewportRows)
    {
        if (_inlineEdit is not { } edit) return false;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (key.Key == ConsoleKey.Escape || (ctrl && key.Key == ConsoleKey.C && !_composer.HasSelection))
        {
            CancelInlineEdit();
            return true;
        }
        if (key.Key == ConsoleKey.Enter && !key.Modifiers.HasFlag(ConsoleModifiers.Alt))
        {
            SubmitInlineEdit();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.V)
        {
            PasteClipboardText();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.C && _composer.HasSelection)
        {
            CopyComposerSelection();
            return true;
        }
        if (ctrl && key.Key == ConsoleKey.X && _composer.HasSelection)
        {
            CutComposerSelection();
            return true;
        }
        _composer.Edit(key, Math.Max(1, viewportRows - 1), ComposerWrapWidth);
        Dirty = true;
        return true;
    }

    private void CancelInlineEdit(bool reopenSettings = true)
    {
        if (_inlineEdit is not { } edit) return;
        _inlineEdit = null;
        _composer.ImportDraft(edit.SavedDraft);
        _status = "已取消编辑";
        if (reopenSettings && edit.Kind is "setting" or "fumo-setting" or "security-setting" or "surface-control" or "setting-bound")
            OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, edit.SettingKey);
        Dirty = true;
    }

    private void SubmitInlineEdit()
    {
        if (_inlineEdit is not { } edit) return;
        var raw = (_composer.HasAtoms ? _composer.ExpandText() : _composer.Text).Trim();
        switch (edit.Kind)
        {
            case "labmem" when _labmemEdit is { } command:
                SubmitLabmemInlineEdit(edit, raw, command);
                return;
            case "setting" when edit.SettingKey is { } key && FuiSettingCatalog.Find(key) is { } definition:
                try
                {
                    var next = FuiSettingCatalog.Set(_settings, definition, raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, definition.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "fumo-setting" when edit.SettingKey is { } fumoKey && FuiFumoSettingsCatalog.Find(fumoKey) is { } fumoDef:
                try
                {
                    var preview = fumoDef.Apply(CurrentFumoSettings(), raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    if (ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}"))
                        OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, fumoDef.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "security-setting" when edit.SettingKey is { } secKey && FuiSecuritySettingsCatalog.Find(secKey) is { } secDef:
                try
                {
                    var preview = secDef.Apply(CurrentSecuritySettings(), raw);
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    if (ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}"))
                        OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, secDef.Key);
                }
                catch (ArgumentException ex)
                {
                    _status = "输入无效：" + ex.Message;
                    Error(ex.Message);
                }
                return;
            case "surface-control" when edit.SettingKey is { } surfKey:
                if (ApplySurfaceControl(surfKey, raw, FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(surfKey, out var surfEntry) ? surfEntry.Title : surfKey))
                {
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, surfKey);
                }
                return;
            case "setting-bound" when edit.SettingKey is { } boundKey:
            {
                if (!FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(boundKey, out var def) || !def.Lockable)
                {
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    return;
                }
                if (!FuFuCode.Core.Backend.PermissionLockBound.TryParseHumanSpec(raw, def.Schema, out var state, out var bound, out var parseErr))
                {
                    _status = "输入无效：" + parseErr;
                    Error(parseErr);
                    return;
                }
                if (ApplyKeyLockSpec(def.Key, state, bound, ResolveLockDisplayLabel(def.Key)))
                {
                    _inlineEdit = null;
                    _composer.ImportDraft(edit.SavedDraft);
                    OpenSettings(edit.ReturnQuery ?? "", edit.ReturnCategory, def.Key);
                }
                return;
            }
            case "surface-input" when edit.SettingKey is { } surfTarget:
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                var parts = surfTarget.Split('|', 2);
                if (parts.Length == 2)
                    ExecuteSurfaceActionAsync(parts[0], parts[1], raw);
                Dirty = true;
                return;
            case "rename":
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                if (raw.Length == 0)
                {
                    _status = "名称为空，未修改";
                    Dirty = true;
                    return;
                }
                if (FuiCommands.Get("rename") is { } renameCmd && CanRun(renameCmd, raw))
                    Run(renameCmd, raw);
                return;
            case "steer":
                _inlineEdit = null;
                _composer.ImportDraft(edit.SavedDraft);
                if (raw.Length == 0)
                {
                    _status = "插话为空，已取消";
                    Dirty = true;
                    return;
                }
                if (FuiCommands.Get("steer") is { } steerCmd && CanRun(steerCmd, raw))
                    Run(steerCmd, raw);
                return;
            default:
                CancelInlineEdit();
                return;
        }
    }

    private void BeginKeyCapture(string action)
    {
        if (FuiKeyBindingCatalog.Find(action) is not { } definition)
        {
            Error($"未知按键动作：{action}");
            return;
        }
        ClosePicker();
        _keyCaptureAction = action;
        _status = "等待按键";
        Info($"按下“{definition.Label}”的新按键；Esc 取消。");
        Dirty = true;
    }

    private void CaptureKey(ConsoleKeyInfo key)
    {
        var action = _keyCaptureAction!;
        if (key.Key == ConsoleKey.Escape && key.Modifiers == 0)
        {
            _keyCaptureAction = null;
            _status = "就绪";
            Info("按键绑定未修改。");
            return;
        }
        if (MouseInput.IsRoutedKey(key.Key)) return;
        if (!FuiKeyChord.TryFromKey(key, out var chord, out var shapeError))
        {
            Error($"按键未绑定：{shapeError}");
            return;
        }
        if (!FuiKeyBindingCatalog.TrySet(_settings, action, chord, out var next, out var error))
        {
            Error($"按键未绑定：{error}");
            return;
        }

        var name = FuiKeyBindingCatalog.Find(action)!.Label;
        var result = _settingsStore.Update(_ => next);
        if (!result.Ok)
        {
            Error(result.Error ?? "按键设置未保存。");
            return;
        }
        _settings = _settingsStore.Current;
        _keyCaptureAction = null;
        _status = "就绪";
        Info($"{name}：{chord.Format()}（已保存）");
        Dirty = true;
    }
}
