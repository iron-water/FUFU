using Fumo;
using Fumo.Acp;
using Fumo.Kernel;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private sealed class ExternalMemberSlot(string teamId, string memberId, IExternalAgentAdapter adapter) : IAsyncDisposable
    {
        public string TeamId { get; } = teamId;
        public string MemberId { get; } = memberId;
        public IExternalAgentAdapter Adapter { get; } = adapter;
        public SemaphoreSlim TurnGate { get; } = new(1, 1);
        public CancellationTokenSource? ActiveTurnCts;
        public IDisposable? McpLease;
        public ExternalMcpServerSpec? McpSpec;
        public long TurnSequence;
        public KernelEventLog Observations { get; } = new();
        public string? ActiveSessionId;
        public int Disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref Disposed, 1) != 0) return;
            try { ActiveTurnCts?.Cancel(); } catch { }
            try { McpLease?.Dispose(); } catch { }
            McpLease = null;
            McpSpec = null;
            try { await Adapter.DisposeAsync().ConfigureAwait(false); } catch { }
            TurnGate.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, Func<IExternalAgentAdapter>> _externalAdapterFactories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ExternalMemberSlot> _externalSlots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _externalAskWaiters = new(StringComparer.Ordinal);
    private volatile Func<(string Executable, IReadOnlyList<string>? PrefixArgs)?>? _cliLocator;

    /// <summary>注册外部代理后端适配器工厂（由宿主或测试注入；核心层不认识具体插件名）。</summary>
    internal void RegisterExternalAdapterFactory(string backendId, Func<IExternalAgentAdapter> factory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backendId);
        ArgumentNullException.ThrowIfNull(factory);
        if (string.Equals(backendId, "fumo", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("不能用外部适配器覆盖原生 fumo 内核。");
        _externalAdapterFactories[backendId.Trim()] = factory;
    }

    /// <summary>配置用于成员作用域 MCP 注入的 `fufucode` CLI 启动器定位函数。</summary>
    internal void ConfigureExternalCliLocator(Func<(string Executable, IReadOnlyList<string>? PrefixArgs)?> locator) =>
        _cliLocator = locator;

    internal static bool IsExternalMember(TeamMember member) =>
        !string.IsNullOrWhiteSpace(member.Backend) &&
        !string.Equals(member.Backend, "fumo", StringComparison.OrdinalIgnoreCase);

    internal bool HasExternalAskWaiter(string? callId) =>
        !string.IsNullOrWhiteSpace(callId) && _externalAskWaiters.ContainsKey(callId);

    /// <summary>外部成员强制使用物理工作目录；严禁把尚未物化的逻辑占位根交给外部 CLI。</summary>
    internal static string ValidateExternalWorkspace(string? workingDirectory, bool isLogical)
    {
        if (isLogical)
            throw new NotSupportedException("外部代理必须先借用执行槽位。");
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory))
            throw new InvalidOperationException("外部代理成员缺少有效的物理工作目录。");
        if (!Directory.Exists(workingDirectory))
            throw new DirectoryNotFoundException($"外部代理成员的物理工作目录不存在：{workingDirectory}");
        return Path.GetFullPath(workingDirectory);
    }

    /// <summary>按成员工作区与审批档映射为保守的 CLI 模式与沙箱开关（绝不默认传跳过权限标志）。</summary>
    internal static (string Mode, bool Sandbox) MapExternalExecutionMode(TeamMember member)
    {
        if (member.Workspace is "none" or "ro")
            return ("plan", true);
        var approval = member.Identity?.Permissions.Approval ?? ApprovalLevel.Human;
        return approval == ApprovalLevel.Full
            ? ("auto", true)
            : ("accept-edits", true);
    }

    private ExternalMemberSlot GetOrCreateExternalSlot(TeamSnapshot team, TeamMember member)
    {
        if (_externalSlots.TryGetValue(member.Id, out var existing)) return existing;
        if (!IsExternalMember(member))
            throw new InvalidOperationException("目标成员不是外部代理成员。");
        Func<IExternalAgentAdapter>? factory = null;
        if (_externalAdapterFactories.TryGetValue(member.Backend!, out var direct))
        {
            factory = direct;
        }
        else if (_services.Extensions.Services.All<IExternalAgentAdapterFactory>()
                     .LastOrDefault(f => string.Equals(f.BackendId, member.Backend, StringComparison.OrdinalIgnoreCase)) is { } extFactory)
        {
            factory = extFactory.Create;
        }
        if (factory is null)
            throw new NotSupportedException($"未注册外部代理后端：'{member.Backend}'。");
        var slot = new ExternalMemberSlot(team.Id, member.Id, factory());
        if (!_externalSlots.TryAdd(member.Id, slot))
        {
            _ = slot.DisposeAsync().AsTask();
            return _externalSlots[member.Id];
        }
        return slot;
    }

    /// <summary>在外部成员下一回合提示词头部注入未读事实板与下属结果摘要（对齐原生 PrepareTurn 语义）。</summary>
    private string BuildExternalPromptWithDigest(string teamId, string memberId, string prompt, out string? workingDir, out Func<WorkspaceBranch.Lease>? factory)
    {
        string? digest = null;
        string? projectPath;
        TeamMember member;
        lock (_gate)
        {
            var team = Get(teamId);
            member = Member(team, memberId);
            projectPath = member.Project;
            var notes = new List<string>();
            var boardChanged = member.BoardCursor < team.Board.Length;
            if (boardChanged)
            {
                var hidden = team.Board.SelectMany(e => e.Supersedes ?? []).ToHashSet(StringComparer.Ordinal);
                var count = team.Board.Skip(member.BoardCursor).Count(e => e.Author != member.Id && !hidden.Contains(e.Id) && Subscribed(team, member, e));
                if (count > 0)
                    notes.Add($"共享事实板有 {count} 条新内容，可调用 board(action=\"list\") 按需查看。");
                member = member with { BoardCursor = team.Board.Length };
                team = Replace(team, member);
            }
            var unread = team.Members.Where(m => m.OperatorId == member.Id && !m.IsScribe && !Unsettled(m) &&
                m.ResultRevision > m.ResultSeenRevision).ToArray();
            var resultChanged = false;
            if (unread.Length > 0)
            {
                var lines = unread.Select(m => $"- {m.Name} ({m.Id}) · {m.State}：{SummarizeResult(m.Result, m.OutputWarning)}");
                notes.Add($"有 {unread.Length} 位下属成员已有未读结果（可按需调用 team(action=\"read_result\") 查看全文）：\n{string.Join('\n', lines)}");
                (team, resultChanged) = MarkResultsSeen(team, member.Id, unread.Select(m => m.Id).ToHashSet(StringComparer.Ordinal));
            }
            if (boardChanged || resultChanged)
                Save(team, boardChanged ? "board-cursor" : "result-cursor");
            if (notes.Count > 0)
                digest = "[宿主通知]\n" + string.Join("\n", notes);
        }

        if (ReceiveWorkspaceChanges(memberId, _externalSlots.GetValueOrDefault(memberId)?.Observations) is { } changes)
            digest = digest == null ? "[宿主通知]\n" + changes : digest + "\n" + changes;
        var binding = WorkspaceBinding(member);
        factory = binding.LogicalLease;
        workingDir = binding.Directory ?? projectPath;
        return digest is null ? prompt : $"{digest}\n\n{prompt}";
    }

    /// <summary>执行外部代理成员的一个完整回合，诚实记录 ExternalSessionId、Token/Unknown 与分类错误。</summary>
    internal async Task<ExternalAgentTurnResult> RunExternalMemberTurnAsync(
        string teamId,
        string memberId,
        string prompt,
        string origin = "operator",
        Action<ExternalAgentEvent>? onEvent = null,
        Func<ExternalAgentPermissionRequest, CancellationToken, Task<ExternalAgentPermissionDecision>>? onPermission = null,
        CancellationToken cancellationToken = default)
    {
        TeamSnapshot snapshot;
        TeamMember member;
        lock (_gate)
        {
            snapshot = Get(teamId);
            member = Member(snapshot, memberId);
            if (IsTerminated(member))
                throw new InvalidOperationException("成员已结束，不能运行外部回合。");
            if (IsBudgetExceeded(snapshot, out var budgetReason))
            {
                var noted = WithBudgetNotice(snapshot, budgetReason);
                if (!ReferenceEquals(noted, snapshot)) Save(noted, "budget");
                throw new InvalidOperationException(budgetReason);
            }
        }

        var slot = GetOrCreateExternalSlot(snapshot, member);
        await slot.TurnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        using var turnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        slot.ActiveTurnCts = turnCts;
        ExternalAgentTurnResult result;
        string? observedGeneration = null;
        string? capturedGeneration = null;
        WorkspaceExecution? active = null;
        try
        {
            var effectivePrompt = BuildExternalPromptWithDigest(teamId, memberId, prompt, out var rawDir, out var factory);
            using var logical = factory?.Invoke();
            await using var borrowed = logical == null ? null : await logical.BorrowAsync(turnCts.Token).ConfigureAwait(false);
            active = borrowed;
            var workingDir = ValidateExternalWorkspace(borrowed?.Root ?? rawDir, false);
            ExternalAgentTurnResult Redact(ExternalAgentTurnResult response) => borrowed == null ? response : response with
            {
                Text = borrowed.Redact(response.Text), Error = response.Error == null ? null : borrowed.Redact(response.Error)
            };
            void Deliver(ExternalAgentEvent update) => onEvent?.Invoke(borrowed == null ? update : update switch
            {
                ExternalAgentEvent.TextDelta e => e with { Text = borrowed.Redact(e.Text) },
                ExternalAgentEvent.ThinkingDelta e => e with { Text = borrowed.Redact(e.Text) },
                ExternalAgentEvent.Diagnostic e => e with { Message = borrowed.Redact(e.Message) },
                ExternalAgentEvent.ToolCallUpdated e => e with { Title = borrowed.Redact(e.Title), Output = e.Output == null ? null : borrowed.Redact(e.Output) },
                ExternalAgentEvent.Completed e => new ExternalAgentEvent.Completed(Redact(e.Result)),
                _ => update
            });

            ExternalMcpServerSpec[] mcpServers = [];
            if (slot.Adapter.Capabilities.SupportsMcpInjection && _cliLocator?.Invoke() is { } cli)
            {
                if (slot.McpSpec is null)
                {
                    var issued = IssueMemberMcpBridge(teamId, memberId, cli.Executable, cli.PrefixArgs);
                    slot.McpSpec = issued.Spec;
                    slot.McpLease = issued.Lease;
                }
                mcpServers = [slot.McpSpec];
            }

            var (mode, sandbox) = MapExternalExecutionMode(member);
            lock (_gate)
            {
                var current = Get(teamId);
                var currentMember = Member(current, memberId);
                Save(Replace(current, ClearStaleFailureOnResume(currentMember) with
                {
                    State = "running",
                    ActiveTurnOrigin = origin,
                    ApprovalGranularity = slot.Adapter.Capabilities.ApprovalGranularity.ToString(),
                }), "external-turn-started");
            }

            var extraDirs = ResolveExternalAdditionalDirs(snapshot, member);
            var request = new ExternalAgentTurnRequest(
                Prompt: effectivePrompt,
                WorkingDirectory: workingDir,
                ExternalSessionId: member.ExternalSessionId ?? slot.ActiveSessionId,
                Model: member.Model,
                Effort: member.Effort,
                Mode: mode,
                AdditionalDirs: extraDirs,
                McpServers: mcpServers,
                Sandbox: sandbox,
                SystemPromptAppend: BuildExternalSystemPrompt(member) + (borrowed == null ? "" : " 工作区内仅使用相对路径。"))
            { SlotEnvironment = borrowed?.Ports };

            observedGeneration = borrowed?.Before ?? ExternalGeneration(member) ?? "";
            result = Redact(await slot.Adapter.RunTurnAsync(request, Deliver, onPermission, turnCts.Token).ConfigureAwait(false));
            capturedGeneration = borrowed?.Capture();
            if (!string.IsNullOrWhiteSpace(result.ExternalSessionId))
                slot.ActiveSessionId = result.ExternalSessionId;
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            result = new ExternalAgentTurnResult(
                ExternalAgentTurnStatus.HostShutdown,
                slot.ActiveSessionId ?? member.ExternalSessionId,
                "",
                ExternalAgentErrorClassifier.BuildUserMessage(ExternalAgentTurnStatus.HostShutdown, null));
        }
        catch (OperationCanceledException)
        {
            result = new ExternalAgentTurnResult(
                ExternalAgentTurnStatus.Cancelled,
                slot.ActiveSessionId ?? member.ExternalSessionId,
                "",
                "外部回合已取消。");
        }
        catch (Exception ex)
        {
            var status = ExternalAgentErrorClassifier.ClassifyFailure(ex.Message);
            result = new ExternalAgentTurnResult(
                status,
                slot.ActiveSessionId ?? member.ExternalSessionId,
                "",
                ExternalAgentErrorClassifier.BuildUserMessage(status, active?.Redact(ex.Message) ?? ex.Message));
        }
        finally
        {
            slot.ActiveTurnCts = null;
            slot.TurnGate.Release();
        }

        await SettleExternalMemberTurnAsync(teamId, memberId, slot, result, observedGeneration, capturedGeneration).ConfigureAwait(false);
        return result;
    }

    private IReadOnlyList<string>? ResolveExternalAdditionalDirs(TeamSnapshot snapshot, TeamMember member)
    {
        if (member.Workspace == "none") return null;
        var metadata = _services.Manager.Metadata;
        var dirs = metadata.ListSessionDirectories(member.Id);
        if (dirs.Count == 0 && !string.IsNullOrWhiteSpace(member.OperatorId))
            dirs = metadata.ListSessionDirectories(member.OperatorId);
        if (dirs.Count == 0 && snapshot.Members.Length > 0)
            dirs = metadata.ListSessionDirectories(snapshot.Members[0].Id);
        if (dirs.Count == 0) return null;
        return dirs.Select(d => d.Path).Where(Directory.Exists).Distinct(PlatformFs.PathComparer).ToArray();
    }

    private static string BuildExternalSystemPrompt(TeamMember member) =>
        $"你是 FuFuCode Labmem 团队中的受托成员「{member.Name}」（工作区：{member.Workspace}）。" +
        "如需查阅或更新团队状态、收发消息或读写共享事实板，请使用注入的 fufucode-labmem MCP 工具（team / msg / board）。" +
        "除非收到明确指令，不要擅自派生大量嵌套子代理或修改无关目录。";

    // External adapters do not require a native chat session. Their per-member event log uses
    // the same hashed team directory as TeamStore and never persists prompts or CLI output.
    internal static string ExternalObservationPath(string root, string teamId, string memberId)
    {
        static string KeyFor(string id) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)));
        return Path.Combine(root, "teams", KeyFor(teamId), "observations", KeyFor(memberId) + ".jsonl");
    }

    private string? ExternalGeneration(TeamMember member)
    {
        if (member.ForkKey is null) return null;
        try
        {
            using var view = OpenFork(member, _shutdown.Token).Resume(member.ForkKey);
            return view.Current;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _services.Log.Write($"External observation generation unavailable ({ex.GetType().Name})");
            return null;
        }
    }

    private void RecordExternalObservation(ExternalMemberSlot slot, ExternalAgentTurnResult turn,
        string generation, string? stateAfter)
    {
        try
        {
            var call = new PureToolCall(Key(), "external_cli", "{}");
            var result = new PureToolResult(call.Id, turn.Status == ExternalAgentTurnStatus.Completed, "")
            {
                Observed = [Observation.WholeTree(generation)], StateAfter = stateAfter,
                Cancelled = turn.Status is ExternalAgentTurnStatus.Cancelled or ExternalAgentTurnStatus.HostShutdown
            };
            var path = ExternalObservationPath(_services.Manager.Layout.Root, slot.TeamId, slot.MemberId);
            lock (slot.Observations)
            {
                slot.Observations.Bind(path);
                slot.Observations.Append(new("result", Call: call, Result: result, ExternalEffects: true));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _services.Log.Write($"External observation unavailable ({ex.GetType().Name})");
        }
    }

    private async Task SettleExternalMemberTurnAsync(
        string teamId,
        string memberId,
        ExternalMemberSlot slot,
        ExternalAgentTurnResult result,
        string? observedGeneration, string? capturedGeneration)
    {
        var turnSeq = Interlocked.Increment(ref slot.TurnSequence);
        var memberSnapshot = Member(Get(teamId), memberId);
        var status = result.Status switch
        {
            ExternalAgentTurnStatus.Completed => "idle",
            ExternalAgentTurnStatus.HostShutdown => "suspended",
            ExternalAgentTurnStatus.Cancelled => IsRoot(memberSnapshot) ? "idle" : "canceled",
            _ => "failed",
        };
        var body = status == "failed"
            ? string.IsNullOrWhiteSpace(result.Error) ? result.Text : result.Error
            : result.Text;

        string? stateAfter = capturedGeneration;
        if (status is "idle" or "failed" && memberSnapshot.ForkKey != null && !IsTerminated(memberSnapshot))
        {
            try
            {
                Checkpoint(memberSnapshot);
                if (observedGeneration is not null && memberSnapshot.Workspace == "rw")
                    stateAfter = ExternalGeneration(memberSnapshot);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                status = "failed";
                body = $"工作区检查点失败：{ex.Message}\n{body}";
            }
        }

        if (observedGeneration is not null) RecordExternalObservation(slot, result, observedGeneration, stateAfter);

        var outputWarning = status == "idle" ? TeamOutput.Validate(body, memberSnapshot.OutputSchema, memberSnapshot.SchemaMode) : null;
        if (outputWarning != null && memberSnapshot.SchemaMode == MemberSchemaMode.Strict) status = "failed";

        var wakeups = new List<TeamNotice>();
        var reportSettings = CurrentReportSettings();
        TeamSnapshot settled;
        lock (_gate)
        {
            var team = Get(teamId);
            var current = Member(team, memberId);
            if (current.State == "ended") return;

            var reportedTokens = result.Usage?.EffectiveTotal;
            var nextTokens = reportedTokens is >= 0 and long total ? current.Tokens + total : current.Tokens;
            var nextUnknown = reportedTokens is >= 0 ? current.UnknownTokenMessages : current.UnknownTokenMessages + 1;
            var wasCanceled = !IsRoot(current) && current.State == "canceled";
            if (wasCanceled && result.Status != ExternalAgentTurnStatus.HostShutdown) status = "canceled";
            var nextRevision = current.OperatorId != null && !current.IsScribe && !wasCanceled && status != "suspended"
                ? current.ResultRevision + 1 : current.ResultRevision;

            var updated = current with
            {
                State = status,
                Result = status == "suspended" ? current.Result : body,
                OutputWarning = status == "suspended" ? current.OutputWarning : outputWarning,
                Tokens = nextTokens,
                UnknownTokenMessages = nextUnknown,
                ExternalSessionId = result.ExternalSessionId ?? current.ExternalSessionId,
                SettledThrough = turnSeq,
                ResultRevision = nextRevision,
                WaitingFor = null,
                WaitCall = null,
                WaitScope = null,
                WaitDeadline = null,
                ActiveTurnOrigin = null,
                HumanIntervened = false,
            };
            team = Replace(team, updated);

            if (updated.OperatorId is { } parent && status != "suspended" && !wasCanceled && !updated.IsScribe)
            {
                var summary = string.IsNullOrWhiteSpace(body) ? status : body;
                if (outputWarning != null) summary = $"{outputWarning}\n{summary}";
                var report = new TeamNotice(Key(), memberId, parent, summary, "result", DateTimeOffset.UtcNow);
                team = team with { Inbox = AppendResultNoticeBounded(team.Inbox, team.Members, report with { Body = TrimTextPreview(report.Body, 400) }) };
                var owner = Member(team, parent);
                if (!CannotAct(owner) && owner.WaitCall == null)
                {
                    var deliveryMode = updated.ReportDelivery ?? reportSettings.EffectiveCompletionDelivery;
                    var wantFollowup = (owner.IdleWake != false && deliveryMode == FuFuCode.Core.TeamReportSettings.DeliveryFollowup) ||
                        reportSettings.WakeOnFailure && status == "failed";
                    if (wantFollowup && MayWake(team, updated, owner, allowFailed: reportSettings.WakeOnFailure))
                    {
                        team = Replace(Replace(team, updated with { ResultSeenRevision = nextRevision }),
                            ClearStaleFailureOnResume(owner) with { State = "running", ActiveTurnOrigin = "operator", HumanIntervened = false });
                        wakeups.Add(report with { Delivery = "followup" });
                    }
                    else if (deliveryMode == FuFuCode.Core.TeamReportSettings.DeliveryPassive)
                    {
                        team = Replace(team, updated with { ResultSeenRevision = nextRevision });
                        wakeups.Add(report with { Delivery = "passive" });
                    }
                }
            }
            team = Save(team, status == "suspended" ? "suspended" : "settled", intents: wakeups.Count == 0 ? null : wakeups.ToArray());
            DisarmWaitLocked(memberId);
            settled = WakeWaitersLocked(team, wakeups, memberId);
        }

        foreach (var wake in wakeups) Dispatch(teamId, wake);
        if (result.Status != ExternalAgentTurnStatus.HostShutdown)
            await ReviewSettlementAsync(settled).ConfigureAwait(false);
    }

    private async Task DispatchExternalNoticeAsync(string teamId, TeamNotice notice, CancellationToken token)
    {
        if (notice.Delivery == "reply" && HasExternalAskWaiter(notice.InReplyTo))
            return; // 留给阻塞中的 AskInMcpCallAsync 消费，绝不误交原生内核。
        if (IsPassiveDelivery(notice.Delivery))
        {
            lock (_gate)
            {
                if (_store.IsPending(teamId, notice.DeliveryId))
                    Save(Get(teamId), "delivered", notice);
            }
            return;
        }
        lock (_gate)
        {
            if (!_store.IsPending(teamId, notice.DeliveryId)) return;
            Save(Get(teamId), "delivered", notice);
        }
        await RunExternalMemberTurnAsync(teamId, notice.To, notice.Body,
            origin: notice.From == "human" ? "human_command" : "operator",
            cancellationToken: token).ConfigureAwait(false);
    }

    internal async Task StopExternalMemberAsync(string memberId)
    {
        RevokeMemberMcp(memberId);
        if (!_externalSlots.TryGetValue(memberId, out var slot)) return;
        try { slot.ActiveTurnCts?.Cancel(); } catch { }
        try { await slot.Adapter.CancelAsync(slot.ActiveSessionId, CancellationToken.None).ConfigureAwait(false); } catch { }
    }

    internal async Task<bool> SwitchExternalMemberModelAsync(string teamId, string memberId, string? model, string? effort, CancellationToken token)
    {
        var team = Get(teamId);
        var member = Member(team, memberId);
        if (!IsExternalMember(member)) return false;
        if (!string.IsNullOrWhiteSpace(model) && _externalSlots.TryGetValue(memberId, out var slot) &&
            slot.Adapter.Capabilities.SupportsModelSwitch && !string.IsNullOrWhiteSpace(slot.ActiveSessionId))
        {
            await slot.Adapter.SwitchModelAsync(slot.ActiveSessionId, model, effort, token).ConfigureAwait(false);
        }
        lock (_gate)
        {
            var latest = Get(teamId);
            var current = Member(latest, memberId);
            Save(Replace(latest, current with
            {
                Model = string.IsNullOrWhiteSpace(model) ? current.Model : model.Trim(),
                Effort = string.IsNullOrWhiteSpace(effort) ? current.Effort : ThinkingLevels.Normalize(effort),
            }), "model-changed");
        }
        return true;
    }

    private void DisposeExternalMembers()
    {
        foreach (var (id, _) in _externalSlots)
        {
            if (_externalSlots.TryRemove(id, out var slot))
            {
                try { slot.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3)); } catch { }
            }
        }
    }
}
