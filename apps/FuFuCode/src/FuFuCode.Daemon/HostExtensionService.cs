using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Extensions.Sdk;
using Fumo.Extensions;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// 宿主侧无头扩展管理、交互转发与定时任务常驻调度（fumohost-scope §4 H5）。
/// 即使没有任何客户端在线，定时任务等后台扩展仍由 <c>FumoHost</c> 持续驱动。
/// </summary>
internal sealed class HostExtensionService(
    ExtensionRuntime extensions,
    Func<SessionHub?> hubAccessor,
    HostLog log)
{
    public HostExtensionsSnapshot Snapshot() =>
        new(HostExtension.From(extensions), extensions.Catalog.Errors, extensions.Project.Path);

    public async Task<HostExtensionsSnapshot> SetEnabledAsync(string id, bool enabled, CancellationToken ct)
    {
        await extensions.SetEnabledAsync(id, enabled, ct).ConfigureAwait(false);
        return Snapshot();
    }

    public async Task<HostExtensionsSnapshot> SetLockedAsync(string id, bool locked, CancellationToken ct)
    {
        await extensions.SetLockedAsync(id, locked, ct).ConfigureAwait(false);
        return Snapshot();
    }

    public async Task<HostExtensionsSnapshot> ResetAsync(string id, CancellationToken ct)
    {
        await extensions.ResetAsync(id, ct).ConfigureAwait(false);
        return Snapshot();
    }

    public async Task<HostExtensionsSnapshot> RetryAsync(string id, CancellationToken ct)
    {
        await extensions.RetryAsync(id, ct).ConfigureAwait(false);
        return Snapshot();
    }

    public async Task<HostExtensionsSnapshot> RescanAsync(CancellationToken ct)
    {
        await extensions.RescanAsync(ct).ConfigureAwait(false);
        return Snapshot();
    }

    public async Task<object> SetProjectAsync(string? projectPath)
    {
        await extensions.SetProjectAsync(string.IsNullOrWhiteSpace(projectPath) ? null : projectPath.Trim())
            .ConfigureAwait(false);
        return new { activeProject = extensions.Project.Path };
    }

    public IReadOnlyList<HostExtensionSettingsSection> ReadSettings(string id)
    {
        EnsureKnown(id);
        return extensions.Settings.For(id)
            .Select(section => new HostExtensionSettingsSection(
                section.Namespace,
                section.Title,
                section.Fields.Select(f => new HostExtensionSettingField(
                    f.Key,
                    f.Label,
                    f.Kind,
                    ReadSafe(f.ReadValue),
                    f.Choices,
                    f.Min,
                    f.Max,
                    f.Step)).ToArray()))
            .ToArray();
    }

    public async Task<IReadOnlyList<HostExtensionSettingsSection>> WriteSettingAsync(
        HostExtensionSettingWriteArgs args, CancellationToken ct)
    {
        EnsureKnown(args.Id);
        var section = extensions.Settings.For(args.Id)
            .FirstOrDefault(s => string.Equals(s.Namespace, args.Namespace, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"扩展 '{args.Id}' 不存在设置分组 '{args.Namespace}'。");
        var field = section.Fields
            .FirstOrDefault(f => string.Equals(f.Key, args.Key, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"扩展 '{args.Id}' 设置分组 '{args.Namespace}' 不存在键 '{args.Key}'。");
        await field.WriteValueAsync(args.Value, ct).ConfigureAwait(false);
        return ReadSettings(args.Id);
    }

    public IReadOnlyList<HostExtensionPanelSnapshot> ReadPanels(string id)
    {
        EnsureKnown(id);
        return extensions.Panels.For(id)
            .Select(panel =>
            {
                var snap = panel.BuildSnapshot();
                return new HostExtensionPanelSnapshot(
                    panel.PanelId,
                    snap.Title,
                    snap.Metrics,
                    snap.Rows,
                    snap.Actions.Select(a => new HostExtensionPanelAction(a.Id, a.Label)).ToArray(),
                    snap.Badge,
                    snap.Lines);
            })
            .ToArray();
    }

    public IReadOnlyList<HostSidebarPanelDescriptor> ReadSidebarPanels()
    {
        var result = new List<HostSidebarPanelDescriptor>();
        foreach (var (extId, panel) in extensions.Panels.Entries)
        {
            if (!panel.IsSidebarPanel) continue;
            var desc = SidebarPanelDescriptor.FromExtensionPanel(extId, panel, SidebarPanelSource.HostExtension);
            string? badge = null;
            try { badge = panel.BuildSnapshot().Badge; }
            catch { }
            result.Add(new HostSidebarPanelDescriptor(
                ExtensionId: extId,
                PanelId: desc.Id,
                Title: desc.Title,
                ShortTitle: desc.ShortTitle,
                Icon: desc.Icon,
                AppIconKey: desc.AppIconKey,
                DefaultZone: desc.DefaultZone,
                Order: desc.Order,
                FullscreenCommand: desc.FullscreenCommand,
                Aliases: desc.Aliases ?? [],
                Badge: badge));
        }
        return result;
    }

    public async Task<HostTextResult> RunPanelActionAsync(HostExtensionPanelActionArgs args, CancellationToken ct)
    {
        EnsureKnown(args.Id);
        var panel = extensions.Panels.For(args.Id)
            .FirstOrDefault(p => string.Equals(p.PanelId, args.PanelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"扩展 '{args.Id}' 不存在数据面板 '{args.PanelId}'。");
        var snap = panel.BuildSnapshot();
        var action = snap.Actions
            .FirstOrDefault(a => string.Equals(a.Id, args.ActionId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"数据面板 '{args.PanelId}' 不存在动作 '{args.ActionId}'。");
        var message = await action.ExecuteAsync(ct).ConfigureAwait(false);
        return new HostTextResult(message ?? string.Empty);
    }

    public IReadOnlyList<HostDiagramRendererInfo> Diagrams() =>
        extensions.Diagrams.Entries
            .Select(e => new HostDiagramRendererInfo(e.ExtensionId, e.Item.Fences, e.Item.FileSuffixes))
            .ToArray();

    public HostDiagramRenderResult RenderDiagram(HostDiagramRenderArgs args)
    {
        var format = (args.Format ?? string.Empty).Trim().ToLowerInvariant();
        foreach (var (extId, renderer) in extensions.Diagrams.Entries)
        {
            var matched = renderer.Fences.Any(f => string.Equals(f, format, StringComparison.OrdinalIgnoreCase)) ||
                          renderer.FileSuffixes.Any(s => string.Equals(s, format, StringComparison.OrdinalIgnoreCase));
            if (!matched) continue;
            byte[]? bytes = null;
            if (!string.IsNullOrEmpty(args.SourceBase64))
                bytes = Convert.FromBase64String(args.SourceBase64);
            var req = new DiagramRenderRequest(format, args.SourceText, bytes, args.FilePath,
                args.IsDark, args.MaxWidthPx, args.MaxHeightPx);
            var res = renderer.Render(req);
            return new HostDiagramRenderResult(true, res.Ok, extId, res.MediaType,
                res.Ok && res.Data.Length > 0 ? Convert.ToBase64String(res.Data) : null, res.Error);
        }
        return new HostDiagramRenderResult(false, false, null, string.Empty, null, null);
    }

    public IExtensionInteraction CreateInteraction() => new HostExtensionInteraction(hubAccessor, log);

    public HostSchedulesSnapshot ReadSchedules()
    {
        var store = extensions.Services.Get<IScheduleStore>();
        if (store is null) return new(false, []);
        store.Reload();
        return new(true, store.Tasks.ToArray(), store.LoadError);
    }

    public HostSchedulesSnapshot SaveSchedules(IReadOnlyList<ScheduledTaskItem> tasks)
    {
        var store = extensions.Services.Get<IScheduleStore>()
            ?? throw new InvalidOperationException("定时任务扩展未启用。");
        store.Save(tasks);
        return new(true, store.Tasks.ToArray(), store.LoadError);
    }

    public HostScheduleClaimResult ClaimSchedule(string id, string state)
    {
        var store = extensions.Services.Get<IScheduleStore>();
        if (store is null) return new(false);
        return new(store.TryClaim(id, state));
    }

    public HostSpeechStatus ReadSpeechStatus()
    {
        var speech = extensions.Services.Get<ISpeechService>();
        return speech is null
            ? new(false, false, false, 0, 100, "未安装")
            : new(true, speech.IsSpeaking, speech.IsPaused, speech.Rate, speech.Volume, speech.Status);
    }

    public async Task<HostSpeechStatus> SpeakAsync(HostSpeechSpeakArgs args, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var speech = extensions.Services.Get<ISpeechService>()
            ?? throw new InvalidOperationException("语音朗读扩展未启用。");
        if (args.Rate is { } rate) speech.Rate = rate;
        if (args.Volume is { } volume) speech.Volume = volume;
        await speech.SpeakAsync(args.Text).ConfigureAwait(false);
        return ReadSpeechStatus();
    }

    public async Task<HostSpeechStatus> PauseSpeechAsync()
    {
        var speech = extensions.Services.Get<ISpeechService>()
            ?? throw new InvalidOperationException("语音朗读扩展未启用。");
        await speech.PauseAsync().ConfigureAwait(false);
        return ReadSpeechStatus();
    }

    public async Task<HostSpeechStatus> ResumeSpeechAsync()
    {
        var speech = extensions.Services.Get<ISpeechService>()
            ?? throw new InvalidOperationException("语音朗读扩展未启用。");
        await speech.ResumeAsync().ConfigureAwait(false);
        return ReadSpeechStatus();
    }

    public HostSpeechStatus StopSpeech()
    {
        var speech = extensions.Services.Get<ISpeechService>();
        speech?.Stop();
        return ReadSpeechStatus();
    }

    public HostSpeechStatus ConfigureSpeech(HostSpeechConfigureArgs args)
    {
        var speech = extensions.Services.Get<ISpeechService>()
            ?? throw new InvalidOperationException("语音朗读扩展未启用。");
        if (args.Rate is { } rate) speech.Rate = rate;
        if (args.Volume is { } volume) speech.Volume = volume;
        return ReadSpeechStatus();
    }

    private void EnsureKnown(string id)
    {
        if (extensions.Catalog.Find(id) is null)
            throw new ArgumentException($"没有找到扩展 '{id}'。", nameof(id));
    }

    private static string ReadSafe(Func<string> reader)
    {
        try { return reader() ?? string.Empty; }
        catch (Exception ex) { return "读取失败：" + ex.GetBaseException().Message; }
    }

    /// <summary>无头宿主交互实现：优先转发给当前聚焦的在线订阅会话；无在线客户端时快速 fail-closed。</summary>
    private sealed class HostExtensionInteraction(Func<SessionHub?> hubAccessor, HostLog log) : IExtensionInteraction
    {
        private static readonly TimeSpan DefaultDialogTimeout = TimeSpan.FromMinutes(5);

        public async Task<string?> SelectAsync(string title, IReadOnlyList<string> options, CancellationToken ct = default)
        {
            var target = hubAccessor()?.FindFocusedInteractiveSession();
            if (target is null) return null;
            var payload = JsonSerializer.SerializeToElement(new { title, options });
            var response = await target.RequestExtensionDialogAsync("select", payload, DefaultDialogTimeout, ct).ConfigureAwait(false);
            return response.Kind == PiExtensionUiResponseKind.Value ? response.Value : null;
        }

        public async Task<bool> ConfirmAsync(string title, string message, CancellationToken ct = default)
        {
            var target = hubAccessor()?.FindFocusedInteractiveSession();
            if (target is null) return false;
            return await target.RequestExtensionConfirmAsync(title, message, ct).ConfigureAwait(false);
        }

        public async Task<string?> InputAsync(string title, string? placeholder = null, string? initialValue = null,
            CancellationToken ct = default)
        {
            var target = hubAccessor()?.FindFocusedInteractiveSession();
            if (target is null) return null;
            var payload = JsonSerializer.SerializeToElement(new { title, placeholder, prefill = initialValue });
            var response = await target.RequestExtensionDialogAsync("input", payload, DefaultDialogTimeout, ct).ConfigureAwait(false);
            return response.Kind == PiExtensionUiResponseKind.Value ? response.Value : null;
        }

        public async Task<string?> EditAsync(string title, string? prefill = null, CancellationToken ct = default)
        {
            var target = hubAccessor()?.FindFocusedInteractiveSession();
            if (target is null) return null;
            var payload = JsonSerializer.SerializeToElement(new { title, prefill });
            var response = await target.RequestExtensionDialogAsync("editor", payload, DefaultDialogTimeout, ct).ConfigureAwait(false);
            return response.Kind == PiExtensionUiResponseKind.Value ? response.Value : null;
        }

        public void Notify(string message, NoticeLevel level = NoticeLevel.Info)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            var kind = level == NoticeLevel.Error ? "error" : "info";
            var text = level == NoticeLevel.Warning ? "[警告] " + message : message;
            if (hubAccessor()?.TryNotifyFocused(kind, text) != true)
                log.Write($"ext-notify ({level}): {message}");
        }

        public void SetStatus(string key, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text))
                log.Write($"ext-status [{key}]: {text}");
        }
    }
}

/// <summary>
/// 宿主内常驻定时任务调度器（H5）：无客户端在线时同样按到期时间原子认领（<see cref="IScheduleStore.TryClaim"/>）
/// 并直接把 <c>AutoRun</c> 任务投递进 <see cref="SessionHub"/>。
/// </summary>
internal sealed class HostScheduleRunner : IAsyncDisposable
{
    private readonly ExtensionRuntime _extensions;
    private readonly SessionHub _hub;
    private readonly HostLog _log;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private int _disposed;

    public HostScheduleRunner(ExtensionRuntime extensions, SessionHub hub, HostLog log, TimeSpan interval)
    {
        _extensions = extensions;
        _hub = hub;
        _log = log;
        _interval = interval < TimeSpan.FromMilliseconds(20) ? TimeSpan.FromMilliseconds(20) : interval;
        _loop = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(_interval);
        try
        {
            await TickOnceAsync(_cts.Token).ConfigureAwait(false);
            while (await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false))
                await TickOnceAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
    }

    internal async Task TickOnceAsync(CancellationToken ct)
    {
        var store = _extensions.Services.Get<IScheduleStore>();
        if (store is null) return;
        try
        {
            store.Reload();
            if (store.LoadError is not null) return;
            var now = DateTimeOffset.UtcNow;
            var due = store.Tasks
                .Where(t => t.State == "pending" && t.DueAt <= now)
                .OrderBy(t => t.DueAt)
                .ToArray();
            foreach (var candidate in due)
            {
                ct.ThrowIfCancellationRequested();
                if (candidate.AutoRun && candidate.Tasks is null && string.IsNullOrWhiteSpace(candidate.TargetTeamId) && string.IsNullOrWhiteSpace(candidate.SessionId)) continue;
                if (candidate.AutoRun && string.IsNullOrWhiteSpace(candidate.TargetTeamId) && candidate.SessionId is { } origin && _hub.FindLive(origin) is { Busy: true }) continue;

                // TryClaim 重新读取存储。只执行认领时仍有效的定义，不能沿用轮询时的旧 AutoRun 授权。
                var state = candidate.AutoRun ? "dispatching" : "ready";
                if (!store.TryClaim(candidate.Id, state)) continue;
                var task = store.Tasks.SingleOrDefault(t => t.Id == candidate.Id);
                if (task is null || task.State != state) continue;
                if (task.AutoRun != candidate.AutoRun || task.SessionId != candidate.SessionId || task.TargetTeamId != candidate.TargetTeamId || task.DueAt > now)
                {
                    store.Update(task.Id, t => t.State == state ? t with { State = "pending" } : t);
                    continue;
                }
                if (!task.AutoRun)
                {
                    if (!string.IsNullOrWhiteSpace(task.SessionId))
                        _hub.TryNotifySession(task.SessionId, "info", "计划任务已到期，等待确认：" + task.Prompt);
                    continue;
                }
                static ScheduledTaskItem CompleteOrReschedule(ScheduledTaskItem current, DateTimeOffset triggeredAt, string? teamId, string[]? createdIds)
                {
                    if (current.RepeatSeconds is > 0 and var interval)
                    {
                        if (current.RemainingRuns is null)
                        {
                            return current with
                            {
                                State = "pending",
                                DueAt = triggeredAt.AddSeconds(interval),
                                Error = null,
                                TeamId = teamId ?? current.TeamId,
                                CreatedMemberIds = createdIds ?? current.CreatedMemberIds,
                            };
                        }
                        if (current.RemainingRuns is > 1 and var left)
                        {
                            return current with
                            {
                                State = "pending",
                                DueAt = triggeredAt.AddSeconds(interval),
                                RemainingRuns = left - 1,
                                Error = null,
                                TeamId = teamId ?? current.TeamId,
                                CreatedMemberIds = createdIds ?? current.CreatedMemberIds,
                            };
                        }
                        return current with
                        {
                            State = "accepted",
                            RemainingRuns = 0,
                            Error = null,
                            TeamId = teamId ?? current.TeamId,
                            CreatedMemberIds = createdIds ?? current.CreatedMemberIds,
                        };
                    }
                    return current with
                    {
                        State = "accepted",
                        Error = null,
                        TeamId = teamId,
                        CreatedMemberIds = createdIds,
                    };
                }
                try
                {
                    if (!string.IsNullOrWhiteSpace(task.TargetTeamId))
                    {
                        var woken = await _hub.Teams.TriggerScheduledHeartbeatAsync(task.TargetTeamId, task.SessionId, task.Prompt, ct)
                            .ConfigureAwait(false);
                        if (!woken)
                        {
                            store.Update(task.Id, t => t.State == "dispatching"
                                ? t with
                                {
                                    State = "pending",
                                    DueAt = t.RepeatSeconds is > 0 and var interval ? now.AddSeconds(interval) : t.DueAt,
                                    Error = null,
                                }
                                : t);
                            continue;
                        }
                        store.Update(task.Id, t => t.State == "dispatching"
                            ? CompleteOrReschedule(t, now, task.TargetTeamId, null) : t);
                        _log.Write($"cron heartbeat task={task.Id} team={task.TargetTeamId} member={task.SessionId ?? "root"}");
                        continue;
                    }
                    if (string.IsNullOrWhiteSpace(task.SessionId))
                        throw new InvalidOperationException("定时调集需要已有的起源会话。");
                    if (task.Tasks is { } tasks)
                    {
                        // 空批次也走同一校验；团队调集失败时绝不回退成发给起源会话的用户消息。
                        var result = await _hub.Teams.SummonScheduledAsync(task.SessionId, task.Prompt, tasks, task.DoneWhen, ct)
                            .ConfigureAwait(false);
                        var teamId = result.Teams.Single().Id;
                        store.Update(task.Id, t => t.State == "dispatching" ? t with
                        {
                            State = "accepted", Error = null, TeamId = teamId, CreatedMemberIds = result.CreatedMemberIds
                        } : t);
                        _log.Write($"cron summoned task={task.Id} session={task.SessionId} team={teamId}");
                        continue;
                    }
                    var (session, pin) = await _hub.AcquireAsync(task.SessionId, ct).ConfigureAwait(false);
                    using (pin)
                    {
                        if (session.State.Busy)
                        {
                            store.Update(task.Id, t => t.State == "dispatching" ? t with { State = "pending" } : t);
                            continue;
                        }
                        await session.SendAsync("cron", new HostSendArgs(task.SessionId, task.Prompt, HostDelivery.Immediate))
                            .ConfigureAwait(false);
                        store.Update(task.Id, t => t.State == "dispatching"
                            ? CompleteOrReschedule(t, now, null, null) : t);
                        _log.Write($"cron dispatched task={task.Id} session={task.SessionId}");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    store.Update(task.Id, t => t.State == "dispatching" ? t with
                    {
                        State = "failed", Error = ex.GetBaseException().Message, TeamId = null, CreatedMemberIds = null
                    } : t);
                    _log.Write($"cron failed task={task.Id}: {ex.GetBaseException().Message}");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _log.Write("cron tick error: " + ex.GetBaseException().Message);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        try { await _loop.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        _cts.Dispose();
    }
}
