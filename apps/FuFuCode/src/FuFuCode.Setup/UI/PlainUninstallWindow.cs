using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.Setup.Engine;

namespace FuFuCode.Setup.UI;

/// <summary>
/// Clean dark Fluent plain uninstaller window. Automatically used whenever the user chose
/// post-onboarding cleanup of setup/fancy/ (default) or manually deleted setup/fancy/.
/// Performs the exact same U0–U6 zero-leftover cleanup as the fancy uninstaller.
/// </summary>
public sealed class PlainUninstallWindow : Window
{
    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#0D1117"));
    private static readonly IBrush CardBrush = new SolidColorBrush(Color.Parse("#161B22"));
    private static readonly IBrush BorderBrushColor = new SolidColorBrush(Color.Parse("#2B3544"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#39C5BB"));
    private static readonly IBrush MutedTextBrush = new SolidColorBrush(Color.Parse("#8B949E"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#F85149"));

    private readonly SetupArguments _args;
    private readonly UninstallInventory _inventory;
    private readonly UninstallSelection _selection = new();
    private readonly ContentControl _stageHost = new();
    private readonly TextBlock _header = new() { Text = "卸载 FuFuCode", FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
    private readonly Button _actionBtn = new() { Content = "开始卸载", MinWidth = 112 };
    private readonly Button _cancelBtn = new() { Content = "取消", MinWidth = 84 };

    private bool _u1DoubleConfirmed;
    private bool _running;
    private bool _finished;
    private UninstallExecutionResult? _result;
    private ProgressBar? _bar;
    private TextBlock? _statusText;
    private TextBlock? _detailText;

    public PlainUninstallWindow(SetupArguments args, UninstallInventory inventory)
    {
        _args = args;
        _inventory = inventory;

        Title = "FuFuCode 卸载程序";
        Width = 740;
        Height = 560;
        MinWidth = 660;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = BgBrush;
        Icon = SetupApp.TryLoadWindowIcon();

        _actionBtn.Click += async (_, _) => await OnActionClickAsync();
        _cancelBtn.Click += (_, _) => Close();

        var root = new DockPanel { Margin = new Thickness(24) };
        DockPanel.SetDock(_header, Dock.Top);
        _header.Margin = new Thickness(0, 0, 0, 14);
        root.Children.Add(_header);

        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(_actionBtn, Dock.Right);
        footer.Children.Add(_actionBtn);
        footer.Children.Add(_cancelBtn);
        root.Children.Add(footer);

        root.Children.Add(new Border
        {
            Background = CardBrush,
            BorderBrush = BorderBrushColor,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16),
            Child = _stageHost
        });

        Content = root;
        Closing += (_, e) => { if (_running) e.Cancel = true; };

        _stageHost.Content = BuildSelectionView();
    }

    private Control BuildSelectionView()
    {
        var stack = new StackPanel { Spacing = 10 };

        stack.Children.Add(new TextBlock
        {
            Text = "必选清理（U0 · 零残留标准卸载）",
            FontWeight = FontWeight.SemiBold,
            Foreground = AccentBrush
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"• 程序目录：{_inventory.InstallDirectory}（{UninstallExecutor.FormatBytes(_inventory.InstallDirBytes)}）\n" +
                   "• 快捷方式、用户 PATH、fufucode:// 协议、Toast AUMID、FumoHost 自启、浏览器 NativeMessaging 与全部运行期注册表项及 %TEMP% 残留",
            Foreground = MutedTextBrush,
            TextWrapping = TextWrapping.Wrap
        });

        stack.Children.Add(new Separator { Margin = new Thickness(0, 6) });
        stack.Children.Add(new TextBlock
        {
            Text = "可选清理（默认全部保留）",
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White
        });

        var u1ConfirmChk = new CheckBox
        {
            Content = "我确认永久删除全部历史会话、数据库与个人配置（不可恢复）",
            Foreground = DangerBrush,
            IsVisible = false,
            Margin = new Thickness(24, 0, 0, 0)
        };
        u1ConfirmChk.IsCheckedChanged += (_, _) =>
        {
            _u1DoubleConfirmed = u1ConfirmChk.IsChecked == true;
            UpdateActionButtonState();
        };

        var u1Chk = new CheckBox
        {
            Content = $"[U1] 删除用户数据目录：{_inventory.DataRoot}（{UninstallExecutor.FormatBytes(_inventory.DataRootBytes)}）"
        };
        u1Chk.IsCheckedChanged += (_, _) =>
        {
            _selection.RemoveUserDataRoot = u1Chk.IsChecked == true;
            u1ConfirmChk.IsVisible = _selection.RemoveUserDataRoot;
            if (!_selection.RemoveUserDataRoot)
            {
                u1ConfirmChk.IsChecked = false;
                _u1DoubleConfirmed = false;
            }
            UpdateActionButtonState();
        };
        stack.Children.Add(u1Chk);
        stack.Children.Add(u1ConfirmChk);

        if (_inventory.UserInstalledExtensions.Count > 0)
        {
            var u2 = new CheckBox
            {
                Content = $"[U2] 删除用户自装扩展（{_inventory.UserInstalledExtensions.Count} 个，{UninstallExecutor.FormatBytes(_inventory.UserExtensionsBytes)}；不勾选则自动保留到数据目录）"
            };
            u2.IsCheckedChanged += (_, _) => _selection.RemoveUserExtensions = u2.IsChecked == true;
            stack.Children.Add(u2);
        }

        if (_inventory.SavedCredentialTargets.Count > 0)
        {
            var u3 = new CheckBox
            {
                Content = $"[U3] 清理 Windows 凭据管理器中的模型 API Key（{_inventory.SavedCredentialTargets.Count} 项）"
            };
            u3.IsCheckedChanged += (_, _) => _selection.RemoveCredentials = u3.IsChecked == true;
            stack.Children.Add(u3);
        }

        if (Directory.Exists(_inventory.GlobalFumoDir))
        {
            var u4 = new CheckBox
            {
                Content = $"[U4] 清理全局 {_inventory.GlobalFumoDir}（{UninstallExecutor.FormatBytes(_inventory.GlobalFumoBytes)}）"
            };
            u4.IsCheckedChanged += (_, _) => _selection.RemoveGlobalFumoDir = u4.IsChecked == true;
            stack.Children.Add(u4);
        }

        if (_inventory.WorkspacePoolDirs.Count > 0)
        {
            var u5 = new CheckBox
            {
                Content = $"[U5] 清理工作区缓存池（{_inventory.WorkspacePoolDirs.Count} 处，{UninstallExecutor.FormatBytes(_inventory.WorkspacePoolBytes)}）"
            };
            u5.IsCheckedChanged += (_, _) => _selection.RemoveWorkspacePools = u5.IsChecked == true;
            stack.Children.Add(u5);
        }

        if (_inventory.HasDevDriveTaskOrVhdx)
        {
            var u6 = new CheckBox
            {
                Content = $"[U6] 移除 FuFuCode Dev Drive 计划任务与虚拟磁盘（{UninstallExecutor.FormatBytes(_inventory.DevDriveBytes)}，需要管理员确认）"
            };
            u6.IsCheckedChanged += (_, _) => _selection.RemoveDevDrive = u6.IsChecked == true;
            stack.Children.Add(u6);
        }

        return new ScrollViewer { Content = stack };
    }

    private void UpdateActionButtonState()
    {
        if (_running)
        {
            _actionBtn.IsEnabled = false;
            return;
        }
        _actionBtn.IsEnabled = !_selection.RemoveUserDataRoot || _u1DoubleConfirmed;
    }

    private async Task OnActionClickAsync()
    {
        if (_finished)
        {
            Close();
            return;
        }
        if (_running) return;

        _running = true;
        _cancelBtn.IsEnabled = false;
        _actionBtn.IsEnabled = false;
        _actionBtn.Content = "卸载中...";

        _bar = new ProgressBar { Minimum = 0, Maximum = 100, Height = 12 };
        _statusText = new TextBlock { Text = "准备卸载...", FontSize = 15, Foreground = Brushes.White };
        _detailText = new TextBlock { Foreground = MutedTextBrush };
        _stageHost.Content = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12,
            Margin = new Thickness(12),
            Children = { _statusText, _bar, _detailText }
        };

        var progress = new Progress<UninstallProgressUpdate>(u =>
        {
            if (_bar is not null) _bar.Value = Math.Clamp(u.Fraction * 100.0, 0, 100);
            if (_statusText is not null) _statusText.Text = u.Title;
            if (_detailText is not null) _detailText.Text = u.Detail;
        });

        try
        {
            if (_args.PreviewMode)
            {
                foreach (var (k, title, f) in new[]
                {
                    ("processes", "关闭运行中进程（预览）", 0.30),
                    ("program", "清理程序目录（预览）", 0.65),
                    ("registry", "清理注册表与快捷方式（预览）", 1.0)
                })
                {
                    ((IProgress<UninstallProgressUpdate>)progress).Report(new UninstallProgressUpdate(k, title, f, "[Preview] 不实际删除文件"));
                    await Task.Delay(320);
                }
                _result = new UninstallExecutionResult(true, ["[预览模式] 未修改本机文件或注册表"], [], null, null);
            }
            else
            {
                _result = await UninstallExecutor.ExecuteAsync(_inventory, _selection, progress);
            }
        }
        finally
        {
            _running = false;
            _finished = true;
            Dispatcher.UIThread.Post(ShowSummaryView);
        }
    }

    private void ShowSummaryView()
    {
        _header.Text = _result?.Succeeded == true ? "FuFuCode 已卸载" : "卸载遇到问题";
        _cancelBtn.IsVisible = false;
        _actionBtn.Content = "关闭";
        _actionBtn.IsEnabled = true;

        var stack = new StackPanel { Spacing = 8 };
        if (_result is { Succeeded: true })
        {
            stack.Children.Add(new TextBlock { Text = "已完成以下清理：", FontWeight = FontWeight.SemiBold, Foreground = AccentBrush });
            foreach (var item in _result.CleanedItems)
                stack.Children.Add(new TextBlock { Text = "• " + item, Foreground = MutedTextBrush, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(_result.PreservedExtensionsDir))
                stack.Children.Add(new TextBlock { Text = $"用户扩展已安全保留于：{_result.PreservedExtensionsDir}", Foreground = AccentBrush });
            foreach (var warn in _result.Warnings)
                stack.Children.Add(new TextBlock { Text = "⚠ " + warn, Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            stack.Children.Add(new TextBlock { Text = _result?.ErrorMessage ?? "卸载失败。", Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap });
        }
        _stageHost.Content = new ScrollViewer { Content = stack };
    }
}
