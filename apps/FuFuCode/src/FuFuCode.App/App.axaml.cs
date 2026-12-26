using Fumo.Kernel.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using System;
using System.Threading.Tasks;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;

namespace FuFuCode.App;

public partial class App : Application
{
    private static bool _controlDefaultsOverridden;
    private static AppSettingsStore? _settingsStore;
    private readonly AppOptions _options;

    /// <summary>应用级设置存储（M6）：按进程的 AppOptions 数据根创建；自测经 AppDataRootOverride 隔离。</summary>
    internal static AppSettingsStore SettingsStore =>
        _settingsStore ??= new AppSettingsStore(new AppDataLayout(_currentOptions?.AppDataRootOverride));

    private static AppOptions? _currentOptions;

    /// <summary>无参构造供设计器与无头自测使用（mock 会话）。</summary>
    public App() : this(AppOptions.Mock)
    {
    }

    public App(AppOptions options)
    {
        _options = options;
        _currentOptions = options;
    }

    public override void Initialize()
    {
        Fumo.Kernel.Diagnostics.StartupProbe.Mark("app.xaml", "Avalonia XAML load begins");
        if (!_controlDefaultsOverridden)
        {
            _controlDefaultsOverridden = true;
            // 用属性变更类处理器替代全局 :is(Control) 样式，避免为数千个控件逐一生成 StyleInstance，
            // 同时避免对已在 Control 上注册元数据的 ToolTip.ServiceEnabledProperty 重复 OverrideDefaultValue 抛异常。
            ToolTip.TipProperty.Changed.AddClassHandler<Control>((control, _) =>
                ToolTip.SetServiceEnabled(control, false));
        }
        Infrastructure.AppTypography.Initialize();
        // 2026-12-20：焦点外框仅在键盘聚焦时通过 AdornerLayer.DefaultFocusAdorner（关闭裁剪、同心圆角）呈现，
        // 并为 TextBox 聚焦态叠画 WinUI 3 底边 2px 主题色指示线；不恢复全局鼠标悬停外框。
        Infrastructure.FocusVisualSupport.Install();
        AvaloniaXamlLoader.Load(this);
        Fumo.Kernel.Diagnostics.StartupProbe.Mark("app.xaml", "Avalonia XAML loaded");
        // 扩展对话框经宿主展示以继承当前皮肤；扩展只依赖 ExtensionUi 契约，不引用宿主内部类型。
        // 这一步也让契约程序集先于任何扩展进入默认加载上下文，扩展解析到的是宿主同一份类型。
        Features.Extensions.HostDialogs.Presenter = (dialog, owner) => Views.SkinDialog.ShowAsync<object?>(dialog, owner);
        Infrastructure.SyntaxHighlighter.RegisterHost();
        Features.Extensions.ExtensionHostEnvironment.Configure(
            new Integration.AppExtensionHostEnvironment(() => _options.CreateAppDataLayout().Root));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Fumo.Kernel.Diagnostics.StartupProbe.Mark("app.theme.begin", "theme settings load");
        // 启动时应用持久化主题（selftest 自行控制主题，跳过）。
        if (!Program.SelfTestMode)
        {
            try
            {
                RequestedThemeVariant = SettingsPageViewModel.ThemeVariantFor(SettingsStore.Current.Theme);
            }
            catch (Exception)
            {
                // 设置存储不可用（目录权限等）：保持跟随系统，不阻止启动。
            }
        }
        Fumo.Kernel.Diagnostics.StartupProbe.Mark("app.theme.end", "theme applied");

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow(_options);
            desktop.MainWindow = window;
            desktop.ShutdownMode = Avalonia.Controls.ShutdownMode.OnLastWindowClose;
            if (Program.NativeModuleSelfTest) desktop.MainWindow.ShowActivated = false;

            // 第二个实例的激活请求：恢复主窗口（可能在托盘隐藏）并退出第二个进程。
            // 监听线程在后台，必须切回 UI 线程。
            if (Program.SingleInstance is { } singleInstance)
            {
                singleInstance.ActivationRequested += () =>
                {
                    Avalonia.Threading.Dispatcher.UIThread.Post(ApplicationWindows.ShowCurrent);
                    // 系统通知按钮经第二个进程转发：取走投递箱里的审批动作再应答。
                    Avalonia.Threading.Dispatcher.UIThread.Post(() => ApplicationWindows.Current?.OnExternalActivation());
                };
            }
            // 会话/项目元数据变更时同步刷新 Windows 任务栏跳转列表（防抖、后台 STA、自测自动跳过）。
            Action<object?> onSessionChanged = _ =>
                Infrastructure.WindowsJumpListService.ScheduleRefresh(_options, ApplicationWindows.Current?.CurrentSessionId);
            SessionChangeBus.Changed += onSessionChanged;
            Infrastructure.WindowsJumpListService.ScheduleRefresh(_options);

            desktop.Exit += (_, _) =>
            {
                SessionChangeBus.Changed -= onSessionChanged;
                Infrastructure.WindowsJumpListService.Shutdown();
                Program.SingleInstance?.Dispose();
                try { Task.Run(() => AppExtensionHost.DisposeAllAsync().AsTask()).Wait(TimeSpan.FromSeconds(3)); }
                catch { }
            };
        }
        Fumo.Kernel.Diagnostics.StartupProbe.Mark("app.window-created", "MainWindow assigned to lifetime");

        base.OnFrameworkInitializationCompleted();
    }
}
