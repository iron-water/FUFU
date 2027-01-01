using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    public void Key(ConsoleKeyInfo key, int viewportRows, int maxScroll, int pickerRows = 5)
    {
        // MouseInput is the only producer of this key. The pending event carries
        // a layout hit; a bare F24 is ignored rather than becoming a shortcut.
        if (MouseInput.IsRoutedKey(key.Key))
        {
            if (MouseInput.TryTake(out var mouse, out var hit))
                Mouse(mouse, viewportRows, maxScroll, pickerRows, hit);
            return;
        }
        Dirty = true;
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        if (key.Key != 0) _pendingCompletionRefresh = 0;
        if (ctrl && key.Key == ConsoleKey.D) { RequestExit(); return; }
        if (_dialog?.Id == ExitDialogId && HandleDialogKey(key)) return;
        if (FullscreenRichViewport is not null || (DockedRichViewport is not null && _richViewportFocused))
        {
            if (TryHandleTabShortcutKey(key)) return;
            RichViewportKey(key);
            return;
        }
        if (VisibleLabmem is not null)
        {
            if (TryHandleTabShortcutKey(key)) return;
            if (_inlineEdit is not null && HandleInlineEditKey(key, viewportRows)) return;
            if (_picker is null)
            {
                if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleLeftPanel))
                {
                    HandleAltL();
                    return;
                }
                if (FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleRightPanel))
                {
                    HandleAltR();
                    return;
                }
                if (ctrl && !alt && !shift && key.Key == ConsoleKey.L)
                {
                    HandleCtrlL();
                    return;
                }
                if (!ctrl && alt && !shift && key.Key == ConsoleKey.L && !IsKeyBoundToAnyAction(key))
                {
                    HandleAltL();
                    return;
                }
                if (!ctrl && alt && !shift && key.Key == ConsoleKey.R && !IsKeyBoundToAnyAction(key))
                {
                    HandleAltR();
                    return;
                }
                if (HandleSidePanelKey(key, viewportRows)) return;
                LabmemKey(key);
                return;
            }
        }
        if (TryHandleTabShortcutKey(key)) return;
        if (_approvals.Count == 0 && _dialog is null && _picker is null && _inlineEdit is null &&
            _providerSetup is null && _keyCaptureAction is null && !ctrl && !alt && !shift &&
            key.Key == ConsoleKey.F6)
        {
            ToggleLabmem();
            return;
        }
        var previewScrolling = _composerMarkdownPreview && _picker is null && _completion is null &&
            !_sidePanelFocused && !_rightPanelFocused && (_lastFrame?.Mouse?.ComposerPreviewMaxScroll ?? 0) > 0;
        var dialogEditingText = _dialog?.FocusedField?.Kind == FuiDialogControlKind.TextInput;
        if ((_approvals.Count != 0 || (_picker is null && _completion is null && !shift && !_sidePanelFocused && !previewScrolling)) &&
            key.Key is (ConsoleKey.PageUp or ConsoleKey.PageDown))
        {
            var step = Math.Max(1, viewportRows - 1);
            _scroll = key.Key == ConsoleKey.PageUp ? (int)Math.Min((long)_scroll + step, maxScroll) : Math.Max(0, _scroll - step);
            if (_scroll == 0) _unseenLines = 0;
            _transcriptSelection = null;
            _selectingTranscript = false;
            MarkUserScrollChanged();
            return;
        }
        if (_approvals.Count == 0 && _picker is null && _completion is null && !_sidePanelFocused && !previewScrolling &&
            _scroll > 0 && key.Key == ConsoleKey.End &&
            ((ctrl && !alt && !shift) || (!ctrl && !alt && !shift && !dialogEditingText && _composer.Text.Length == 0)))
        {
            JumpToLatest();
            return;
        }
        if (_approvals.FirstOrDefault() is { } approval)
        {
            if (ctrl && key.Key == ConsoleKey.C) { Stop(); return; }
            // A buffered key must not approve a newly arrived or newly revealed request before it was painted.
            // F4 grants an outside command start directory for the session; it exists only on such requests.
            if (key.Modifiers == 0 && key.Key is (ConsoleKey.F2 or ConsoleKey.F3 or ConsoleKey.F4 or ConsoleKey.Escape) &&
                (key.Key != ConsoleKey.F4 || approval.AllowSession) &&
                !_approvalFocusChanged && !_stopping && (key.Key is not (ConsoleKey.F2 or ConsoleKey.F4) || _canApprove) &&
                _paintedApproval == approval.Id && _answeredApproval != approval.Id && _reply is null)
            {
                _answeredApproval = approval.Id;
                _reply = key.Key == ConsoleKey.F4
                    ? Invoke(() => _active.RespondForSessionAsync(approval.Id, token))
                    : Invoke(() => _active.RespondAsync(approval.Id, key.Key == ConsoleKey.F2, token));
            }
            return;
        }
        // The terminal still shows the old approval until the next frame. Its Enter/Esc cannot operate the draft.
        if (_approvalFocusChanged) return;
        if (key.Key == ConsoleKey.Escape && _picker is null && _providerSetup is not null)
        {
            CancelProviderSetup();
            return;
        }
        if (_keyCaptureAction is not null)
        {
            CaptureKey(key);
            return;
        }
        if (_picker is null && _dialog is not null)
        {
            if (!ctrl && !alt && key.Key == ConsoleKey.Escape && _transcriptSelection is not null)
            {
                _transcriptSelection = null;
                _selectingTranscript = false;
                return;
            }
            if ((FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.CopySelection) ||
                 (ctrl && !alt && !shift && key.Key == ConsoleKey.C)) &&
                _transcriptSelection is { } dlgSel && !TranscriptSelectionHelper.IsEmpty(dlgSel))
            {
                CopyTranscriptSelection(dlgSel);
                _transcriptSelection = null;
                _selectingTranscript = false;
                return;
            }
        }
        if (HandleDialogKey(key)) return;
        if (HandleInlineEditKey(key, viewportRows)) return;
        if (HandleHelpModalKey(key, pickerRows)) return;
        if (_picker is null && _providerSetup is null &&
            FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleMarkdownPreview))
        {
            ToggleComposerMarkdownPreview();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleLeftPanel))
        {
            HandleAltL();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleRightPanel))
        {
            HandleAltR();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.ToggleTimelinePreview))
        {
            ToggleActivePanelTimelinePreview();
            return;
        }
        if (_picker is null && FuiKeyBindingCatalog.Matches(_settings, key, FuiKeyBindingCatalog.CopySelection))
        {
            if (_composer.HasSelection) { CopyComposerSelection(); return; }
            if (_transcriptSelection is { } selCopy && !TranscriptSelectionHelper.IsEmpty(selCopy))
            {
                CopyTranscriptSelection(selCopy);
                _transcriptSelection = null;
                _selectingTranscript = false;
                return;
            }
            _status = "当前没有选中的文字";
            Dirty = true;
            return;
        }
        if (ctrl && !alt && !shift && key.Key == ConsoleKey.L && _picker is null)
        {
            HandleCtrlL();
            return;
        }
        if (!ctrl && alt && !shift && key.Key == ConsoleKey.L && _picker is null && !IsKeyBoundToAnyAction(key))
        {
            HandleAltL();
            return;
        }
        if (!ctrl && alt && !shift && key.Key == ConsoleKey.R && _picker is null && !IsKeyBoundToAnyAction(key))
        {
            HandleAltR();
            return;
        }
        if (HandleSidePanelKey(key, viewportRows)) return;
        if (!ctrl && !alt && _picker is null && _providerSetup is null && _composer.Text.Length == 0 &&
            key.KeyChar is '?' or '？')
        {
            OpenHelpModal();
            return;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.Escape && _picker is null && _transcriptSelection is not null)
        {
            _transcriptSelection = null;
            _selectingTranscript = false;
            return;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.Escape && _picker is null && _composer.HasSelection)
        {
            _composer.ClearSelection();
            return;
        }
        if (CompletionKey(key)) return;
        if (ctrl && key.Key == ConsoleKey.Spacebar)
        {
            OpenWordCompletion(announceIfEmpty: true);
            return;
        }
        if (key.Key == ConsoleKey.Escape && _composer.VimEnabled && _picker is null)
        {
            CloseCompletion();
            _composer.HandleVimKey(key, Math.Max(1, viewportRows - 1));
            return;
        }
        if (ctrl && key.Key == ConsoleKey.C && _picker is null && _composer.HasSelection)
        {
            CopyComposerSelection();
            return;
        }
        if (ctrl && key.Key == ConsoleKey.C && _picker is null &&
            _transcriptSelection is { } activeTranscriptSel && !TranscriptSelectionHelper.IsEmpty(activeTranscriptSel))
        {
            CopyTranscriptSelection(activeTranscriptSel);
            _transcriptSelection = null;
            _selectingTranscript = false;
            return;
        }
        if (((ctrl && key.Key == ConsoleKey.V) || (shift && key.Key == ConsoleKey.Insert)) && _picker is null)
        {
            HandleSmartClipboardPaste();
            return;
        }
        if (ctrl && key.Key == ConsoleKey.X && _composer.HasSelection && _picker is null)
        {
            CutComposerSelection();
            return;
        }
        if (!ctrl && !alt && _picker is null && _composer is { VimEnabled: true, VimMode: VimEditorMode.Normal } &&
            HandleVimNormal(key, viewportRows))
        {
            CloseCompletion();
            return;
        }
        if (key is { Key: ConsoleKey.Enter, Modifiers: 0 } && _pickerAction == "commands" &&
            _picker?.Current is { Value: "paste" } command &&
            CanRun(FuiCommands.Get(command.Value)!))
        {
            ClosePicker();
            PasteClipboardImage();
            return;
        }
        if (WorkbenchKey(key, pickerRows)) return;
        if (_composerMarkdownPreview && _picker is null)
        {
            if (HandleComposerMarkdownPreviewKey(key, ctrl, shift, alt)) return;
        }
        if (ctrl && !alt && !shift && key.Key == ConsoleKey.B && _picker is null && _dialog is null && IsWaitingForCollaborator)
        {
            BackgroundWait();
            return;
        }
        if (ctrl && key.Key == ConsoleKey.C)
        {
            if (_busy || _canStop) Stop();
            else if (_composer.Text.Length != 0)
            {
                _pendingPastes.Clear();
                _pendingSubmitAfterPaste = null;
                ExitComposerMarkdownPreview();
                _composer.Clear();
                SyncComposerAtomsWithAttachments();
            }
            else RequestExit();
            return;
        }
        if (key.Key == ConsoleKey.Escape) { Stop(); return; }
        if (key.Key == ConsoleKey.F1) { OpenHelpModal(); return; }
        if (HandleEnterKey(key)) return;
        var revision = _composer.Revision;
        var cursor = _composer.Cursor;
        _composer.Edit(key, Math.Max(1, viewportRows - 1), ComposerWrapWidth);
        if (_composer.Revision == revision && _composer.Cursor == cursor) return;
        SyncComposerAtomsWithAttachments();
        _pendingCompletionRefresh = 0;
        if (key.Key != 0 || _completion is not null || _composer.Text.StartsWith('/'))
            RefreshCompletionAfterEdit();
        else ScheduleCompletionRefresh();
    }

    private bool HandleComposerMarkdownPreviewKey(ConsoleKeyInfo key, bool ctrl, bool shift, bool alt)
    {
        if (key.Key == ConsoleKey.Escape && !ctrl && !alt)
        {
            ToggleComposerMarkdownPreview();
            return true;
        }
        if (key.Key == ConsoleKey.F1 || (ctrl && key.Key == ConsoleKey.C))
            return false;
        var maxPreviewScroll = Math.Max(0, _lastFrame?.Mouse?.ComposerPreviewMaxScroll ?? 0);
        if (!ctrl && !alt && key.Key == ConsoleKey.UpArrow)
        {
            _composerPreviewScroll = Math.Max(0, _composerPreviewScroll - 1);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.DownArrow)
        {
            _composerPreviewScroll = Math.Min(maxPreviewScroll, _composerPreviewScroll + 1);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.PageUp)
        {
            _composerPreviewScroll = Math.Max(0, _composerPreviewScroll - 5);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.PageDown)
        {
            _composerPreviewScroll = Math.Min(maxPreviewScroll, _composerPreviewScroll + 5);
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.Home)
        {
            _composerPreviewScroll = 0;
            return true;
        }
        if (!ctrl && !alt && key.Key == ConsoleKey.End)
        {
            _composerPreviewScroll = maxPreviewScroll;
            return true;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            var action = FuiEnterProfiles.Resolve(_settings, _busy || !string.IsNullOrWhiteSpace(_blockedWaitingFor), ctrl, shift, alt);
            if (action is FuiEnterAction.Send or FuiEnterAction.Steer or FuiEnterAction.Queue)
            {
                ExitComposerMarkdownPreview();
                return false;
            }
            _status = $"Markdown 预览中 · 按 {MarkdownPreviewKeyHint} 返回编辑，或按发送键提交";
            return true;
        }
        _status = $"Markdown 预览中 · 按 {MarkdownPreviewKeyHint} 返回编辑";
        return true;
    }

    private bool HandleVimNormal(ConsoleKeyInfo key, int viewportRows)
    {
        if (key.KeyChar is 'x' or 'p' or 'u' or 'i' or 'a' or 'o' or 'd' or 'y')
            PrepareComposerMutation();
        return _composer.HandleVimKey(key, Math.Max(1, viewportRows - 1));
    }

    internal static ConsoleKey ResolveCommandKey(ConsoleKeyInfo keyInfo) =>
        keyInfo.Key != 0
            ? keyInfo.Key
            : keyInfo.KeyChar switch
            {
                >= 'a' and <= 'z' => ConsoleKey.A + (keyInfo.KeyChar - 'a'),
                >= 'A' and <= 'Z' => ConsoleKey.A + (keyInfo.KeyChar - 'A'),
                >= '0' and <= '9' => ConsoleKey.D0 + (keyInfo.KeyChar - '0'),
                _ => (ConsoleKey)0
            };
}
