using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class HubSession
{
    /// <summary>
    /// 读取本会话在宿主内存中的只读富快照；不触发模型调用、不触盘、不置位 <c>_activityObserved</c>。
    /// </summary>
    internal HostLiveSessionOverview ReadOverview(IReadOnlyList<HostSessionTeamRef> teams)
    {
        lock (_gate)
        {
            var clients = _subscribers
                .Select(s => s.Client)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (_externalSubscribers > 0 && !clients.Contains("browser", StringComparer.OrdinalIgnoreCase))
                clients.Add("browser");
            clients.Sort(StringComparer.OrdinalIgnoreCase);

            var busy = _pins > 0 || _state.Busy || _state.BackgroundCommands.Count > 0 ||
                       _approvals.Count > 0 || _dialogs.Count > 0;
            return new HostLiveSessionOverview(
                Info.Id,
                Epoch,
                Info.ProjectId,
                Info.ProjectPath,
                Info.Name,
                _state.Title ?? Info.Name,
                Info.Backend,
                Info.ParentSessionId,
                _state.Activity,
                _closed ? null : _teamPhase,
                _state.LastOutcome,
                busy,
                _previousRunInterrupted,
                clients,
                _subscribers.Count,
                _externalSubscribers,
                _state.Model,
                _state.ThinkingLevel,
                _state.ExecutionMode,
                _state.PlanSnippet,
                _state.BlockedWaitingFor,
                _state.Queue.Count,
                _state.BackgroundCommands,
                _approvals.Count,
                _dialogs.Count,
                _state.ContextTokens,
                _state.ContextWindow,
                _state.CompactionThreshold,
                _state.Usage,
                teams);
        }
    }
}
