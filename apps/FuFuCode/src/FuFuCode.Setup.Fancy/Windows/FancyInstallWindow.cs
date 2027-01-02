using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Fancy.Visuals;
using FuFuVrm.Stage;

namespace FuFuCode.Setup.Fancy.Windows;

/// <summary>
/// Frameless pixel-neon 6-act Miku installer window inspired by Image-1.
/// Features smooth stage mood transitions, dynamic Pixel Miku / drop-in VRM presenter,
/// safe zero-risk Act-1 highlight auto-assist (never auto-clicks risky steps),
/// E1–E6 environment + hard compatibility audit, C1/C2/C4/C5 top pixel tabs,
/// live PixelEqualizerBar + module energy nodes, and default-checked post-onboarding cleanup.
/// </summary>
public sealed class FancyInstallWindow : Window
{
    private static readonly IBrush CyanBrush = new SolidColorBrush(Color.Parse("#39C5BB"));
    private static readonly IBrush CyanBrightBrush = new SolidColorBrush(Color.Parse("#78FFF5"));
    private static readonly IBrush MagentaBrush = new SolidColorBrush(Color.Parse("#FF2A85"));
    private static readonly IBrush PanelBrush = new SolidColorBrush(Color.Parse("#CC0C1426"));
    private static readonly IBrush PanelBorderBrush = new SolidColorBrush(Color.Parse("#9939C5BB"));
    private static readonly IBrush SubtleBorderBrush = new SolidColorBrush(Color.Parse("#5539C5BB"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#9FB4C9"));
    private static readonly IBrush WarnBrush = new SolidColorBrush(Color.Parse("#F5C451"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#FF4F6D"));

    private static readonly string[] StepLabels =
    [
        "01 导览", "02 条款", "03 体检", "04 配置", "05 安装", "06 启航"
    ];

    private static readonly (string Key, string Label, int NoteIndex)[] InstallModules =
    [
        ("dotnet", ".NET 11", 0),
        ("cli", "CLI", 1),
        ("host", "FumoHost", 2),
        ("fui", "FUI", 3),
        ("app", "Desktop", 4),
        ("ext", "Extensions", 5),
        ("config", "Config", 6)
    ];

    private readonly SetupArguments _args;
    private readonly SetupConfiguration _config;
    private readonly FastPixelStageCanvas _stageCanvas;
    private readonly MikuGuidePresenter _guide;
    private readonly ElectroSynthAudio _audio = new();
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private readonly DispatcherTimer _frameTimer;
    private double _lastFrameSeconds;
    private double _lastActivitySeconds;

    private readonly Border[] _stepPills = new Border[6];
    private readonly TextBlock[] _stepPillTexts = new TextBlock[6];
    private readonly TextBlock _speechLine = new()
    {
        FontSize = 13,
        Foreground = CyanBrightBrush,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly ContentControl _actHost = new();
    private readonly Button _backBtn;
    private readonly Button _nextBtn;
    private readonly Button _muteBtn;
    private readonly Button? _modeSwitchBtn;
    private readonly Button? _shaderBtn;
    private readonly TextBlock _footerModeLabel = new()
    {
        FontSize = 11,
        Foreground = MutedBrush,
        VerticalAlignment = VerticalAlignment.Center
    };
    private bool _mockInjectIncompatible;

    // Act 1 safe zero-risk highlight card auto-assist state.
    private readonly Button[] _introCardButtons = new Button[3];
    private Border? _autoAssistBanner;
    private TextBlock? _autoAssistLabel;
    private DispatcherTimer? _autoAssistTimer;
    private int _activeIntroCard;
    private int _autoAssistTicks;
    private bool _autoAssistCancelled;

    // Act 4 top pixel tabs state.
    private int _activeConfigTab;
    private readonly Button[] _configTabBtns = new Button[4];
    private ContentControl? _configTabHost;

    // Act 5 live install controls.
    private PixelEqualizerBar? _eqBar;
    private TextBlock? _installStageTitle;
    private TextBlock? _installDetailText;
    private readonly Dictionary<string, Border> _moduleBadges = new(StringComparer.OrdinalIgnoreCase);

    private int _actIndex;
    private bool _disclaimerAccepted;
    private bool _auditRunning;
    private bool _installing;
    private bool _installFinished;
    private bool _launchOnFinish = true;
    private bool _cleanupFinalized;
    private EnvironmentAuditReport? _audit;
    private InstallExecutionResult? _installResult;
    private CancellationTokenSource? _cts;

    public FancyInstallWindow(SetupArguments args, SetupConfiguration config)
    {
        _args = args;
        _config = config;

        Title = "FuFuCode 安装引导";
        Width = 1080;
        Height = 680;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Icon = SetupApp.TryLoadWindowIcon();

        var reducedMotion = OperatingSystem.IsWindows() && RegistrySetupHelper.IsSystemReducedMotionEnabled();

        _stageCanvas = new FastPixelStageCanvas
        {
            FrameInset = 32f,
            SpectrumAnchorX = 0.24f,
            SpectrumAnchorY = 0.53f,
            Mood = StageMood.DeepSpace,
            ReducedMotion = reducedMotion
        };

        _guide = new MikuGuidePresenter(args.AvatarPath);
        _guide.SetReducedMotion(reducedMotion);
        _guide.CharacterInteracted += OnGuideInteracted;

        _frameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _frameTimer.Tick += OnUnifiedFrameTick;
        if (!reducedMotion)
        {
            _lastFrameSeconds = _frameClock.Elapsed.TotalSeconds;
            _frameTimer.Start();
        }

        _muteBtn = MakeChromePillButton("🔊 SFX", OnToggleMute);
        if (_guide.HasVrmLoaded)
        {
            _modeSwitchBtn = MakeChromePillButton("切像素立绘", OnToggleAvatarMode);
            _shaderBtn = MakeChromePillButton(_guide.ActiveShaderName, OnCycleShader);
        }
        _guide.PresentationModeChanged += RefreshPresenterButtons;
        RefreshPresenterButtons();

        _backBtn = MakeNeonButton("上一步", primary: false);
        _backBtn.Click += (_, _) => GoBack();

        _nextBtn = MakeNeonButton("开始导览", primary: true);
        _nextBtn.Click += async (_, _) => await GoNextAsync();
        BindOptionHover(_nextBtn, PixelOptionIcon.CheckOk, OptionReactionTone.Excited, isPrimaryCta: true);

        var root = new Grid { ClipToBounds = false };
        root.Children.Add(_stageCanvas);

        // Left overflowing Miku character container.
        var guideContainer = new Grid
        {
            Width = 420,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(4, 18, 0, 26),
            ClipToBounds = false,
            Children = { _guide }
        };
        root.Children.Add(guideContainer);

        // Right interactive HUD inside chamfered frame.
        var hud = new DockPanel
        {
            Margin = new Thickness(408, 50, 54, 48)
        };

        var topBar = BuildTopBar();
        DockPanel.SetDock(topBar, Dock.Top);
        hud.Children.Add(topBar);

        var stepBar = BuildStepBar();
        DockPanel.SetDock(stepBar, Dock.Top);
        hud.Children.Add(stepBar);

        var speechBanner = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#AA091628")),
            BorderBrush = SubtleBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 7),
            Margin = new Thickness(0, 0, 0, 10),
            Child = _speechLine
        };
        DockPanel.SetDock(speechBanner, Dock.Top);
        hud.Children.Add(speechBanner);

        var footer = BuildFooter();
        DockPanel.SetDock(footer, Dock.Bottom);
        hud.Children.Add(footer);

        var contentCard = new Border
        {
            Background = PanelBrush,
            BorderBrush = PanelBorderBrush,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(16),
            Child = _actHost
        };
        hud.Children.Add(contentCard);

        root.Children.Add(hud);
        Content = root;

        PointerMoved += OnWindowPointerMoved;
        PointerExited += (_, _) => _guide.ClearGaze();
        Closing += OnWindowClosing;

        EnterAct(0);
    }

    private void OnUnifiedFrameTick(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized || !IsVisible) return;
        var now = _frameClock.Elapsed.TotalSeconds;
        int targetIntervalMs;
        if (_guide.IsUsingVrmModel)
        {
            // Clean 30fps external stepping for 3D VRM (prevents 165Hz laptop vsync CPU saturation!).
            targetIntervalMs = 33;
        }
        else
        {
            var active = _guide.HasActivePixelMotion || (now - _lastActivitySeconds) < 0.75;
            targetIntervalMs = active ? 25 : 55;
        }
        if ((int)_frameTimer.Interval.TotalMilliseconds != targetIntervalMs)
            _frameTimer.Interval = TimeSpan.FromMilliseconds(targetIntervalMs);

        var dt = Math.Clamp((float)(now - _lastFrameSeconds), 0.001f, 0.06f);
        _lastFrameSeconds = now;
        _guide.AdvanceFrame(dt);
    }

    private void BindOptionHover(Control ctrl, PixelOptionIcon icon, OptionReactionTone tone, bool isPrimaryCta = false)
    {
        ctrl.PointerEntered += (_, _) =>
        {
            _lastActivitySeconds = _frameClock.Elapsed.TotalSeconds;
            _guide.OnOptionHovered(ctrl, icon, tone, isPrimaryCta);
        };
        ctrl.PointerExited += (_, _) => _guide.ClearOptionHover();
    }

    private Control BuildTopBar()
    {
        var bar = new DockPanel { Margin = new Thickness(0, 0, 0, 10), Background = Brushes.Transparent };
        bar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        };

        var rightControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        DockPanel.SetDock(rightControls, Dock.Right);

        if (_modeSwitchBtn is not null) rightControls.Children.Add(_modeSwitchBtn);
        if (_shaderBtn is not null) rightControls.Children.Add(_shaderBtn);
        rightControls.Children.Add(_muteBtn);
        rightControls.Children.Add(MakeChromePillButton("─", () => WindowState = WindowState.Minimized));
        rightControls.Children.Add(MakeChromePillButton("✕", () => { if (!_installing) Close(); }, isClose: true));
        bar.Children.Add(rightControls);

        var brandStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        brandStack.Children.Add(MakeEqualizerBrandMark());
        brandStack.Children.Add(new TextBlock
        {
            Text = "FuFuCode",
            FontSize = 22,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        });
        brandStack.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.Parse("#44FF2A85")),
            BorderBrush = MagentaBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(3),
            Padding = new Thickness(6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = _args.PreviewMode ? "MOCK" : "SETUP",
                FontSize = 10,
                FontWeight = FontWeight.Bold,
                Foreground = Brushes.White
            }
        });
        bar.Children.Add(brandStack);
        return bar;
    }

    private Control BuildStepBar()
    {
        var grid = new UniformGrid { Columns = 6, Margin = new Thickness(0, 0, 0, 10) };
        for (var i = 0; i < 6; i++)
        {
            var stepIdx = i;
            var tb = new TextBlock
            {
                Text = StepLabels[i],
                FontSize = 11,
                FontWeight = FontWeight.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = MutedBrush
            };
            var pill = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#880C1528")),
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(4, 5),
                Margin = new Thickness(i == 0 ? 0 : 4, 0, 0, 0),
                Cursor = _args.PreviewMode ? new Cursor(StandardCursorType.Hand) : Cursor.Default,
                Child = tb
            };
            if (_args.PreviewMode)
            {
                pill.PointerPressed += async (_, _) =>
                {
                    if (_installing) return;
                    _audio.Play(SynthCue.TabSwitch);
                    if (stepIdx == 4)
                    {
                        EnterAct(4);
                        await RunInstallAsync();
                    }
                    else if (stepIdx == 5)
                    {
                        _installResult ??= new InstallExecutionResult(
                            true, _config.InstallDirectory, _config.ResolveEffectiveDataRoot(),
                            _args.AppVersionOverride ?? "3.2.0", 511, 184_000_000, null, null);
                        EnterAct(5);
                    }
                    else
                    {
                        EnterAct(stepIdx);
                    }
                };
            }
            _stepPills[i] = pill;
            _stepPillTexts[i] = tb;
            grid.Children.Add(pill);
        }
        return grid;
    }

    private Control BuildFooter()
    {
        var bar = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(right, Dock.Right);
        right.Children.Add(_backBtn);
        right.Children.Add(_nextBtn);
        bar.Children.Add(right);

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (_args.PreviewMode)
        {
            left.Children.Add(MakeChromePillButton("卸载预览", OpenUninstallPreview));
            left.Children.Add(MakeChromePillButton("普通版", OpenPlainPreview));
        }
        left.Children.Add(_footerModeLabel);
        bar.Children.Add(left);
        return bar;
    }

    private void OnToggleAvatarMode()
    {
        _guide.ToggleVrmVsPixelMode();
        _audio.Play(SynthCue.TabSwitch);
        _stageCanvas.ExternalPulse = 0.7f;
        RefreshPresenterButtons();
    }

    private void RefreshPresenterButtons()
    {
        var isVrm = _guide.IsUsingVrmModel;
        if (_modeSwitchBtn is not null)
            _modeSwitchBtn.Content = isVrm ? "切像素立绘" : "切 3D 初音";
        if (_shaderBtn is not null)
            _shaderBtn.IsVisible = isVrm;
        _footerModeLabel.Text = isVrm
            ? $"3D · {_guide.LoadedAvatarLabel}"
            : _guide.HasVrmLoaded
                ? "GitHub 默认 · 高精像素初音"
                : "GitHub 默认 · 高精像素初音（放 .vrm 解锁 3D）";
    }

    private void OpenUninstallPreview()
    {
        _audio.Play(SynthCue.TabSwitch);
        var inv = CreateMockUninstallInventory();
        var win = new FancyUninstallWindow(_args with { Uninstall = true, PreviewMode = true }, inv);
        win.Show();
    }

    private void OpenPlainPreview()
    {
        _audio.Play(SynthCue.TabSwitch);
        var win = new FuFuCode.Setup.UI.PlainInstallWindow(_args with { PlainUi = true, PreviewMode = true }, _config);
        win.Show();
    }

    private UninstallInventory CreateMockUninstallInventory() => new(
        InstallDirectory: _config.InstallDirectory,
        DataRoot: _config.ResolveEffectiveDataRoot(),
        InstallDirBytes: 295L * 1024 * 1024,
        DataRootBytes: 142L * 1024 * 1024,
        UserInstalledExtensions: ["backend.acp", "tool.headless-ui"],
        UserExtensionsBytes: 4L * 1024 * 1024,
        SavedCredentialTargets: ["FuFuCode.CompatibleEndpoint.OPENAI_API_KEY"],
        GlobalFumoDir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fumo"),
        GlobalFumoBytes: 8L * 1024 * 1024,
        WorkspacePoolDirs: [@"C:\Users\Public\Documents\Fumo"],
        WorkspacePoolBytes: 680L * 1024 * 1024,
        HasDevDriveTaskOrVhdx: false,
        DevDriveVhdxPath: string.Empty,
        DevDriveBytes: 0,
        HasFancyGuidePack: true,
        RunningProcessIds: []);

    private static Control MakeEqualizerBrandMark()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var heights = new[] { 10.0, 18.0, 13.0, 20.0, 12.0 };
        for (var i = 0; i < heights.Length; i++)
        {
            row.Children.Add(new Border
            {
                Width = 3.5,
                Height = heights[i],
                CornerRadius = new CornerRadius(1.5),
                Background = i >= 3 ? MagentaBrush : CyanBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        return row;
    }

    private void OnToggleMute()
    {
        _audio.IsMuted = !_audio.IsMuted;
        _muteBtn.Content = _audio.IsMuted ? "🔇 静音" : "🔊 SFX";
        if (!_audio.IsMuted) _audio.Play(SynthCue.Click);
    }

    private void OnCycleShader()
    {
        var next = _guide.CycleShaderPreset();
        if (_shaderBtn is not null) _shaderBtn.Content = next;
        _audio.Play(SynthCue.TabSwitch);
        _stageCanvas.ExternalPulse = 0.6f;
    }

    private void OnWindowPointerMoved(object? sender, PointerEventArgs e)
    {
        _lastActivitySeconds = _frameClock.Elapsed.TotalSeconds;
        var pos = e.GetPosition(this);
        _guide.UpdatePointerInWindow(this, pos, Bounds.Size);

        // Moving pointer during Act-1 auto-assist countdown cancels auto-click immediately.
        if (_actIndex == 0 && _autoAssistTicks > 0 && !_autoAssistCancelled)
            CancelAutoAssist();
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_installing)
        {
            e.Cancel = true;
            return;
        }
        _frameTimer.Stop();
        StopAutoAssistTimer();
        FinalizePostInstallChoiceIfNeeded();
        _cts?.Cancel();
        _audio.Dispose();
    }

    private void GoBack()
    {
        if (_installing || _installFinished || _actIndex <= 0) return;
        _audio.Play(SynthCue.Click);
        EnterAct(_actIndex - 1);
    }

    private async Task GoNextAsync()
    {
        if (_installing) return;

        if (_actIndex == 5)
        {
            _audio.Play(SynthCue.Click);
            FinalizePostInstallChoiceIfNeeded();
            if (_launchOnFinish && _installResult is { Succeeded: true } && !_args.PreviewMode)
            {
                var exe = Path.Combine(_installResult.InstallDirectory, "FuFuCode.exe");
                if (File.Exists(exe))
                {
                    try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); } catch { }
                }
            }
            Close();
            return;
        }

        if (_actIndex == 3)
        {
            _audio.Play(SynthCue.StepAdvance);
            EnterAct(4);
            await RunInstallAsync();
            return;
        }

        _audio.Play(SynthCue.StepAdvance);
        EnterAct(_actIndex + 1);
    }

    private void EnterAct(int index)
    {
        StopAutoAssistTimer();
        _guide.ClearPoint();
        _actIndex = Math.Clamp(index, 0, 5);
        _stageCanvas.ExternalPulse = 0.75f;

        for (var i = 0; i < 6; i++)
        {
            var active = i == _actIndex;
            var done = i < _actIndex;
            _stepPills[i].Background = active
                ? new SolidColorBrush(Color.Parse("#CC205D66"))
                : done
                    ? new SolidColorBrush(Color.Parse("#88112B36"))
                    : new SolidColorBrush(Color.Parse("#880C1528"));
            _stepPills[i].BorderBrush = active ? CyanBrightBrush : done ? CyanBrush : SubtleBorderBrush;
            _stepPillTexts[i].Foreground = active ? Brushes.White : done ? CyanBrush : MutedBrush;
        }

        _backBtn.IsVisible = _actIndex > 0 && _actIndex < 4;
        _backBtn.IsEnabled = !_installing;

        switch (_actIndex)
        {
            case 0:
                _stageCanvas.Mood = StageMood.DeepSpace;
                SetSpeech("你好！我是今天的安装领航员初音，带你快速完成 FuFuCode 部署。");
                _guide.SetAct(GuideActPose.WelcomeWave, StageMood.DeepSpace, _speechLine.Text);
                _nextBtn.Content = "下一步 · 条款";
                _nextBtn.IsEnabled = true;
                _actHost.Content = BuildAct1Intro();
                StartAct1AutoAssistIfAllowed();
                break;

            case 1:
                _stageCanvas.Mood = StageMood.DeepSpace;
                SetSpeech("先确认一下免责与许可条款，确认勾选后我们立刻开始本机体检。");
                _guide.SetAct(GuideActPose.DisclaimerAttention, StageMood.DeepSpace, _speechLine.Text);
                _nextBtn.Content = "同意并体检";
                _nextBtn.IsEnabled = _disclaimerAccepted;
                _actHost.Content = BuildAct2Disclaimer();
                break;

            case 2:
                _stageCanvas.Mood = StageMood.TechBlue;
                SetSpeech("正在扫描硬件、Shell、代理与旧版数据兼容性，不会修改任何文件。");
                _guide.SetAct(GuideActPose.AuditScan, StageMood.TechBlue, _speechLine.Text);
                _nextBtn.Content = "进入配置";
                _nextBtn.IsEnabled = _audit is not null && !_auditRunning;
                _actHost.Content = BuildAct3Audit();
                if (_audit is null && !_auditRunning)
                    _ = RunAuditAsync();
                break;

            case 3:
                _stageCanvas.Mood = StageMood.TechBlue;
                SetSpeech("顶部四个标签可按需微调目录、模型端点、性能与 FUMO 安全策略。");
                _guide.SetAct(GuideActPose.ConfigPoint, StageMood.TechBlue, _speechLine.Text);
                _nextBtn.Content = "确认并开始安装";
                _nextBtn.IsEnabled = true;
                _actHost.Content = BuildAct4Config();
                break;

            case 4:
                _stageCanvas.Mood = StageMood.HighEnergy;
                SetSpeech("能量全开！正在流式解压并逐文件校验 SHA-256，马上就好！");
                _guide.SetAct(GuideActPose.InstallEncore, StageMood.HighEnergy, _speechLine.Text);
                _nextBtn.Content = "安装中...";
                _nextBtn.IsEnabled = false;
                _actHost.Content = BuildAct5Installing();
                break;

            case 5:
                _stageCanvas.Mood = StageMood.BrightEncore;
                var ok = _installResult?.Succeeded == true;
                SetSpeech(ok ? "安装大成功！要不要留下舞台资源，等将来告别时再见一面呢？" : "安装中断了，请查看下方错误详情。");
                _guide.SetAct(GuideActPose.CompleteCheer, StageMood.BrightEncore, _speechLine.Text);
                _audio.Play(ok ? SynthCue.EncoreChord : SynthCue.Warning);
                _nextBtn.Content = ok ? "完成启航" : "关闭";
                _nextBtn.IsEnabled = true;
                _actHost.Content = BuildAct6Complete();
                break;
        }
    }

    private void SetSpeech(string line) => _speechLine.Text = $"♪ {line}";

    private void OnGuideInteracted(PixelInteractionEvent ev)
    {
        CancelAutoAssist();
        SetSpeech(ev.SpeechLine);
        _audio.Play(ev.Cue);
        _stageCanvas.ExternalPulse = MathF.Max(_stageCanvas.ExternalPulse, ev.StagePulse);
    }

    // ==================== Act 1: Intro + Safe Auto-Assist ====================

    private Control BuildAct1Intro()
    {
        var cards = new (string Tag, string Title, string Desc)[]
        {
            ("01 · FULL-STACK", "Desktop · FUI · CLI · FumoHost", "一套离线全量包即包含桌面工作台、全屏终端、命令行与常驻后台内核，零系统污染。"),
            ("02 · FUMO KERNEL", "纯 C# 原生内核 + Starry v4", "免 Node 依赖，内置 Starry v4 工作区检查点、多代理协作与可插拔自定义 Shell。"),
            ("03 · ZERO LEFTOVER", "免 UAC 用户级部署与零残留卸载", "安装不碰系统目录；自带卸载器一键清净快捷方式、PATH、协议与全部运行期注册表项。")
        };

        var cardIcons = new[] { PixelOptionIcon.FullStack, PixelOptionIcon.KernelChip, PixelOptionIcon.CleanShield };
        var cardLines = new[]
        {
            "全栈离线包：一次安装齐备桌面端、FUI 全屏终端、CLI 与后台常驻内核！",
            "纯 C# 原生 FUMO 内核 + Starry v4 检查点，零 Node 依赖且支持多代理协作！",
            "免 UAC 用户级部署，卸载时可一键把 PATH、快捷方式与注册表清得干干净净！"
        };

        var stack = new StackPanel { Spacing = 10 };
        for (var i = 0; i < 3; i++)
        {
            var idx = i;
            var card = cards[i];
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(14, 11),
                CornerRadius = new CornerRadius(5),
                Cursor = new Cursor(StandardCursorType.Hand),
                Content = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = card.Tag, FontSize = 11, FontWeight = FontWeight.Bold, Foreground = idx == 1 ? MagentaBrush : CyanBrush },
                        new TextBlock { Text = card.Title, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White },
                        new TextBlock { Text = card.Desc, FontSize = 12, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap }
                    }
                }
            };
            BindOptionHover(btn, cardIcons[idx], idx == 1 ? OptionReactionTone.Excited : OptionReactionTone.Friendly);
            btn.Click += (_, _) =>
            {
                CancelAutoAssist();
                SelectIntroCard(idx, fromUser: true);
                _guide.OnOptionSelected(btn, cardIcons[idx], idx == 1 ? OptionReactionTone.Excited : OptionReactionTone.Friendly);
                SetSpeech(cardLines[idx]);
                _guide.SpeakCue(cardLines[idx]);
            };
            _introCardButtons[i] = btn;
            stack.Children.Add(btn);
        }

        _autoAssistLabel = new TextBlock { FontSize = 11, Foreground = CyanBrightBrush, VerticalAlignment = VerticalAlignment.Center };
        var cancelAutoBtn = MakeChromePillButton("取消自动演示", CancelAutoAssist);
        var bannerRow = new DockPanel();
        DockPanel.SetDock(cancelAutoBtn, Dock.Right);
        bannerRow.Children.Add(cancelAutoBtn);
        bannerRow.Children.Add(_autoAssistLabel);
        _autoAssistBanner = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#88112F3B")),
            BorderBrush = CyanBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 6),
            IsVisible = false,
            Child = bannerRow
        };
        stack.Children.Add(_autoAssistBanner);

        SelectIntroCard(_activeIntroCard, fromUser: false);
        return stack;
    }

    private void SelectIntroCard(int idx, bool fromUser)
    {
        _activeIntroCard = idx;
        for (var i = 0; i < 3; i++)
        {
            var sel = i == idx;
            _introCardButtons[i].Background = new SolidColorBrush(Color.Parse(sel ? "#CC143347" : "#990E172C"));
            _introCardButtons[i].BorderBrush = sel ? CyanBrightBrush : SubtleBorderBrush;
            _introCardButtons[i].BorderThickness = new Thickness(sel ? 1.6 : 1.0);
        }

        if (fromUser)
        {
            _audio.Play(SynthCue.TabSwitch);
            _guide.PulseReaction(true);
            _stageCanvas.ExternalPulse = 0.55f;
        }
    }

    private void StartAct1AutoAssistIfAllowed()
    {
        if (_autoAssistCancelled || _stageCanvas.ReducedMotion) return;
        _autoAssistTicks = 0;
        _autoAssistTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1000) };
        _autoAssistTimer.Tick += OnAutoAssistTick;
        _autoAssistTimer.Start();
    }

    private void OnAutoAssistTick(object? sender, EventArgs e)
    {
        if (_actIndex != 0 || _autoAssistCancelled)
        {
            StopAutoAssistTimer();
            return;
        }

        _autoAssistTicks++;
        var nextIdx = (_activeIntroCard + 1) % 3;

        if (_autoAssistTicks == 3 && _autoAssistBanner is not null && _autoAssistLabel is not null)
        {
            _autoAssistBanner.IsVisible = true;
            _autoAssistLabel.Text = $"初音即将帮你点开亮点卡片 0{nextIdx + 1}（2 秒后，移动鼠标即可取消）";
            _guide.PointAtControl(_introCardButtons[nextIdx]);
        }
        else if (_autoAssistTicks == 4 && _autoAssistLabel is not null)
        {
            _autoAssistLabel.Text = $"初音即将帮你点开亮点卡片 0{nextIdx + 1}（1 秒后）";
        }
        else if (_autoAssistTicks >= 5)
        {
            SelectIntroCard(nextIdx, fromUser: false);
            _audio.Play(SynthCue.Click);
            _guide.PulseReaction(true);
            _stageCanvas.ExternalPulse = 0.65f;
            SetSpeech($"已切换到第 {nextIdx + 1} 张亮点卡！准备好就可以点右下角进入条款。");
            _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            _autoAssistTicks = 0;
            if (_autoAssistBanner is not null) _autoAssistBanner.IsVisible = false;
            _guide.ClearPoint();
        }
    }

    private void CancelAutoAssist()
    {
        _autoAssistCancelled = true;
        StopAutoAssistTimer();
        _guide.ClearPoint();
        if (_autoAssistBanner is not null) _autoAssistBanner.IsVisible = false;
    }

    private void StopAutoAssistTimer()
    {
        if (_autoAssistTimer is null) return;
        _autoAssistTimer.Stop();
        _autoAssistTimer.Tick -= OnAutoAssistTick;
        _autoAssistTimer = null;
    }

    // ==================== Act 2: Disclaimer (Never Auto-Click) ====================

    private Control BuildAct2Disclaimer()
    {
        var dock = new DockPanel();
        var consent = new CheckBox
        {
            Content = "我已阅读并同意上述免责与使用条款",
            IsChecked = _disclaimerAccepted,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 12, 0, 0)
        };
        BindOptionHover(consent, _disclaimerAccepted ? PixelOptionIcon.CheckOk : PixelOptionIcon.ContractLock, OptionReactionTone.Focused);
        consent.IsCheckedChanged += (_, _) =>
        {
            _disclaimerAccepted = consent.IsChecked == true;
            _nextBtn.IsEnabled = _disclaimerAccepted;
            _audio.Play(SynthCue.Click);
            _guide.SetDisclaimerAccepted(_disclaimerAccepted);
            if (_disclaimerAccepted)
            {
                _guide.OnOptionSelected(_nextBtn, PixelOptionIcon.CheckOk, OptionReactionTone.Happy);
                SetSpeech("收到！点击“同意并体检”开始扫描本机环境。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            }
            else
            {
                SetSpeech("还没勾选条款哦，阅读确认后再继续下一步。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            }
        };
        DockPanel.SetDock(consent, Dock.Bottom);
        dock.Children.Add(consent);

        var clauseBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Background = new SolidColorBrush(Color.Parse("#AA09101E")),
            BorderBrush = SubtleBorderBrush,
            Foreground = new SolidColorBrush(Color.Parse("#D6E4F0")),
            Text = """
                1. 本软件按“现状（AS IS）”提供，用于本地软件研发与 AI 协作。
                2. FuFuCode 拥有本地命令执行、文件编辑与模型 API 调用能力；请结合实际项目合理配置工具审批级别与安全策略。
                3. 安装程序及 FuFuCode 本体不会在未授权情况下外传源码或密钥；模型 API Key 仅写入本机 Windows 凭据管理器，绝不写入明文 JSON。
                4. 检测到不兼容旧版数据（如 1.x 快照、过新/已退役数据库或损坏安全配置）时，安装器将暂停并由你选择备份升级、并存隔离或导出报告中止。
                5. 若用户自行加载第三方 VRM 3D 角色文件，请严格遵守原作者的非商用与禁止再分发条款。
                """
        };
        dock.Children.Add(clauseBox);
        return dock;
    }

    // ==================== Act 3: E1–E6 Audit & Compatibility Guard ====================

    private Control BuildAct3Audit()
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
                    new ProgressBar { IsIndeterminate = true, Width = 300, Foreground = CyanBrush },
                    new TextBlock { Text = "正在执行 E1–E6 本机硬件、依赖、网络与数据兼容性体检...", Foreground = MutedBrush }
                }
            };
        }

        var dock = new DockPanel();
        if (_args.PreviewMode)
        {
            var mockBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 0, 0, 8) };
            var toggleIncompat = MakeChromePillButton(_mockInjectIncompatible ? "关闭 E6 不兼容模拟" : "模拟 E6 兼容警报", () =>
            {
                _mockInjectIncompatible = !_mockInjectIncompatible;
                _audit = _audit is null ? null : _audit with
                {
                    HasHardIncompatibilities = _mockInjectIncompatible,
                    IncompatibilityReasons = _mockInjectIncompatible
                        ? ["[Mock] 检测到 FUMO 1.x 旧版 .json 会话快照与旧版 Starry v3 目录。"]
                        : []
                };
                if (_mockInjectIncompatible) _config.UpgradePlan = UpgradePlanMode.BackupAndUpgrade;
                _audio.Play(_mockInjectIncompatible ? SynthCue.Warning : SynthCue.ModulePulse);
                _stageCanvas.ExternalPulse = 0.9f;
                _guide.SetAuditState(scanning: false, hasAlert: _mockInjectIncompatible);
                SetSpeech(_mockInjectIncompatible
                    ? "警报！模拟检测到旧版 FUMO 1.x 不兼容快照，请在下方选择备份升级或隔离方案！"
                    : "警报解除！体检全部绿灯通过，可以安心进入配置。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
                _actHost.Content = BuildAct3Audit();
            });
            mockBar.Children.Add(toggleIncompat);
            mockBar.Children.Add(new TextBlock { Text = "（Mock 预览：点顶部步骤胶囊可任意跳幕）", FontSize = 11, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center });
            DockPanel.SetDock(mockBar, Dock.Top);
            dock.Children.Add(mockBar);
        }
        if (_audit.HasHardIncompatibilities)
        {
            var planCard = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#CC2C1020")),
                BorderBrush = DangerBrush,
                BorderThickness = new Thickness(1.4),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 10, 0, 0)
            };
            var ps = new StackPanel { Spacing = 5 };
            ps.Children.Add(new TextBlock
            {
                Text = "E6 兼容性警报：发现不兼容旧数据/配置，请选择处理方案",
                FontWeight = FontWeight.Bold,
                Foreground = DangerBrush
            });

            var r1 = new RadioButton { GroupName = "FancyCompatPlan", Content = "备份旧数据后就地升级（推荐，原数据完整备份至 .backup-时间戳）", IsChecked = _config.UpgradePlan == UpgradePlanMode.BackupAndUpgrade };
            var r2 = new RadioButton { GroupName = "FancyCompatPlan", Content = "并存隔离安装（新安装目录 + 独立数据目录）", IsChecked = _config.UpgradePlan == UpgradePlanMode.SideBySideIsolate };
            var r3 = new RadioButton { GroupName = "FancyCompatPlan", Content = "导出 JSON 兼容性报告到桌面并中止安装", IsChecked = _config.UpgradePlan == UpgradePlanMode.ExportReportAndAbort };
            BindOptionHover(r1, PixelOptionIcon.BackupSafe, OptionReactionTone.Happy);
            BindOptionHover(r2, PixelOptionIcon.DualIsolate, OptionReactionTone.Friendly);
            BindOptionHover(r3, PixelOptionIcon.ReportDoc, OptionReactionTone.Focused);
            r1.IsCheckedChanged += (_, _) =>
            {
                if (r1.IsChecked != true) return;
                _config.UpgradePlan = UpgradePlanMode.BackupAndUpgrade;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(r1, PixelOptionIcon.BackupSafe, OptionReactionTone.Happy);
                SetSpeech("最稳妥的选择！原数据会完整备份到时间戳目录，再安全升级。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            };
            r2.IsCheckedChanged += (_, _) =>
            {
                if (r2.IsChecked != true) return;
                _config.UpgradePlan = UpgradePlanMode.SideBySideIsolate;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(r2, PixelOptionIcon.DualIsolate, OptionReactionTone.Friendly);
                SetSpeech("并存隔离模式！新旧版本各自独立目录与数据根，完全互不干扰。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            };
            r3.IsCheckedChanged += (_, _) =>
            {
                if (r3.IsChecked != true) return;
                _config.UpgradePlan = UpgradePlanMode.ExportReportAndAbort;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(r3, PixelOptionIcon.ReportDoc, OptionReactionTone.Focused);
                SetSpeech("了解！将把详细 JSON 兼容性体检报告导出到桌面并安全中止。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            };
            ps.Children.Add(r1);
            ps.Children.Add(r2);
            ps.Children.Add(r3);
            planCard.Child = ps;
            DockPanel.SetDock(planCard, Dock.Bottom);
            dock.Children.Add(planCard);
        }

        var list = new StackPanel { Spacing = 6 };
        foreach (var item in _audit.Checks)
        {
            var badgeBrush = item.Severity switch
            {
                AuditSeverity.Ok => CyanBrush,
                AuditSeverity.Warn => WarnBrush,
                AuditSeverity.Incompatible => DangerBrush,
                _ => MutedBrush
            };
            var row = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#880C172C")),
                BorderBrush = item.Severity == AuditSeverity.Incompatible ? DangerBrush : SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 5),
                Child = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("42,138,*"),
                    Children =
                    {
                        new TextBlock { Text = item.CategoryId, FontWeight = FontWeight.Bold, Foreground = badgeBrush, FontSize = 11, VerticalAlignment = VerticalAlignment.Center },
                        SetGridCol(new TextBlock { Text = item.Name, Foreground = Brushes.White, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, 1),
                        SetGridCol(new TextBlock { Text = item.Summary, Foreground = MutedBrush, FontSize = 11, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, 2)
                    }
                }
            };
            BindOptionHover(
                row,
                item.Severity == AuditSeverity.Incompatible ? PixelOptionIcon.AlertWarn : PixelOptionIcon.CheckOk,
                item.Severity == AuditSeverity.Incompatible ? OptionReactionTone.Caution
                    : item.Severity == AuditSeverity.Warn ? OptionReactionTone.Focused : OptionReactionTone.Friendly);
            list.Children.Add(row);
        }

        dock.Children.Add(new ScrollViewer { Content = list });
        return dock;
    }

    // ==================== Act 4: C1 / C2 / C4 / C5 Top Pixel Tabs ====================

    private Control BuildAct4Config()
    {
        var dock = new DockPanel();
        var tabBar = new UniformGrid { Columns = 4, Margin = new Thickness(0, 0, 0, 10) };
        var headers = new[] { "C1 安装集成", "C2 模型网络", "C4 性能池", "C5 FUMO内核" };
        var tabIcons = new[] { PixelOptionIcon.FolderPath, PixelOptionIcon.NetworkAi, PixelOptionIcon.PerfMeter, PixelOptionIcon.SecurityGuard };
        for (var i = 0; i < 4; i++)
        {
            var idx = i;
            var btn = new Button
            {
                Content = headers[i],
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Padding = new Thickness(6, 7),
                Margin = new Thickness(i == 0 ? 0 : 6, 0, 0, 0),
                CornerRadius = new CornerRadius(4)
            };
            BindOptionHover(btn, tabIcons[idx], idx == 3 ? OptionReactionTone.Guard : OptionReactionTone.Friendly);
            btn.Click += (_, _) =>
            {
                _audio.Play(SynthCue.TabSwitch);
                _stageCanvas.ExternalPulse = 0.45f;
                SelectConfigTab(idx, fromUser: true);
            };
            _configTabBtns[i] = btn;
            tabBar.Children.Add(btn);
        }

        DockPanel.SetDock(tabBar, Dock.Top);
        dock.Children.Add(tabBar);

        _configTabHost = new ContentControl();
        dock.Children.Add(_configTabHost);
        SelectConfigTab(_activeConfigTab, fromUser: false);
        return dock;
    }

    private void SelectConfigTab(int idx, bool fromUser = false)
    {
        _activeConfigTab = Math.Clamp(idx, 0, 3);
        for (var i = 0; i < 4; i++)
        {
            var active = i == _activeConfigTab;
            _configTabBtns[i].Background = new SolidColorBrush(Color.Parse(active ? "#CC1B5360" : "#880D162A"));
            _configTabBtns[i].BorderBrush = active ? CyanBrightBrush : SubtleBorderBrush;
            _configTabBtns[i].Foreground = active ? Brushes.White : MutedBrush;
        }

        _guide.SetConfigTab(_activeConfigTab);
        if (fromUser)
        {
            var cue = _activeConfigTab switch
            {
                0 => "安装集成：默认用户级免 UAC 安装，也可以自定义目录与快捷方式。",
                1 => "模型与网络：API Key 会安全写入 Windows 凭据管理器，绝不存明文。",
                2 => "性能与工作区池：可根据核显或内存预算微调渲染和缓存策略。",
                _ => "FUMO 内核：支持切换首选 Shell、Starry v4 检查点与默认审批档位。"
            };
            SetSpeech(cue);
            _guide.SpeakCue(cue);
        }

        if (_configTabHost is null) return;
        _configTabHost.Content = _activeConfigTab switch
        {
            0 => BuildTabC1(),
            1 => BuildTabC2(),
            2 => BuildTabC4(),
            _ => BuildTabC5()
        };
    }

    private Control BuildTabC1()
    {
        var s = new StackPanel { Spacing = 8 };
        var dirBox = new TextBox { Text = _config.InstallDirectory };
        dirBox.TextChanged += (_, _) => _config.InstallDirectory = dirBox.Text ?? string.Empty;
        var browse = MakeChromePillButton("浏览...", async () =>
        {
            var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "选择安装目录" });
            if (picked.Count > 0 && picked[0].TryGetLocalPath() is { Length: > 0 } local)
            {
                dirBox.Text = local;
                _config.InstallDirectory = local;
            }
        });
        var dirRow = new DockPanel();
        DockPanel.SetDock(browse, Dock.Right);
        browse.Margin = new Thickness(8, 0, 0, 0);
        dirRow.Children.Add(browse);
        dirRow.Children.Add(dirBox);
        s.Children.Add(new TextBlock { Text = "安装目录（默认用户级免 UAC）", FontSize = 12, Foreground = MutedBrush });
        s.Children.Add(dirRow);

        var customDataChk = new CheckBox { Content = "使用独立数据目录（写入 data-root.txt）", IsChecked = _config.UseCustomDataRoot };
        var customDataBox = new TextBox { Text = _config.CustomDataRoot, IsEnabled = _config.UseCustomDataRoot, PlaceholderText = _config.ResolveEffectiveDataRoot() };
        BindOptionHover(customDataChk, PixelOptionIcon.FolderPath, OptionReactionTone.Focused);
        customDataChk.IsCheckedChanged += (_, _) =>
        {
            _config.UseCustomDataRoot = customDataChk.IsChecked == true;
            customDataBox.IsEnabled = _config.UseCustomDataRoot;
            ReactOptionToggle(customDataChk, _config.UseCustomDataRoot, PixelOptionIcon.FolderPath, OptionReactionTone.Focused,
                "已启用独立数据目录，便携隔离更省心！", "已恢复默认 LocalAppData 数据目录。");
        };
        customDataBox.TextChanged += (_, _) => _config.CustomDataRoot = customDataBox.Text ?? string.Empty;
        s.Children.Add(customDataChk);
        s.Children.Add(customDataBox);

        s.Children.Add(MakeOptionCheck("创建桌面快捷方式", _config.CreateDesktopShortcut, v => _config.CreateDesktopShortcut = v, PixelOptionIcon.FullStack, OptionReactionTone.Friendly, "桌面快捷方式已就绪，双击即可呼出工作台。", "已取消创建桌面快捷方式。"));
        s.Children.Add(MakeOptionCheck("创建开始菜单快捷方式", _config.CreateStartMenuShortcut, v => _config.CreateStartMenuShortcut = v, PixelOptionIcon.FullStack, OptionReactionTone.Friendly, "开始菜单快捷方式已开启。", "已取消创建开始菜单快捷方式。"));
        s.Children.Add(MakeOptionCheck("添加至用户 PATH（注册 fufucode / fui 命令）", _config.AddToUserPath, v => _config.AddToUserPath = v, PixelOptionIcon.KernelChip, OptionReactionTone.Excited, "装完后在任意终端输 fufucode 或 fui 就能秒启！", "已关闭 PATH 注册，不改动用户环境变量。"));
        s.Children.Add(MakeOptionCheck("注册 fufucode:// 协议", _config.RegisterUrlProtocol, v => _config.RegisterUrlProtocol = v, PixelOptionIcon.NetworkAi, OptionReactionTone.Friendly, "已开启 fufucode:// 深度链接协议。", "已关闭 URL 协议注册。"));
        s.Children.Add(MakeOptionCheck("开机自启 FumoHost 后台内核", _config.EnableFumoHostAutostart, v => _config.EnableFumoHostAutostart = v, PixelOptionIcon.KernelChip, OptionReactionTone.Excited, "开启常驻后台内核后，桌面端与终端都能毫秒热连！", "已关闭开机自启，按需启动内核。"));
        return new ScrollViewer { Content = s };
    }

    private Control BuildTabC2()
    {
        var s = new StackPanel { Spacing = 8 };
        s.Children.Add(MakeTextField("HTTP/SOCKS 代理（留空直连）", _config.ProxyUrl, v => _config.ProxyUrl = v, "http://127.0.0.1:7890"));
        s.Children.Add(MakeOptionCheck("预配置模型端点（也可装完在 App 内随时添加）", _config.ConfigureEndpoint, v => _config.ConfigureEndpoint = v, PixelOptionIcon.NetworkAi, OptionReactionTone.Excited, "预配置好端点后，首次打开 FuFuCode 就能直接开聊！", "跳过预配置，装完在设置页随时添加端点。"));
        s.Children.Add(MakeTextField("端点 Base URL", _config.EndpointBaseUrl, v => _config.EndpointBaseUrl = v, "https://api.openai.com/v1"));
        s.Children.Add(MakeTextField("默认模型 ID", _config.EndpointModelId, v => _config.EndpointModelId = v, "gpt-5 / claude-sonnet-4-6"));
        s.Children.Add(MakeTextField("API Key 环境变量名", _config.EndpointApiKeyEnvVar, v => _config.EndpointApiKeyEnvVar = v, "OPENAI_API_KEY"));

        var secret = new TextBox { PasswordChar = '●', Text = _config.EndpointApiKeySecret, PlaceholderText = "写入 Windows 凭据管理器，不存明文 JSON" };
        secret.TextChanged += (_, _) => _config.EndpointApiKeySecret = secret.Text ?? string.Empty;
        s.Children.Add(new TextBlock { Text = "API Key（可选）", FontSize = 12, Foreground = MutedBrush });
        s.Children.Add(secret);

        var testStatus = new TextBlock { FontSize = 12, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center };
        var testBtn = MakeChromePillButton("测试 /models 连通性", async () =>
        {
            testStatus.Text = "检测中...";
            _guide.OnOptionSelected(testStatus, PixelOptionIcon.RadarScan, OptionReactionTone.Focused);
            var (ok, msg) = await ConfigWriter.TestEndpointConnectivityAsync(_config);
            testStatus.Foreground = ok ? CyanBrightBrush : WarnBrush;
            testStatus.Text = msg;
            _audio.Play(ok ? SynthCue.ModulePulse : SynthCue.Warning);
            _guide.OnOptionSelected(testStatus, ok ? PixelOptionIcon.CheckOk : PixelOptionIcon.AlertWarn,
                ok ? OptionReactionTone.Excited : OptionReactionTone.Caution);
            SetSpeech(ok ? "端点连通测试通过，随时可以开跑！" : "端点暂时连不通，请检查 Base URL 或代理地址。");
            _guide.SpeakCue(_speechLine.Text ?? string.Empty);
        });
        BindOptionHover(testBtn, PixelOptionIcon.RadarScan, OptionReactionTone.Focused);
        s.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { testBtn, testStatus } });
        s.Children.Add(MakeOptionCheck("启动时自动检查版本更新", _config.AutoCheckUpdates, v => _config.AutoCheckUpdates = v, PixelOptionIcon.NetworkAi, OptionReactionTone.Friendly, "有新版本时自动提醒升级。", "已关闭自动更新检查。"));
        return new ScrollViewer { Content = s };
    }

    private Control BuildTabC4()
    {
        var s = new StackPanel { Spacing = 8 };
        if (_audit is not null)
        {
            s.Children.Add(new TextBlock
            {
                Text = $"体检推荐档位：{_audit.RecommendedPerformancePreset}",
                FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = CyanBrush
            });
        }
        s.Children.Add(MakeOptionCheck("强制软件渲染（核显/远程桌面兼容）", _config.SoftwareRendering, v => _config.SoftwareRendering = v, PixelOptionIcon.PerfMeter, OptionReactionTone.Focused, "已开启软件渲染兼容模式，老显卡或远程桌面更稳！", "已切回 GPU 硬件加速渲染。"));
        s.Children.Add(MakeOptionCheck("关闭窗口模糊等视觉特效", _config.DisableVisualEffects, v => _config.DisableVisualEffects = v, PixelOptionIcon.PerfMeter, OptionReactionTone.Focused, "关闭透明模糊特效，界面更轻量省电。", "保留默认视觉特效。"));
        s.Children.Add(MakeOptionCheck("缩减终端滚动缓冲区", _config.ReduceTerminalScrollback, v => _config.ReduceTerminalScrollback = v, PixelOptionIcon.PerfMeter, OptionReactionTone.Focused, "已缩减滚动缓冲，多终端并行更省内存。", "恢复完整终端滚动缓冲。"));
        s.Children.Add(MakeOptionCheck("降低后台浏览器扩展内存占用", _config.ReduceBackgroundBrowserMemory, v => _config.ReduceBackgroundBrowserMemory = v, PixelOptionIcon.PerfMeter, OptionReactionTone.Focused, "已开启后台浏览器省内存策略。", "恢复标准浏览器内存策略。"));
        s.Children.Add(MakeTextField("工作区缓存池目录（可选）", _config.WorkspacePoolRoot, v => _config.WorkspacePoolRoot = v, "留空使用默认目录"));
        s.Children.Add(MakeTextField("缓存池空间预算 GB（可选）", _config.WorkspacePoolBudgetGb?.ToString() ?? string.Empty, v =>
        {
            _config.WorkspacePoolBudgetGb = long.TryParse(v, out var gb) && gb > 0 ? gb : null;
        }, "例如 20"));
        return new ScrollViewer { Content = s };
    }

    private Control BuildTabC5()
    {
        var s = new StackPanel { Spacing = 8 };
        var shellCombo = new ComboBox { ItemsSource = new[] { "auto", "pwsh", "powershell", "cmd", "git-bash" }, SelectedItem = _config.PreferredShell, MinWidth = 170 };
        BindOptionHover(shellCombo, PixelOptionIcon.KernelChip, OptionReactionTone.Friendly);
        shellCombo.SelectionChanged += (_, _) =>
        {
            _config.PreferredShell = shellCombo.SelectedItem?.ToString() ?? "auto";
            _audio.Play(SynthCue.Click);
            _guide.OnOptionSelected(shellCombo, PixelOptionIcon.KernelChip, OptionReactionTone.Friendly);
            SetSpeech($"首选命令 Shell 已切换为 {_config.PreferredShell}。");
            _guide.SpeakCue(_speechLine.Text ?? string.Empty);
        };
        s.Children.Add(MakeInline("首选命令 Shell", shellCombo));

        var cpCombo = new ComboBox { ItemsSource = new[] { "auto", "on", "off" }, SelectedItem = _config.StarryCheckpointsMode, MinWidth = 170 };
        BindOptionHover(cpCombo, PixelOptionIcon.BackupSafe, OptionReactionTone.Excited);
        cpCombo.SelectionChanged += (_, _) =>
        {
            _config.StarryCheckpointsMode = cpCombo.SelectedItem?.ToString() ?? "auto";
            _audio.Play(SynthCue.Click);
            _guide.OnOptionSelected(cpCombo, PixelOptionIcon.BackupSafe, _config.StarryCheckpointsMode == "off" ? OptionReactionTone.Focused : OptionReactionTone.Excited);
            SetSpeech(_config.StarryCheckpointsMode == "off"
                ? "已关闭 Starry v4 检查点快照。"
                : $"Starry v4 检查点设为 {_config.StarryCheckpointsMode}，随时安心回滚代码！");
            _guide.SpeakCue(_speechLine.Text ?? string.Empty);
        };
        s.Children.Add(MakeInline("Starry v4 检查点", cpCombo));

        var apprCombo = new ComboBox { ItemsSource = new[] { "Full", "Automatic", "Rules", "Human" }, SelectedItem = _config.DefaultApprovalLevel, MinWidth = 170 };
        BindOptionHover(apprCombo, PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard);
        apprCombo.SelectionChanged += (_, _) =>
        {
            _config.DefaultApprovalLevel = apprCombo.SelectedItem?.ToString() ?? "Full";
            _audio.Play(SynthCue.Click);
            var excited = _config.DefaultApprovalLevel == "Full";
            _guide.OnOptionSelected(apprCombo, excited ? PixelOptionIcon.KernelChip : PixelOptionIcon.SecurityGuard,
                excited ? OptionReactionTone.Excited : OptionReactionTone.Guard);
            SetSpeech(excited
                ? "全速极客 Full 档位！AI 自主执行零打扰。"
                : $"默认审批设为 {_config.DefaultApprovalLevel}，敏感操作会先征求你的许可。");
            _guide.SpeakCue(_speechLine.Text ?? string.Empty);
        };
        s.Children.Add(MakeInline("默认审批级别", apprCombo));

        s.Children.Add(MakeOptionCheck("启用 FUMO 原生联网搜索", _config.NativeWebSearch, v => _config.NativeWebSearch = v, PixelOptionIcon.NetworkAi, OptionReactionTone.Excited, "原生联网搜索已开启，查资料更快！", "已关闭原生联网搜索。"));
        s.Children.Add(MakeOptionCheck("启用安全策略（默认关闭以保持极客无感体验）", _config.EnableSecurityPolicy, v => _config.EnableSecurityPolicy = v, PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard, "安全策略护盾已启动，将按规则把关命令与文件！", "已关闭安全策略，保持极客无感体验。"));
        s.Children.Add(MakeOptionCheck("预置敏感文件保护（.ssh / .env / credentials）", _config.LoadSensitiveFilePresets, v => _config.LoadSensitiveFilePresets = v, PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard, "敏感密钥目录保护已预置就位！", "已取消预置敏感文件规则。"));

        var adv = new StackPanel { Spacing = 6 };
        adv.Children.Add(MakeOptionCheck("启用写隔离（WriteIsolation）", _config.EnableWriteIsolation, v => _config.EnableWriteIsolation = v, PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard, "写隔离已开启，写入操作严格限制在授权根目录内！", "已关闭写隔离。"));
        adv.Children.Add(MakeTextField("额外可写根目录（分号分隔）", _config.WritableRootsSemicolon, v => _config.WritableRootsSemicolon = v, "C:\\Projects;D:\\Work"));
        adv.Children.Add(MakeOptionCheck("信任项目内 MCP 配置（~/.fumo/mcp.json）", _config.TrustProjectMcpConfig, v => _config.TrustProjectMcpConfig = v, PixelOptionIcon.KernelChip, OptionReactionTone.Focused, "将自动加载受信任项目内的 MCP 配置。", "已取消自动信任项目内 MCP 配置。"));
        adv.Children.Add(MakeTextField("自定义 Shell ID（CustomShellSpec）", _config.CustomShellId, v => _config.CustomShellId = v, "例如 nushell"));
        adv.Children.Add(MakeTextField("自定义 Shell 可执行路径", _config.CustomShellExecutable, v => _config.CustomShellExecutable = v, "C:\\Tools\\nu.exe"));
        s.Children.Add(new Expander { Header = "高级安全与自定义 Shell", Content = adv });
        return new ScrollViewer { Content = s };
    }

    // ==================== Act 5: Install Show + PixelEqualizerBar ====================

    private Control BuildAct5Installing()
    {
        _moduleBadges.Clear();
        _eqBar = new PixelEqualizerBar
        {
            Height = 96,
            Progress = 0.04,
            Energy = 0.95f,
            ReducedMotion = _stageCanvas.ReducedMotion
        };
        _installStageTitle = new TextBlock { Text = "正在初始化安装流水线...", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = Brushes.White };
        _installDetailText = new TextBlock { Text = string.Empty, FontSize = 11, Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis };

        var moduleWrap = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 8 };
        foreach (var (key, label, _) in InstallModules)
        {
            var badge = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#880D162A")),
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 5),
                Child = new TextBlock { Text = $"◇ {label}", FontSize = 11, Foreground = MutedBrush }
            };
            _moduleBadges[key] = badge;
            moduleWrap.Children.Add(badge);
        }

        return new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 14,
            Children =
            {
                _installStageTitle,
                _eqBar,
                _installDetailText,
                moduleWrap
            }
        };
    }

    // ==================== Act 6: Bright Encore + Self-Destruct Choice ====================

    private Control BuildAct6Complete()
    {
        var stack = new StackPanel { Spacing = 10 };
        if (_installResult is { Succeeded: true })
        {
            stack.Children.Add(new TextBlock
            {
                Text = $"FuFuCode v{_installResult.AppVersion} 已准备就绪！",
                FontSize = 18,
                FontWeight = FontWeight.Bold,
                Foreground = CyanBrightBrush
            });
            stack.Children.Add(new TextBlock { Text = $"程序目录：{_installResult.InstallDirectory}", FontSize = 12, Foreground = MutedBrush });
            stack.Children.Add(new TextBlock { Text = $"数据目录：{_installResult.DataRoot}", FontSize = 12, Foreground = MutedBrush });
            if (!string.IsNullOrWhiteSpace(_installResult.BackupDirectory))
                stack.Children.Add(new TextBlock { Text = $"旧版备份：{_installResult.BackupDirectory}", FontSize = 12, Foreground = WarnBrush });

            var cmdCard = new Border
            {
                Background = new SolidColorBrush(Color.Parse("#880E1E32")),
                BorderBrush = SubtleBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8),
                Child = new TextBlock
                {
                    Text = "终端速查：输入 fufucode 启动 CLI · 输入 fui 启动全屏终端工作台",
                    FontSize = 12,
                    Foreground = Brushes.White
                }
            };
            stack.Children.Add(cmdCard);

            var launchChk = new CheckBox { Content = "关闭后立即启动 FuFuCode 桌面端", IsChecked = _launchOnFinish, Foreground = Brushes.White };
            BindOptionHover(launchChk, PixelOptionIcon.FullStack, OptionReactionTone.Excited);
            launchChk.IsCheckedChanged += (_, _) =>
            {
                _launchOnFinish = launchChk.IsChecked == true;
                ReactOptionToggle(launchChk, _launchOnFinish, PixelOptionIcon.FullStack, OptionReactionTone.Excited,
                    "关掉安装器立刻为你拉起 FuFuCode 桌面工作台！", "好的，安装完成后暂不自动启动。");
            };
            stack.Children.Add(launchChk);

            // Default CHECKED self-destruct option for optional setup/fancy/ guide assets.
            var statusHint = new TextBlock { FontSize = 11, Foreground = CyanBrush };
            void UpdateHint() => statusHint.Text = _config.CleanupFancyGuideOnExit
                ? "当前策略：退出后自动清理 setup/fancy/，后续卸载采用极简清爽普通界面。"
                : "当前策略：保留 setup/fancy/，后续卸载将触发初音暮光告别引导（也可随时手动删除 setup/fancy/ 切回普通卸载）。";
            UpdateHint();

            var cleanupChk = new CheckBox
            {
                Content = "完成界面初始化后自动销毁花哨引导资源（释放空间；取消勾选则保留用于卸载时的初音告别引导）",
                IsChecked = _config.CleanupFancyGuideOnExit,
                Foreground = Brushes.White
            };
            BindOptionHover(cleanupChk, PixelOptionIcon.HeartLove, OptionReactionTone.Happy);
            cleanupChk.IsCheckedChanged += (_, _) =>
            {
                _config.CleanupFancyGuideOnExit = cleanupChk.IsChecked == true;
                UpdateHint();
                _audio.Play(SynthCue.Click);
                SetSpeech(_config.CleanupFancyGuideOnExit
                    ? "好的！退出后会自动清理舞台资源，干干净净不占空间。"
                    : "太好啦！那我就先留在这里，等哪天告别时再为你演奏最后一曲。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
                _guide.SetKeepFancyChoice(!_config.CleanupFancyGuideOnExit);
                _guide.PulseReaction(true);
            };
            stack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#99131F36")),
                BorderBrush = MagentaBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(10, 8),
                Child = new StackPanel { Spacing = 4, Children = { cleanupChk, statusHint } }
            });
        }
        else
        {
            stack.Children.Add(new TextBlock
            {
                Text = _installResult?.ErrorMessage ?? "安装未能完成。",
                Foreground = DangerBrush,
                FontSize = 13,
                TextWrapping = TextWrapping.Wrap
            });
        }

        return new ScrollViewer { Content = stack };
    }

    // ==================== Async Runners ====================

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

            Dispatcher.UIThread.Post(() =>
            {
                _audio.Play(report.HasHardIncompatibilities ? SynthCue.Warning : SynthCue.ModulePulse);
                _guide.SetAuditState(scanning: false, hasAlert: report.HasHardIncompatibilities);
                _guide.PulseReaction(!report.HasHardIncompatibilities);
                SetSpeech(report.HasHardIncompatibilities
                    ? "体检发现旧版数据不兼容项，请先在下方选择升级或并存隔离方案。"
                    : $"体检全部通过！推荐性能档位：{report.RecommendedPerformancePreset}。");
                _guide.SpeakCue(_speechLine.Text ?? string.Empty);
            });
        }
        catch { }
        finally
        {
            _auditRunning = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (_actIndex == 2)
                {
                    _actHost.Content = BuildAct3Audit();
                    _nextBtn.IsEnabled = _audit is not null;
                }
            });
        }
    }

    private async Task RunInstallAsync()
    {
        _installing = true;
        _cts = new CancellationTokenSource();

        var progress = new Progress<InstallProgressUpdate>(u =>
        {
            if (_eqBar is not null)
            {
                _eqBar.Progress = Math.Clamp(u.Fraction, 0.0, 1.0);
                _eqBar.Energy = u.ModuleCompleted ? 1.35f : 0.95f;
                _eqBar.InvalidateVisual();
            }
            if (_installStageTitle is not null) _installStageTitle.Text = $"{u.StageTitle}  ({u.Fraction * 100:F0}%)";
            if (_installDetailText is not null) _installDetailText.Text = u.Detail;

            if (_moduleBadges.TryGetValue(u.ModuleKey, out var badge))
            {
                badge.Background = new SolidColorBrush(Color.Parse(u.ModuleCompleted ? "#CC1B6870" : "#AA18324D"));
                badge.BorderBrush = u.ModuleCompleted ? CyanBrightBrush : MagentaBrush;
                if (badge.Child is TextBlock tb)
                {
                    var raw = tb.Text?.TrimStart('◇', '◈', '✦', ' ') ?? u.ModuleKey;
                    tb.Text = (u.ModuleCompleted ? "✦ " : "◈ ") + raw;
                    tb.Foreground = u.ModuleCompleted ? Brushes.White : CyanBrightBrush;
                }
            }

            _guide.SetInstallProgress(u.Fraction, u.ModuleCompleted);
            if (u.ModuleCompleted)
            {
                var noteIdx = InstallModules.FirstOrDefault(m => m.Key.Equals(u.ModuleKey, StringComparison.OrdinalIgnoreCase)).NoteIndex;
                _audio.Play(SynthCue.ModulePulse, noteIdx);
                _stageCanvas.ExternalPulse = 0.95f;
                _guide.PulseReaction(true);
            }
        });

        try
        {
            if (_args.PreviewMode)
            {
                for (var i = 0; i < InstallModules.Length; i++)
                {
                    var m = InstallModules[i];
                    var frac = (i + 1.0) / InstallModules.Length;
                    ((IProgress<InstallProgressUpdate>)progress).Report(
                        new InstallProgressUpdate(m.Key, $"预览部署 {m.Label}", frac, $"[Preview] 模拟校验 {m.Label}...", ModuleCompleted: true));
                    await Task.Delay(340, _cts.Token);
                }

                _installResult = new InstallExecutionResult(
                    true,
                    _config.InstallDirectory,
                    _config.ResolveEffectiveDataRoot(),
                    _args.AppVersionOverride ?? "3.2.0",
                    0,
                    0,
                    null,
                    null);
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
            Dispatcher.UIThread.Post(() => EnterAct(5));
        }
    }

    private void FinalizePostInstallChoiceIfNeeded()
    {
        if (_cleanupFinalized || _args.PreviewMode || _installResult is not { Succeeded: true })
            return;
        _cleanupFinalized = true;
        InstallExecutor.FinalizeOptionalFancyGuidePack(_installResult.InstallDirectory, _config.CleanupFancyGuideOnExit);
    }

    // ==================== Styling Helpers ====================

    private static Button MakeChromePillButton(string text, Action onClick, bool isClose = false)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(9, 4),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.Parse(isClose ? "#66FF2A85" : "#88101C33")),
            BorderBrush = isClose ? MagentaBrush : SubtleBorderBrush,
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button MakeChromePillButton(string text, Func<Task> onClickAsync)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(9, 5),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.Parse("#88101C33")),
            BorderBrush = SubtleBorderBrush,
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Click += async (_, _) =>
        {
            btn.IsEnabled = false;
            try { await onClickAsync(); } finally { btn.IsEnabled = true; }
        };
        return btn;
    }

    private static Button MakeNeonButton(string text, bool primary) => new()
    {
        Content = text,
        MinWidth = primary ? 132 : 90,
        Padding = new Thickness(16, 8),
        FontSize = 13,
        FontWeight = FontWeight.Bold,
        CornerRadius = new CornerRadius(4),
        Background = primary
            ? new SolidColorBrush(Color.Parse("#DD23A89F"))
            : new SolidColorBrush(Color.Parse("#99111C30")),
        BorderBrush = primary ? CyanBrightBrush : SubtleBorderBrush,
        BorderThickness = new Thickness(1.3),
        Foreground = Brushes.White,
        Cursor = new Cursor(StandardCursorType.Hand)
    };

    private CheckBox MakeOptionCheck(
        string label,
        bool initial,
        Action<bool> setter,
        PixelOptionIcon icon,
        OptionReactionTone onTone,
        string onLine,
        string offLine)
    {
        var c = new CheckBox { Content = label, IsChecked = initial, Foreground = Brushes.White };
        BindOptionHover(c, icon, onTone);
        c.IsCheckedChanged += (_, _) =>
        {
            var on = c.IsChecked == true;
            setter(on);
            ReactOptionToggle(c, on, icon, onTone, onLine, offLine);
        };
        return c;
    }

    private void ReactOptionToggle(
        Control ctrl,
        bool enabled,
        PixelOptionIcon icon,
        OptionReactionTone onTone,
        string onLine,
        string offLine)
    {
        _audio.Play(SynthCue.Click);
        _stageCanvas.ExternalPulse = 0.45f;
        _guide.OnOptionSelected(ctrl, icon, enabled ? onTone : OptionReactionTone.Focused);
        var line = enabled ? onLine : offLine;
        SetSpeech(line);
        _guide.SpeakCue(line);
    }

    private static Control MakeTextField(string label, string initial, Action<string> setter, string placeholder)
    {
        var tb = new TextBox { Text = initial, PlaceholderText = placeholder };
        tb.TextChanged += (_, _) => setter(tb.Text ?? string.Empty);
        return new StackPanel { Spacing = 3, Children = { new TextBlock { Text = label, FontSize = 12, Foreground = MutedBrush }, tb } };
    }

    private static Control MakeInline(string label, Control field) => new StackPanel
    {
        Orientation = Orientation.Horizontal,
        Spacing = 12,
        Children =
        {
            new TextBlock { Text = label, Width = 130, FontSize = 12, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center },
            field
        }
    };

    private static Control SetGridCol(Control c, int col)
    {
        Grid.SetColumn(c, col);
        return c;
    }
}
