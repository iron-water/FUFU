using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Hosting;

namespace FuFuCode.Setup.UI;

/// <summary>
/// Clean dark Fluent fallback installer window used when --plain is specified or when
/// the optional fancy guide module is absent. Covers the full 6-step setup flow.
/// </summary>
public sealed class PlainInstallWindow : Window
{
    private static readonly IBrush BgBrush = new SolidColorBrush(Color.Parse("#0D1117"));
    private static readonly IBrush CardBrush = new SolidColorBrush(Color.Parse("#161B22"));
    private static readonly IBrush BorderBrushColor = new SolidColorBrush(Color.Parse("#2B3544"));
    private static readonly IBrush AccentBrush = new SolidColorBrush(Color.Parse("#39C5BB"));
    private static readonly IBrush MutedTextBrush = new SolidColorBrush(Color.Parse("#8B949E"));
    private static readonly IBrush WarnBrush = new SolidColorBrush(Color.Parse("#E3B341"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#F85149"));

    private readonly SetupArguments _args;
    private readonly SetupConfiguration _config;
    private readonly ContentControl _stageHost = new();
    private readonly TextBlock _stepHeader = new() { FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
    private readonly TextBlock _stepCounter = new() { FontSize = 12, Foreground = MutedTextBrush };
    private readonly Button _backBtn = new() { Content = "上一步", MinWidth = 96 };
    private readonly Button _nextBtn = new() { Content = "下一步", MinWidth = 112 };
    private readonly Button _cancelBtn = new() { Content = "取消", MinWidth = 84 };

    private int _stepIndex;
    private bool _acceptedDisclaimer;
    private bool _auditRunning;
    private bool _installing;
    private bool _installFinished;
    private bool _launchOnFinish = true;
    private bool _cleanupFinalized;
    private EnvironmentAuditReport? _audit;
    private InstallExecutionResult? _installResult;
    private CancellationTokenSource? _cts;

    // Step 5 live controls
    private ProgressBar? _installBar;
    private TextBlock? _installStatus;
    private TextBlock? _installDetail;

    public PlainInstallWindow(SetupArguments args, SetupConfiguration config)
    {
        _args = args;
        _config = config;

        Title = "FuFuCode 安装程序";
        Width = 820;
        Height = 580;
        MinWidth = 740;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = BgBrush;
        Icon = SetupApp.TryLoadWindowIcon();

        _backBtn.Click += (_, _) => GoBack();
        _nextBtn.Click += async (_, _) => await GoNextAsync();
        _cancelBtn.Click += (_, _) => Close();

        var root = new DockPanel { Margin = new Thickness(24) };

        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        DockPanel.SetDock(header, Dock.Top);
        var titleStack = new StackPanel { Spacing = 2 };
        titleStack.Children.Add(_stepHeader);
        titleStack.Children.Add(_stepCounter);
        header.Children.Add(titleStack);
        root.Children.Add(header);

        var footer = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        var rightButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(rightButtons, Dock.Right);
        rightButtons.Children.Add(_backBtn);
        rightButtons.Children.Add(_nextBtn);
        footer.Children.Add(rightButtons);
        footer.Children.Add(_cancelBtn);
        root.Children.Add(footer);

        var bodyCard = new Border
        {
            Background = CardBrush,
            BorderBrush = BorderBrushColor,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(18),
            Child = _stageHost
        };
        root.Children.Add(bodyCard);

        Content = root;
        Closing += OnWindowClosing;

        RenderStep();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_installing)
        {
            e.Cancel = true;
            return;
        }
        FinalizePostInstallChoiceIfNeeded();
        _cts?.Cancel();
    }

    private void GoBack()
    {
        if (_installing || _installFinished || _stepIndex <= 0) return;
        _stepIndex--;
        RenderStep();
    }

    private async Task GoNextAsync()
    {
        if (_installing) return;

        if (_stepIndex == 5)
        {
            FinalizePostInstallChoiceIfNeeded();
            if (_launchOnFinish && _installResult is { Succeeded: true } && !_args.PreviewMode)
            {
                var exe = Path.Combine(_installResult.InstallDirectory, "FuFuCode.exe");
                if (File.Exists(exe))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
                    }
                    catch { }
                }
            }
            Close();
            return;
        }

        if (_stepIndex == 3)
        {
            _stepIndex = 4;
            RenderStep();
            await RunInstallAsync();
            return;
        }

        _stepIndex++;
        RenderStep();
    }

    private void RenderStep()
    {
        _stepCounter.Text = $"步骤 {_stepIndex + 1} / 6" + (_args.PreviewMode ? " · 预览模式（不写入磁盘）" : string.Empty);
        _backBtn.IsEnabled = _stepIndex > 0 && _stepIndex < 4 && !_installing;
        _cancelBtn.IsVisible = _stepIndex < 5;
        _cancelBtn.IsEnabled = !_installing;

        switch (_stepIndex)
        {
            case 0:
                _stepHeader.Text = "欢迎安装 FuFuCode";
                _nextBtn.Content = "开始设置";
                _nextBtn.IsEnabled = true;
                _stageHost.Content = BuildIntroView();
                break;

            case 1:
                _stepHeader.Text = "免责与使用条款";
                _nextBtn.Content = "同意并体检";
                _nextBtn.IsEnabled = _acceptedDisclaimer;
                _stageHost.Content = BuildDisclaimerView();
                break;

            case 2:
                _stepHeader.Text = "本机环境体检与兼容性审查";
                _nextBtn.Content = "继续配置";
                _nextBtn.IsEnabled = _audit is not null && !_auditRunning;
                _stageHost.Content = BuildAuditView();
                if (_audit is null && !_auditRunning)
                    _ = RunAuditAsync();
                break;

            case 3:
                _stepHeader.Text = "安装与内核配置";
                _nextBtn.Content = "开始安装";
                _nextBtn.IsEnabled = true;
                _stageHost.Content = BuildConfigView();
                break;

            case 4:
                _stepHeader.Text = "正在安装 FuFuCode";
                _nextBtn.Content = "安装中...";
                _nextBtn.IsEnabled = false;
                _stageHost.Content = BuildInstallingView();
                break;

            case 5:
                _stepHeader.Text = _installResult?.Succeeded == true ? "FuFuCode 安装完成" : "安装未完成";
                _nextBtn.Content = "完成";
                _nextBtn.IsEnabled = true;
                _stageHost.Content = BuildCompleteView();
                break;
        }
    }

    private Control BuildIntroView()
    {
        var stack = new StackPanel { Spacing = 14 };
        stack.Children.Add(new TextBlock
        {
            Text = "原生多端协同 AI 编码工作台（Desktop · FUI · CLI · FumoHost）",
            FontSize = 15,
            FontWeight = FontWeight.Medium,
            Foreground = AccentBrush
        });

        stack.Children.Add(MakeFeatureCard("全栈离线就绪", "内置共享 .NET 11 运行时与桌面/终端/常驻内核，免提权安装到用户目录。"));
        stack.Children.Add(MakeFeatureCard("FUMO 原生内核与安全策略", "纯 C# 驱动，支持 Starry v4 检查点、多代理团队协作与可选写隔离策略。"));
        stack.Children.Add(MakeFeatureCard("零残留卸载保障", "安装完成可一键卸载，自动清理快捷方式、PATH、协议与全部运行期注册表项。"));
        return stack;
    }

    private Control BuildDisclaimerView()
    {
        var dock = new DockPanel();
        var check = new CheckBox
        {
            Content = "我已阅读并同意上述使用与免责条款",
            IsChecked = _acceptedDisclaimer,
            Margin = new Thickness(0, 12, 0, 0)
        };
        check.IsCheckedChanged += (_, _) =>
        {
            _acceptedDisclaimer = check.IsChecked == true;
            _nextBtn.IsEnabled = _acceptedDisclaimer;
        };
        DockPanel.SetDock(check, Dock.Bottom);
        dock.Children.Add(check);

        var box = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Text = """
                1. 本软件按“现状（AS IS）”提供，仅供本地开发与研究使用。
                2. FuFuCode 内置代码执行、文件读写与外部模型调用能力；请在执行破坏性命令或连接外部模型前自行核对权限与审批级别。
                3. 本程序不会在未经明确配置的情况下上传你的源代码或 API 凭据；API Key 仅保存在本机 Windows 凭据管理器中。
                4. 升级旧版本时，如本机体检检测到不兼容数据格式，请先使用备份升级或并存隔离方案以保护历史会话。
                5. 如附带第三方 VRM 模型，请遵守对应模型作者的许可与再分发条款。
                """
        };
        dock.Children.Add(box);
        return dock;
    }

    private Control BuildAuditView()
    {
        if (_auditRunning || _audit is null)
        {
            return new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Spacing = 12,
                Children =
                {
                    new ProgressBar { IsIndeterminate = true, Width = 280 },
                    new TextBlock { Text = "正在执行 E1–E6 本机环境与数据兼容性体检...", Foreground = MutedTextBrush }
                }
            };
        }

        var dock = new DockPanel();
        if (_audit.HasHardIncompatibilities)
        {
            var planPanel = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#2B181A")),
                BorderBrush = DangerBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 12, 0, 0)
            };
            var ps = new StackPanel { Spacing = 6 };
            ps.Children.Add(new TextBlock { Text = "检测到旧版数据/配置不兼容项，请选择处理方案：", Foreground = DangerBrush, FontWeight = FontWeight.SemiBold });

            var r1 = new RadioButton { GroupName = "CompatPlan", Content = "备份旧数据后就地升级（推荐）", IsChecked = _config.UpgradePlan == UpgradePlanMode.BackupAndUpgrade };
            var r2 = new RadioButton { GroupName = "CompatPlan", Content = "安装到独立目录与独立数据目录（并存隔离）", IsChecked = _config.UpgradePlan == UpgradePlanMode.SideBySideIsolate };
            var r3 = new RadioButton { GroupName = "CompatPlan", Content = "仅导出 JSON 兼容性报告并中止安装", IsChecked = _config.UpgradePlan == UpgradePlanMode.ExportReportAndAbort };
            r1.IsCheckedChanged += (_, _) => { if (r1.IsChecked == true) _config.UpgradePlan = UpgradePlanMode.BackupAndUpgrade; };
            r2.IsCheckedChanged += (_, _) => { if (r2.IsChecked == true) _config.UpgradePlan = UpgradePlanMode.SideBySideIsolate; };
            r3.IsCheckedChanged += (_, _) => { if (r3.IsChecked == true) _config.UpgradePlan = UpgradePlanMode.ExportReportAndAbort; };
            ps.Children.Add(r1);
            ps.Children.Add(r2);
            ps.Children.Add(r3);
            planPanel.Child = ps;
            DockPanel.SetDock(planPanel, Dock.Bottom);
            dock.Children.Add(planPanel);
        }

        var list = new StackPanel { Spacing = 6 };
        foreach (var c in _audit.Checks)
        {
            var badgeColor = c.Severity switch
            {
                AuditSeverity.Ok => AccentBrush,
                AuditSeverity.Warn => WarnBrush,
                AuditSeverity.Incompatible => DangerBrush,
                _ => MutedTextBrush
            };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("50,150,*") };
            row.Children.Add(new TextBlock { Text = c.CategoryId, Foreground = badgeColor, FontWeight = FontWeight.SemiBold });
            var nameTb = new TextBlock { Text = c.Name, Foreground = Brushes.White };
            Grid.SetColumn(nameTb, 1);
            row.Children.Add(nameTb);
            var sumTb = new TextBlock { Text = c.Summary, Foreground = MutedTextBrush, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(sumTb, 2);
            row.Children.Add(sumTb);
            list.Children.Add(row);
        }

        dock.Children.Add(new ScrollViewer { Content = list });
        return dock;
    }

    private Control BuildConfigView()
    {
        var tabs = new TabControl();
        tabs.Items.Add(new TabItem { Header = "安装与集成", Content = BuildC1Tab() });
        tabs.Items.Add(new TabItem { Header = "模型与网络", Content = BuildC2Tab() });
        tabs.Items.Add(new TabItem { Header = "性能与工作区", Content = BuildC4Tab() });
        tabs.Items.Add(new TabItem { Header = "FUMO 内核与安全", Content = BuildC5Tab() });
        return tabs;
    }

    private Control BuildC1Tab()
    {
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };

        var dirBox = new TextBox { Text = _config.InstallDirectory };
        dirBox.TextChanged += (_, _) => _config.InstallDirectory = dirBox.Text ?? string.Empty;
        var browseBtn = new Button { Content = "浏览...", Margin = new Thickness(8, 0, 0, 0) };
        browseBtn.Click += async (_, _) =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择安装目录" });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { Length: > 0 } local)
            {
                dirBox.Text = local;
                _config.InstallDirectory = local;
            }
        };
        var dirRow = new DockPanel();
        DockPanel.SetDock(browseBtn, Dock.Right);
        dirRow.Children.Add(browseBtn);
        dirRow.Children.Add(dirBox);
        stack.Children.Add(new TextBlock { Text = "安装目录", Foreground = MutedTextBrush });
        stack.Children.Add(dirRow);

        var customDataChk = new CheckBox { Content = "使用独立数据目录（写入 data-root.txt）", IsChecked = _config.UseCustomDataRoot };
        var customDataBox = new TextBox { Text = _config.CustomDataRoot, IsEnabled = _config.UseCustomDataRoot, PlaceholderText = _config.ResolveEffectiveDataRoot() };
        customDataChk.IsCheckedChanged += (_, _) =>
        {
            _config.UseCustomDataRoot = customDataChk.IsChecked == true;
            customDataBox.IsEnabled = _config.UseCustomDataRoot;
        };
        customDataBox.TextChanged += (_, _) => _config.CustomDataRoot = customDataBox.Text ?? string.Empty;
        stack.Children.Add(customDataChk);
        stack.Children.Add(customDataBox);

        stack.Children.Add(MakeBoundCheck("创建桌面快捷方式", _config.CreateDesktopShortcut, v => _config.CreateDesktopShortcut = v));
        stack.Children.Add(MakeBoundCheck("创建开始菜单快捷方式", _config.CreateStartMenuShortcut, v => _config.CreateStartMenuShortcut = v));
        stack.Children.Add(MakeBoundCheck("添加到用户 PATH（注册 fufucode / fui 命令）", _config.AddToUserPath, v => _config.AddToUserPath = v));
        stack.Children.Add(MakeBoundCheck("注册 fufucode:// 协议", _config.RegisterUrlProtocol, v => _config.RegisterUrlProtocol = v));
        stack.Children.Add(MakeBoundCheck("开机自启 FumoHost 后台内核", _config.EnableFumoHostAutostart, v => _config.EnableFumoHostAutostart = v));

        return new ScrollViewer { Content = stack };
    }

    private Control BuildC2Tab()
    {
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };
        stack.Children.Add(MakeLabeledTextBox("代理 URL（留空直连）", _config.ProxyUrl, v => _config.ProxyUrl = v, "http://127.0.0.1:7890"));

        var enableEp = MakeBoundCheck("预配置模型端点", _config.ConfigureEndpoint, v => _config.ConfigureEndpoint = v);
        stack.Children.Add(enableEp);

        stack.Children.Add(MakeLabeledTextBox("端点 Base URL", _config.EndpointBaseUrl, v => _config.EndpointBaseUrl = v, "https://api.openai.com/v1"));
        stack.Children.Add(MakeLabeledTextBox("模型 ID", _config.EndpointModelId, v => _config.EndpointModelId = v, "gpt-5 / claude-sonnet-4-6"));
        stack.Children.Add(MakeLabeledTextBox("API Key 环境变量名", _config.EndpointApiKeyEnvVar, v => _config.EndpointApiKeyEnvVar = v, "OPENAI_API_KEY"));

        var secretBox = new TextBox { PasswordChar = '●', Text = _config.EndpointApiKeySecret, PlaceholderText = "可选：写入 Windows 凭据管理器（不落明文 JSON）" };
        secretBox.TextChanged += (_, _) => _config.EndpointApiKeySecret = secretBox.Text ?? string.Empty;
        stack.Children.Add(new TextBlock { Text = "API Key（安全存储）", Foreground = MutedTextBrush });
        stack.Children.Add(secretBox);

        var testBtn = new Button { Content = "测试 /models 连通性" };
        var testResult = new TextBlock { Foreground = MutedTextBrush, VerticalAlignment = VerticalAlignment.Center };
        testBtn.Click += async (_, _) =>
        {
            testBtn.IsEnabled = false;
            testResult.Text = "测试中...";
            var (ok, msg) = await ConfigWriter.TestEndpointConnectivityAsync(_config);
            testResult.Foreground = ok ? AccentBrush : WarnBrush;
            testResult.Text = msg;
            testBtn.IsEnabled = true;
        };
        stack.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { testBtn, testResult } });
        stack.Children.Add(MakeBoundCheck("自动检查版本更新", _config.AutoCheckUpdates, v => _config.AutoCheckUpdates = v));

        return new ScrollViewer { Content = stack };
    }

    private Control BuildC4Tab()
    {
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };
        stack.Children.Add(MakeBoundCheck("强制软件渲染（无独立 GPU / 远程桌面兼容）", _config.SoftwareRendering, v => _config.SoftwareRendering = v));
        stack.Children.Add(MakeBoundCheck("禁用透明模糊等视觉特效", _config.DisableVisualEffects, v => _config.DisableVisualEffects = v));
        stack.Children.Add(MakeBoundCheck("缩减终端回滚缓冲以节省内存", _config.ReduceTerminalScrollback, v => _config.ReduceTerminalScrollback = v));
        stack.Children.Add(MakeBoundCheck("降低后台浏览器扩展内存占用", _config.ReduceBackgroundBrowserMemory, v => _config.ReduceBackgroundBrowserMemory = v));
        stack.Children.Add(MakeLabeledTextBox("工作区缓存池根目录（可选）", _config.WorkspacePoolRoot, v => _config.WorkspacePoolRoot = v, "留空使用默认位置"));
        stack.Children.Add(MakeLabeledTextBox("工作区缓存预算 GB（可选）", _config.WorkspacePoolBudgetGb?.ToString() ?? string.Empty, v =>
        {
            _config.WorkspacePoolBudgetGb = long.TryParse(v, out var gb) && gb > 0 ? gb : null;
        }, "例如 20"));
        return new ScrollViewer { Content = stack };
    }

    private Control BuildC5Tab()
    {
        var stack = new StackPanel { Spacing = 10, Margin = new Thickness(4, 10, 4, 4) };

        var shells = new[] { "auto", "pwsh", "powershell", "cmd", "git-bash" };
        var shellCombo = new ComboBox { ItemsSource = shells, SelectedItem = _config.PreferredShell, MinWidth = 180 };
        shellCombo.SelectionChanged += (_, _) => _config.PreferredShell = shellCombo.SelectedItem?.ToString() ?? "auto";
        stack.Children.Add(MakeInlineField("首选 Shell", shellCombo));

        var cpCombo = new ComboBox { ItemsSource = new[] { "auto", "on", "off" }, SelectedItem = _config.StarryCheckpointsMode, MinWidth = 180 };
        cpCombo.SelectionChanged += (_, _) => _config.StarryCheckpointsMode = cpCombo.SelectedItem?.ToString() ?? "auto";
        stack.Children.Add(MakeInlineField("Starry v4 检查点", cpCombo));

        var apprCombo = new ComboBox { ItemsSource = new[] { "Full", "Automatic", "Rules", "Human" }, SelectedItem = _config.DefaultApprovalLevel, MinWidth = 180 };
        apprCombo.SelectionChanged += (_, _) => _config.DefaultApprovalLevel = apprCombo.SelectedItem?.ToString() ?? "Full";
        stack.Children.Add(MakeInlineField("默认工具审批级别", apprCombo));

        stack.Children.Add(MakeBoundCheck("启用原生联网搜索", _config.NativeWebSearch, v => _config.NativeWebSearch = v));
        stack.Children.Add(MakeBoundCheck("启用安全策略（默认关闭以保持极客无感）", _config.EnableSecurityPolicy, v => _config.EnableSecurityPolicy = v));
        stack.Children.Add(MakeBoundCheck("预置敏感文件保护规则（.ssh / .env / credentials）", _config.LoadSensitiveFilePresets, v => _config.LoadSensitiveFilePresets = v));

        var advPanel = new StackPanel { Spacing = 8 };
        advPanel.Children.Add(MakeBoundCheck("启用工作区写隔离（WriteIsolation）", _config.EnableWriteIsolation, v => _config.EnableWriteIsolation = v));
        advPanel.Children.Add(MakeLabeledTextBox("额外可写根目录（分号分隔）", _config.WritableRootsSemicolon, v => _config.WritableRootsSemicolon = v, "C:\\Projects;D:\\Work"));
        advPanel.Children.Add(MakeBoundCheck("信任项目内 MCP 配置（~/.fumo/mcp.json）", _config.TrustProjectMcpConfig, v => _config.TrustProjectMcpConfig = v));
        advPanel.Children.Add(MakeLabeledTextBox("自定义 Shell ID（CustomShellSpec）", _config.CustomShellId, v => _config.CustomShellId = v, "例如 nushell"));
        advPanel.Children.Add(MakeLabeledTextBox("自定义 Shell 可执行路径", _config.CustomShellExecutable, v => _config.CustomShellExecutable = v, "C:\\Tools\\nu.exe"));
        stack.Children.Add(new Expander { Header = "高级内核与自定义 Shell", Content = advPanel });

        return new ScrollViewer { Content = stack };
    }

    private Control BuildInstallingView()
    {
        _installBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0, Height = 12 };
        _installStatus = new TextBlock { Text = "准备安装...", FontSize = 15, Foreground = Brushes.White };
        _installDetail = new TextBlock { Text = string.Empty, Foreground = MutedTextBrush, TextTrimming = TextTrimming.CharacterEllipsis };
        return new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12,
            Margin = new Thickness(16),
            Children = { _installStatus, _installBar, _installDetail }
        };
    }

    private Control BuildCompleteView()
    {
        var stack = new StackPanel { Spacing = 12 };
        if (_installResult is { Succeeded: true })
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"已成功安装 FuFuCode v{_installResult.AppVersion}",
                FontSize = 16,
                FontWeight = FontWeight.SemiBold,
                Foreground = AccentBrush
            });
            stack.Children.Add(new TextBlock { Text = $"安装目录：{_installResult.InstallDirectory}", Foreground = MutedTextBrush });
            stack.Children.Add(new TextBlock { Text = $"数据目录：{_installResult.DataRoot}", Foreground = MutedTextBrush });
            if (!string.IsNullOrWhiteSpace(_installResult.BackupDirectory))
                stack.Children.Add(new TextBlock { Text = $"旧版数据备份：{_installResult.BackupDirectory}", Foreground = WarnBrush });

            stack.Children.Add(MakeFeatureCard("快捷命令", "终端输入 fufucode 启动 CLI，输入 fui 启动全屏终端工作台。"));

            var launchChk = new CheckBox { Content = "关闭向导后立即启动 FuFuCode", IsChecked = _launchOnFinish };
            launchChk.IsCheckedChanged += (_, _) => _launchOnFinish = launchChk.IsChecked == true;
            stack.Children.Add(launchChk);

            var showFancyCleanup = _args.PreviewMode ||
                InstallExecutor.HasInstalledFancyGuidePack(_installResult.InstallDirectory) ||
                FancyModuleLoader.HasFancyModule();
            if (showFancyCleanup)
            {
                var cleanupChk = new CheckBox
                {
                    Content = "完成界面初始化后自动销毁花哨引导资源（释放空间；取消勾选则保留用于卸载时的初音告别引导）",
                    IsChecked = _config.CleanupFancyGuideOnExit
                };
                cleanupChk.IsCheckedChanged += (_, _) => _config.CleanupFancyGuideOnExit = cleanupChk.IsChecked == true;
                stack.Children.Add(cleanupChk);
            }
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = _installResult?.ErrorMessage ?? "安装失败。",
                Foreground = DangerBrush,
                TextWrapping = TextWrapping.Wrap
            });
        }
        return stack;
    }

    private async Task RunAuditAsync()
    {
        _auditRunning = true;
        _nextBtn.IsEnabled = false;
        _cts = new CancellationTokenSource();
        try
        {
            var report = await EnvironmentAuditor.RunAuditAsync(
                _config.InstallDirectory,
                _config.UseCustomDataRoot ? _config.CustomDataRoot : null,
                probeNetwork: !_args.PreviewMode,
                ct: _cts.Token);

            _audit = report;
            if (!string.IsNullOrWhiteSpace(report.DetectedProxyUrl) && string.IsNullOrWhiteSpace(_config.ProxyUrl))
                _config.ProxyUrl = report.DetectedProxyUrl;
            if (report.SystemReducedMotion)
                _config.DisableVisualEffects = true;
            if (report.HasHardIncompatibilities)
                _config.UpgradePlan = UpgradePlanMode.BackupAndUpgrade;
            if (report.ExistingInstall is { } ex)
            {
                if (string.IsNullOrWhiteSpace(_args.InstallDirOverride))
                    _config.InstallDirectory = ex.InstallDir;
                ConfigWriter.LoadExistingInto(_config, ex.DataRoot);
            }
        }
        catch { }
        finally
        {
            _auditRunning = false;
            Dispatcher.UIThread.Post(RenderStep);
        }
    }

    private async Task RunInstallAsync()
    {
        _installing = true;
        _cts = new CancellationTokenSource();
        var progress = new Progress<InstallProgressUpdate>(u =>
        {
            if (_installBar is not null) _installBar.Value = Math.Clamp(u.Fraction * 100.0, 0, 100);
            if (_installStatus is not null) _installStatus.Text = u.StageTitle;
            if (_installDetail is not null) _installDetail.Text = u.Detail;
        });

        try
        {
            if (_args.PreviewMode)
            {
                var stages = new[]
                {
                    ("dotnet", "共享 .NET 11 运行时", 0.25),
                    ("host", "FumoHost 常驻内核宿主", 0.50),
                    ("fui", "FUI 全屏终端工作台", 0.72),
                    ("app", "FuFuCode 桌面端", 0.90),
                    ("config", "写入用户配置（预览模拟）", 1.0)
                };
                foreach (var (k, title, f) in stages)
                {
                    ((IProgress<InstallProgressUpdate>)progress).Report(new InstallProgressUpdate(k, title, f, $"[Preview] {title}", true));
                    await Task.Delay(320, _cts.Token);
                }
                _installResult = new InstallExecutionResult(true, _config.InstallDirectory, _config.ResolveEffectiveDataRoot(),
                    _args.AppVersionOverride ?? "3.2.0", 0, 0, null, null);
            }
            else
            {
                _audit ??= await EnvironmentAuditor.RunAuditAsync(_config.InstallDirectory, probeNetwork: false, ct: _cts.Token);
                _installResult = await InstallExecutor.ExecuteAsync(_args, _config, _audit, progress, ct: _cts.Token);
            }
        }
        finally
        {
            _installing = false;
            _installFinished = true;
            _stepIndex = 5;
            Dispatcher.UIThread.Post(RenderStep);
        }
    }

    private void FinalizePostInstallChoiceIfNeeded()
    {
        if (_cleanupFinalized || _args.PreviewMode || _installResult is not { Succeeded: true })
            return;
        _cleanupFinalized = true;
        InstallExecutor.FinalizeOptionalFancyGuidePack(_installResult.InstallDirectory, _config.CleanupFancyGuideOnExit);
    }

    private static Border MakeFeatureCard(string title, string detail) => new()
    {
        Background = new SolidColorBrush(Color.Parse("#1C2330")),
        BorderBrush = BorderBrushColor,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(6),
        Padding = new Thickness(12),
        Child = new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = title, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White },
                new TextBlock { Text = detail, Foreground = MutedTextBrush, TextWrapping = TextWrapping.Wrap }
            }
        }
    };

    private static CheckBox MakeBoundCheck(string text, bool initial, Action<bool> setter)
    {
        var chk = new CheckBox { Content = text, IsChecked = initial };
        chk.IsCheckedChanged += (_, _) => setter(chk.IsChecked == true);
        return chk;
    }

    private static Control MakeLabeledTextBox(string label, string initial, Action<string> setter, string watermark)
    {
        var box = new TextBox { Text = initial, PlaceholderText = watermark };
        box.TextChanged += (_, _) => setter(box.Text ?? string.Empty);
        return new StackPanel
        {
            Spacing = 4,
            Children = { new TextBlock { Text = label, Foreground = MutedTextBrush }, box }
        };
    }

    private static Control MakeInlineField(string label, Control field)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(new TextBlock { Text = label, Width = 140, VerticalAlignment = VerticalAlignment.Center, Foreground = MutedTextBrush });
        row.Children.Add(field);
        return row;
    }
}
