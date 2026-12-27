using Fumo.Kernel.Diagnostics;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;

namespace FuFuCode.App;

public partial class MainWindow
{
    private void OnWindowActivatedSyncExternal(object? sender, EventArgs e)
    {
        if (_closed || _switching || _restarting || _host is not { HasLiveSession: true } || _vm is null)
            return;
        _host.NotifyFocused();
        if (_extensionHost is { } extHost)
            _ = extHost.SyncWithHostAsync(startHost: false);
        RefreshConversationName();
        WindowsJumpListService.ScheduleRefresh(_options, CurrentSessionId);
    }

    private async void OnLoaded(object? sender, RoutedEventArgs e)
    {
        Fumo.Kernel.Diagnostics.StartupProbe.Mark("window.loaded", "first layout pass done");
        ApplyMicaOverrides();
        // 发布渠道构建：启动后台检查 GitHub 新版本，有更新弹提示窗口（自身延迟，不阻塞启动）。
        if (_host is null) _ = Updates.CheckForUpdatesOnStartupAsync();
        if (_options.Mode == AppSessionMode.Real)
        {
            if (_host is { } sharedHost)
            {
                try
                {
                    Integration.SessionWindowRegistry.RegisterOwner(sharedHost.Current.Session.Id, sharedHost, this);
                    _dialogHost = Approvals.CreateDialogHost(sharedHost.ProjectPath);
                    await AttachRealSessionLoadedAsync();
                    Startup.HideStartupOverlay();
                    ScrollToEnd();
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { Startup.ShowStartup("打开会话视图失败：" + error.GetBaseException().Message, inProgress: false); }
                finally
                {
                    _sharedViewLoading = false;
                    SyncTopProgress();
                }
                return;
            }
            await BootstrapRealAsync();
            return;
        }

        if (DataContext is MainViewModel vm)
        {
            await vm.InitializeCommand.ExecuteAsync(null);
        }

        ScrollToEnd();
    }

    // 解析项目同样会打开共享数据库，必须在启动和重试的异常处理范围内执行。
    private bool ResolveStartupProject(bool chooseProject)
    {
        if (!chooseProject && _options.ProjectPath is not null) return true;

        var layout = _options.CreateAppDataLayout();
        var metadata = new DesktopMetadataStore(layout);
        if (!chooseProject && _options.SessionId is { Length: > 0 } id)
        {
            // 指定会话不存在时禁止退回最近项目。
            if (metadata.TryGetSession(id) is not { } record)
            {
                Startup.ShowStartup("未找到指定对话：" + id, inProgress: false);
                StartupOpenOtherButton.IsVisible = true;
                return false;
            }
            _options = _options with { ProjectPath = metadata.GetProject(record.ProjectId).Path };
            return true;
        }

        var recent = ProjectPreferences.LoadRecent(metadata)
            .Where(path => !ScratchWorkspace.Matches(layout, path)).ToArray();
        if (!chooseProject && ProjectPreferences.ResolveStartupProject(null, recent, Directory.Exists) is { } path)
        {
            _options = _options with { ProjectPath = path };
            return true;
        }

        Startup.ShowProjectPicker(recent.Where(Directory.Exists).Take(5).ToArray());
        return false;
    }

    /// <summary>
    /// 真实组合根：连接 FumoHost、恢复（或新建）持久会话、回放历史，然后才接收新工作
    /// （计划 §7.2）。失败时保留遮罩并给出可操作诊断，不静默退回 mock。
    /// </summary>
    private async Task BootstrapRealAsync(bool chooseProject = false)
    {
        try
        {
            Startup.StartupRetry = null;
            StartupRetryButton.IsVisible = false;
            StartupPickProject.IsVisible = false;
            Startup.ShowStartup("正在启动会话…", inProgress: true);
            if (!ResolveStartupProject(chooseProject)) return;
            Fumo.Kernel.Diagnostics.StartupProbe.Mark("session.open.begin", "RealSessionHost.OpenAsync");
            var host = await ProjectTrustFlow.RunAsync(
                () => OpenHostForTesting is { } testOpen
                    ? testOpen(_bootstrapCts.Token)
                    : Task.Run(() => RealSessionHost.OpenAsync(_options, _bootstrapCts.Token), _bootstrapCts.Token),
                AskTrustAsync,
                (status, decision) => RealSessionHost.SaveTrustDecision(_options, status, decision));
            Fumo.Kernel.Diagnostics.StartupProbe.Mark("session.open.end", "RealSessionHost.OpenAsync returned");
            if (_closed)
            {
                await host.DisposeAsync();
                return;
            }

            _host = host;
            Integration.SessionWindowRegistry.RegisterOwner(host.Current.Session.Id, host, this);
            _dialogHost = Approvals.CreateDialogHost(host.ProjectPath);
            await AttachRealSessionLoadedAsync();
            ProjectPreferences.RecordOpened(host.Manager.Metadata, host.ProjectPath);
            WindowsJumpListService.ScheduleRefresh(_options, host.Current.Session.Id);
            Startup.HideStartupOverlay();
            StartupPickProject.IsVisible = false;
            ScrollToEnd();
            Fumo.Kernel.Diagnostics.StartupProbe.Mark("session.ready", "startup overlay hidden, timeline scrolled");
            // 系统通知激活：会话和窗口级订阅就绪后再定位收件箱或处理审批请求。
            if (Program.StartupActivationPayload is { } startPayload)
            {
                Program.StartupActivationPayload = null;
                _ = Approvals.HandleActivationPayloadAsync(startPayload);
            }
        }
        catch (OperationCanceledException)
        {
            // 窗口在启动期间被关闭，属正常路径。
        }
        catch (ProjectTrustDeclinedException)
        {
            // 用户放弃信任决定：不启动会话，保留遮罩并给出重试入口。
            Startup.ShowStartup("未作出信任决定，会话未启动。", inProgress: false);
            StartupRetryButton.IsVisible = true;
            StartupOpenOtherButton.IsVisible = true;
        }
        catch (Exception ex)
        {
            var cause = ex.GetBaseException();
            _lastStartupFailure = cause.Message;
            var message = cause is MetadataSchemaTooNewException newer
                ? $"会话索引已升级到第 {newer.Version} 版，当前桌面端只支持到第 {DesktopMetadataStore.SchemaVersion} 版。请更新 FuFuCode 并重新启动。无需删除会话或重置数据。"
                : "启动失败：" + _lastStartupFailure;
            Startup.ShowStartup(message, inProgress: false);
            if (chooseProject) Startup.StartupRetry = () => BootstrapRealAsync(chooseProject: true);
            StartupRetryButton.IsVisible = true;
            StartupOpenOtherButton.IsVisible = !chooseProject && cause is not MetadataSchemaTooNewException;
        }
    }

    /// <summary>项目信任询问：模态对话框返回决定；点 X 放弃（null）。</summary>
    private Task<ProjectTrustDecision?> AskTrustAsync(ProjectTrustStatus status) =>
        AskTrustForTesting?.Invoke(status) ?? AskTrustDialogAsync(status);

    private async Task<ProjectTrustDecision?> AskTrustDialogAsync(ProjectTrustStatus status)
    {
        var dialog = new ProjectTrustDialog(status);
        return await FuFuCode.App.Views.SkinDialog.ShowAsync<ProjectTrustDecision?>(dialog, this);
    }

    /// <summary>
    /// 参考 UniGetUI Styles.WindowsMica.axaml 的做法：只有当窗口激活且 ActualTransparencyLevel 为 Mica/Acrylic
    /// 时才覆盖页面/侧栏背景为透明层让材质透出；窗口失焦或回退（含无头渲染）时恢复 Win11 中性实色。
    /// </summary>
    private void ApplyMicaOverrides()
    {
        var canShowMica = IsActive &&
            (ActualTransparencyLevel == WindowTransparencyLevel.Mica ||
             ActualTransparencyLevel == WindowTransparencyLevel.AcrylicBlur);
        if (!canShowMica)
        {
            if (_micaOverrides is not null)
            {
                Resources.MergedDictionaries.Remove(_micaOverrides);
                _micaOverrides = null;
            }
            return;
        }

        if (_micaOverrides is not null) return;

        var dict = (ResourceDictionary)Avalonia.Markup.Xaml.AvaloniaXamlLoader.Load(
            new Uri("avares://FuFuCode.App/Styles/MicaOverrides.axaml"));
        Resources.MergedDictionaries.Add(dict);
        _micaOverrides = dict;
    }
}
