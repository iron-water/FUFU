using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Extensions.Sdk;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private static bool IsSoundSettingKey(string key) =>
        key is "sound-complete" or "sound-attention" or "sound-error" or "sound-background";

    private void OpenSoundPicker(FuiSettingDefinition definition, string? returnCategory)
    {
        var current = definition.Read(_settings);
        var customDir = string.IsNullOrWhiteSpace(_dataRoot)
            ? "<dataRoot>/sounds"
            : SoundLibrary.DefaultCustomSoundsDirectory(_dataRoot);
        var choices = FuiAudioPlayer.AllPresets(_dataRoot).Select(preset =>
        {
            var isCur = string.Equals(preset.Id, current, StringComparison.OrdinalIgnoreCase);
            var customTag = preset.IsCustom ? " [自定义]" : "";
            var unavailableTag = !preset.Playable ? " (需解码器)" : "";
            var label = isCur
                ? $"● {preset.Label} ({preset.Id}){customTag}{unavailableTag} · 当前"
                : $"○ {preset.Label} ({preset.Id}){customTag}{unavailableTag}";
            var detail = preset.IsCustom && !string.IsNullOrWhiteSpace(preset.SourcePath)
                ? $"{preset.Description} · 来源：{preset.SourcePath}"
                : $"{preset.Description} · 自定义音色目录：{customDir}";
            return new FuiChoice(preset.Id, label, detail, SearchText: $"{preset.Id} {preset.Label} {preset.Description} {(preset.IsCustom ? "custom 自定义" : "")}");
        }).ToArray();
        _settingsCategory = returnCategory;
        OpenPicker("sound-pick:" + definition.Key, $"{definition.Label}（点击或移动即可试听）", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 移动试听 · 点击/Space 试听 · Enter 保存并返回 · Esc 取消"),
            selectedValue: current);
    }

    private void ApplySoundPickerChoice(string settingKey, string presetId)
    {
        if (FuiSettingCatalog.Find(settingKey) is not { } definition) return;
        if (!string.IsNullOrWhiteSpace(_dataRoot)) FuiAudioPlayer.ConfigureDataRoot(_dataRoot);
        var next = FuiSettingCatalog.Set(_settings, definition, presetId);
        ApplySettings(next, null);
        PreviewSound(presetId);
        _status = $"{definition.Label}：{FuiAudioPlayer.LabelFor(presetId, _dataRoot)}";
        OpenSettings(categoryId: "notifications", selectedValue: settingKey);
    }

    private void MaybePreviewSelectedSound()
    {
        if (_picker is not null && _pickerAction is { Length: > 0 } act &&
            act.StartsWith("sound-pick:", StringComparison.Ordinal) &&
            _picker.Current is { } current)
        {
            PreviewSound(current.Value);
        }
    }

    private void PreviewSound(string? timbreId)
    {
        if (string.IsNullOrWhiteSpace(timbreId) || string.Equals(timbreId, FuiAudioPlayer.OffId, StringComparison.OrdinalIgnoreCase))
            return;
        try { _soundPlayer?.Invoke(timbreId, false); }
        catch (Exception) { }
    }

    private string ProjectShortName()
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(_active.Project));
        return string.IsNullOrWhiteSpace(name) ? _active.Project : name;
    }

    private void PlayNotificationSound(FuiNotificationEventKind kind, bool synchronous = false, string? fingerprint = null)
    {
        var timbre = FuiAudioPlayer.SoundIdFor(_settings, kind, _dataRoot);
        if (timbre == FuiAudioPlayer.OffId) return;
        if (FuiTerminalDetector.NotificationsDisabled(FuiTerminalDetector.EnvironmentDictionary())) return;
        var now = Environment.TickCount64;
        if (_lastSoundTickByKind.TryGetValue(kind, out var last) && now - last < 1200)
            return;
        if (!string.IsNullOrWhiteSpace(_dataRoot))
        {
            var resolvedFp = string.IsNullOrWhiteSpace(fingerprint)
                ? $"fui:{kind}:{_active.Id}"
                : fingerprint;
            if (!SoundPlaybackGate.TryAcquireSlot(
                    _dataRoot,
                    channelKey: $"fui:{kind}",
                    channelCooldownMs: 1200,
                    fingerprint: resolvedFp,
                    fingerprintDedupeMs: 1500))
            {
                return;
            }
        }
        _lastSoundTickByKind[kind] = now;
        try { _soundPlayer?.Invoke(timbre, synchronous); }
        catch (Exception) { }
    }

    private void NotifyEvent(FuiNotificationEventKind kind, string body, string? fingerprint = null)
    {
        var resolvedFp = string.IsNullOrWhiteSpace(fingerprint)
            ? $"evt:{kind}:{_active.Id}:{body}"
            : fingerprint;
        PlayNotificationSound(kind, fingerprint: resolvedFp);
        try { _notification?.Invoke(_settings, "FUI", body); }
        catch (Exception)
        {
            // Notification delivery never changes the turn outcome or interrupts the UI loop.
        }
    }

    private void NotifyTurn(TuiEvent.TurnFinished turn)
    {
        if (turn.Outcome is not (FuiTurnOutcome.Completed or FuiTurnOutcome.Failed)) return;
        var project = ProjectShortName();
        var body = turn.Outcome == FuiTurnOutcome.Completed
            ? $"{project} · 回合已完成"
            : $"{project} · 回合失败" +
              (string.IsNullOrWhiteSpace(turn.Summary) ? "" : " · " + TerminalText.SingleLine(turn.Summary));
        if (turn.Outcome == FuiTurnOutcome.Completed && CurrentTurnPlayedModelSound())
        {
            // 模型在本轮已通过 sound 扩展主动挑选并播放了音色，跳过默认完成音避免重响，但仍保留桌面通知。
            try { _notification?.Invoke(_settings, "FUI", body); }
            catch (Exception) { }
            return;
        }
        var kind = turn.Outcome == FuiTurnOutcome.Completed
            ? FuiNotificationEventKind.Complete
            : FuiNotificationEventKind.Error;
        NotifyEvent(kind, body, fingerprint: $"turn:{_active.Id}:{turn.Outcome}");
    }

    private bool CurrentTurnPlayedModelSound()
    {
        for (var i = _lines.Count - 1; i >= 0; i--)
        {
            var line = _lines[i];
            if (line.Kind == "user") break;
            if (line.Kind != "tool" || line.Tool is not { } tool) continue;
            if (!IsSoundToolName(tool.Name)) continue;
            if (tool.Status != ToolCallStatus.Completed || tool.IsErrorOutput) continue;
            if (DidSoundToolActuallyPlay(tool)) return true;
        }
        return false;
    }

    private static bool IsSoundToolName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        return string.Equals(trimmed, "sound", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "tool.sound", StringComparison.OrdinalIgnoreCase);
    }

    private static bool DidSoundToolActuallyPlay(ToolCallSnapshot tool)
    {
        if (!string.IsNullOrWhiteSpace(tool.Output))
        {
            try
            {
                using var doc = JsonDocument.Parse(tool.Output);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("played", out var played))
                        return played.ValueKind == JsonValueKind.True;
                    if (doc.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String)
                        return string.Equals(status.GetString(), "played", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (JsonException) { }
        }
        if (!string.IsNullOrWhiteSpace(tool.ArgumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(tool.ArgumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    var action = doc.RootElement.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String
                        ? act.GetString()?.Trim().ToLowerInvariant()
                        : null;
                    if (action is "list" or "catalog" or "ls") return false;
                    if (action is "play" or "ring" or "chime") return true;
                    return doc.RootElement.TryGetProperty("timbre", out var t) && t.ValueKind == JsonValueKind.String &&
                           !string.IsNullOrWhiteSpace(t.GetString());
                }
            }
            catch (JsonException) { }
        }
        return false;
    }

    private FuiToolBadgeContext CurrentToolBadgeContext()
    {
        var ver = _versionSnapshot ?? FuiVersionChecker.GetQuickSnapshot(RunningFuiBuild);
        var plan = CurrentPlan;
        var provider = _active as IFuiStatusProvider;
        return new FuiToolBadgeContext(
            ContextTokens: CurrentContextTokens(),
            ContextWindow: CurrentContextWindow(),
            CompactionThreshold: CurrentCompactionThreshold(),
            CurrentVersion: ver.CurrentVersion,
            LatestVersionSummary: ver.Summary,
            PendingLocalVersion: ver.PendingLocalVersion,
            LatestRemoteVersion: ver.LatestRemoteVersion,
            UpdateAvailable: ver.UpdateAvailable,
            PlanCompleted: plan.Completed,
            PlanTotal: plan.Items.Count,
            JobsActive: _backgroundCommands.Count,
            Changes: string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal) ? _sidebarChangesReport : null,
            Busy: _busy,
            ClientElevated: FuFuCode.Core.Hosting.HostElevation.IsCurrentProcessElevated(),
            HostElevated: provider?.HostIsElevated);
    }

    private IReadOnlyList<FuiStatusToolBadge> CurrentToolBadges()
    {
        if (_settings.StatusTools.Contains("changes", StringComparer.Ordinal) &&
            (_sidebarChangesReport is null || !string.Equals(_sidebarChangesProject, _active.Project, StringComparison.Ordinal)))
        {
            RefreshSidebarChanges(force: false);
        }
        if (_settings.StatusTools.Contains("info", StringComparer.Ordinal) && _versionSnapshot is null && _active is IFuiDoctorSession)
            RefreshLatestVersion(force: false);
        return FuiToolStatusCatalog.RenderPinnedBadges(_settings, CurrentToolBadgeContext());
    }

    private bool HandleToolsHubDetailClick(string payload)
    {
        var sep = payload.LastIndexOf(':');
        if (sep <= 0 || sep + 1 >= payload.Length) return false;
        var toolId = payload[..sep];
        var mode = payload[(sep + 1)..];
        var target = mode == "show" ? true : mode == "hide" ? false : (bool?)null;
        return ToggleToolsHubBadge(toolId, target);
    }

    private bool ToggleToolsHubBadge(string toolId, bool? pinned = null)
    {
        if (FuiToolStatusCatalog.Find(toolId) is not { } def) return false;
        var next = FuiToolStatusCatalog.TogglePinned(_settings, def.Id, pinned);
        var isPinned = next.StatusTools.Contains(def.Id, StringComparer.Ordinal);
        if (next != _settings)
        {
            ApplySettings(next, $"右下角工具 · {def.Title}：{(isPinned ? "显示" : "隐藏")}", preserveScroll: true);
        }
        else
        {
            _status = $"右下角工具 · {def.Title}：{(isPinned ? "已显示" : "已隐藏")}";
        }
        RefreshToolsHubIfOpen();
        Dirty = true;
        return true;
    }

    private IReadOnlyList<string> StatusSegments()
    {
        var provider = _active as IFuiStatusProvider;
        var project = Path.GetFileName(Path.TrimEndingDirectorySeparator(_active.Project));
        if (project.Length == 0) project = _active.Project;
        var snapshot = new FuiStatusLine.Snapshot(project, _active.Model ?? "未配置",
            provider?.RuntimeLabel ?? "FUMO", provider?.QueuedCount ?? 0,
            provider?.UsageSummary,
            provider?.ThinkingLevel, provider?.ExecutionMode, provider?.ContextWindow);
        var value = FuiStatusLine.Segments(_settings, snapshot);
        if (_extensionStatuses.Count == 0)
            return value.Length == 0 ? [] : [value];
        var extText = string.Join(" · ",
            _extensionStatuses.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase).Select(pair => pair.Value));
        return value.Length == 0 ? [extText] : [value + " · " + extText];
    }

    private bool IsKeyBoundToAnyAction(ConsoleKeyInfo key) =>
        FuiKeyBindingCatalog.All.Any(action => FuiKeyBindingCatalog.Matches(_settings, key, action.Id));

    private string CommandKeyHint =>
        FuiKeyBindingCatalog.TryResolve(_settings.Keybindings, FuiKeyBindingCatalog.Commands, out var chord, out _)
            ? chord.FormatDisplay() : "Ctrl+P";
}
