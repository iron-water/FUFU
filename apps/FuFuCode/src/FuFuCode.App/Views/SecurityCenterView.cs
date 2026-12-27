using Fumo.Kernel;
using Fumo.Security;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.Views;

/// <summary>设置 → 安全防护：文件/命令与写入隔离/网络/敏感信息/系统提示约束/始终允许放行表/审计账本。</summary>
public sealed class SecurityCenterView : UserControl
{
    public static readonly StyledProperty<string> PageProperty =
        AvaloniaProperty.Register<SecurityCenterView, string>(nameof(Page), "security");
    public string Page { get => GetValue(PageProperty); set => SetValue(PageProperty, value); }

    private SecurityCenterViewModel? _model;
    private StackPanel _body = new();
    private TextBlock _status = new();
    private bool _first;
    private bool _rendering;
    private static readonly string[] ActionNames = ["允许", "询问", "拒绝"];

    public SecurityCenterView()
    {
        SizeChanged += (_, _) => UpdateRows();
        DataContextChanged += (_, _) =>
        {
            if (_model is not null) _model.PropertyChanged -= OnModelChanged;
            _model = DataContext as SecurityCenterViewModel;
            if (_model is not null) _model.PropertyChanged += OnModelChanged;
            Render();
        };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PageProperty) Render();
    }

    private void OnModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SecurityCenterViewModel.Status) or nameof(SecurityCenterViewModel.HasError))
        {
            _status.Text = _model?.Status ?? "";
            _status.IsVisible = !string.IsNullOrWhiteSpace(_model?.Status);
        }
        if (!_rendering && args.PropertyName is nameof(SecurityCenterViewModel.IsAvailable) or nameof(SecurityCenterViewModel.PermissionLocks))
            Render();
    }

    private void Render()
    {
        _rendering = true;
        try
        {
            _body = new StackPanel { Spacing = 0 };
            Content = _body;
            _first = true;
            if (_model is null) return;
            _status = SettingsLayout.Note(_model.Status, warning: _model.HasError);
            _status.IsVisible = !string.IsNullOrWhiteSpace(_model.Status);
            AutomationProperties.SetAutomationId(_status, "security-status");
            _body.Children.Add(_status);
            if (!_model.IsAvailable)
            {
                if (_model.DataRoot is { } root)
                {
                    _body.Children.Add(Actions(
                        Button("重新读取", () => _model.Attach(root, _model.OpenFolder, _model.ProjectRoot), "security-reload"),
                        Button("重置为默认", () => { if (_model.ResetSecurityRules()) Render(); }, "security-corrupt-reset")));
                }
                return;
            }
            switch (Page)
            {
                case "security.files": Files(); break;
                case "security.commands": Commands(); break;
                case "security.network": Network(); break;
                case "security.sensitive": Sensitive(); break;
                case "security.prompts": Prompts(); break;
                case "security.allowlist": Allowlist(); break;
                case "security.audit": Audit(); break;
                default: Overview(); break;
            }
        }
        finally { _rendering = false; }
    }

    private void UpdateRows()
    {
        if (Bounds.Width <= 0) return;
        var narrow = Bounds.Width < 620;
        foreach (var row in this.GetVisualDescendants().OfType<Border>().Where(x => x.Classes.Contains("settingsRow")))
        {
            if (row.Child is not Grid grid || grid.Children.Count < 2) continue;
            var text = grid.Children.OfType<StackPanel>().FirstOrDefault();
            var control = grid.Children.OfType<Border>().FirstOrDefault();
            if (text is null || control is null) continue;
            grid.ColumnDefinitions = new ColumnDefinitions(narrow ? "Auto,*" : "Auto,*,Auto");
            grid.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
            Grid.SetRow(control, narrow ? 1 : 0);
            Grid.SetColumn(control, narrow ? 0 : 2);
            Grid.SetColumnSpan(control, narrow ? 2 : 1);
            control.Margin = narrow ? new Thickness(0, 8, 0, 0) : default;
            control.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        }
    }

    private void Group(string title, params Control[] controls)
    {
        _body.Children.Add(SettingsLayout.GroupHeader(title, _first));
        _first = false;
        _body.Children.Add(SettingsLayout.Group(controls));
    }

    private static Button Button(string text, Action action, string? id = null)
    {
        var button = new Button { Content = text, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(button, text);
        if (id is not null) AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => action();
        return button;
    }

    private static Button IconAction(string iconKey, string tip, Action action, bool enabled = true, string? id = null)
    {
        var icon = new PathIcon { Width = 14, Height = 14 };
        IconResources.Apply(icon, iconKey);
        var btn = new Button
        {
            Width = 28,
            Height = 28,
            MinWidth = 28,
            MinHeight = 28,
            Padding = new Thickness(4),
            Content = icon,
            IsEnabled = enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        btn.Classes.Add("iconButton");
        btn.Classes.Add("subtle");
        ToolTip.SetTip(btn, tip);
        AutomationProperties.SetName(btn, tip);
        if (id is not null) AutomationProperties.SetAutomationId(btn, id);
        btn.Click += (_, _) => action();
        return btn;
    }

    private static WrapPanel Actions(params Control[] controls)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 6, LineSpacing = 6 };
        foreach (var control in controls) wrap.Children.Add(control);
        return wrap;
    }

    private static Border Panel(params Control[] controls)
    {
        var content = new StackPanel { Spacing = 8 };
        foreach (var control in controls) content.Children.Add(control);
        var panel = new Border { Child = content };
        panel.Classes.Add("settingsPanel");
        return panel;
    }

    private static TextBox Input(string placeholder, string id, int maxLength = 2048)
    {
        var input = new TextBox { PlaceholderText = placeholder, MaxLength = maxLength, HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(input, placeholder);
        AutomationProperties.SetAutomationId(input, id);
        return input;
    }

    private static ComboBox Choice(SecurityAction value, Action<SecurityAction> changed, string name)
    {
        var box = new ComboBox { ItemsSource = ActionNames, SelectedIndex = (int)value, MinWidth = 86 };
        AutomationProperties.SetName(box, name);
        box.SelectionChanged += (_, _) => { if (box.SelectedIndex >= 0) changed((SecurityAction)box.SelectedIndex); };
        return box;
    }

    private Border Toggle(string title, bool value, Func<SecuritySettings, bool, SecuritySettings> change, string id,
        string? icon = null, string? lockKey = null)
    {
        var toggle = new ToggleSwitch { IsChecked = value, OnContent = "", OffContent = "" };
        AutomationProperties.SetAutomationId(toggle, id);
        AutomationProperties.SetName(toggle, title);
        var reverting = false;
        toggle.IsCheckedChanged += (_, _) =>
        {
            if (reverting || _model is null) return;
            if (_model.Save(s => change(s, toggle.IsChecked == true), tightenedKey: lockKey))
            {
                if (lockKey is not null) Render();
                return;
            }
            reverting = true;
            toggle.IsChecked = !toggle.IsChecked;
            reverting = false;
        };
        var row = SettingsLayout.ToggleRow(title, null, toggle, icon);
        if (lockKey is not null && row.Child is Grid grid && grid.Children.OfType<Border>().FirstOrDefault()?.Child is StackPanel host)
            host.Children.Add(PolicyLockButton(lockKey, id + "-lock"));
        return row;
    }

    private Control PolicyLockButton(string lockKey, string id)
    {
        if (CapabilityRegistry.TryResolve(lockKey, out var entry) && _model?.PermissionLocks is { } locks)
        {
            return SettingsLockControl.Create(
                entry,
                locks,
                readCurrentValue: () => SerializePolicyValue(lockKey),
                onError: msg => _model.Fail(msg),
                onChanged: Render,
                automationId: id);
        }
        return IconAction("Icon.LockOpen", "不可用", () => { }, enabled: false, id: id);
    }

    private JsonElement? SerializePolicyValue(string lockKey)
    {
        if (_model is null) return null;
        var val = SecurityPolicyKeys.Read(_model.Settings, lockKey);
        return val is null ? null : JsonSerializer.SerializeToElement(val);
    }

    private Border Link(string title, string? summary, string page, string icon) =>
        SettingsLayout.ChevronRow(title, summary, () => _model?.Navigate?.Invoke(page), icon);

    private void Overview()
    {
        var s = _model!.Settings;
        var resetConfirm = new StackPanel { Spacing = 8, IsVisible = false };
        resetConfirm.Children.Add(Actions(
            Button("确认重置", () => { _model.ResetSecurityRules(); Render(); }, "security-confirm-reset"),
            Button("取消", () => resetConfirm.IsVisible = false)));

        Group("安全策略",
            Toggle("启用安全策略", s.Enabled, (x, v) => x with { Enabled = v }, "security-enabled", "ShieldCheckmark", SecurityPolicyKeys.SecurityEnabled),
            SettingsLayout.Row("重置安全策略", null, Button("重置为默认", () => resetConfirm.IsVisible = true, "security-reset"), "ArrowUndo"));
        _body.Children.Add(resetConfirm);

        Group("访问拦截",
            Link("文件规则", $"{s.FileRules.Count} 条", "security.files", "Folder"),
            Link("命令与写入隔离", $"{s.CommandRules.Count} 条规则 · {s.BlockedPrograms.Count} 黑名单{(s.WriteIsolation ? " · 写入隔离开" : "")}", "security.commands", "Terminal"),
            Link("网络规则", $"{s.NetworkRules.Count} 条", "security.network", "Globe"));

        Group("内容与约束",
            Link("敏感信息保护", $"{(s.SensitiveDataProtectionEnabled ? "开" : "关")} · {s.SecretRules.Count(r => r.Enabled)} 条", "security.sensitive", "Key"),
            Toggle("注入特征拦截", s.InjectionProtectionEnabled, (x, v) => x with { InjectionProtectionEnabled = v }, "security-injection", "ShieldError", SecurityPolicyKeys.SecurityInjectionProtection),
            Link("系统提示约束", $"{s.ReviewInstructions.Count} 条", "security.prompts", "Document"));

        var allowCount = _model.ApprovalRules().Count;
        Group("放行与审计",
            Link("始终允许放行表", $"{allowCount} 条", "security.allowlist", "CheckmarkCircle"),
            Link("审计账本", s.AuditEnabled ? "开" : "关", "security.audit", "History"));
    }

    private Control OrderButtons(int index, int count, Action<int> move, Action remove) =>
        Actions(
            IconAction("Icon.ArrowUp", "上移", () => move(-1), enabled: index > 0),
            IconAction("Icon.ArrowDown", "下移", () => move(1), enabled: index + 1 < count),
            IconAction("Icon.Trash", "删除", remove));

    private void ChangeList<T>(Func<SecuritySettings, IReadOnlyList<T>> select, Func<SecuritySettings, IReadOnlyList<T>, SecuritySettings> replace,
        Action<List<T>> edit, string? tightenedKey = null, bool render = true)
    {
        if (_model!.Save(s => { var values = select(s).ToList(); edit(values); return replace(s, values); }, tightenedKey) && render)
            Render();
    }

    private static void Move<T>(List<T> values, int index, int offset)
    {
        var other = index + offset;
        if (index < 0 || index >= values.Count || other < 0 || other >= values.Count) return;
        (values[index], values[other]) = (values[other], values[index]);
    }

    private void Files()
    {
        var path = Input("路径模式，如 **/.env*", "security-file-pattern");
        var read = SecurityAction.Ask; var write = SecurityAction.Ask; var delete = SecurityAction.Ask;
        Group("路径规则",
            SettingsLayout.Row("规则表权限锁", null, PolicyLockButton(SecurityPolicyKeys.SecurityFileRules, "security-rules-files-lock"), "Folder"),
            Panel(path, Actions(
                Label("读"), Choice(read, v => read = v, "新规则读取"),
                Label("写"), Choice(write, v => write = v, "新规则写入"),
                Label("删"), Choice(delete, v => delete = v, "新规则删除"),
                Button("添加", () =>
                {
                    if (string.IsNullOrWhiteSpace(path.Text)) { _model!.Fail("请输入路径模式"); return; }
                    ChangeList(s => s.FileRules, (s, x) => s with { FileRules = x }, x => x.Insert(0, new(path.Text.Trim(), read, write, delete)),
                        SecurityPolicyKeys.SecurityFileRules);
                }, "security-add-file"),
                Button("敏感路径预设", () =>
                {
                    if (_model!.LoadSensitiveFilePresets()) Render();
                }, "security-load-file-presets"))));

        var rules = _model!.Settings.FileRules;
        var rows = new List<Control>();
        for (var i = 0; i < rules.Count; i++)
        {
            var index = i; var rule = rules[i];
            void Update(Func<FileSecurityRule, FileSecurityRule> change) => ChangeList(s => s.FileRules,
                (s, x) => s with { FileRules = x }, x => x[index] = change(x[index]), SecurityPolicyKeys.SecurityFileRules, render: false);
            rows.Add(Panel(
                SettingsLayout.Row(rule.Pattern, null, OrderButtons(index, rules.Count,
                    offset => ChangeList(s => s.FileRules, (s, x) => s with { FileRules = x }, x => Move(x, index, offset)),
                    () => ChangeList(s => s.FileRules, (s, x) => s with { FileRules = x }, x => x.RemoveAt(index)))),
                Actions(
                    Label("读"), Choice(rule.Read, v => Update(x => x with { Read = v }), "读 " + rule.Pattern),
                    Label("写"), Choice(rule.Write, v => Update(x => x with { Write = v }), "写 " + rule.Pattern),
                    Label("删"), Choice(rule.Delete, v => Update(x => x with { Delete = v }), "删 " + rule.Pattern))));
        }
        if (rows.Count > 0) Group("已配置", rows.ToArray());
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        label.Classes.Add("settingsRowDesc");
        return label;
    }

    private void Commands()
    {
        var s = _model!.Settings;
        var locks = _model.PermissionLocks;

        Group("高危命令",
            Toggle("高危命令风险检测", s.BehaviorReviewEnabled,
                (x, v) => x with { BehaviorReviewEnabled = v }, "security-high-risk-command", "Terminal", SecurityPolicyKeys.SecurityHighRiskCommand));

        // 写入隔离（原高级页移入安全防护 → 命令与写入隔离）
        var isoControls = new List<Control>();
        foreach (var (key, autoId) in new[]
                 {
                     (SecurityPolicyKeys.WriteIsolation, "security-isolate-writes"),
                     (SecurityPolicyKeys.DisableIsolationInFull, "security-isolate-bypass-full"),
                 })
        {
            if (!CapabilityRegistry.TryResolve(key, out var def)) continue;
            var rendered = SettingsEntryRenderer.Render(new SettingEntryBinding(
                def,
                ReadValue: () => SecurityPolicyKeys.Read(_model.Settings, key),
                WriteValue: v => { _model.SetSecurityKey(key, v is true ? "true" : "false"); Render(); },
                Locks: locks,
                ControlAutomationId: autoId,
                LockAutomationId: autoId + "-lock",
                IsEnabled: () => SecurityPolicyKeys.IsWriteIsolationSupported,
                OnError: msg => _model.Fail(msg),
                AfterChange: Render));
            isoControls.Add(rendered.Row);
        }

        var rootInput = Input("额外可写目录完整路径", "security-writable-root-input");
        var addRootBtn = Button("添加", () =>
        {
            if (_model.AddWritableRoot(rootInput.Text ?? "")) { rootInput.Text = ""; Render(); }
        }, "security-add-writable-root");
        var rootActions = new List<Control> { rootInput, addRootBtn, PolicyLockButton(SecurityPolicyKeys.WritableRoots, "security-writable-roots-lock") };
        isoControls.Add(Panel(Actions(rootActions.ToArray())));
        foreach (var root in s.WritableRoots)
        {
            var captured = root;
            isoControls.Add(SettingsLayout.Row(captured, null, IconAction("Icon.Trash", "删除", () =>
            {
                if (_model.RemoveWritableRoot(captured)) Render();
            }), "Folder"));
        }
        Group("写入隔离", isoControls.ToArray());

        var program = Input("禁用程序名，如 diskpart", "security-blocked-program");
        var blockedRows = new List<Control>
        {
            SettingsLayout.Row("禁用程序权限锁", null, PolicyLockButton(SecurityPolicyKeys.SecurityBlockedPrograms, "security-rules-programs-lock"), "Terminal"),
            Panel(program, Button("添加", () =>
            {
                if (string.IsNullOrWhiteSpace(program.Text)) { _model.Fail("请输入程序名"); return; }
                ChangeList(x => x.BlockedPrograms, (x, vals) => x with { BlockedPrograms = vals },
                    vals => vals.Insert(0, program.Text.Trim()), SecurityPolicyKeys.SecurityBlockedPrograms);
            }, "security-add-program")),
        };
        foreach (var name in s.BlockedPrograms)
        {
            var captured = name;
            blockedRows.Add(SettingsLayout.Row(captured, null, IconAction("Icon.Trash", "删除", () =>
                ChangeList(x => x.BlockedPrograms, (x, vals) => x with { BlockedPrograms = vals }, vals => vals.Remove(captured)))));
        }
        Group("程序黑名单", blockedRows.ToArray());

        RuleEditor("命令前缀规则", "命令前缀，如 git push", "command", SecurityPolicyKeys.SecurityCommandRules,
            x => x.CommandRules, (x, vals) => x with { CommandRules = vals });
    }

    private void Network()
    {
        Group("明文 HTTP",
            SettingsLayout.Row("远程连接", null, Actions(
                Choice(_model!.Settings.RemoteHttpAction, value => { _model.Save(s => s with { RemoteHttpAction = value }, SecurityPolicyKeys.SecurityRemoteHttp); Render(); }, "远程连接"),
                PolicyLockButton(SecurityPolicyKeys.SecurityRemoteHttp, "security-remote-http-lock"))),
            SettingsLayout.Row("本地连接", null, Actions(
                Choice(_model.Settings.LocalHttpAction, value => { _model.Save(s => s with { LocalHttpAction = value }, SecurityPolicyKeys.SecurityLocalHttp); Render(); }, "本地连接"),
                PolicyLockButton(SecurityPolicyKeys.SecurityLocalHttp, "security-local-http-lock"))));
        RuleEditor("域名规则", "域名，如 *.example.com", "network", SecurityPolicyKeys.SecurityNetworkRules,
            s => s.NetworkRules, (s, x) => s with { NetworkRules = x });
    }

    private void RuleEditor(string title, string placeholder, string id, string lockKey,
        Func<SecuritySettings, IReadOnlyList<SecurityRule>> select, Func<SecuritySettings, IReadOnlyList<SecurityRule>, SecuritySettings> replace)
    {
        var pattern = Input(placeholder, "security-" + id + "-pattern");
        var action = SecurityAction.Ask;
        var rows = new List<Control>
        {
            SettingsLayout.Row("规则表权限锁", null, PolicyLockButton(lockKey, $"security-rules-{id}-lock"), "ShieldCheckmark"),
            Panel(pattern, Actions(Choice(action, value => action = value, "动作"),
                Button("添加", () =>
                {
                    if (string.IsNullOrWhiteSpace(pattern.Text)) { _model!.Fail("请输入规则内容"); return; }
                    ChangeList(select, replace, values => values.Insert(0, new(pattern.Text.Trim(), action)), lockKey);
                }, "security-add-" + id))),
        };
        var rules = select(_model!.Settings);
        for (var i = 0; i < rules.Count; i++)
        {
            var index = i; var rule = rules[i];
            rows.Add(SettingsLayout.Row(rule.Pattern, null, Actions(
                Choice(rule.Action, v => ChangeList(select, replace, x => x[index] = x[index] with { Action = v }, lockKey, render: false), "动作 " + rule.Pattern),
                OrderButtons(index, rules.Count,
                    offset => ChangeList(select, replace, x => Move(x, index, offset)),
                    () => ChangeList(select, replace, x => x.RemoveAt(index))))));
        }
        Group(title, rows.ToArray());
    }

    private void Sensitive()
    {
        var s = _model!.Settings;
        Group("敏感信息保护",
            Toggle("敏感信息保护", s.SensitiveDataProtectionEnabled,
                (x, v) => x with { SensitiveDataProtectionEnabled = v }, "security-sensitive-switch", "Key", SecurityPolicyKeys.SecuritySensitiveData),
            SettingsLayout.Row("检测规则权限锁", null, PolicyLockButton(SecurityPolicyKeys.SecuritySecretRules, "security-rules-secrets-lock"), "Key"));

        var name = Input("规则名称", "security-secret-name", 100);
        var pattern = Input("正则表达式", "security-secret-pattern", 2048);
        var rows = new List<Control>
        {
            Panel(name, pattern, Button("添加", () =>
            {
                if (string.IsNullOrWhiteSpace(name.Text) || string.IsNullOrWhiteSpace(pattern.Text))
                { _model.Fail("请输入规则名称与正则表达式"); return; }
                try { _ = new Regex(pattern.Text, RegexOptions.None, TimeSpan.FromMilliseconds(100)); }
                catch (ArgumentException) { _model.Fail("正则表达式无效"); return; }
                ChangeList(x => x.SecretRules, (x, values) => x with { SecretRules = values },
                    values => values.Insert(0, new(name.Text.Trim(), pattern.Text)), SecurityPolicyKeys.SecuritySecretRules);
            }, "security-add-secret")),
        };
        var rules = s.SecretRules;
        for (var i = 0; i < rules.Count; i++)
        {
            var index = i; var rule = rules[i];
            var toggle = new ToggleSwitch { IsChecked = rule.Enabled, OnContent = "", OffContent = "" };
            AutomationProperties.SetName(toggle, "启用 " + rule.Name);
            toggle.IsCheckedChanged += (_, _) => ChangeList(x => x.SecretRules, (x, values) => x with { SecretRules = values },
                values => values[index] = values[index] with { Enabled = toggle.IsChecked == true }, SecurityPolicyKeys.SecuritySecretRules, render: false);
            rows.Add(SettingsLayout.Row(rule.Name, rule.Pattern, Actions(toggle, IconAction("Icon.Trash", "删除", () =>
                ChangeList(x => x.SecretRules, (x, values) => x with { SecretRules = values }, values => values.RemoveAt(index))))));
        }
        Group("检测规则", rows.ToArray());
    }

    private void Prompts()
    {
        var input = Input("约束条款（最多 5 条，每条 ≤300 字）", "security-review-instruction", 300);
        input.AcceptsReturn = true;
        var add = Button("添加", () =>
        {
            if (string.IsNullOrWhiteSpace(input.Text)) { _model!.Fail("请输入约束内容"); return; }
            ChangeList(s => s.ReviewInstructions, (s, x) => s with { ReviewInstructions = x },
                x => x.Add(input.Text.Trim()), SecurityPolicyKeys.SecurityReviewInstructions);
        }, "security-add-review");
        add.IsEnabled = _model!.Settings.ReviewInstructions.Count < 5;

        var rows = new List<Control>
        {
            SettingsLayout.Row("约束条款权限锁", null, PolicyLockButton(SecurityPolicyKeys.SecurityReviewInstructions, "security-rules-prompts-lock"), "Document"),
            Panel(input, add),
        };
        foreach (var instruction in _model.Settings.ReviewInstructions)
        {
            var captured = instruction;
            rows.Add(SettingsLayout.Row(captured, null, IconAction("Icon.Trash", "删除", () =>
                ChangeList(s => s.ReviewInstructions, (s, x) => s with { ReviewInstructions = x }, x => x.Remove(captured)))));
        }
        Group("系统提示约束", rows.ToArray());
    }

    private void Allowlist()
    {
        var confirmClear = new StackPanel { Spacing = 8, IsVisible = false };
        confirmClear.Children.Add(Actions(
            Button("确认清空", () => { _model!.ClearApprovalRules(); Render(); }, "security-confirm-clear-allowlist"),
            Button("取消", () => confirmClear.IsVisible = false)));

        var rules = _model!.ApprovalRules();
        var rows = new List<Control>
        {
            SettingsLayout.Row($"{rules.Count} 条", null, Actions(
                Button("刷新", Render, "security-refresh-allowlist"),
                Button("清空", () => confirmClear.IsVisible = true, "security-clear-allowlist"))),
        };
        foreach (var rule in rules)
        {
            var captured = rule;
            rows.Add(SettingsLayout.Row(captured.Tool, captured.Project, IconAction("Icon.Trash", "删除", () =>
            {
                if (_model.RemoveApprovalRule(captured.Project, captured.Tool)) Render();
            })));
        }
        Group("始终允许放行表", rows.ToArray());
        _body.Children.Add(confirmClear);
    }

    private void Audit()
    {
        var confirmation = new StackPanel { Spacing = 8, IsVisible = false };
        confirmation.Children.Add(Actions(
            Button("确认清空", () => { _model!.ClearAudit(); Render(); }, "security-confirm-clear-audit"),
            Button("取消", () => confirmation.IsVisible = false)));

        Group("审计账本",
            Toggle("记录安全与提权事件", _model!.Settings.AuditEnabled,
                (x, v) => x with { AuditEnabled = v }, "security-audit-enabled", "History", SecurityPolicyKeys.SecurityAudit),
            SettingsLayout.Row("最近 100 条", null, Actions(
                Button("刷新", () => { _model.Refresh(); Render(); }, "security-refresh-audit"),
                Button("导出", ExportAudit, "security-export-audit"),
                Button("清空", () => confirmation.IsVisible = true, "security-clear-audit"))));
        _body.Children.Add(confirmation);

        var entries = _model.AuditEntries();
        if (entries.Count > 0)
        {
            var rows = entries.Select(entry =>
            {
                var head = SecurityCenterViewModel.FormatAuditLine(entry);
                var subParts = new List<string>();
                if (!string.IsNullOrWhiteSpace(entry.Target)) subParts.Add(entry.Target);
                if (!string.IsNullOrWhiteSpace(entry.Summary)) subParts.Add(entry.Summary);
                if (!string.IsNullOrWhiteSpace(entry.SessionId)) subParts.Add("#" + entry.SessionId[..Math.Min(8, entry.SessionId.Length)]);
                var sub = subParts.Count > 0 ? string.Join(" · ", subParts) : null;
                return (Control)SettingsLayout.Row(head, sub, null);
            }).ToArray();
            Group("记录", rows);
        }
    }

    private async void ExportAudit()
    {
        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider.CanSave != true) { _model!.Fail("当前窗口不支持导出"); return; }
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "导出审计日志", SuggestedFileName = $"fufucode-audit-{DateTime.Now:yyyyMMdd-HHmmss}.json",
                DefaultExtension = "json", ShowOverwritePrompt = true,
            });
            if (file?.TryGetLocalPath() is { } path) _model!.ExportAudit(path);
        }
        catch (Exception error) { _model!.Fail("导出失败：" + error.Message); }
    }
}
