using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.App.Features.Imports;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Views;

/// <summary>
/// 设置 → 储存 → 会话导入。
/// 严格沿用 <see cref="SettingsLayout"/> 行卡与 <c>SettingsStyles.axaml</c> 语义样式，
/// 不写内嵌样式、不写裸 hex、不写内联字号、不堆辅助说明文案。
/// </summary>
public sealed class SessionImportSettingsView : UserControl
{
    private SessionImportSettingsViewModel? _vm;
    private readonly StackPanel _root = new() { Spacing = 0 };
    private readonly StackPanel _filtersHost = new() { Spacing = 0 };
    private readonly StackPanel _candidatesHost = new() { Spacing = 0 };
    private readonly StackPanel _previewHost = new() { Spacing = 0 };
    private readonly StackPanel _resultHost = new() { Spacing = 0 };
    private readonly TextBox _searchBox;
    private readonly TextBox _customPathBox;
    private bool _syncingBoxes;
    private bool _optionsExpanded;

    public SessionImportSettingsView()
    {
        Infrastructure.ScopedStyles.Attach(this, "SettingsStyles.axaml");

        _searchBox = new TextBox
        {
            PlaceholderText = "筛选标题、工作区或 ID",
            MinWidth = 220,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _searchBox.Classes.Add("searchInput");
        AutomationProperties.SetAutomationId(_searchBox, "imports-search");
        _searchBox.TextChanged += (_, _) =>
        {
            if (_syncingBoxes || _vm is null) return;
            _vm.SearchText = _searchBox.Text ?? string.Empty;
        };

        _customPathBox = new TextBox
        {
            PlaceholderText = "可选：文件或目录路径",
            MinWidth = 220,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(_customPathBox, "imports-custom-path");
        _customPathBox.TextChanged += (_, _) =>
        {
            if (_syncingBoxes || _vm is null) return;
            _vm.CustomPath = _customPathBox.Text ?? string.Empty;
        };

        _root.Children.Add(_filtersHost);
        _root.Children.Add(_candidatesHost);
        _root.Children.Add(_previewHost);
        _root.Children.Add(_resultHost);
        Content = _root;

        DataContextChanged += (_, _) => AttachViewModel();
        PropertyChanged += (_, args) =>
        {
            if (args.Property == IsVisibleProperty && IsVisible)
            {
                RenderAll();
                _ = _vm?.EnsureLoadedAsync();
            }
        };
    }

    private void AttachViewModel()
    {
        if (ReferenceEquals(_vm, DataContext)) return;
        if (_vm is not null) _vm.ViewChanged -= OnViewChanged;
        _vm = DataContext as SessionImportSettingsViewModel;
        if (_vm is not null) _vm.ViewChanged += OnViewChanged;
        RenderAll();
        if (IsVisible && _vm is not null)
            _ = _vm.EnsureLoadedAsync();
    }

    private void OnViewChanged() => Dispatcher.UIThread.Post(RenderAll);

    private void RenderAll()
    {
        if (_vm is not { } vm)
        {
            _filtersHost.Children.Clear();
            _candidatesHost.Children.Clear();
            _previewHost.Children.Clear();
            _resultHost.Children.Clear();
            return;
        }

        _syncingBoxes = true;
        try
        {
            if (_searchBox.Text != vm.SearchText) _searchBox.Text = vm.SearchText;
            if (_customPathBox.Text != vm.CustomPath) _customPathBox.Text = vm.CustomPath;
        }
        finally { _syncingBoxes = false; }

        RenderFilters(vm);
        RenderCandidates(vm);
        RenderPreview(vm);
        RenderResult(vm);
    }

    private void RenderFilters(SessionImportSettingsViewModel vm)
    {
        _filtersHost.Children.Clear();
        _filtersHost.Children.Add(SettingsLayout.GroupHeader("来源与范围", first: true));

        if (!vm.IsAvailable)
        {
            _filtersHost.Children.Add(SettingsLayout.Group(
                SettingsLayout.Row("会话导入暂不可用", vm.StatusText, null, "Info")));
            return;
        }

        // 来源选择
        var sourceCombo = new ComboBox { MinWidth = 200, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(sourceCombo, "imports-source");
        var sourceKeys = new List<string> { "auto" };
        sourceCombo.Items.Add("全部来源");
        foreach (var s in vm.Sources)
        {
            sourceKeys.Add(s.Id);
            var suffix = s.Available ? $" ({s.EstimatedSessions})" : " (未检测到)";
            sourceCombo.Items.Add(s.DisplayName + suffix);
        }
        var selectedIdx = sourceKeys.FindIndex(k => string.Equals(k, vm.SelectedSourceId, StringComparison.OrdinalIgnoreCase));
        sourceCombo.SelectedIndex = selectedIdx >= 0 ? selectedIdx : 0;
        sourceCombo.IsEnabled = !vm.IsBusy;
        sourceCombo.SelectionChanged += (_, _) =>
        {
            if (sourceCombo.SelectedIndex < 0 || sourceCombo.SelectedIndex >= sourceKeys.Count) return;
            var next = sourceKeys[sourceCombo.SelectedIndex];
            if (string.Equals(vm.SelectedSourceId, next, StringComparison.OrdinalIgnoreCase)) return;
            vm.SelectedSourceId = next;
            _ = vm.ScanAsync();
        };

        // 范围选择 + 扫描按钮
        var scopeCombo = new ComboBox { MinWidth = 140, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(scopeCombo, "imports-scope");
        scopeCombo.Items.Add("仅当前项目");
        scopeCombo.Items.Add("全部项目");
        scopeCombo.SelectedIndex = vm.AllProjects || !vm.HasActiveProject ? 1 : 0;
        scopeCombo.IsEnabled = !vm.IsBusy && vm.HasActiveProject;
        scopeCombo.SelectionChanged += (_, _) =>
        {
            var nextAll = scopeCombo.SelectedIndex == 1;
            if (vm.AllProjects == nextAll) return;
            vm.AllProjects = nextAll;
            _ = vm.ScanAsync();
        };

        var rescanBtn = new Button { Content = vm.IsScanning ? "扫描中…" : "重新扫描", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetAutomationId(rescanBtn, "imports-rescan");
        rescanBtn.IsEnabled = vm.CanScan;
        rescanBtn.Click += (_, _) => _ = vm.ScanAsync();

        var scopeControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        scopeControls.Children.Add(scopeCombo);
        scopeControls.Children.Add(rescanBtn);

        // 自定义路径行
        DetachFromParent(_customPathBox);
        var pickFileBtn = new Button { Content = "文件", VerticalAlignment = VerticalAlignment.Center };
        pickFileBtn.Classes.Add("subtle");
        pickFileBtn.IsEnabled = !vm.IsBusy;
        pickFileBtn.Click += (_, _) => _ = PickFileAsync(vm);

        var pickFolderBtn = new Button { Content = "目录", VerticalAlignment = VerticalAlignment.Center };
        pickFolderBtn.Classes.Add("subtle");
        pickFolderBtn.IsEnabled = !vm.IsBusy;
        pickFolderBtn.Click += (_, _) => _ = PickFolderAsync(vm);

        var clearPathBtn = new Button { Content = "清除", VerticalAlignment = VerticalAlignment.Center, IsVisible = !string.IsNullOrWhiteSpace(vm.CustomPath) };
        clearPathBtn.Classes.Add("subtle");
        clearPathBtn.IsEnabled = !vm.IsBusy;
        clearPathBtn.Click += (_, _) =>
        {
            vm.CustomPath = string.Empty;
            _ = vm.ScanAsync();
        };

        var pathControls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        pathControls.Children.Add(_customPathBox);
        pathControls.Children.Add(pickFileBtn);
        pathControls.Children.Add(pickFolderBtn);
        pathControls.Children.Add(clearPathBtn);

        // 折叠选项卡
        var modeCombo = new ComboBox { MinWidth = 150, VerticalAlignment = VerticalAlignment.Center };
        modeCombo.Items.Add("标准");
        modeCombo.Items.Add("仅文本纪要");
        modeCombo.SelectedIndex = vm.Mode == "transcript-only" ? 1 : 0;
        modeCombo.IsEnabled = !vm.IsBusy;
        modeCombo.SelectionChanged += (_, _) => vm.Mode = modeCombo.SelectedIndex == 1 ? "transcript-only" : "standard";

        var conflictCombo = new ComboBox { MinWidth = 150, VerticalAlignment = VerticalAlignment.Center };
        conflictCombo.Items.Add("跳过已有");
        conflictCombo.Items.Add("增量更新");
        conflictCombo.Items.Add("另存副本");
        conflictCombo.SelectedIndex = vm.OnConflict switch { "update" => 1, "duplicate" => 2, _ => 0 };
        conflictCombo.IsEnabled = !vm.IsBusy;
        conflictCombo.SelectionChanged += (_, _) => vm.OnConflict = conflictCombo.SelectedIndex switch
        {
            1 => "update",
            2 => "duplicate",
            _ => "skip",
        };

        var subagentToggle = new ToggleSwitch { OnContent = "", OffContent = "", IsChecked = vm.IncludeSubagents, IsEnabled = !vm.IsBusy };
        subagentToggle.IsCheckedChanged += (_, _) =>
        {
            var next = subagentToggle.IsChecked == true;
            if (vm.IncludeSubagents == next) return;
            vm.IncludeSubagents = next;
            _ = vm.ScanAsync();
        };

        var optionChildren = new List<Control>
        {
            SettingsLayout.Row("保真模式", null, modeCombo, "Sliders"),
            SettingsLayout.Row("冲突策略", null, conflictCombo, "History"),
            SettingsLayout.ToggleRow("包含子代理会话", null, subagentToggle, "Branch"),
        };
        if (vm.HasActiveProject)
        {
            var forceProjectToggle = new ToggleSwitch { OnContent = "", OffContent = "", IsChecked = vm.ForceCurrentProject, IsEnabled = !vm.IsBusy };
            forceProjectToggle.IsCheckedChanged += (_, _) => vm.ForceCurrentProject = forceProjectToggle.IsChecked == true;
            optionChildren.Add(SettingsLayout.ToggleRow("统一归入当前项目", vm.ActiveProjectPath, forceProjectToggle, "Folder"));
        }

        var optionsCard = SettingsLayout.ExpanderCard(
            "导入选项",
            null,
            vm.OptionsSummary,
            optionChildren.ToArray(),
            iconKey: "Settings",
            expanded: _optionsExpanded,
            automationId: "imports-options");
        if (optionsCard.Child is StackPanel expStack && expStack.Children.FirstOrDefault() is Border expHeader)
            expHeader.PointerPressed += (_, _) => _optionsExpanded = !_optionsExpanded;

        _filtersHost.Children.Add(SettingsLayout.Group(
            SettingsLayout.Row("来源", null, sourceCombo, "History"),
            SettingsLayout.Row("扫描范围", vm.AllProjects ? "全部项目" : vm.ActiveProjectPath, scopeControls, "Folder"),
            SettingsLayout.Row("自定义路径", null, pathControls, "Open"),
            optionsCard));

        if (!string.IsNullOrWhiteSpace(vm.ErrorText))
            _filtersHost.Children.Add(BuildErrorBanner(vm.ErrorText));
        if (vm.Warnings.Count > 0)
            _filtersHost.Children.Add(SettingsLayout.Note(string.Join("\n", vm.Warnings), warning: true));
    }

    private void RenderCandidates(SessionImportSettingsViewModel vm)
    {
        _candidatesHost.Children.Clear();
        if (!vm.IsAvailable) return;

        var headerLabel = vm.AllCandidates.Count == 0
            ? "候选会话"
            : $"候选会话（{vm.FilteredCandidates.Count}/{vm.AllCandidates.Count}）";
        _candidatesHost.Children.Add(SettingsLayout.GroupHeader(headerLabel));

        // 顶部筛选与动作栏
        DetachFromParent(_searchBox);
        var selectAllBtn = new Button { Content = "全选可导入", VerticalAlignment = VerticalAlignment.Center };
        selectAllBtn.Classes.Add("subtle");
        selectAllBtn.IsEnabled = !vm.IsBusy && vm.ImportableFilteredCount > 0;
        AutomationProperties.SetAutomationId(selectAllBtn, "imports-select-all");
        selectAllBtn.Click += (_, _) => vm.SelectAllImportable();

        var clearSelBtn = new Button { Content = "清空选择", VerticalAlignment = VerticalAlignment.Center };
        clearSelBtn.Classes.Add("subtle");
        clearSelBtn.IsEnabled = !vm.IsBusy && vm.SelectedCount > 0;
        clearSelBtn.Click += (_, _) => vm.ClearSelection();

        var importBtn = new Button
        {
            Content = vm.IsImporting ? "导入中…" : vm.SelectedCount > 0 ? $"导入所选 ({vm.SelectedCount})" : "导入所选",
            VerticalAlignment = VerticalAlignment.Center,
        };
        importBtn.Classes.Add("accent");
        importBtn.IsEnabled = vm.CanImport;
        AutomationProperties.SetAutomationId(importBtn, "imports-run");
        importBtn.Click += (_, _) => _ = vm.RunImportAsync();

        var toolbarRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        toolbarRight.Children.Add(selectAllBtn);
        toolbarRight.Children.Add(clearSelBtn);
        if (vm.IsBusy)
        {
            var cancelBtn = new Button { Content = "取消", VerticalAlignment = VerticalAlignment.Center };
            cancelBtn.Click += (_, _) => vm.CancelActive();
            toolbarRight.Children.Add(cancelBtn);
        }
        toolbarRight.Children.Add(importBtn);

        var toolbarGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 10,
        };
        toolbarGrid.Classes.Add("settingsControlRow");
        Grid.SetColumn(_searchBox, 0);
        Grid.SetColumn(toolbarRight, 1);
        toolbarGrid.Children.Add(_searchBox);
        toolbarGrid.Children.Add(toolbarRight);

        var toolbarPanel = new Border { Child = toolbarGrid };
        toolbarPanel.Classes.Add("settingsPanel");
        _candidatesHost.Children.Add(toolbarPanel);

        if (!string.IsNullOrWhiteSpace(vm.StatusText))
            _candidatesHost.Children.Add(SettingsLayout.Note(vm.StatusText));

        if (vm.FilteredCandidates.Count == 0)
        {
            if (!vm.IsScanning)
            {
                var emptyText = vm.AllCandidates.Count == 0 ? "未发现可导入会话" : "没有匹配的候选会话";
                _candidatesHost.Children.Add(SettingsLayout.Group(SettingsLayout.Row(emptyText, null, null, "Search")));
            }
            return;
        }

        var visible = vm.FilteredCandidates.Take(vm.VisibleLimit).ToArray();
        var rows = new List<Control>(visible.Length + 1);
        foreach (var item in visible)
            rows.Add(BuildCandidateRow(vm, item));
        _candidatesHost.Children.Add(SettingsLayout.Group(rows.ToArray()));

        if (vm.HasMoreCandidates)
        {
            var remaining = vm.FilteredCandidates.Count - visible.Length;
            var moreBtn = new Button
            {
                Content = $"显示更多（剩余 {remaining} 条）",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 4, 0, 8),
            };
            moreBtn.Classes.Add("subtle");
            moreBtn.Click += (_, _) => vm.ShowMore();
            _candidatesHost.Children.Add(moreBtn);
        }
    }

    private Control BuildCandidateRow(SessionImportSettingsViewModel vm, ImportCandidateItem item)
    {
        var check = new CheckBox
        {
            IsChecked = item.IsSelected,
            IsEnabled = !vm.IsBusy,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        AutomationProperties.SetName(check, "选择导入：" + item.DisplayTitle);
        check.IsCheckedChanged += (_, _) => item.IsSelected = check.IsChecked == true;

        var isFocused = ReferenceEquals(vm.FocusedCandidate, item);
        var previewBtn = new Button
        {
            Content = isFocused ? "预览中" : "预览",
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(10, 4),
        };
        if (!isFocused) previewBtn.Classes.Add("subtle");
        previewBtn.Click += (_, _) => _ = vm.LoadPreviewAsync(item);

        var titleBlock = new TextBlock { Text = item.DisplayTitle };
        titleBlock.Classes.Add("settingsRowTitle");
        var descBlock = new TextBlock { Text = item.MetaLine };
        descBlock.Classes.Add("settingsRowDesc");

        var textStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(descBlock);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
        };
        Grid.SetColumn(check, 0);
        Grid.SetColumn(textStack, 1);
        Grid.SetColumn(previewBtn, 2);
        grid.Children.Add(check);
        grid.Children.Add(textStack);
        grid.Children.Add(previewBtn);

        var row = new Border { Child = grid };
        row.Classes.Add("settingsRow");
        return row;
    }

    private void RenderPreview(SessionImportSettingsViewModel vm)
    {
        _previewHost.Children.Clear();
        if (vm.FocusedCandidate is not { } focused) return;

        _previewHost.Children.Add(SettingsLayout.GroupHeader("预览"));

        var stack = new StackPanel { Spacing = 6 };
        var title = new TextBlock { Text = focused.DisplayTitle };
        title.Classes.Add("settingsRowTitle");
        stack.Children.Add(title);

        if (vm.IsPreviewing)
        {
            var loading = new TextBlock { Text = "正在读取会话预览…" };
            loading.Classes.Add("settingsRowDesc");
            stack.Children.Add(loading);
        }
        else if (!string.IsNullOrWhiteSpace(vm.PreviewError))
        {
            var err = new TextBlock { Text = "预览失败：" + vm.PreviewError, TextWrapping = TextWrapping.Wrap };
            err.Classes.Add("settingsRowDesc");
            err[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppCriticalForeground");
            stack.Children.Add(err);
        }
        else if (vm.Preview is { } p)
        {
            var statsParts = new List<string>
            {
                $"[{p.Candidate.SourceBadge}] {p.Candidate.SourceDisplayName}",
                $"{p.TotalMessages} 轮（用户 {p.UserMessages} / 助手 {p.AssistantMessages}）",
            };
            if (p.ToolCalls > 0) statsParts.Add($"工具 {p.ToolCalls}");
            if (p.Images > 0) statsParts.Add($"图片 {p.Images}");
            if (p.ThinkingBlocks > 0) statsParts.Add($"思考 {p.ThinkingBlocks}");
            if (!string.IsNullOrWhiteSpace(p.SourceModel)) statsParts.Add(p.SourceModel);
            statsParts.Add(SessionImportSettingsViewModel.FormatBytes(p.Candidate.SizeBytes));

            var stats = new TextBlock { Text = string.Join(" · ", statsParts), TextWrapping = TextWrapping.Wrap };
            stats.Classes.Add("settingsRowDesc");
            stack.Children.Add(stats);

            if (!string.IsNullOrWhiteSpace(p.Candidate.OriginalWorkspace))
            {
                var wsLine = p.Candidate.ResolvedWorkspace is not null
                    ? p.Candidate.FoldedFrom is not null
                        ? $"工作区：{p.Candidate.OriginalWorkspace} → {p.Candidate.ResolvedWorkspace}"
                        : $"工作区：{p.Candidate.ResolvedWorkspace}"
                    : $"原工作区（目录缺失）：{p.Candidate.OriginalWorkspace}";
                var ws = new TextBlock { Text = wsLine, TextWrapping = TextWrapping.Wrap };
                ws.Classes.Add("settingsRowDesc");
                stack.Children.Add(ws);
            }

            if (p.Warnings.Count > 0)
            {
                var warn = new TextBlock { Text = string.Join("\n", p.Warnings), TextWrapping = TextWrapping.Wrap };
                warn.Classes.Add("settingsRowDesc");
                warn[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("AppCriticalForeground");
                stack.Children.Add(warn);
            }

            AppendPreviewMessages(stack, p.HeadMessages);
            if (p.TailMessages.Count > 0)
            {
                var sep = new TextBlock { Text = "…" };
                sep.Classes.Add("meta");
                stack.Children.Add(sep);
                AppendPreviewMessages(stack, p.TailMessages);
            }
        }

        var panel = new Border { Child = stack };
        panel.Classes.Add("settingsPanel");
        _previewHost.Children.Add(panel);
    }

    private static void AppendPreviewMessages(StackPanel stack, IReadOnlyList<HostImportPreviewMessage> messages)
    {
        foreach (var msg in messages)
        {
            var role = msg.Role switch
            {
                "user" => "用户",
                "assistant" => "助手",
                _ => msg.Role,
            };
            var extras = new List<string>(3);
            if (msg.ToolCallCount > 0) extras.Add($"{msg.ToolCallCount} 工具");
            if (msg.ImageCount > 0) extras.Add($"{msg.ImageCount} 图");
            if (msg.HasThinking) extras.Add("思考");
            var prefix = extras.Count > 0 ? $"[{role} · {string.Join('/', extras)}] " : $"[{role}] ";
            var line = new TextBlock { Text = prefix + msg.Preview, TextWrapping = TextWrapping.Wrap };
            line.Classes.Add("settingsRowDesc");
            stack.Children.Add(line);
        }
    }

    private void RenderResult(SessionImportSettingsViewModel vm)
    {
        _resultHost.Children.Clear();
        if (vm.LastResult is not { } result) return;

        _resultHost.Children.Add(SettingsLayout.GroupHeader("导入结果"));
        var rows = new List<Control>
        {
            SettingsLayout.Row(
                $"已导入 {result.Imported} · 更新 {result.Updated} · 跳过 {result.Skipped} · 失败 {result.Failed}",
                $"模式：{result.Mode} · 冲突：{result.OnConflict} · {SessionImportSettingsViewModel.FormatBytes(result.TotalBytes)}",
                null,
                result.Failed > 0 ? "Warning" : "CheckmarkCircle"),
        };

        foreach (var entry in result.Entries.Take(20))
        {
            var label = string.IsNullOrWhiteSpace(entry.SessionName) ? entry.ExternalId : entry.SessionName;
            var statusLabel = SessionImportSettingsViewModel.FormatEntryStatus(entry.Status);
            var detailParts = new List<string> { $"[{entry.SourceBadge}] {statusLabel}" };
            if (entry.MessageCount > 0) detailParts.Add($"{entry.MessageCount} 条");
            if (!string.IsNullOrWhiteSpace(entry.Detail)) detailParts.Add(entry.Detail);

            Button? openBtn = null;
            if (entry.Status is "imported" or "updated" &&
                !string.IsNullOrWhiteSpace(entry.SessionId) &&
                vm.CanOpenImportedSession)
            {
                var sessionId = entry.SessionId;
                openBtn = new Button { Content = "打开会话", Padding = new Thickness(10, 4) };
                openBtn.Classes.Add("subtle");
                AutomationProperties.SetAutomationId(openBtn, "imports-open-" + sessionId);
                openBtn.Click += (_, _) => _ = vm.OpenImportedSessionAsync(sessionId);
            }

            rows.Add(SettingsLayout.Row(label, string.Join(" · ", detailParts), openBtn,
                entry.Status == "failed" ? "Warning" : "Chat"));
        }

        _resultHost.Children.Add(SettingsLayout.Group(rows.ToArray()));
    }

    private static Control BuildErrorBanner(string message)
    {
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        text.Classes.Add("body");
        var card = new Border { Child = text, Margin = new Thickness(0, 0, 0, 8) };
        card.Classes.Add("errorCard");
        return card;
    }

    private async Task PickFileAsync(SessionImportSettingsViewModel vm)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        try
        {
            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择外部会话文件",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new("会话文件") { Patterns = ["*.jsonl", "*.jsonl.zst", "*.json", "*.zip"] },
                    new("所有文件") { Patterns = ["*.*"] },
                ],
            });
            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;
            vm.CustomPath = path;
            await vm.ScanAsync();
        }
        catch (Exception ex)
        {
            vm.ErrorText = ex.GetBaseException().Message;
        }
    }

    private async Task PickFolderAsync(SessionImportSettingsViewModel vm)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return;
        try
        {
            var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "选择外部会话目录",
                AllowMultiple = false,
            });
            var path = folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
            if (string.IsNullOrWhiteSpace(path)) return;
            vm.CustomPath = path;
            await vm.ScanAsync();
        }
        catch (Exception ex)
        {
            vm.ErrorText = ex.GetBaseException().Message;
        }
    }

    private static void DetachFromParent(Control control)
    {
        switch (control.Parent)
        {
            case Panel p: p.Children.Remove(control); break;
            case Decorator d when ReferenceEquals(d.Child, control): d.Child = null; break;
            case ContentControl c when ReferenceEquals(c.Content, control): c.Content = null; break;
        }
    }
}
