using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private bool HandleEnterKey(ConsoleKeyInfo key)
    {
        if (key.Key != ConsoleKey.Enter) return false;
        if (_providerSetup is not null && key.Modifiers == 0)
        {
            Submit();
            return true;
        }
        var ctrl = key.Modifiers.HasFlag(ConsoleModifiers.Control);
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var alt = key.Modifiers.HasFlag(ConsoleModifiers.Alt);
        var action = FuiEnterProfiles.Resolve(_settings, _busy || !string.IsNullOrWhiteSpace(_blockedWaitingFor), ctrl, shift, alt);
        switch (action)
        {
            case FuiEnterAction.Newline:
                _composer.InsertNewline();
                break;
            case FuiEnterAction.Send:
                Submit();
                break;
            case FuiEnterAction.Steer:
            case FuiEnterAction.Queue:
                SubmitBusyPrompt(action);
                break;
        }
        return true;
    }

    private void CancelPendingBusyPrompt()
    {
        try { _busyPromptCts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void SubmitBusyPrompt(FuiEnterAction action)
    {
        ExitComposerMarkdownPreview();
        if (action is not (FuiEnterAction.Steer or FuiEnterAction.Queue)) return;
        if (_job is { Id: "attach-paste" } && _busyPrompt is null)
        {
            _pendingSubmitAfterPaste = action;
            _status = action == FuiEnterAction.Steer ? "等待粘贴附件读取后插话" : "等待粘贴附件读取后排队";
            Dirty = true;
            return;
        }
        ObserveBusyPrompt();
        if (_busyPrompt is not null)
        {
            _status = action == FuiEnterAction.Steer ? "插话仍在确认" : "排队仍在确认";
            Dirty = true;
            return;
        }
        var rawDraft = _composer.Text;
        var rawExpanded = _composer.HasAtoms ? _composer.ExpandText() : rawDraft;
        // Command/shell/queue prefixes must come from user-typed raw draft text, never from an expanded paste atom.
        if (IsLocalCommand(rawDraft))
        {
            Submit();
            return;
        }
        if (ComposerInputExtractor.TryParseShellCommand(rawDraft, out var includeInContext, out _))
        {
            var shellCommand = rawDraft.StartsWith("!!", StringComparison.Ordinal)
                ? rawExpanded[2..].Trim()
                : rawExpanded[1..].Trim();
            if (shellCommand.Length > 0)
            {
                RunComposerShellCommand(rawExpanded, shellCommand, includeInContext);
                return;
            }
        }
        var effectiveAction = action;
        var text = rawExpanded;
        if (ComposerInputExtractor.TryParseQueueShorthand(rawDraft, out _))
        {
            var queueBody = rawExpanded[2..].Trim();
            if (queueBody.Length > 0)
            {
                effectiveAction = FuiEnterAction.Queue;
                text = queueBody;
            }
        }
        if (string.IsNullOrWhiteSpace(text) &&
            !_attachments.Any(file => file.MimeType is not null || file.Source == FileAttachmentSource.External))
        {
            _status = "草稿为空";
            Dirty = true;
            return;
        }
        if (_active is not IFuiBusyPromptSession input)
        {
            Error("当前会话未提供运行中插话/排队入口；草稿已保留。");
            return;
        }

        if (_settings.EmojiAutocomplete == "auto") text = EmojiShortcodes.ExpandCompletedShortcodes(text);
        var revision = _composer.Revision;
        var segments = ComposerInputExtractor.SplitQueuedMessages(text);
        var needsExtraction = _attachments.Count != 0 || ComposerInputExtractor.HasPotentialReference(text);
        var attached = _attachments.ToArray();
        var activeSession = _active;
        var progress = new BusyPromptProgress { RemainingSegments = [.. segments] };
        _busyPromptCts?.Dispose();
        var promptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var promptToken = promptCts.Token;
        _busyPromptCts = promptCts;
        _busyPromptProgress = progress;
        _busyPromptAction = effectiveAction;
        _busyPromptRevision = revision;
        _busyPromptFiles = attached;
        _busyPromptHistoryText = rawExpanded;
        _busyPromptDraft = _composer.HasAtoms ? _composer.ExportDraft() : null;
        _status = effectiveAction == FuiEnterAction.Steer ? "正在提交插话" : "正在排队";
        if (!needsExtraction && segments.Count == 1)
        {
            var single = segments[0];
            _busyPrompt = Invoke(() => effectiveAction == FuiEnterAction.Steer
                ? input.SteerAsync(single, promptToken)
                : input.QueueAsync(single, promptToken));
        }
        else
        {
            var files = Files();
            var project = activeSession.Project;
            _busyPrompt = Task.Run(async () =>
            {
                for (var i = 0; i < segments.Count; i++)
                {
                    promptToken.ThrowIfCancellationRequested();
                    var stepAction = i == 0 ? effectiveAction : FuiEnterAction.Queue;
                    var stepFiles = i == 0 ? attached : Array.Empty<FileAttachment>();
                    var extracted = await ComposerInputExtractor.ExtractAsync(
                        segments[i], stepFiles, files, project, promptToken);
                    promptToken.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(extracted.Text) &&
                        !extracted.Attachments.Any(f => f.MimeType is not null || f.Source == FileAttachmentSource.External))
                    {
                        progress.SentCount = i + 1;
                        progress.RemainingSegments = segments.Skip(i + 1).ToArray();
                        continue;
                    }
                    var prepared = extracted.Attachments.Length == 0
                        ? new FuiPrompt(extracted.Text, [])
                        : await files.PrepareAsync(extracted.Text, extracted.Attachments, promptToken);
                    promptToken.ThrowIfCancellationRequested();
                    if (prepared.Images.Count > 0)
                    {
                        if (activeSession is not IFuiBusyAttachmentSession mediaInput)
                            throw new InvalidOperationException("当前会话未提供带图插话/排队入口；草稿已保留。");
                        if (stepAction == FuiEnterAction.Steer)
                            await mediaInput.SteerWithImagesAsync(prepared.Text, prepared.Images, promptToken);
                        else
                            await mediaInput.QueueWithImagesAsync(prepared.Text, prepared.Images, promptToken);
                    }
                    else
                    {
                        if (stepAction == FuiEnterAction.Steer)
                            await input.SteerAsync(prepared.Text, promptToken);
                        else
                            await input.QueueAsync(prepared.Text, promptToken);
                    }
                    progress.SentCount = i + 1;
                    progress.RemainingSegments = segments.Skip(i + 1).ToArray();
                }
            }, promptToken);
        }
        Dirty = true;
        ObserveBusyPrompt();
    }

    private static bool IsLocalCommand(string text) =>
        text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal) &&
        !text.StartsWith("/skill:", StringComparison.Ordinal);

    private void ObserveBusyPrompt()
    {
        if (_busyPrompt is not { IsCompleted: true } submitted) return;
        _busyPrompt = null;
        var cts = _busyPromptCts;
        _busyPromptCts = null;
        var progress = _busyPromptProgress;
        _busyPromptProgress = null;
        var canceledByHost = cts?.IsCancellationRequested == true && !token.IsCancellationRequested;
        cts?.Dispose();
        var files = _busyPromptFiles;
        var historyText = _busyPromptHistoryText;
        var historyDraft = _busyPromptDraft;
        _busyPromptFiles = [];
        _busyPromptHistoryText = null;
        _busyPromptDraft = null;
        Dirty = true;
        try
        {
            submitted.GetAwaiter().GetResult();
            if (_composer.Revision == _busyPromptRevision)
            {
                var taken = _composer.Take();
                RecordInputHistory(historyText ?? taken, historyDraft);
            }
            foreach (var file in files) _attachments.Remove(file);
            RemoveSentDraftImagePreviews(files);
            _status = _busyPromptAction == FuiEnterAction.Steer ? "插话已提交" : "已排队";
        }
        catch (OperationCanceledException) when (canceledByHost)
        {
            var sentCount = progress?.SentCount ?? 0;
            if (sentCount > 0)
            {
                foreach (var file in files) _attachments.Remove(file);
                if (_composer.Revision == _busyPromptRevision)
                {
                    var remainingText = FormatRemainingQueueDraft(progress?.RemainingSegments ?? []);
                    _composer.Replace(remainingText, remainingText.Length);
                }
            }
            _status = sentCount > 0
                ? $"已提交前 {sentCount} 条，剩余已保留"
                : "运行状态变化，草稿已保留";
        }
        catch (Exception error)
        {
            var sentCount = progress?.SentCount ?? 0;
            if (sentCount > 0)
            {
                foreach (var file in files) _attachments.Remove(file);
                if (_composer.Revision == _busyPromptRevision)
                {
                    var remainingText = FormatRemainingQueueDraft(progress?.RemainingSegments ?? []);
                    _composer.Replace(remainingText, remainingText.Length);
                }
            }
            _status = _busyPromptAction == FuiEnterAction.Steer ? "插话失败" : "排队失败";
            var msg = error.GetBaseException().Message;
            Error(sentCount > 0 ? $"已提交前 {sentCount} 条，剩余已保留在草稿：{msg}" : msg);
        }
    }

    private static string FormatRemainingQueueDraft(string[] remaining)
    {
        if (remaining.Length <= 1) return remaining.Length == 1 ? remaining[0] : "";
        return string.Join("\n", remaining.Select((segment, index) => $"{index + 1}. {segment}"));
    }

    private void Submit()
    {
        ExitComposerMarkdownPreview();
        var rawDraft = _composer.Text;
        var draftSnapshot = _composer.HasAtoms ? _composer.ExportDraft() : null;
        var document = _composer.HasAtoms
            ? _composer.BuildPromptDocument(_settings.LargePasteLines)
            : PromptDocument.FromDraft(rawDraft, null, _settings.LargePasteLines);
        var text = document.ToVerbatimText();
        if (_providerSetup is not null)
        {
            SubmitProviderSetup(text);
            return;
        }
        if (_job is { Id: "attach-paste" } && !_busy && _send is null && _stop is null &&
            !rawDraft.StartsWith('/') && !ComposerInputExtractor.TryParseShellCommand(rawDraft, out _, out _))
        {
            _pendingSubmitAfterPaste = FuiEnterAction.Send;
            _status = "等待粘贴附件读取后发送";
            Dirty = true;
            return;
        }
        if (string.IsNullOrWhiteSpace(text) && !HasStandaloneAttachment(_attachments))
            return;
        // Only treat leading '/' or '!' as local command/shell syntax when typed directly in raw draft text,
        // never when produced by expanding a folded paste atom.
        if (rawDraft.StartsWith('/'))
        {
            if (rawDraft.StartsWith("//", StringComparison.Ordinal)) text = text[1..];
            else if (!rawDraft.StartsWith("/skill:", StringComparison.Ordinal))
            {
                var command = text.TrimEnd();
                if (command.Equals("/paste", StringComparison.OrdinalIgnoreCase))
                {
                    if (CanRun(FuiCommands.Get("paste")!))
                    {
                        TakeComposerText();
                        PasteClipboardImage();
                    }
                }
                else SubmitCommand(text);
                return;
            }
        }
        if (ComposerInputExtractor.TryParseShellCommand(rawDraft, out var includeInContext, out _))
        {
            var shellCommand = rawDraft.StartsWith("!!", StringComparison.Ordinal)
                ? text[2..].Trim()
                : text[1..].Trim();
            if (shellCommand.Length > 0)
            {
                RunComposerShellCommand(text, shellCommand, includeInContext);
                return;
            }
        }
        if (ComposerInputExtractor.TryParseQueueShorthand(rawDraft, out _))
        {
            var queueBody = text[2..].Trim();
            if (queueBody.Length > 0 && (_busy || !string.IsNullOrWhiteSpace(_blockedWaitingFor)))
            {
                SubmitBusyPrompt(FuiEnterAction.Queue);
                return;
            }
        }
        if (_busy || _send is not null || _stop is not null || _job is not null) return; // Keep the next draft editable.
        var modelText = document.ToModelText();
        if (rawDraft.StartsWith("//", StringComparison.Ordinal) && modelText.StartsWith("//", StringComparison.Ordinal))
            modelText = modelText[1..];
        if (_settings.EmojiAutocomplete == "auto") modelText = EmojiShortcodes.ExpandCompletedShortcodes(modelText);
        var inputParts = document.ToInputParts();
        var displayText = _composer.HasAtoms ? rawDraft : null;
        if (_attachments.Count != 0 || ComposerInputExtractor.HasPotentialReference(modelText))
        {
            SendWithContext(modelText, text, inputParts, displayText, draftSnapshot);
            return;
        }
        Send(new FuiPrompt(modelText, [], inputParts, displayText), historyText: text, draftSnapshot: draftSnapshot);
    }

    private void Send(FuiPrompt prompt, string? historyText = null, IReadOnlyList<string>? autoAttachedPaths = null,
        ComposerDraftState? draftSnapshot = null)
    {
        _scroll = 0;
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        MarkUserScrollChanged();
        ResetWheelGestures();
        _busy = true;
        _busySince ??= Stopwatch.GetTimestamp();
        _tokenSpeed.BeginTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
        var statusParts = new List<string>(3) { "发送中" };
        if (autoAttachedPaths is { Count: > 0 })
            statusParts.Add($"自动附加 {autoAttachedPaths.Count} 项");
        if (prompt.RefreshedPaths is { Count: > 0 })
            statusParts.Add($"已刷新 {prompt.RefreshedPaths.Count} 个变更附件");
        _status = string.Join(" · ", statusParts);
        var hasStructuredParts = prompt.Parts is { Count: > 0 } p &&
                                 (p.Count > 1 || p.Any(x => x.Kind != ChatInputPartKind.Text));
        var acknowledged = Invoke(() =>
        {
            if (_active is IFuiStructuredPromptSession structured && (prompt.Images.Count > 0 || hasStructuredParts))
                return structured.SendStructuredAsync(prompt.ToChatPayload(), token);
            return prompt.Images.Count == 0
                ? _active.SendAsync(prompt.Text, token)
                : _active is IChatAttachments images ? images.SendWithImagesAsync(prompt.Text, prompt.Images, token)
                : throw new InvalidOperationException("当前会话没有图片发送入口。");
        });
        _pendingSendDraft = draftSnapshot;
        _send = new(acknowledged, _composer.Revision, [.. _attachments], historyText);
        ObserveSend();
    }

    private void ObserveSend()
    {
        if (_send is not { Acknowledged.IsCompleted: true } sent) return;
        _send = null;
        var draftSnapshot = _pendingSendDraft;
        _pendingSendDraft = null;
        Dirty = true;
        try
        {
            sent.Acknowledged.GetAwaiter().GetResult();
            if (_drainingBackgroundTab)
            {
                var tab = _tabs[_activeTabIndex];
                if (tab.SavedDraftRevision == sent.DraftRevision)
                {
                    tab.Draft = null;
                    _lastFoldedPasteToken = null;
                    RecordInputHistory(sent.HistoryText ?? draftSnapshot?.Text, draftSnapshot);
                }
            }
            else if (_composer.Revision == sent.DraftRevision)
            {
                var taken = _composer.Take();
                _lastFoldedPasteToken = null;
                RecordInputHistory(sent.HistoryText ?? taken, draftSnapshot);
            }
            foreach (var file in sent.Files) _attachments.Remove(file);
            RemoveSentDraftImagePreviews(sent.Files);
        }
        catch (Exception error)
        {
            _busy = false;
            _status = "发送失败";
            Error(error.GetBaseException().Message);
            NotifyEvent(FuiNotificationEventKind.Error,
                $"{ProjectShortName()} · 发送失败 · {TerminalText.SingleLine(error.GetBaseException().Message)}");
        }
    }

    private void BackgroundWait()
    {
        if (!IsWaitingForCollaborator || _backgroundWait is not null || _stopping || _stop is not null) return;
        if (_active is not IFuiBackgroundWaitSession bg)
        {
            Error("当前会话不支持将协作等待送入后台。");
            return;
        }
        _status = "正在将协作等待转入后台…";
        _backgroundWait = Invoke(() => bg.BackgroundWaitAsync(token));
        Dirty = true;
    }

    private void ObserveBackgroundWait()
    {
        if (_backgroundWait is not { IsCompleted: true } finished) return;
        _backgroundWait = null;
        try
        {
            var summary = finished.GetAwaiter().GetResult();
            _status = string.IsNullOrWhiteSpace(summary) ? "协作等待已转入后台" : summary;
            if (!string.IsNullOrWhiteSpace(summary)) Info(summary);
        }
        catch (Exception e)
        {
            Error(e.GetBaseException().Message);
            _status = "转入后台失败";
        }
        Dirty = true;
    }

    private void Stop()
    {
        if ((!_busy && !_canStop && _approvals.Count == 0) || _stopping || _stop is not null) return;
        _stopping = true;
        _status = "正在停止";
        _stop = Invoke(() => _active.StopAsync(token));
    }

    private void ObserveStop()
    {
        if (_stop is not { IsCompleted: true } finished) return;
        _stop = null;
        try
        {
            finished.GetAwaiter().GetResult();
            if (!_busy && !_canStop) _stopping = false;
        }
        catch (Exception e)
        {
            AppendLine("error", e.GetBaseException().Message);
            Dirty = true;
            _stopping = false;
            _status = "停止失败";
        }
    }
}
