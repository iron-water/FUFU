using Fumo;
using Fumo.Kernel;
using Fumo.Security;
namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void RunSettingsCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenSettings();
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "config":
                RunConfigCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "show" or "list" or "path" or "reload" or "export" or "reset" or "set":
                RunConfigCommand(trimmed);
                return;
            case "theme":
                if (parts.Length == 1) OpenTheme();
                else SetSetting("theme", parts[1].ToLowerInvariant(), announce: true, preserveScroll: true);
                return;
            case "border-color" or "border" or "line-color":
                if (parts.Length == 1) OpenBorderColor();
                else ApplyConfigSet("border-color", parts[1]);
                return;
            case "keys":
                OpenKeys();
                return;
            case "title-model":
                OpenTitleModel(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "vim":
                if (parts.Length == 1) ToggleSetting("vim-mode");
                else SetSetting("vim-mode", parts[1], announce: true, preserveScroll: true);
                return;
            case "thoughts":
                if (parts.Length == 1) ToggleSetting("show-thinking");
                else SetSetting("show-thinking", parts[1], announce: true, preserveScroll: true);
                return;
            case "math-syntax" or "math":
                RunMathSyntaxCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "math-size" or "math-scale":
                RunMathSizeCommand(parts.Length > 1 ? trimmed[parts[0].Length..].Trim() : "");
                return;
            case "render-max":
                ApplyRenderPresetAndNotify("max", reopenCategory: null);
                return;
            case "render" or "rendering" or "渲染":
                if (parts.Length == 1) OpenSettings(categoryId: FuFuCode.Core.SettingsSections.Appearance, selectedValue: RenderPresetPrefix + "max");
                else ApplyRenderPresetAndNotify(parts[1], reopenCategory: null);
                return;
            case "checkpoints":
                if (parts.Length == 1) OpenSettings(categoryId: FuFuCode.Core.SettingsSections.Agent, selectedValue: FuFuCode.Core.SettingKeys.FumoCheckpoints);
                else ApplyConfigSet(FuFuCode.Core.SettingKeys.FumoCheckpoints, parts[1]);
                return;
            default:
                if (parts.Length == 1 && FuiSettingsSections.Find(trimmed) is { } section)
                {
                    OpenSettings(categoryId: section.Id);
                    return;
                }
                OpenSettings(trimmed);
                return;
        }
    }

    private void RunConfigCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenPicker("config", "FUI 配置文件管理",
            [
                new("show", "查看全部配置表", $"当前文件：{_settingsStore.Path}"),
                new("export", "导出带中文注释的配置模板 (.jsonc)", "写入 settings.example.jsonc 方便对照手调"),
                new("reload", "从磁盘热重载 fui/settings.json", "外部编辑器改完后立即生效，无需重启"),
                new("path", "显示并复制配置文件路径", _settingsStore.Path),
                new("settings", "打开交互式设置中心 (/settings)", "分类浏览、切换与直接输入修改"),
                new("reset", "恢复 FUI 前端默认配置", "仅重置 fui/settings.json 与快捷键（不影响 FUMO、安全、浏览器与权限锁）")
            ], options: new(PreserveOrder: true, Detail: choice => choice.Detail));
            return;
        }

        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "show" or "list":
                var appSettingsPath = TryGetAppSettingsStore() is { } appStore
                    ? Path.Combine(appStore.DataRoot, "settings.json")
                    : null;
                Info(FuiConfigGuide.BuildOverviewSummary(_settingsStore.Path, _settings, appSettingsPath, CurrentFumoSettings(), CurrentTeamReportSettings()));
                return;
            case "path":
                var copied = _clipboard.CopyText(_settingsStore.Path);
                Info($"FUI 配置文件路径：{_settingsStore.Path}" + (copied.Success ? "（已复制）" : ""));
                return;
            case "reload":
                var reloaded = _settingsStore.Reload();
                if (!reloaded.Ok) { Error(reloaded.Error ?? "配置重载失败。"); return; }
                TryGetAppSettingsStore()?.ReloadIfChanged();
                SyncLiveSettingsState(_settingsStore.Current);
                Info($"已从磁盘热重载配置：{_settingsStore.Path}");
                return;
            case "export":
                ExportAnnotatedConfig();
                return;
            case "reset":
                if (parts.Length >= 2 && parts[1].Equals("confirm", StringComparison.OrdinalIgnoreCase))
                {
                    ApplySettings(FuiSettings.Default, "已将 FUI 前端设置与快捷键恢复默认（FUMO、安全防护、浏览器与权限锁保持不变）。");
                    return;
                }
                OpenConfigResetConfirmDialog();
                return;
            case "set":
                if (parts.Length < 3)
                {
                    Error("用法：/settings set <键> <值> [--project]（例如 /settings set session.approval.locked true --project 或 /settings set key.panel-left ctrl+alt+l）");
                    return;
                }
                var setKey = parts[1];
                var setValue = parts[2];
                var projectScope = false;
                var valueParts = setValue.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (valueParts.Length >= 2 &&
                    (string.Equals(valueParts[^1], "--project", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(valueParts[^1], "-p", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(valueParts[^1], "project", StringComparison.OrdinalIgnoreCase)))
                {
                    projectScope = true;
                    setValue = string.Join(' ', valueParts[..^1]);
                }
                ApplyConfigSet(setKey, setValue, projectScope);
                return;
            default:
                Error($"未知设置子命令：{verb}。可选：show、path、set、reload、export、reset。");
                return;
        }
    }

    private void ApplyConfigChoice(string value)
    {
        switch (value)
        {
            case "show": RunConfigCommand("show"); break;
            case "export": ExportAnnotatedConfig(); break;
            case "reload": RunConfigCommand("reload"); break;
            case "path": RunConfigCommand("path"); break;
            case "settings": OpenSettings(); break;
            case "reset": OpenConfigResetConfirmDialog(); break;
            case "extensions": ClosePicker(); Extensions(""); break;
        }
    }

    private void ExportAnnotatedConfig()
    {
        var dir = Path.GetDirectoryName(_settingsStore.Path) ?? Path.GetTempPath();
        var examplePath = Path.Combine(dir, "settings.example.jsonc");
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(examplePath, FuiConfigGuide.BuildAnnotatedTemplate(_settings));
            var copied = _clipboard.CopyText(examplePath);
            Info($"已导出带中文注释的配置参考模板：\n{examplePath}" + (copied.Success ? "\n（路径已复制）" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error($"导出配置模板失败：{ex.GetBaseException().Message}");
        }
    }

    private void ApplyConfigSet(string key, string value, bool projectScope = false)
    {
        if (key.StartsWith("key.", StringComparison.OrdinalIgnoreCase))
        {
            var actionId = key[4..].Trim().ToLowerInvariant();
            if (!FuiKeyChord.TryParse(value, out var chord, out var parseErr))
            {
                Error($"快捷键格式无效：{parseErr}");
                return;
            }
            if (!FuiKeyBindingCatalog.TrySet(_settings, actionId, chord, out var nextKeys, out var bindErr))
            {
                Error($"快捷键设置失败：{bindErr}");
                return;
            }
            var actionLabel = FuiKeyBindingCatalog.Find(actionId)?.Label ?? actionId;
            ApplySettings(nextKeys, $"{actionLabel}：{chord.Format()}（已保存）");
            return;
        }
        if (key.EndsWith(".bound", StringComparison.OrdinalIgnoreCase) &&
            TrySetSettingBound(key[..^".bound".Length], value, projectScope))
            return;
        if (key.EndsWith(".locked", StringComparison.OrdinalIgnoreCase) &&
            TrySetSettingLock(key[..^".locked".Length], value, projectScope))
            return;
        if (projectScope)
        {
            Error("--project 仅支持权限锁（<键>.locked / <键>.bound）；设置值本身为全局配置。");
            return;
        }
        if (FuiBrowserSettingsCatalog.Find(key) is { } browserDef)
        {
            ApplyBrowserSetting(browserDef, value);
            return;
        }
        if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(key, out var surfEntry) &&
            surfEntry.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
        {
            ApplySurfaceControl(surfEntry.Key, value, surfEntry.Title);
            return;
        }
        if (FuiFumoSettingsCatalog.Find(key) is { } fumoDef)
        {
            Fumo.Kernel.FumoSettings preview;
            try { preview = fumoDef.Apply(CurrentFumoSettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplyFumoSettings(_ => preview, $"{fumoDef.Label}：{fumoDef.FormatValue(preview)}");
            return;
        }
        if (FuiTeamSettingsCatalog.Find(key) is { } teamDef)
        {
            FuFuCode.Core.TeamReportSettings preview;
            try { preview = teamDef.Apply(CurrentTeamReportSettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplyTeamReportSettings(_ => preview, $"{teamDef.Label}：{teamDef.FormatValue(preview)}");
            return;
        }
        if (FuiSecuritySettingsCatalog.Find(key) is { } secDef)
        {
            Fumo.Security.SecuritySettings preview;
            try { preview = secDef.Apply(CurrentSecuritySettings(), value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplySecuritySettings(_ => preview, $"{secDef.Label}：{secDef.FormatValue(preview)}");
            return;
        }
        if (FuFuCode.Core.Security.SecurityPolicyKeys.IsKnown(key))
        {
            Fumo.Security.SecuritySettings preview;
            try { preview = FuFuCode.Core.Security.SecurityPolicyKeys.Apply(CurrentSecuritySettings(), key, value); }
            catch (ArgumentException ex) { Error(ex.Message); return; }
            ApplySecuritySettings(_ => preview, $"{key}：{value}");
            return;
        }
        if (FuiSettingCatalog.Find(key) is not { } definition)
        {
            Error($"未知配置键：{key}。运行 /settings show 查看全部键名。");
            return;
        }
        try
        {
            var next = FuiSettingCatalog.Set(_settings, definition, value);
            ApplySettings(next, $"{definition.Label}：{FuiSettingCatalog.GroupValue(next, definition)}");
        }
        catch (ArgumentException ex)
        {
            Error(ex.Message);
        }
    }

    private void RunMathSyntaxCommand(string argument)
    {
        var norm = argument.Trim().ToLowerInvariant();
        if (norm.Length == 0)
        {
            OpenMathSyntax();
            return;
        }
        if (norm == "typ") norm = "typst";
        else if (norm == "tex") norm = "latex";

        if (!FuiSettingCatalog.MathSyntaxValues.Contains(norm, StringComparer.Ordinal))
        {
            Error($"未知公式语法：{argument}。可选：latex、typst。");
            return;
        }
        SetSetting("math-syntax", norm, announce: true);
    }

    private void OpenMathSyntax()
    {
        var current = _settings.MathSyntax;
        var choices = FuiSettingCatalog.OptionsFor(FuiSettingCatalog.Find("math-syntax")!)
            .Select(option => new FuiChoice(
                option.Value,
                option.Value == current ? $"● {option.Label} ({option.Value}) · 当前" : $"○ {option.Label} ({option.Value})",
                option.Value == "typst"
                    ? "使用 Typst 数学语法解析 $...$ 与 $$...$$（本机 typst 编译高清 SVG，缺失时自动回退 Unicode）"
                    : "使用标准 LaTeX 数学语法解析 $...$ 与 $$...$$（默认，内置 2x SSAA 彩色渲染与 \\ce 化学方程式）"))
            .ToArray();
        OpenPicker("math-syntax", "数学公式语法", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择公式语法 · Enter 立即切换并保存 · Esc 取消"),
            selectedValue: current);
    }

    private void RunMathSizeCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            OpenMathSize();
            return;
        }

        double target;
        switch (trimmed.ToLowerInvariant())
        {
            case "+" or "up" or "larger" or "放大":
                target = Math.Round(Math.Clamp(_settings.MathScale + 0.10, 0.4, 2.5), 2);
                break;
            case "-" or "down" or "smaller" or "缩小":
                target = Math.Round(Math.Clamp(_settings.MathScale - 0.10, 0.4, 2.5), 2);
                break;
            default:
                try
                {
                    target = FuiSettingCatalog.ParseMathScale(trimmed);
                }
                catch (ArgumentException ex)
                {
                    Error(ex.Message);
                    return;
                }
                break;
        }

        SetSetting("math-scale", target.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
            announce: true, preserveScroll: true);
    }

    private void OpenMathSize()
    {
        var current = Math.Round(_settings.MathScale, 2);
        var presets = new (string Value, string Label, string Detail)[]
        {
            ("0.6", "0.6× 极小", "紧凑行高占比，适合密排行内公式与多图总览"),
            ("0.75", "0.75× 紧凑", "偏小清晰排版，降低公式视觉突兀感"),
            ("0.85", "0.85× 偏小", "略小于标准默认值，仍保持高可读性"),
            ("1", "1.0× 标准默认", "校准后的正文协调默认字号（100%）"),
            ("1.2", "1.2× 偏大", "适度放大复杂上下标与分式细节"),
            ("1.5", "1.5× 大号", "演示/高分屏放大视图（或用 /math-size <0.4..2.5>）")
        };

        string? selected = null;
        var choices = new List<FuiChoice>(presets.Length + 1);
        foreach (var (value, label, detail) in presets)
        {
            var presetNum = double.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
            var isCur = Math.Abs(current - presetNum) < 0.015;
            if (isCur && selected is null) selected = value;
            choices.Add(new(value, isCur ? $"● {label} · 当前" : $"○ {label}", detail));
        }

        var customLabel = selected is null
            ? $"✎ 自定义输入倍率 (0.4–2.5 / 40%–250%)…（当前 {current:0.##}×）"
            : "✎ 自定义输入倍率 (0.4–2.5 / 40%–250%)…";
        choices.Add(new("custom", customLabel, "打开公式缩放倍率直接输入框，支持小数倍率、百分比或预设词"));

        OpenPicker("math-size", "数学公式渲染大小", choices,
            options: new FuiPickerOptions(
                Detail: choice => choice.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 选择公式大小 · Enter 立即生效并保存 · Esc 取消"),
            selectedValue: selected ?? "custom");
    }

    private void RunDoctorCommand(string argument)
    {
        var arg = argument.Trim();
        if (arg.Length == 0)
        {
            Doctor();
            return;
        }
        if (arg.Equals("terminal", StringComparison.OrdinalIgnoreCase))
        {
            OpenTerminalPanel();
            return;
        }
        Error($"未知 /doctor 参数：{arg}。可选：留空或 terminal。");
    }

    private void Doctor()
    {
        InvalidateWorkspaceStatusCache();
        var settings = _settings;
        var terminal = _terminal;
        var runtimeState = TerminalState();
        var environment = FuiTerminalDetector.EnvironmentDictionary();
        var projectPath = _active.Project;
        var local = new FuiDoctorLocalContext(
            SettingsPath: _settingsStore.Path,
            SettingsLoadIssue: _settingsStore.LoadIssue,
            ClipboardStatus: FuiDoctor.ProbeClipboardSummary(_clipboard),
            TranscriptLineCount: _lines.Count,
            AttachmentCount: _attachments.Count,
            BackgroundCommandCount: _backgroundCommands.Count);

        if (_active is IFuiDoctorSession doctorSession)
        {
            Begin("doctor", async ct =>
            {
                var live = await doctorSession.CollectDoctorSnapshotAsync(ct).ConfigureAwait(false);
                var report = FuiDoctor.Format(settings, terminal, runtimeState, environment, projectPath, live, local);
                return new Result(Action: new(report));
            }, cancellable: true);
            return;
        }

        var syncLocal = local with { LegacyStores = WorkspaceLegacyDiagnostics.Inspect(runtimeState.DataRoot) };
        var syncReport = FuiDoctor.Format(settings, terminal, runtimeState, environment, projectPath, live: null, local: syncLocal);
        Info(syncReport);
    }

    private void OpenKeys()
    {
        var choices = FuiKeyBindingCatalog.All.Select(action =>
        {
            var key = FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, action.Id, out var chord, out _)
                ? chord.Format() : "无效";
            return new FuiChoice(action.Id, $"{action.Label}  {key}", action.Description);
        }).ToArray();
        OpenPicker("keys", "按键", choices, options: new FuiPickerOptions(
            Detail: choice => FuiKeyBindingCatalog.Find(choice.Value)?.Description,
            PreserveOrder: true));
    }
}
