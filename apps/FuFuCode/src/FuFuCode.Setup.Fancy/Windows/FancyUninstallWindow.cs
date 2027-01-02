using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Fancy.Visuals;
using FuFuVrm.Stage;
using SkiaSharp;

namespace FuFuCode.Setup.Fancy.Windows;

/// <summary>
/// Twilight farewell uninstaller window used when the user opted to keep setup/fancy/ during
/// installation. Delivers the exact same U0–U6 zero-leftover cleanup as the plain uninstaller
/// with twilight stage lighting, gentle Miku farewell animation, and strict U1 double confirmation.
/// </summary>
public sealed class FancyUninstallWindow : Window
{
    private static readonly IBrush TwilightAccent = new SolidColorBrush(Color.Parse("#7DB8EE"));
    private static readonly IBrush VioletBrush = new SolidColorBrush(Color.Parse("#B95BD8"));
    private static readonly IBrush PanelBrush = new SolidColorBrush(Color.Parse("#D014112B"));
    private static readonly IBrush BorderCol = new SolidColorBrush(Color.Parse("#99886BC8"));
    private static readonly IBrush MutedBrush = new SolidColorBrush(Color.Parse("#A9A8C8"));
    private static readonly IBrush DangerBrush = new SolidColorBrush(Color.Parse("#FF5C77"));

    private readonly SetupArguments _args;
    private readonly UninstallInventory _inventory;
    private readonly UninstallSelection _selection = new();
    private readonly FastPixelStageCanvas _stageCanvas;
    private readonly MikuGuidePresenter _guide;
    private readonly ElectroSynthAudio _audio = new();
    private readonly Stopwatch _frameClock = Stopwatch.StartNew();
    private readonly DispatcherTimer _frameTimer;
    private double _lastFrameSeconds;
    private double _lastActivitySeconds;

    private readonly ContentControl _stageHost = new();
    private readonly TextBlock _speechLine = new() { FontSize = 13, Foreground = TwilightAccent, TextWrapping = TextWrapping.Wrap };
    private readonly Button _actionBtn;
    private readonly Button _cancelBtn;
    private readonly Button _muteBtn;
    private readonly Button? _modeSwitchBtn;
    private readonly Button? _shaderBtn;

    private bool _u1DoubleConfirmed;
    private bool _running;
    private bool _finished;
    private UninstallExecutionResult? _result;
    private PixelEqualizerBar? _eqBar;
    private TextBlock? _statusText;
    private TextBlock? _detailText;

    public FancyUninstallWindow(SetupArguments args, UninstallInventory inventory)
    {
        _args = args;
        _inventory = inventory;

        Title = "FuFuCode 卸载告别";
        Width = 980;
        Height = 620;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        Background = Brushes.Transparent;
        Icon = SetupApp.TryLoadWindowIcon();

        var reducedMotion = OperatingSystem.IsWindows() && RegistrySetupHelper.IsSystemReducedMotionEnabled();
        _stageCanvas = new FastPixelStageCanvas
        {
            FrameInset = 30f,
            SpectrumAnchorX = 0.23f,
            SpectrumAnchorY = 0.54f,
            Mood = StageMood.TwilightFarewell,
            ReducedMotion = reducedMotion
        };

        _guide = new MikuGuidePresenter(args.AvatarPath);
        _guide.SetReducedMotion(reducedMotion);
        _guide.SetAct(GuideActPose.TwilightFarewell, StageMood.TwilightFarewell, "感谢一路相伴，卸载会帮你把系统清理得干干净净。");
        _guide.CharacterInteracted += ev =>
        {
            _speechLine.Text = $"♪ {ev.SpeechLine}";
            _audio.Play(ev.Cue);
            _stageCanvas.ExternalPulse = MathF.Max(_stageCanvas.ExternalPulse, ev.StagePulse);
        };

        _frameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _frameTimer.Tick += (_, _) =>
        {
            if (WindowState == WindowState.Minimized || !IsVisible) return;
            var now = _frameClock.Elapsed.TotalSeconds;
            int targetMs;
            if (_guide.IsUsingVrmModel)
                targetMs = 33;
            else
                targetMs = (_guide.HasActivePixelMotion || (now - _lastActivitySeconds) < 0.75) ? 25 : 55;
            if ((int)_frameTimer.Interval.TotalMilliseconds != targetMs)
                _frameTimer.Interval = TimeSpan.FromMilliseconds(targetMs);
            var dt = Math.Clamp((float)(now - _lastFrameSeconds), 0.001f, 0.06f);
            _lastFrameSeconds = now;
            _guide.AdvanceFrame(dt);
        };
        if (!reducedMotion)
        {
            _lastFrameSeconds = _frameClock.Elapsed.TotalSeconds;
            _frameTimer.Start();
        }

        _muteBtn = MakeSmallBtn("🔊 SFX", OnToggleMute);
        if (_guide.HasVrmLoaded)
        {
            _modeSwitchBtn = MakeSmallBtn("切像素立绘", OnToggleAvatarMode);
            _shaderBtn = MakeSmallBtn(_guide.ActiveShaderName, OnCycleShader);
        }
        RefreshPresenterButtons();

        _cancelBtn = MakeSmallBtn("取消", () => { if (!_running) Close(); });
        _actionBtn = new Button
        {
            Content = "开始零残留卸载",
            MinWidth = 140,
            Padding = new Thickness(16, 8),
            FontWeight = FontWeight.Bold,
            Background = new SolidColorBrush(Color.Parse("#CC7A3EB5")),
            BorderBrush = TwilightAccent,
            BorderThickness = new Thickness(1.2),
            Foreground = Brushes.White,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        _actionBtn.Click += async (_, _) => await OnActionAsync();
        BindOptionHover(_actionBtn, PixelOptionIcon.CleanShield, OptionReactionTone.Focused, isPrimaryCta: true);

        var root = new Grid { ClipToBounds = false };
        root.Children.Add(_stageCanvas);
        root.Children.Add(new Grid
        {
            Width = 390,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(6, 18, 0, 26),
            ClipToBounds = false,
            Children = { _guide }
        });

        var hud = new DockPanel { Margin = new Thickness(378, 48, 52, 48) };

        var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10), Background = Brushes.Transparent };
        topBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
        };
        var topRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(topRight, Dock.Right);
        if (_modeSwitchBtn is not null) topRight.Children.Add(_modeSwitchBtn);
        if (_shaderBtn is not null) topRight.Children.Add(_shaderBtn);
        topRight.Children.Add(_muteBtn);
        topRight.Children.Add(MakeSmallBtn("─", () => WindowState = WindowState.Minimized));
        topRight.Children.Add(MakeSmallBtn("✕", () => { if (!_running) Close(); }));
        topBar.Children.Add(topRight);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "FuFuCode · 告别卸载",
            FontSize = 19,
            FontWeight = FontWeight.Bold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        });
        if (_args.PreviewMode)
        {
            titleStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse("#44B95BD8")),
                BorderBrush = VioletBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Padding = new Thickness(6, 2),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "MOCK", FontSize = 10, FontWeight = FontWeight.Bold, Foreground = Brushes.White }
            });
        }
        topBar.Children.Add(titleStack);
        DockPanel.SetDock(topBar, Dock.Top);
        hud.Children.Add(topBar);

        _speechLine.Text = "♪ 感谢一路相伴。默认仅清理程序与系统残留，你的会话数据与密钥保持安全。";
        var speechCard = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#AA151230")),
            BorderBrush = BorderCol,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(12, 7),
            Margin = new Thickness(0, 0, 0, 10),
            Child = _speechLine
        };
        DockPanel.SetDock(speechCard, Dock.Top);
        hud.Children.Add(speechCard);

        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(_actionBtn, Dock.Right);
        footer.Children.Add(_actionBtn);
        var footerLeft = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        footerLeft.Children.Add(_cancelBtn);
        if (_args.PreviewMode)
            footerLeft.Children.Add(MakeSmallBtn("普通卸载预览", () => new FuFuCode.Setup.UI.PlainUninstallWindow(_args with { PlainUi = true, PreviewMode = true }, _inventory).Show()));
        footer.Children.Add(footerLeft);
        hud.Children.Add(footer);

        hud.Children.Add(new Border
        {
            Background = PanelBrush,
            BorderBrush = BorderCol,
            BorderThickness = new Thickness(1.2),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(14),
            Child = _stageHost
        });

        root.Children.Add(hud);
        Content = root;

        PointerMoved += (_, e) =>
        {
            _lastActivitySeconds = _frameClock.Elapsed.TotalSeconds;
            _guide.UpdatePointerInWindow(this, e.GetPosition(this), Bounds.Size);
        };
        PointerExited += (_, _) => _guide.ClearGaze();
        Closing += (_, e) =>
        {
            if (_running) { e.Cancel = true; return; }
            _frameTimer.Stop();
            _audio.Dispose();
        };

        _stageHost.Content = BuildSelectionView();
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

    private Control BuildSelectionView()
    {
        var stack = new StackPanel { Spacing = 9 };
        stack.Children.Add(new TextBlock
        {
            Text = "U0 必选零残留清理",
            FontWeight = FontWeight.Bold,
            Foreground = TwilightAccent
        });
        stack.Children.Add(new TextBlock
        {
            Text = $"• 程序目录：{_inventory.InstallDirectory}（{UninstallExecutor.FormatBytes(_inventory.InstallDirBytes)}）\n" +
                   "• 快捷方式、用户 PATH、协议、Toast AUMID、FumoHost 自启、浏览器桥接及全部运行期注册表与 %TEMP% 残留",
            FontSize = 12,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap
        });

        stack.Children.Add(new Separator { Margin = new Thickness(0, 4) });
        stack.Children.Add(new TextBlock
        {
            Text = "可选数据清理（默认全部保留，不会自动勾选）",
            FontWeight = FontWeight.SemiBold,
            Foreground = Brushes.White
        });

        var u1Confirm = new CheckBox
        {
            Content = "我确认永久删除上述用户数据目录（历史会话与本地配置不可恢复）",
            Foreground = DangerBrush,
            IsVisible = false,
            Margin = new Thickness(22, 0, 0, 0)
        };
        BindOptionHover(u1Confirm, PixelOptionIcon.AlertWarn, OptionReactionTone.Caution);
        u1Confirm.IsCheckedChanged += (_, _) =>
        {
            _u1DoubleConfirmed = u1Confirm.IsChecked == true;
            _audio.Play(SynthCue.Click);
            if (_u1DoubleConfirmed)
            {
                _guide.OnOptionSelected(u1Confirm, PixelOptionIcon.CleanShield, OptionReactionTone.Focused);
                _speechLine.Text = "♪ 明白，二次确认已生效，卸载时会一并彻底清净用户数据。";
                _guide.SpeakCue(_speechLine.Text);
            }
            UpdateActionEnabled();
        };

        var u1 = new CheckBox
        {
            Content = $"[U1] 删除用户数据目录：{_inventory.DataRoot}（{UninstallExecutor.FormatBytes(_inventory.DataRootBytes)}）",
            Foreground = Brushes.White
        };
        BindOptionHover(u1, PixelOptionIcon.AlertWarn, OptionReactionTone.Caution);
        u1.IsCheckedChanged += (_, _) =>
        {
            _selection.RemoveUserDataRoot = u1.IsChecked == true;
            u1Confirm.IsVisible = _selection.RemoveUserDataRoot;
            _guide.SetUninstallDangerWarning(_selection.RemoveUserDataRoot);
            if (!_selection.RemoveUserDataRoot)
            {
                u1Confirm.IsChecked = false;
                _u1DoubleConfirmed = false;
                _guide.OnOptionSelected(u1, PixelOptionIcon.BackupSafe, OptionReactionTone.Happy);
                _speechLine.Text = "♪ 好的，已改为安全保留你的会话记录与本地配置。";
                _guide.SpeakCue(_speechLine.Text);
            }
            else
            {
                _audio.Play(SynthCue.Warning);
                _speechLine.Text = "♪ 注意：删除用户数据不可恢复，请再勾选一次下方确认框。";
                _guide.SpeakCue(_speechLine.Text);
            }
            UpdateActionEnabled();
        };
        stack.Children.Add(u1);
        stack.Children.Add(u1Confirm);

        if (_inventory.UserInstalledExtensions.Count > 0)
        {
            var u2 = new CheckBox
            {
                Content = $"[U2] 删除用户自装扩展（{_inventory.UserInstalledExtensions.Count} 个，{UninstallExecutor.FormatBytes(_inventory.UserExtensionsBytes)}；不勾选则自动保留）",
                Foreground = Brushes.White
            };
            BindOptionHover(u2, PixelOptionIcon.FolderPath, OptionReactionTone.Focused);
            u2.IsCheckedChanged += (_, _) =>
            {
                _selection.RemoveUserExtensions = u2.IsChecked == true;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(u2, PixelOptionIcon.FolderPath, OptionReactionTone.Focused);
                _speechLine.Text = _selection.RemoveUserExtensions
                    ? "♪ 将一并移除用户自装扩展。"
                    : "♪ 不勾选则自动为你备份用户扩展至 preserved-ext。";
                _guide.SpeakCue(_speechLine.Text);
            };
            stack.Children.Add(u2);
        }

        if (_inventory.SavedCredentialTargets.Count > 0)
        {
            var u3 = new CheckBox
            {
                Content = $"[U3] 清理 Windows 凭据管理器中的 API Key（{_inventory.SavedCredentialTargets.Count} 项）",
                Foreground = Brushes.White
            };
            BindOptionHover(u3, PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard);
            u3.IsCheckedChanged += (_, _) =>
            {
                _selection.RemoveCredentials = u3.IsChecked == true;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(u3, PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard);
                _speechLine.Text = _selection.RemoveCredentials
                    ? "♪ 将清空 Windows 凭据管理器中保存的模型 API Key。"
                    : "♪ 继续安全保留已保存的模型密钥。";
                _guide.SpeakCue(_speechLine.Text);
            };
            stack.Children.Add(u3);
        }

        if (Directory.Exists(_inventory.GlobalFumoDir))
        {
            var u4 = new CheckBox
            {
                Content = $"[U4] 清理全局 {_inventory.GlobalFumoDir}（{UninstallExecutor.FormatBytes(_inventory.GlobalFumoBytes)}）",
                Foreground = Brushes.White
            };
            BindOptionHover(u4, PixelOptionIcon.KernelChip, OptionReactionTone.Focused);
            u4.IsCheckedChanged += (_, _) =>
            {
                _selection.RemoveGlobalFumoDir = u4.IsChecked == true;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(u4, PixelOptionIcon.KernelChip, OptionReactionTone.Focused);
                _speechLine.Text = _selection.RemoveGlobalFumoDir
                    ? "♪ 将一并移除全局 .fumo 配置目录。"
                    : "♪ 保留全局 .fumo 配置目录。";
                _guide.SpeakCue(_speechLine.Text);
            };
            stack.Children.Add(u4);
        }

        if (_inventory.WorkspacePoolDirs.Count > 0)
        {
            var u5 = new CheckBox
            {
                Content = $"[U5] 清理工作区缓存池（{_inventory.WorkspacePoolDirs.Count} 处，{UninstallExecutor.FormatBytes(_inventory.WorkspacePoolBytes)}）",
                Foreground = Brushes.White
            };
            BindOptionHover(u5, PixelOptionIcon.PerfMeter, OptionReactionTone.Focused);
            u5.IsCheckedChanged += (_, _) =>
            {
                _selection.RemoveWorkspacePools = u5.IsChecked == true;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(u5, PixelOptionIcon.PerfMeter, OptionReactionTone.Focused);
                _speechLine.Text = _selection.RemoveWorkspacePools
                    ? "♪ 将释放工作区缓存池占用的磁盘空间。"
                    : "♪ 保留工作区缓存池，下次重装免重建。";
                _guide.SpeakCue(_speechLine.Text);
            };
            stack.Children.Add(u5);
        }

        if (_inventory.HasDevDriveTaskOrVhdx)
        {
            var u6 = new CheckBox
            {
                Content = $"[U6] 移除 FuFuCode Dev Drive 计划任务与虚拟磁盘（{UninstallExecutor.FormatBytes(_inventory.DevDriveBytes)}）",
                Foreground = Brushes.White
            };
            BindOptionHover(u6, PixelOptionIcon.CleanShield, OptionReactionTone.Focused);
            u6.IsCheckedChanged += (_, _) =>
            {
                _selection.RemoveDevDrive = u6.IsChecked == true;
                _audio.Play(SynthCue.Click);
                _guide.OnOptionSelected(u6, PixelOptionIcon.CleanShield, OptionReactionTone.Focused);
            };
            stack.Children.Add(u6);
        }

        return new ScrollViewer { Content = stack };
    }

    private void UpdateActionEnabled()
    {
        if (_running) { _actionBtn.IsEnabled = false; return; }
        _actionBtn.IsEnabled = !_selection.RemoveUserDataRoot || _u1DoubleConfirmed;
    }

    private async Task OnActionAsync()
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
        _actionBtn.Content = "清理中...";
        _audio.Play(SynthCue.StepAdvance);

        _eqBar = new PixelEqualizerBar
        {
            Height = 86,
            Progress = 0.08,
            Energy = 0.5f,
            PrimaryColor = new SKColor(0x56, 0x9C, 0xD6),
            SecondaryColor = new SKColor(0xB9, 0x5B, 0xD8),
            ReducedMotion = _stageCanvas.ReducedMotion
        };
        _statusText = new TextBlock { Text = "正在优雅停机并清理文件...", FontSize = 14, Foreground = Brushes.White };
        _detailText = new TextBlock { FontSize = 11, Foreground = MutedBrush };

        _stageHost.Content = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 12,
            Children = { _statusText, _eqBar, _detailText }
        };

        var progress = new Progress<UninstallProgressUpdate>(u =>
        {
            if (_eqBar is not null)
            {
                _eqBar.Progress = Math.Clamp(u.Fraction, 0.0, 1.0);
                _eqBar.InvalidateVisual();
            }
            if (_statusText is not null) _statusText.Text = u.Title;
            if (_detailText is not null) _detailText.Text = u.Detail;
        });

        try
        {
            if (_args.PreviewMode)
            {
                foreach (var (k, t, f) in new[]
                {
                    ("processes", "优雅停止进程（预览）", 0.35),
                    ("program", "清理程序目录（预览）", 0.72),
                    ("registry", "清理全部注册表与快捷方式（预览）", 1.0)
                })
                {
                    ((IProgress<UninstallProgressUpdate>)progress).Report(new UninstallProgressUpdate(k, t, f, "[Preview] 不实际删除任何文件"));
                    await Task.Delay(350);
                }
                _result = new UninstallExecutionResult(true, ["[预览模式] 零改动演示完成"], [], null, null);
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
            Dispatcher.UIThread.Post(ShowFarewellSummary);
        }
    }

    private void ShowFarewellSummary()
    {
        _cancelBtn.IsVisible = false;
        _actionBtn.Content = "后会有期";
        _actionBtn.IsEnabled = true;

        var ok = _result?.Succeeded == true;
        _speechLine.Text = ok
            ? "♪ 全部清理完成，谢谢你一直以来的陪伴，期待下一次重逢！"
            : "♪ 卸载过程遇到了部分阻力，请检查下方提示。";
        _guide.SetAct(GuideActPose.TwilightFarewell, StageMood.TwilightFarewell, _speechLine.Text);
        _audio.Play(ok ? SynthCue.EncoreChord : SynthCue.Warning);

        var stack = new StackPanel { Spacing = 7 };
        if (ok && _result is not null)
        {
            stack.Children.Add(new TextBlock { Text = "本次零残留清理清单：", FontWeight = FontWeight.Bold, Foreground = TwilightAccent });
            foreach (var c in _result.CleanedItems)
                stack.Children.Add(new TextBlock { Text = "• " + c, FontSize = 12, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap });
            if (!string.IsNullOrWhiteSpace(_result.PreservedExtensionsDir))
                stack.Children.Add(new TextBlock { Text = $"用户自装扩展已安全备份至：{_result.PreservedExtensionsDir}", FontSize = 12, Foreground = VioletBrush });
            foreach (var w in _result.Warnings)
                stack.Children.Add(new TextBlock { Text = "⚠ " + w, FontSize = 12, Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            stack.Children.Add(new TextBlock { Text = _result?.ErrorMessage ?? "卸载失败。", Foreground = DangerBrush, TextWrapping = TextWrapping.Wrap });
        }

        _stageHost.Content = new ScrollViewer { Content = stack };
    }

    private void OnToggleMute()
    {
        _audio.IsMuted = !_audio.IsMuted;
        _muteBtn.Content = _audio.IsMuted ? "🔇 静音" : "🔊 SFX";
    }

    private void OnToggleAvatarMode()
    {
        _guide.ToggleVrmVsPixelMode();
        _audio.Play(SynthCue.TabSwitch);
        RefreshPresenterButtons();
    }

    private void OnCycleShader()
    {
        var next = _guide.CycleShaderPreset();
        if (_shaderBtn is not null) _shaderBtn.Content = next;
        _audio.Play(SynthCue.TabSwitch);
    }

    private void RefreshPresenterButtons()
    {
        var isVrm = _guide.IsUsingVrmModel;
        if (_modeSwitchBtn is not null) _modeSwitchBtn.Content = isVrm ? "切像素立绘" : "切 3D 初音";
        if (_shaderBtn is not null) _shaderBtn.IsVisible = isVrm;
    }

    private static Button MakeSmallBtn(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 11,
            Padding = new Thickness(9, 4),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.Parse("#881B1638")),
            BorderBrush = BorderCol,
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
