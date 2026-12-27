using Avalonia;
using System;
using System.IO;
using System.ComponentModel;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Fumo.Kernel;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Features.Plugins;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Views;

public partial class ChatPage
{
    // 统一字阶：辅助下拉 11 归入 12（该控件只承载选项，不进入可视树）。
    private readonly ComboBox _executionMode = new() { MinWidth = 112, MinHeight = 28, FontSize = 12 };
    private readonly string[] _modes = ["manual", "rules", "auto", "full"];
    private bool _updatingComposer;
    private Button? _executionModeButton;
    private MenuFlyout? _executionModeMenu;
    private Button? _sessionPermissionsButton;
    /// <summary>边写边渲染：预览与编辑器同时显示，随每次输入更新。</summary>
    private bool _livePreview;

    /// <summary>「更多」菜单里属于输入栏自己的固定项数量；插件项只追加在它们之后。</summary>
    private int _composerBaseMenuItemCount;
    private void InitializeComposerTools()
    {
        DragDrop.SetAllowDrop(ComposerCard, true);
        ComposerCard.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        { e.DragEffects = e.DataTransfer.TryGetFiles() is not null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; });
        ComposerCard.AddHandler(DragDrop.DropEvent, async (_, e) =>
        { e.Handled = true; await AttachFilesAsync(e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>() ?? []); });
        // 粘贴：剪贴板里有文件或图片时作为附件加入；否则保持默认文本粘贴。
        InputBox.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (e.Key != Key.V || !e.KeyModifiers.HasFlag(KeyModifiers.Control)) return;
            if (await TryPasteAttachmentsAsync()) e.Handled = true;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        _executionMode.ItemsSource = new[] { "人工确认", "规则放行", "自动审批", "完全访问" };
        Avalonia.Automation.AutomationProperties.SetHelpText(_executionMode, "切换当前会话审批档位，运行中可实时生效。");
        _executionMode.SelectionChanged += async (_, _) =>
        {
            if (_updatingComposer || _executionMode.SelectedIndex < 0 || DataContext is not MainViewModel vm) return;
            var mode = _modes[_executionMode.SelectedIndex];
            if (mode == vm.Input.ApprovalLevel && !vm.Input.IsPlanMode) return;
            _executionMode.IsEnabled = false;
            try
            {
                if (mode == "full" && TopLevel.GetTopLevel(this) is MainWindow owner)
                {
                    // 权限升级对话框：警示标题 + 能力清单卡 + 风险说明 + 右下按钮。
                    // 必须经 SkinDialog 展示，否则代码构建的 Window 没有主题资源（纯黑底）。
                    var confirm = new Button { Content = "确认" };
                    confirm.Classes.Add("danger");
                    var cancel = new Button { Content = "取消", IsCancel = true };

                    var heading = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            BindIcon(new PathIcon { Width = 20, Height = 20 }, "Icon.Warning", "AppCautionForeground"),
                            // 统一字阶：权限对话框标题 18 归入 20。
                            new TextBlock { Text = "要开启完整访问权限吗？", FontSize = 20, FontWeight = Avalonia.Media.FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                        },
                    };

                    var intro = new TextBlock
                    {
                        Text = "FuFuCode 将能够在未经你确认的情况下，在这台计算机上的任何位置运行命令、使用互联网，以及创建和编辑文件。这包括但不限于：",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        // 统一字阶：说明正文 13 归入 14。
                        FontSize = 14,
                        LineHeight = 20,
                    };
                    intro.Classes.Add("secondary");

                    var details = new StackPanel();
                    details.Children.Add(DetailRow("Icon.Folder", "文件和文件夹", "读取、创建、修改或删除计算机上任意位置的文件"));
                    details.Children.Add(Divider());
                    details.Children.Add(DetailRow("Icon.Terminal", "终端命令", "运行命令、安装软件和更改系统设置"));
                    details.Children.Add(Divider());
                    details.Children.Add(DetailRow("Icon.Globe", "互联网和已连接的应用", "访问网站、发送数据并使用已启用的扩展"));
                    // 对话框内嵌卡：显式底/描边、不加浮起阴影（设计规范：普通卡无阴影）。
                    var detailsCard = new Border { Child = details, Padding = new Thickness(0), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8) };
                    detailsCard.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppCardBackground"));
                    detailsCard.Bind(Border.BorderBrushProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppCardStroke"));

                    var risk = new TextBlock
                    {
                        Text = "这会带来敏感数据丢失或泄露、提示注入等风险。你可以随时将其关闭。",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                        FontSize = 12,
                    };
                    risk.Classes.Add("secondary");

                    var actions = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Children = { cancel, confirm },
                    };

                    var dialog = new Window
                    {
                        Title = "完全访问：工具无需人工确认",
                        Width = 560,
                        SizeToContent = SizeToContent.Height,
                        CanResize = false,
                        ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        Content = new StackPanel
                        {
                            Margin = new Thickness(24, 20, 24, 20),
                            Spacing = 16,
                            Children = { heading, intro, detailsCard, risk, actions },
                        },
                    };
                    cancel.Click += (_, _) => dialog.Close(false);
                    confirm.Click += (_, _) => dialog.Close(true);
                    if (!await SkinDialog.ShowAsync<bool>(dialog, owner)) return;
                }
                await vm.Input.SetExecutionModeAsync(mode);
            }
            catch (Exception error) { ReportActionError("权限模式切换失败：" + error.Message); }
            finally { RefreshComposerTools(); }
        };
        // 权限模式 + 本会话权限面板入口
        var modeButton = WorkbenchUi.IconButton("ShieldCheckmark", "权限模式", 30);
        var modeMenu = new MenuFlyout { Placement = PlacementMode.TopEdgeAlignedRight };
        modeButton.Flyout = modeMenu;
        _executionModeMenu = modeMenu;
        _executionModeButton = modeButton;
        ComposerModes.Children.Insert(0, modeButton);

        var sessionPermsButton = WorkbenchUi.IconButton("Sliders", "当前会话权限", 30);
        sessionPermsButton.Click += async (_, _) => await OpenSessionPermissionsPopoverAsync(sessionPermsButton);
        _sessionPermissionsButton = sessionPermsButton;
        ComposerModes.Children.Insert(1, sessionPermsButton);

        Avalonia.Automation.AutomationProperties.SetName(AttachContextButton, "添加附件");
        Avalonia.Automation.AutomationProperties.SetName(ModelButton, "选择模型");
        Avalonia.Automation.AutomationProperties.SetName(ThinkingButton, "思考强度");
        Avalonia.Automation.AutomationProperties.SetName(modeButton, "权限模式");
        Avalonia.Automation.AutomationProperties.SetAutomationId(modeButton, "composer-permission");
        Avalonia.Automation.AutomationProperties.SetName(sessionPermsButton, "当前会话权限");
        Avalonia.Automation.AutomationProperties.SetAutomationId(sessionPermsButton, "composer-session-perms");
        InitializeAttachmentReferences();
        _ = new ChatInfoBubble(modeButton, () => ("权限模式", DataContext is MainViewModel current
            ? FormatComposerModeText(current.Input)
            : "暂无会话"));
        _ = new ChatInfoBubble(sessionPermsButton, () => ("当前会话权限", DataContext is MainViewModel current
            ? (current.Input.ActiveSessionOverrides > 0 ? $"已有 {current.Input.ActiveSessionOverrides} 项本会话覆写" : "仅作用于本次会话")
            : "暂无会话"));
        _ = new ChatInfoBubble(SessionProjectChip, () => ("会话目录", (DataContext as MainViewModel)?.Conversation.ProjectSummary ?? "无项目"));
        _ = new ChatInfoBubble(ModelButton, () => ("当前模型", DataContext is MainViewModel current
            ? current.Settings.CurrentModelText : "暂无会话"));
        _ = new ChatInfoBubble(ThinkingButton, () => ("思考等级", DataContext is MainViewModel current
            ? current.Settings.SelectedThinking?.Label ?? "默认" : "暂无会话"));
        Avalonia.Automation.AutomationProperties.SetHelpText(RestartButton, "重发上一条消息，带着已有上下文续跑");

        var menu = new MenuFlyout();
        var live = new MenuItem { Header = "Markdown 即时预览" };
        live.Classes.Add("pickerItem");
        live.Click += (_, _) =>
        {
            _livePreview = !_livePreview;
            live.Classes.Set("permissionSelected", _livePreview);
            RefreshComposerTools();
        };
        var commands = new MenuItem { Header = "命令与技能" };
        commands.Classes.Add("pickerItem");
        commands.Click += (_, _) => CommandFlyoutButton.Flyout?.ShowAt(ComposerMoreButton);
        var hide = new MenuItem { Header = "隐藏输入区" };
        hide.Classes.Add("pickerItem");
        hide.Click += (_, _) => ToggleComposer();
        menu.Opening += (_, _) => live.Classes.Set("permissionSelected", _livePreview);
        menu.Items.Add(live); menu.Items.Add(commands); menu.Items.Add(hide);
        // 记住固定项数量，插件项必须追加在它们之后，不能靠硬编码下标裁剪。
        _composerBaseMenuItemCount = menu.Items.Count;
        ComposerMoreButton.Flyout = menu;
        RefreshComposerPluginMenu();
        DraftPreview.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(DraftPreview).Properties.IsLeftButtonPressed) return;
            // 即时预览只是展示，点一下把焦点交还输入框。
            Input.Focus();
        };
        var attachments = new MenuFlyout();
        foreach (var (title, kind) in new[] { ("文件", "file"), ("文件夹", "folder"), ("图片", "image"), ("PDF", "pdf"), ("链接", "link") })
        {
            var choice = kind;
            var item = new MenuItem { Header = title };
            item.Click += async (_, _) =>
            {
                try { await PickAttachmentAsync(choice); }
                catch (Exception error) { ReportActionError("添加附件失败：" + error.Message); }
            };
            attachments.Items.Add(item);
        }
        AttachContextButton.Flyout = attachments;
    }
    internal string OpenComposerControl(string action)
    {
        if (action == "detach")
        {
            if (DataContext is not MainViewModel vm || !vm.Input.HasAttachments) return "当前没有附件。";
            var menu = new MenuFlyout();
            foreach (var file in vm.Input.Attachments)
            {
                var remove = new MenuItem { Header = "移除 " + file.Name };
            remove.Classes.Add("destructive");
                remove.Click += (_, _) => vm.Input.RemoveAttachmentCommand.Execute(file);
                menu.Items.Add(remove);
            }
            menu.ShowAt(AttachContextButton);
            return string.Empty;
        }
        var target = action switch { "mode" => _executionModeButton, "model" => ModelButton, _ => AttachContextButton };
        if (target is not { IsEnabled: true, Flyout: { } flyout }) return "该操作当前不可用。";
        flyout.ShowAt(target);
        return string.Empty;
    }

    private static string FormatComposerModeText(InputViewModel input)
    {
        var baseLabel = input.ApprovalLevel switch
        {
            "manual" => "人工确认",
            "rules" => "规则放行",
            "auto" => "自动审批",
            "full" => "完全访问",
            var m => m,
        };
        return input.IsPlanMode ? $"{baseLabel} · 规划只读" : baseLabel;
    }

    private void BuildExecutionModeMenu(MenuFlyout menu)
    {
        menu.Items.Clear();
        var vm = DataContext as MainViewModel;
        var labels = _executionMode.ItemsSource as System.Collections.IEnumerable;
        if (labels is null) return;
        var index = 0;
        foreach (var label in labels)
        {
            var captured = index++;
            var text = label?.ToString() ?? string.Empty;
            var item = new MenuItem
            {
                Header = text,
                FontFamily = InputBox.FontFamily,
                FontSize = 14,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                IsEnabled = _executionMode.IsEnabled,
            };
            item.Classes.Add("pickerItem");
            item.Classes.Set("permissionSelected", captured == _executionMode.SelectedIndex);
            item.Click += (_, _) => _executionMode.SelectedIndex = captured;
            menu.Items.Add(item);
        }

        if (vm is not null)
        {
            menu.Items.Add(new Separator());
            var planItem = new MenuItem
            {
                Header = vm.Input.IsPlanMode ? "✓ 规划模式（只读）" : "规划模式（只读）",
                FontFamily = InputBox.FontFamily,
                FontSize = 14,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                IsEnabled = _executionMode.IsEnabled,
            };
            planItem.Classes.Add("pickerItem");
            planItem.Classes.Set("permissionSelected", vm.Input.IsPlanMode);
            planItem.Click += async (_, _) =>
            {
                try { await vm.Input.SetPlanModeAsync(!vm.Input.IsPlanMode); }
                catch (Exception error) { ReportActionError("切换规划模式失败：" + error.Message); }
                finally { RefreshComposerTools(); }
            };
            menu.Items.Add(planItem);
        }
    }

    private async Task OpenSessionPermissionsPopoverAsync(Button anchor)
    {
        if (DataContext is not MainViewModel vm || !vm.Input.SupportsSessionPermissions) return;
        HostSessionPermissionsSnapshot snap;
        try
        {
            snap = await vm.Input.ListSessionPermissionsAsync();
        }
        catch (Exception error)
        {
            ReportActionError("读取会话权限失败：" + error.Message);
            return;
        }

        var root = new StackPanel { Spacing = 10, MinWidth = 320, MaxWidth = 380 };
        var flyout = new Flyout { Content = root, Placement = PlacementMode.TopEdgeAlignedRight };

        void Rebuild(HostSessionPermissionsSnapshot current)
        {
            root.Children.Clear();

            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            var title = new TextBlock { Text = "当前会话权限", VerticalAlignment = VerticalAlignment.Center };
            title.Classes.Add("bodyStrong");
            var modeBadge = new TextBlock
            {
                Text = FormatComposerModeText(vm.Input),
                VerticalAlignment = VerticalAlignment.Center,
            };
            modeBadge.Classes.Add("caption");
            header.Children.Add(title);
            Grid.SetColumn(modeBadge, 1);
            header.Children.Add(modeBadge);
            root.Children.Add(header);

            // 1. 下属成员快捷提权
            if (current.IsSubordinate)
            {
                var subInfo = new TextBlock
                {
                    Text = $"子会话 · 工作区 {current.MemberWorkspace ?? "unknown"} · 效应 {current.MemberEffects ?? "unknown"}",
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                };
                subInfo.Classes.Add("caption");
                var elevateBtn = new Button { Content = "本会话放开全权", HorizontalAlignment = HorizontalAlignment.Left };
                elevateBtn.Classes.Add("accent");
                elevateBtn.Click += async (_, _) =>
                {
                    try
                    {
                        await vm.Input.OverrideSessionPermissionAsync("session.approval", "unlock", JsonSerializer.SerializeToElement("Full"));
                        await vm.Input.OverrideSessionPermissionAsync("agent.workspace", "set", JsonSerializer.SerializeToElement("shared_rw"));
                        var res = await vm.Input.OverrideSessionPermissionAsync("agent.effects", "set", JsonSerializer.SerializeToElement("all"));
                        if (res.Snapshot is { } next) Rebuild(next);
                        RefreshComposerTools();
                    }
                    catch (Exception ex) { ReportActionError("提权失败：" + ex.Message); }
                };
                root.Children.Add(subInfo);
                root.Children.Add(elevateBtn);
            }

            // 2. 已生效的本会话覆写 / 自锁（一键撤销）
            if (current.Overrides.Count > 0)
            {
                var ovTitle = new TextBlock { Text = $"本会话覆写 ({current.Overrides.Count})" };
                ovTitle.Classes.Add("caption");
                root.Children.Add(ovTitle);

                foreach (var ov in current.Overrides)
                {
                    var key = ov.Key;
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    var label = new TextBlock
                    {
                        Text = $"{ov.Key} · {ov.Action ?? ov.Kind}",
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                    };
                    var revoke = new Button { Content = "撤销", Padding = new Thickness(8, 2) };
                    revoke.Classes.Add("subtle");
                    revoke.Click += async (_, _) =>
                    {
                        try
                        {
                            var res = await vm.Input.OverrideSessionPermissionAsync(key, "revoke");
                            if (res.Snapshot is { } next) Rebuild(next);
                            RefreshComposerTools();
                        }
                        catch (Exception ex) { ReportActionError("撤销失败：" + ex.Message); }
                    };
                    row.Children.Add(label);
                    Grid.SetColumn(revoke, 1);
                    row.Children.Add(revoke);
                    root.Children.Add(row);
                }
            }

            // 3. 当前被全局/项目锁定的权限项：仅本会话临时解锁（零全局落盘）
            var locked = current.Entries
                .Where(e => e.Locked || e.Bound is not null)
                .Take(12)
                .ToArray();
            if (locked.Length > 0)
            {
                var lockTitle = new TextBlock { Text = "已锁项（仅本会话临时解锁）" };
                lockTitle.Classes.Add("caption");
                root.Children.Add(lockTitle);

                foreach (var entry in locked)
                {
                    var key = entry.Key;
                    var stateText = entry.Locked ? "已锁" : "范围锁";
                    var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    var label = new TextBlock
                    {
                        Text = $"{entry.Label} ({stateText})",
                        VerticalAlignment = VerticalAlignment.Center,
                        TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
                    };
                    var unlockBtn = new Button { Content = "本会话解锁", Padding = new Thickness(8, 2) };
                    unlockBtn.Classes.Add("subtle");
                    unlockBtn.Click += async (_, _) =>
                    {
                        try
                        {
                            var res = await vm.Input.OverrideSessionPermissionAsync(key, "unlock");
                            if (res.Snapshot is { } next) Rebuild(next);
                            RefreshComposerTools();
                        }
                        catch (Exception ex) { ReportActionError("解锁失败：" + ex.Message); }
                    };
                    row.Children.Add(label);
                    Grid.SetColumn(unlockBtn, 1);
                    row.Children.Add(unlockBtn);
                    root.Children.Add(row);
                }
            }

            if (!current.IsSubordinate && current.Overrides.Count == 0 && locked.Length == 0)
            {
                var empty = new TextBlock { Text = "无活动覆写或锁定项" };
                empty.Classes.Add("caption");
                root.Children.Add(empty);
            }
        }

        Rebuild(snap);
        flyout.ShowAt(anchor);
    }

    /// <summary>思考等级菜单：预构建可选档位（不支持的置灰）。</summary>
    private void BuildThinkingMenu(MenuFlyout menu, MainViewModel vm)
    {
        menu.Items.Clear();
        foreach (var choice in vm.Settings.ThinkingChoices)
        {
            var captured = choice;
            var current = Equals(vm.Settings.SelectedThinking, captured);
            var item = new MenuItem
            {
                Header = captured.Label,
                IsEnabled = captured.IsSupported,
                FontFamily = InputBox.FontFamily,
                FontSize = 14,
            };
            item.Classes.Add("pickerItem");
            item.Classes.Set("permissionSelected", current);
            item.Click += (_, _) => { vm.Settings.SelectedThinking = captured; RefreshComposerTools(); };
            menu.Items.Add(item);
        }
    }

    /// <summary>剪贴板附件：文件列表、常见图片格式（字节流）。成功时返回 true。</summary>
    private async System.Threading.Tasks.Task<bool> TryPasteAttachmentsAsync()
    {
        if (TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return false;
        try
        {
            var transfer = await clipboard.TryGetDataAsync();
            if (transfer is null) return false;
            if (await transfer.TryGetFilesAsync() is { Length: > 0 } files)
            {
                var paths = files.Select(item => item.TryGetLocalPath()).OfType<string>().ToArray();
                if (paths.Length > 0) { await AttachFilesAsync(paths); return true; }
            }
            // 图片：剪贴板里通常是 PNG 字节流；落成临时文件后按普通附件处理。
            foreach (var (name, extension) in new[] { ("PNG", ".png"), ("image/png", ".png"), ("image/jpeg", ".jpg"), ("image/bmp", ".bmp") })
            {
                var bytes = await transfer.TryGetValueAsync<byte[]>(DataFormat.CreateBytesPlatformFormat(name));
                if (bytes is { Length: > 0 })
                {
                    var path = Path.Combine(Path.GetTempPath(), "fufucode-paste-" + Guid.NewGuid().ToString("N") + extension);
                    await File.WriteAllBytesAsync(path, bytes);
                    await AttachFilesAsync(new[] { path });
                    return true;
                }
            }
        }
        catch (Exception error) { ReportActionError("粘贴附件失败：" + error.Message); }
        return false;
    }

    private async System.Threading.Tasks.Task PickAttachmentAsync(string kind)
    {
        if (TopLevel.GetTopLevel(this) is not MainWindow owner) return;
        if (kind == "link")
        {
            var url = new TextBox { PlaceholderText = "https://", MinWidth = 280 };
            var add = new Button { Content = "添加链接" };
            var cancel = new Button { Content = "取消", IsCancel = true };
            var dialog = new Window { Title = "添加链接", Width = 440, Height = 180, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(16), Spacing = 12, Children = { url, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { cancel, add } } } };
            cancel.Click += (_, _) => dialog.Close();
            add.Click += (_, _) =>
            {
                if (!Uri.TryCreate(url.Text, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https")) { ReportActionError("请填写 HTTP/HTTPS 链接"); return; }
                AddContext(address.AbsoluteUri, "链接（未抓取网页内容）"); dialog.Close();
            };
            await FuFuCode.App.Views.SkinDialog.ShowAsync<object?>(dialog, owner); return;
        }
        if (kind == "folder")
        {
            var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "添加文件夹",
                AllowMultiple = true,
            });
            await AttachFilesAsync(folders.Select(f => f.TryGetLocalPath()).OfType<string>());
            return;
        }
        var filter = kind switch
        {
            "image" => new FilePickerFileType("图片") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.gif"] },
            "pdf" => new FilePickerFileType("PDF") { Patterns = ["*.pdf"] },
            _ => FilePickerFileTypes.All
        };
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = "添加" + filter.Name, AllowMultiple = true, FileTypeFilter = [filter] });
        await AttachFilesAsync(files.Select(f => f.TryGetLocalPath()).OfType<string>());
    }
    /// <summary>每次打开模型选择器都从空搜索开始；已有模型且无错误时不再每次弹出都重新拉取以免列表闪烁跳动。</summary>
    private void ModelPicker_Opened(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            if (vm.Settings.ModelPickerFilter.Length > 0)
                vm.Settings.ModelPickerFilter = string.Empty;
            if (!vm.Settings.IsModelsLoading &&
                (vm.Settings.ModelChoices.Count <= 1 || vm.Settings.HasModelsError) &&
                vm.Settings.RefreshModelsCommand.CanExecute(null))
                vm.Settings.RefreshModelsCommand.Execute(null);
        }
    }

    /// <summary>搜索框显式同步到 VM；不依赖控件的默认绑定触发时机。</summary>
    private void ModelPickerSearchBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm && sender is TextBox box)
            vm.Settings.ModelPickerFilter = box.Text ?? string.Empty;
    }

    internal PluginComposerHost? ComposerPluginHost { get; set; }

    internal void RefreshComposerPluginMenu()
    {
        if (ComposerMoreButton.Flyout is not MenuFlyout menu || DataContext is not MainViewModel vm) return;
        while (menu.Items.Count > _composerBaseMenuItemCount) menu.Items.RemoveAt(_composerBaseMenuItemCount);
        ComposerPluginHost?.Populate(menu, vm);
    }

    private void ComposerChanged(object? sender, PropertyChangedEventArgs e) => RefreshComposerTools();
    private void TimelineChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => RefreshRuler();
    private void RefreshComposerTools()
    {
        if (DataContext is not MainViewModel vm) return;
        _updatingComposer = true;
        try
        {
            _executionMode.SelectedIndex = Array.IndexOf(_modes, vm.Input.ApprovalLevel);
            _executionMode.IsEnabled = vm.Input.CanChangeExecutionMode;
            if (_executionModeButton is not null)
            {
                _executionModeButton.IsEnabled = vm.Input.CanChangeExecutionMode;
                _executionModeButton.IsVisible = vm.Input.ShowsExecutionMode;
            }
            if (_sessionPermissionsButton is not null)
            {
                _sessionPermissionsButton.IsEnabled = vm.Input.SupportsSessionPermissions;
                _sessionPermissionsButton.IsVisible = vm.Input.SupportsSessionPermissions;
            }
            ThinkingButton.IsEnabled = vm.Settings.CanChangeModel;
            if (_executionModeMenu is not null) BuildExecutionModeMenu(_executionModeMenu);
            if (ThinkingButton.Flyout is MenuFlyout thinkingMenu) BuildThinkingMenu(thinkingMenu, vm);
        }
        finally { _updatingComposer = false; }
        // 即时预览只在有内容时占位，空草稿不挤占输入区；编辑器始终可用。
        DraftPreview.IsVisible = _livePreview && vm.Input.DraftText.Trim().Length > 0;
        Input.IsVisible = true;
        // 完整富文本：表格、LaTeX、图片、代码高亮；草稿里相对图片按当前项目根解析。
        DraftPreviewText.Markdown = vm.Input.DraftText;
        DraftPreviewText.ImageBasePath = vm.ProjectRootPath;
        RefreshAttachmentPreviews(vm);
    }

    /// <summary>给图标绑动态资源：Data 取 Icon.*，Foreground 取 App* 画刷。</summary>
    private static T BindIcon<T>(T icon, string dataKey, string brushKey) where T : PathIcon
    {
        Infrastructure.IconResources.Apply(icon, dataKey);
        icon.Bind(PathIcon.ForegroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(brushKey));
        return icon;
    }

    /// <summary>权限说明卡里的一行：accent 图标块 + 标题 + 描述。</summary>
    private static Control DetailRow(string iconKey, string title, string description)
    {
        var tile = new Border
        {
            Width = 34, Height = 34, CornerRadius = new Avalonia.CornerRadius(8),
            VerticalAlignment = VerticalAlignment.Top,
        };
        tile.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("ControlFillColorSecondaryBrush"));
        tile.Child = BindIcon(new PathIcon
        {
            Width = 16, Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        }, iconKey, "AppTextPrimary");

        // 统一字阶：行标题 13 归入 14（正文级）。
        var caption = new TextBlock { Text = title, FontSize = 14, FontWeight = Avalonia.Media.FontWeight.SemiBold };
        var detail = new TextBlock { Text = description, FontSize = 12, TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Avalonia.Thickness(0, 2, 0, 0) };
        detail.Classes.Add("secondary");
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Margin = new Avalonia.Thickness(12, 0, 0, 0) };
        texts.Children.Add(caption); texts.Children.Add(detail);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        grid.Children.Add(tile);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        return new Border { Padding = new Avalonia.Thickness(14, 10), Child = grid };
    }

    /// <summary>卡内行之间的 1px 发丝分隔线。</summary>
    private static Border Divider()
    {
        var rule = new Border { Height = 1, Margin = new Avalonia.Thickness(14, 0, 14, 0) };
        rule.Bind(Border.BackgroundProperty, new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension("AppDividerSubtle"));
        return rule;
    }
}
