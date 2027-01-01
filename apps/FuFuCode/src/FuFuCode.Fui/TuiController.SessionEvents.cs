using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void DrainActiveSessionEvents()
    {
        // Bound each batch so an always-ready token producer cannot starve keys or resize.
        for (var n = 0; n < 2048 && _active.Events.TryRead(out var ev); n++)
        {
            Dirty = true;
            switch (ev)
            {
                case TuiEvent.Message m:
                    var priorCount = _lines.Count;
                    Message(m);
                    if (_drainingBackgroundTab && (_lines.Count > priorCount || m.Append))
                        _unseenLines++;
                    break;
                case TuiEvent.Status s:
                    if (!_drainingBackgroundTab) CheckHostElevationMismatch();
                    if (s.Busy)
                    {
                        _busySince ??= Stopwatch.GetTimestamp();
                        _tokenSpeed.BeginTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
                    }
                    else
                    {
                        if (_busy)
                        {
                            if (_busySince is { } started)
                                _lastTurnDuration = Stopwatch.GetElapsedTime(started);
                            _tokenSpeed.CompleteTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
                            if (!_drainingBackgroundTab) MarkSidebarContextDirty();
                        }
                        _busySince = null;
                    }
                    (_status, _busy, _canStop, _blockedWaitingFor) = (s.Text, s.Busy, s.Busy || s.CanStop, s.BlockedWaitingFor);
                    if (!s.Busy)
                    {
                        _stopping = false;
                        _liveThinkingLine = null;
                        _liveWorkingLabel = null;
                    }
                    else
                    {
                        if (s.Text.Contains("压缩", StringComparison.Ordinal)) _liveWorkingLabel = "压缩上下文";
                        else if (s.Text.Contains("重试", StringComparison.Ordinal)) _liveWorkingLabel = "重试请求";
                        if (!_drainingBackgroundTab && _job?.Id == "send-files") _job.Lifetime.Cancel();
                    }
                    break;
                case TuiEvent.QueueUpdated q:
                    _queuedEntries.Clear();
                    _queuedEntries.AddRange(q.Entries);
                    break;
                case TuiEvent.BackgroundCommandsUpdated bg:
                    _backgroundCommands.Clear();
                    _backgroundCommands.AddRange(bg.Commands);
                    if (!_drainingBackgroundTab && _pickerAction == "jobs")
                        _picker?.ReplaceChoices(FuiJobsWorkbench.Choices(_backgroundCommands));
                    if (!string.IsNullOrWhiteSpace(bg.Notice))
                    {
                        AppendLine("info", bg.Notice);
                        NotifyEvent(FuiNotificationEventKind.Background,
                            $"{ProjectShortName()} · {TerminalText.SingleLine(bg.Notice)}");
                    }
                    break;
                case TuiEvent.Approval a when !_approvals.Exists(x => x.Id == a.Id):
                    if (!_drainingBackgroundTab) PreemptWorkbench();
                    if (_approvals.Count == 0) _approvalFocusChanged = true;
                    _approvals.Add(a);
                    AppendLine("approval", a.Text, "approval:" + a.Id); // Full arguments stay available via scrollback.
                    if (!ShouldPreserveTranscriptViewport)
                    {
                        _scroll = 0;
                        MarkUserScrollChanged();
                    }
                    if (_drainingBackgroundTab) _unseenLines++;
                    NotifyEvent(FuiNotificationEventKind.Attention,
                        $"{ProjectShortName()} · 需要人工审批确认");
                    break;
                case TuiEvent.ApprovalClosed a:
                    if (_approvals.FirstOrDefault()?.Id == a.Id) _approvalFocusChanged = true;
                    _approvals.RemoveAll(x => x.Id == a.Id);
                    if (_answeredApproval == a.Id) _answeredApproval = null;
                    if (!_drainingBackgroundTab) TryPumpPendingExtensionDialog();
                    break;
                case TuiEvent.DialogRequest d:
                    if (_drainingBackgroundTab) _pendingExtensionDialogs.Enqueue(d);
                    else EnqueueExtensionDialog(d);
                    NotifyEvent(FuiNotificationEventKind.Attention,
                        $"{ProjectShortName()} · {(d.Method == "ask_user" ? "模型提问等待回答" : d.Title)}");
                    break;
                case TuiEvent.DialogClosed dc:
                    DismissExtensionDialog(dc.Id);
                    break;
                case TuiEvent.TurnFinished turn:
                    FlushPendingDeltas();
                    _tokenSpeed.CompleteTurn(NowSeconds(), CurrentAuthoritativeOutputTokens());
                    if (!_drainingBackgroundTab) MarkSidebarContextDirty();
                    NotifyTurn(turn);
                    MaybeStartAutoTitle(turn);
                    break;
                case TuiEvent.TitleChanged:
                    break;
                case TuiEvent.SessionStateChanged stateChanged:
                    if (!_drainingBackgroundTab)
                    {
                        MarkSidebarContextDirty(clearRound: stateChanged.ContextTokens is null);
                        RefreshToolsHubIfOpen();
                    }
                    break;
                case TuiEvent.DirectoriesChanged:
                    SyncFilesAdditionalDirectories();
                    Dirty = true;
                    break;
                case TuiEvent.ProjectChanged:
                    ResetFilesForProjectChange();
                    if (!_drainingBackgroundTab) MarkSidebarContextDirty();
                    Dirty = true;
                    break;
                case TuiEvent.HistorySynced synced:
                    ApplySyncedHistory(synced);
                    if (!_drainingBackgroundTab) CheckHostElevationMismatch();
                    break;
            }
        }
        FlushPendingDeltas();
    }

    private void FlushPendingDeltas()
    {
        if (_deltas.Count == 0) return;
        foreach (var (i, delta) in _deltas) _lines[i] = _lines[i] with { Text = _lines[i].Text + delta };
        if (!_drainingBackgroundTab)
        {
            _transcriptGeneration++;
            if (ShouldPreserveTranscriptViewport && _unseenLines == 0)
                _unseenLines = 1;
        }
        _deltas.Clear();
    }

    private void ApplySyncedHistory(TuiEvent.HistorySynced synced)
    {
        if (!_drainingBackgroundTab && ShouldPreserveTranscriptViewport) RequestScrollAnchor();
        _lines.Clear();
        _lineSources.Clear();
        _indices.Clear();
        _deltas.Clear();
        _lines.AddRange(synced.Lines);
        _lineSources.AddRange(synced.Sources);
        if (!_drainingBackgroundTab)
        {
            _transcriptGeneration++;
            ResetFilesForProjectChange();
            MarkSidebarContextDirty();
        }
        _status = "已同步跨端更新";
        Dirty = true;
    }

    private void Message(TuiEvent.Message m)
    {
        if (!_indices.TryGetValue(m.Id, out var i))
        {
            _indices.Add(m.Id, _lines.Count);
            AppendLine(m.Kind, m.Text, m.Id, tool: m.Tool, images: m.Images);
            if (_busy && m.Append && m.Kind is "assistant" or "thinking" or "tool" && !string.IsNullOrEmpty(m.Text))
                _tokenSpeed.RecordDelta(m.Text, NowSeconds());
            if (m.Kind == "error" && _busy)
                PlayNotificationSound(FuiNotificationEventKind.Error);
        }
        else if (m.Append)
        {
            if (!_deltas.TryGetValue(i, out var buffer)) _deltas.Add(i, buffer = new());
            buffer.Append(m.Text);
            if (_busy && m.Kind is "assistant" or "thinking" or "tool" && !string.IsNullOrEmpty(m.Text))
                _tokenSpeed.RecordDelta(m.Text, NowSeconds());
            if (m.Tool is not null) _lines[i] = _lines[i] with { Tool = m.Tool };
        }
        else
        {
            _deltas.Remove(i);
            if (_busy && m.Kind == "assistant" && !string.IsNullOrEmpty(m.Text))
                _tokenSpeed.RecordFinalFallback(m.Text, NowSeconds());
            _lines[i] = _lines[i] with
            {
                Kind = m.Kind,
                Text = m.Text,
                Tool = m.Tool,
                Images = m.Images ?? _lines[i].Images
            }; // A final snapshot supersedes all preceding deltas.
            if (!_drainingBackgroundTab)
            {
                _transcriptGeneration++;
                if (ShouldPreserveTranscriptViewport && _unseenLines == 0 && m.Kind is not "info")
                    _unseenLines = 1;
            }
        }

        // Update live 1-line thinking preview and OMP Working activity label.
        if (_busy)
        {
            if (m.Kind == "thinking")
            {
                var line = ExtractLatestNonEmptyLine(m.Text);
                if (line is not null) _liveThinkingLine = line;
                _liveWorkingLabel = "思考中";
            }
            else if (m.Kind == "tool")
            {
                if (m.Tool is { } tool)
                {
                    if (tool.Status is ToolCallStatus.Pending or ToolCallStatus.Running)
                    {
                        var card = ToolCallProjection.Project(tool);
                        var rawLabel = string.IsNullOrWhiteSpace(card.Target)
                            ? $"{card.Verb} {tool.Name}"
                            : $"{card.Verb} {TerminalLayout.ShortenPathsInText(card.Target, _active.Project)}";
                        _liveWorkingLabel = TerminalText.Clip(TerminalText.SingleLine(rawLabel), 38);
                    }
                    else
                    {
                        _liveWorkingLabel = "整理工具结果";
                    }
                }
            }
            else if (m.Kind == "assistant" && !string.IsNullOrWhiteSpace(m.Text))
            {
                _liveThinkingLine = null;
                _liveWorkingLabel = "生成回复";
            }
        }
    }

    private static string? ExtractLatestNonEmptyLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var span = text.AsSpan().TrimEnd();
        var nl = span.LastIndexOf('\n');
        var tail = (nl >= 0 ? span[(nl + 1)..] : span).Trim();
        if (tail.Length > 0) return tail.ToString();
        var lines = text.Split('\n');
        for (var idx = lines.Length - 1; idx >= 0; idx--)
        {
            var trimmed = lines[idx].Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return null;
    }
}
