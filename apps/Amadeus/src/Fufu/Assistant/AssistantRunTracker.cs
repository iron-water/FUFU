using FuFuCode.App.Abstractions;

namespace FuFuCode.Fufu.Assistant;

/// <summary>
/// Projects the native session's actual turn events into local run receipts. It neither starts
/// a session nor replays work. Register only ordinary SendAsync calls, in their submission order.
/// </summary>
public sealed class AssistantRunTracker
{
    private readonly object _gate = new();
    private readonly AssistantRunStore _store;
    private readonly string _sessionId;
    private readonly List<string> _queued = [];
    private readonly HashSet<string> _seenUserMessages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _approvalIds = new(StringComparer.Ordinal);
    private string? _active;
    private string? _latestAnswer;
    private string? _lastError;
    private bool _cancelRequested;

    public AssistantRunTracker(AssistantRunStore store, string sessionId)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        _sessionId = sessionId;
    }

    /// <summary>Call before SendAsync; serialize registration and SendAsync across callers.</summary>
    public string RegisterSubmission(string text, string source = "local")
    {
        lock (_gate)
        {
            var run = _store.Add(_sessionId, source, text);
            _queued.Add(run.Id);
            return run.Id;
        }
    }

    /// <summary>Call if the session rejected the submission before accepting it.</summary>
    public void RejectSubmission(string runId, string reason)
    {
        lock (_gate)
        {
            if (!_queued.Remove(runId)) return;
            _store.Update(runId, run => run with { State = AssistantRunState.Failed, Result = Clip(reason) });
        }
    }

    public void OnSessionEvent(SessionEvent value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            switch (value)
            {
                case SessionEvent.MessageFinished finished when finished.FinalMessage.Role == MessageRole.User:
                    StartUserMessage(finished);
                    break;
                case SessionEvent.MessageFinished finished when finished.FinalMessage.Role == MessageRole.Assistant && _active is not null:
                    var answer = Text(finished.FinalMessage);
                    if (!string.IsNullOrWhiteSpace(answer)) _latestAnswer = Clip(answer);
                    break;
                case SessionEvent.SessionError error when _active is not null:
                    _lastError = Clip(error.Message);
                    break;
                case SessionEvent.ActivityChanged { Activity: SessionActivity.Cancelling } when _active is not null:
                    _cancelRequested = true;
                    break;
                case SessionEvent.QueueCleared cleared:
                    // The first registered item can already be running before its User
                    // event is replayed. Work backwards so duplicate queued texts do not
                    // accidentally cancel that active-but-not-yet-observed first item.
                    for (var i = cleared.ClearedTexts.Count - 1; i >= 0; i--) CancelQueued(cleared.ClearedTexts[i]);
                    break;
                case SessionEvent.TurnSettled settled when _active is not null:
                    Finish(settled);
                    break;
            }
        }
    }

    public void OnApprovalOpened(string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        lock (_gate)
        {
            if (_active is null || !_approvalIds.Add(requestId)) return;
            _store.Update(_active, run => run with { State = AssistantRunState.AwaitingApproval });
        }
    }

    public void OnApprovalClosed(string requestId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        lock (_gate)
        {
            if (_active is null || !_approvalIds.Remove(requestId) || _approvalIds.Count != 0) return;
            _store.Update(_active, run => run with { State = AssistantRunState.Running });
        }
    }

    private void StartUserMessage(SessionEvent.MessageFinished message)
    {
        if (!_seenUserMessages.Add(message.MessageId)) return;
        var text = Text(message.FinalMessage);
        // Session events have no submission id. Only match the FIFO head; never silently
        // associate an unrelated or out-of-order message with another request.
        if (_active is not null || _queued.Count == 0) return;
        var candidate = _store.Runs.FirstOrDefault(r => r.Id == _queued[0]);
        if (candidate is null || !string.Equals(candidate.Request, text, StringComparison.Ordinal)) return;
        _active = candidate.Id;
        _queued.RemoveAt(0);
        _cancelRequested = false;
        _lastError = _latestAnswer = null;
        _approvalIds.Clear();
        _store.Update(_active, run => run with { State = AssistantRunState.Running });
    }

    private void CancelQueued(string text)
    {
        var snapshot = _store.Runs;
        var run = _queued.AsEnumerable().Reverse().Select(id => snapshot.FirstOrDefault(r => r.Id == id))
            .FirstOrDefault(r => r is not null && string.Equals(r.Request, text, StringComparison.Ordinal));
        if (run is null) return;
        _queued.Remove(run.Id);
        _store.Update(run.Id, current => current with { State = AssistantRunState.Cancelled, Result = "排队请求已取消，尚未执行。" });
    }

    private void Finish(SessionEvent.TurnSettled settled)
    {
        var state = settled.Outcome switch
        {
            SessionOutcome.Completed => AssistantRunState.Completed,
            SessionOutcome.Failed => AssistantRunState.Failed,
            SessionOutcome.Interrupted when _cancelRequested => AssistantRunState.Cancelled,
            _ => AssistantRunState.Unknown,
        };
        var detail = state == AssistantRunState.Completed ? _latestAnswer ?? settled.Summary : _lastError ?? settled.Summary;
        _store.Update(_active!, run => run with { State = state, Result = Clip(detail) });
        _active = null;
        _approvalIds.Clear();
        _lastError = _latestAnswer = null;
        _cancelRequested = false;
    }

    private static string Text(ChatMessage message) => string.Concat(message.Blocks.OfType<TextBlock>().Select(b => b.Text));
    private static string? Clip(string? value) => value is { Length: > 4000 } ? value[..4000] + "…" : value;
}
