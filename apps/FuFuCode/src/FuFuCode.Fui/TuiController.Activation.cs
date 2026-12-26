using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void ActivateStatusAction(string? action, FuiTranscriptSelection? priorSelection = null)
    {
        if (action == "copy-selection")
        {
            if (priorSelection is { } sel && !TranscriptSelectionHelper.IsEmpty(sel))
                CopyTranscriptSelection(sel);
            return;
        }
        if (action == "clear-selection")
        {
            _status = "已取消选区";
            return;
        }
        if (action == "jump-latest")
        {
            JumpToLatest();
            return;
        }
        if (action == "status-pill")
        {
            if (_busy || _canStop) Stop();
            else TriggerUiAction("stats");
            return;
        }
        if (_dialog is { IsExtensionDialog: true }) return;
        if (_job is not null)
        {
            if (_job.Cancellable && string.Equals(_job.Id, action, StringComparison.Ordinal))
                _job.Lifetime.Cancel();
            return;
        }
        if (action is "model" or "mode" or "tools-hub" or "settings")
        {
            var sameToolbarViewOpen = IsToolbarViewOpen(action);
            if (_picker is not null) ClosePicker();
            if (_dialog is { IsExtensionDialog: false }) CloseDialog(invokeCancel: true);
            if (_keyCaptureAction is not null) _keyCaptureAction = null;
            if (_inlineEdit is { Kind: "setting" }) CancelInlineEdit(reopenSettings: false);
            if (sameToolbarViewOpen)
            {
                Dirty = true;
                return;
            }
        }
        if (action == "tools-hub")
        {
            OpenToolsHub();
            return;
        }
        if (action == "settings")
        {
            OpenSettings();
            return;
        }
        if (action is not ("model" or "thinking" or "mode" or "info" or "plan" or "jobs" or "usage" or "context" or "changes" or "queue" or "doctor"))
            return;
        TriggerUiAction(action);
    }

    private bool IsToolbarViewOpen(string action) => action switch
    {
        "model" => _picker is not null && _pickerAction is "model" or "model-effort",
        "mode" => _picker is not null && _pickerAction == "mode",
        "tools-hub" => _picker is not null && _pickerAction == "tools-hub",
        "settings" =>
            (_picker is not null && _pickerAction is "settings" or "theme" or "border-color" or
                "status-segments" or "math-syntax" or "math-size" or "keys" or "title-model") ||
            (_dialog is { IsExtensionDialog: false } dlg &&
                dlg.Id is "dialog:border-color" or "studio:layout" or "confirm:config-reset") ||
            _keyCaptureAction is not null ||
            _inlineEdit is { Kind: "setting" },
        _ => false
    };

    private void ActivateHeaderAction(string? action)
    {
        switch (action)
        {
            case "panel-left":
                HandleAltL();
                return;
            case "panel-right":
                HandleAltR();
                return;
            case "commands":
                if (_dialog is null && _job is null) { _labmem = null; Commands(); }
                return;
            case "rename":
                if (_dialog is null && _job is null) { _labmem = null; HandleBareRename(fromMouse: true); }
                return;
            case "host-elevation":
                if (_dialog is null && _job is null) OpenHostElevationDialog();
                return;
            case "team":
                if (_dialog is null && _job is null) ToggleLabmem();
                return;
            case "resume" or "session-id" or "model":
                var cmdName = action == "session-id" ? "resume" : action;
                if (_dialog is null && _job is null && FuiCommands.Get(cmdName) is { } cmd && CanRun(cmd)) { _labmem = null; Run(cmd, ""); }
                return;
        }
    }

    private void ActivateComposerHintAction(string? action)
    {
        switch (action)
        {
            case "inline-submit":
                SubmitInlineEdit();
                return;
            case "inline-cancel":
                CancelInlineEdit();
                return;
            case "picker-accept":
                if (_picker is not null) AcceptPickerCurrent();
                return;
            case "picker-close":
                if (_picker is not null) ClosePicker();
                return;
            case "stop":
                Stop();
                return;
            case "toggle-enter":
                if (_job is null) ToggleSetting("enter-scheme");
                return;
            case "submit":
                Submit();
                return;
            case "busy-steer":
                SubmitBusyPrompt(FuiEnterAction.Steer);
                return;
            case "busy-queue":
                SubmitBusyPrompt(FuiEnterAction.Queue);
                return;
            case "cycle-mode":
                CyclePermissionMode();
                return;
            case "attach":
                if (_job is null && FuiCommands.Get("attach") is { } attachCmd && CanRun(attachCmd)) Run(attachCmd, "");
                return;
            case "settings":
                if (_job is null) OpenSettings();
                return;
            case "toggle-markdown-preview":
                if (_composerMarkdownPreview) ToggleComposerMarkdownPreview();
                return;
        }
    }

    private void ActivateDockAction(string? action)
    {
        switch (action)
        {
            case "plan-dock-toggle":
                var nextMode = string.Equals(_planDockMode, "expanded", StringComparison.OrdinalIgnoreCase)
                    ? "compact"
                    : "expanded";
                SetSetting("plan-dock", nextMode, announce: false);
                _status = nextMode == "expanded" ? "计划栏：已展开全部步骤" : "计划栏：已切换为紧凑模式";
                return;
            case "plan":
                if (_job is null && FuiCommands.Get("plan") is { } planCmd && CanRun(planCmd)) Run(planCmd, "");
                return;
            case "shell-cancel":
                if (_job is { Id: "shell", Cancellable: true } shellJob) shellJob.Lifetime.Cancel();
                return;
            case "bg":
                TriggerUiAction("bg");
                return;
            case "dequeue":
                if (_job is null && _busyPrompt is null) TryDequeueLastBusyPrompt();
                return;
            case "thoughts":
                if (_job is null) ToggleSetting("show-thinking");
                return;
            case "working":
                if (_job is not null) return;
                var target = CurrentPlan.HasItems ? "plan" : _backgroundCommands.Count > 0 ? "jobs" : "stats";
                TriggerUiAction(target);
                return;
        }
    }

    private void ActivateWelcomeAction(string? action)
    {
        if (_dialog is not null || _job is not null) return;
        switch (action)
        {
            case "commands": Commands(); return;
            case "attach":
                TriggerUiAction("attach");
                return;
            case "help": OpenHelpModal(); return;
        }
    }

    private void ActivateSidebarBodyAction(string action)
    {
        if (ActivateInboxSidebarAction(action)) return;
        if (HandleSessionsSidebarAction(action)) return;
        if (HandleDynamicSurfaceSidebarAction(action)) return;
        if (action.StartsWith(ExtensionPanelActionPrefix, StringComparison.Ordinal))
        {
            var payload = action[ExtensionPanelActionPrefix.Length..];
            var parts = payload.Split('|', 3);
            if (parts.Length == 3)
                RunExtensionSidebarAction(parts[0], parts[1], parts[2]);
            return;
        }
        if (action == "refresh")
        {
            var focusedPanel = _rightPanelFocused && _rightPanelOpen ? _rightPanelId : _sidePanelId;
            RefreshActiveSidePanel(focusedPanel);
            return;
        }
        if (action == "rename") { _sidePanelFocused = false; _rightPanelFocused = false; HandleBareRename(fromMouse: true); return; }
        if (action == "stop") { Stop(); return; }
        if (action == "changes-refresh") { RefreshSidebarChanges(force: true); _status = "正在刷新 Git 变更…"; return; }
        if (action == "context-refresh") { RefreshSidebarContext(force: true); _status = "正在刷新上下文采样…"; return; }
        if (action == "update-check") { RefreshLatestVersion(force: true); _status = "正在检查最新版本…"; return; }
        if (_job is not null) return;
        if (action.StartsWith("diff:", StringComparison.Ordinal))
        {
            var path = action[5..];
            if (FuiCommands.Get("diff") is { } diffCmd && CanRun(diffCmd, path))
            {
                _sidePanelFocused = false;
                _rightPanelFocused = false;
                Run(diffCmd, path);
            }
            return;
        }
        _sidePanelFocused = false;
        _rightPanelFocused = false;
        TriggerUiAction(action);
    }

    private void SelectPicker(int index)
    {
        if (_picker is not { } picker) return;
        var view = picker.View;
        if (index < 0 || index >= view.Items.Count ||
            FuiChoiceGroups.IsGroup(view.Items[index])) return;
        var current = view.Selected;
        if (current == index) return;
        var key = index > current ? ConsoleKey.DownArrow : ConsoleKey.UpArrow;
        for (var guard = 0; guard <= view.Items.Count; guard++)
        {
            picker.Edit(new('\0', key, false, false, false), 1);
            var next = picker.View.Selected;
            if (next == index) return;
            if (next == current) return;
            current = next;
        }
    }
}
