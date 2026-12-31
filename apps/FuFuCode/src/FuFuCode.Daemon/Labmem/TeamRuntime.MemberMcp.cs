using Fumo.Acp;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private sealed class MemberMcpBinding(string teamId, string memberId, byte[] tokenBytes, string pipeName) : IDisposable
    {
        public string TeamId { get; } = teamId;
        public string MemberId { get; } = memberId;
        public byte[] TokenBytes { get; } = tokenBytes;
        public string PipeName { get; } = pipeName;
        public CancellationTokenSource Lifetime { get; } = new();
        public int Revoked;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref Revoked, 1) != 0) return;
            try { Lifetime.Cancel(); } catch { }
            Lifetime.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, MemberMcpBinding> _memberMcpBindings = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _memberIdToToken = new(StringComparer.Ordinal);

    private static readonly HashSet<string> AllowedMemberMcpTeamActions = new(StringComparer.Ordinal)
    {
        "list", "status", "observe", "bill", "read_result", "wait", "send", "steer",
        "stop", "retire", "summon", "propose", "approve_proposal", "connect", "reply",
    };

    private static readonly HashSet<string> AllowedMemberMcpMsgActions = new(StringComparer.Ordinal)
    {
        "send", "ask", "reply",
    };

    private static readonly HashSet<string> AllowedMemberMcpBoardActions = new(StringComparer.Ordinal)
    {
        "board_list", "read", "post",
    };

    /// <summary>
    /// 为指定团队成员签发仅本机当前用户可见的命名管道 + 256-bit 临时令牌，
    /// 返回可按会话注入 ACP `mcpServers` 的 stdio 服务描述（绝不写入用户全局配置，也不把令牌放命令行）。
    /// </summary>
    internal (ExternalMcpServerSpec Spec, string Token, string PipeName, IDisposable Lease) IssueMemberMcpBridge(
        string teamId,
        string memberId,
        string cliExecutable,
        IReadOnlyList<string>? prefixArgs = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(memberId);
        ArgumentException.ThrowIfNullOrWhiteSpace(cliExecutable);
        lock (_gate)
        {
            var team = Get(teamId);
            var member = Member(team, memberId);
            if (IsTerminated(member))
                throw new InvalidOperationException("已结束的成员不能签发 MCP 令牌。");
        }

        RevokeMemberMcp(memberId);

        var tokenBytes = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexStringLower(tokenBytes);
        var pipeName = $"fufucode-labmem-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        var binding = new MemberMcpBinding(teamId, memberId, tokenBytes, pipeName);
        var initialServer = CreateMemberPipeServer(pipeName);
        _memberMcpBindings[token] = binding;
        _memberIdToToken[memberId] = token;
        _ = Task.Run(() => ServeMemberPipeLoopAsync(binding, initialServer));

        var args = new List<string>();
        if (prefixArgs is { Count: > 0 }) args.AddRange(prefixArgs);
        args.AddRange(["team", "mcp", "--member"]);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [LabmemMemberPipe.PipeEnvVar] = pipeName,
            [LabmemMemberPipe.TokenEnvVar] = token,
        };
        var spec = new ExternalMcpServerSpec("fufucode-labmem", cliExecutable, args, env);
        var lease = new MemberMcpLease(() => RevokeToken(token));
        return (spec, token, pipeName, lease);
    }

    internal void RevokeMemberMcp(string memberId)
    {
        if (_memberIdToToken.TryRemove(memberId, out var token))
            RevokeToken(token);
    }

    internal void RevokeTeamMemberMcp(string teamId)
    {
        foreach (var (token, binding) in _memberMcpBindings)
        {
            if (binding.TeamId == teamId)
                RevokeToken(token);
        }
    }

    private void DisposeMemberMcp()
    {
        foreach (var token in _memberMcpBindings.Keys.ToArray())
            RevokeToken(token);
    }

    private void RevokeToken(string token)
    {
        if (!_memberMcpBindings.TryRemove(token, out var binding)) return;
        _memberIdToToken.TryRemove(new KeyValuePair<string, string>(binding.MemberId, token));
        binding.Dispose();
    }

    private static NamedPipeServerStream CreateMemberPipeServer(string pipeName) =>
        new(
            pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 8,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task ServeMemberPipeLoopAsync(MemberMcpBinding binding, NamedPipeServerStream? initialServer)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(binding.Lifetime.Token, _shutdown.Token);
        var ct = linked.Token;
        NamedPipeServerStream? server = initialServer;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    server ??= CreateMemberPipeServer(binding.PipeName);
                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var connected = server;
                    server = null;
                    // 在移交已连接实例前先预建下一个监听实例：Linux 上 NamedPipeServerStream 共享底层
                    // Unix 域套接字引用计数，避免快响应连接 Dispose 时把套接字 unlink 造成后继连接空窗。
                    if (!ct.IsCancellationRequested)
                    {
                        try { server = CreateMemberPipeServer(binding.PipeName); }
                        catch { server = null; }
                    }
                    _ = Task.Run(() => HandleMemberPipeConnectionAsync(binding, connected, ct), CancellationToken.None);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    server?.Dispose();
                    server = null;
                    if (!ct.IsCancellationRequested)
                        _services.Log.Write($"Labmem member pipe {binding.MemberId}: {ex.Message}");
                    await Task.Delay(50, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            server?.Dispose();
        }
    }

    private async Task HandleMemberPipeConnectionAsync(MemberMcpBinding binding, NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe.ConfigureAwait(false))
        {
            var utf8 = new UTF8Encoding(false);
            using var reader = new StreamReader(pipe, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            using var writer = new StreamWriter(pipe, utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = false };

            LabmemMemberPipeResponse response;
            try
            {
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(line))
                {
                    response = new(false, Error: "请求为空。");
                }
                else
                {
                    var req = JsonSerializer.Deserialize<LabmemMemberPipeRequest>(line, LabmemMemberPipe.Json);
                    if (req is null)
                    {
                        response = new(false, Error: "无效的成员请求。");
                    }
                    else
                    {
                        var result = await ExecuteMemberMcpAsync(req.Token, req.Tool, req.Command, ct).ConfigureAwait(false);
                        response = new(true, Result: result);
                    }
                }
            }
            catch (Exception ex)
            {
                response = new(false, Error: ex.Message);
            }

            try
            {
                var payload = JsonSerializer.Serialize(response, LabmemMemberPipe.Json);
                await writer.WriteLineAsync(payload.AsMemory(), CancellationToken.None).ConfigureAwait(false);
                await writer.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch { /* 客户端已断开 */ }
        }
    }

    /// <summary>
    /// 以令牌绑定的唯一 `(teamId, memberId)` 执行受限协作动作。
    /// 外部代理调 `team(wait)` 或 `msg(ask, blocking=true)` 时在此处直接阻塞等待真实答复/结果，
    /// 无需外部 CLI 支持 FUMO K1 挂起协议。
    /// </summary>
    internal async Task<TeamResult> ExecuteMemberMcpAsync(
        string token,
        string tool,
        TeamCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(token) || !_memberMcpBindings.TryGetValue(token, out var binding))
            throw new UnauthorizedAccessException("成员 MCP 令牌无效或已撤销。");
        byte[] supplied;
        try { supplied = Convert.FromHexString(token); }
        catch (FormatException) { throw new UnauthorizedAccessException("成员 MCP 令牌格式无效。"); }
        if (!CryptographicOperations.FixedTimeEquals(supplied, binding.TokenBytes))
            throw new UnauthorizedAccessException("成员 MCP 令牌不匹配。");

        var allowed = tool switch
        {
            "team" => AllowedMemberMcpTeamActions.Contains(command.Action),
            "msg" => AllowedMemberMcpMsgActions.Contains(command.Action),
            "board" => AllowedMemberMcpBoardActions.Contains(command.Action),
            _ => false,
        };
        if (!allowed)
            throw new UnauthorizedAccessException($"成员 MCP 不允许通过 {tool} 执行动作 '{command.Action}'。");
        if (command.TeamId != null && command.TeamId != binding.TeamId)
            throw new UnauthorizedAccessException("成员 MCP 禁止跨团队操作。");
        if (command.Policy != null || command.VerifiedGeneration != null && command.Action != "approve_proposal" || command.Steps != null)
            throw new UnauthorizedAccessException("成员 MCP 不允许修改权限策略、代人类核验或发起前台批次。");
        if (command.Action == "summon" && command.MemberId != null)
            throw new UnauthorizedAccessException("成员 MCP 不允许指定调集者身份。");

        lock (_gate)
        {
            var currentTeam = Get(binding.TeamId);
            var currentMember = Member(currentTeam, binding.MemberId);
            if (CannotAct(currentMember))
                throw new UnauthorizedAccessException("成员已结束，协作令牌已失效。");
        }

        var scoped = command with { TeamId = binding.TeamId };
        if (tool == "team" && scoped.Action == "wait")
            return await WaitInMcpCallAsync(binding.TeamId, binding.MemberId, scoped, cancellationToken).ConfigureAwait(false);
        if (tool == "msg" && scoped.Action == "ask")
            return await AskInMcpCallAsync(binding.TeamId, binding.MemberId, scoped, cancellationToken).ConfigureAwait(false);
        return await ExecuteAsync(scoped, binding.MemberId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<TeamResult> WaitInMcpCallAsync(
        string teamId,
        string actor,
        TeamCommand command,
        CancellationToken cancellationToken)
    {
        var waitScope = NormalizeWaitScope(command.Scope);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var team = Get(teamId);
                var waiter = Member(team, actor);
                if (CannotAct(waiter))
                    throw new UnauthorizedAccessException("成员已结束。");
                var targets = WaitTargets(team, actor, command.MemberId, waitScope);
                if (targets.Any(m => !CanRoute(team, waiter, m)))
                    throw new UnauthorizedAccessException("只能等待已连接的成员。");
                if (!targets.Any(t => UnsettledForWait(t, command.MemberId)))
                {
                    var (marked, seenChanged) = MarkResultsSeen(team, actor,
                        targets.Select(t => t.Id).ToHashSet(StringComparer.Ordinal));
                    if (seenChanged) team = Save(marked, "result-cursor");
                    return new([View(team, actor)]);
                }
                if (WouldDeadlock(team, actor, targets.Where(t => UnsettledForWait(t, command.MemberId)).Select(t => t.Id)))
                    throw Deadlock(team.Id, actor, command.MemberId ?? (waitScope == "subtree" ? "整棵子树" : "所有下属"));
                changed = _changed.Task;
            }
            await AwaitChangedWithTimeoutAsync(changed, start, command.TimeoutSeconds, "等待团队超时。", cancellationToken)
                .ConfigureAwait(false);
        }
    }

    private async Task<TeamResult> AskInMcpCallAsync(
        string teamId,
        string actor,
        TeamCommand command,
        CancellationToken cancellationToken)
    {
        var callId = Key();
        if (command.Blocking) _externalAskWaiters[callId] = 1;
        try
        {
            var routed = await RouteAsync(teamId, command with { Id = callId, Blocking = command.Blocking }, actor, cancellationToken)
                .ConfigureAwait(false);
            if (!command.Blocking) return routed;

            var start = Stopwatch.GetTimestamp();
            var completed = false;
            try
            {
                while (true)
                {
                    Task changed;
                    lock (_gate)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var team = Get(teamId);
                        var asker = Member(team, actor);
                        // 查找针对本 callId 的答复意图（包括真实答复或宿主因目标终态/断连生成的失败答复）
                        var replyNotice = _store.Pending(teamId).FirstOrDefault(n =>
                            n.To == actor && n.Delivery == "reply" && n.InReplyTo == callId);
                        if (replyNotice != null)
                        {
                            team = Save(Replace(team, asker with { State = "running", WaitingFor = null, WaitCall = null, WaitDeadline = null }),
                                "delivered", replyNotice);
                            completed = true;
                            return new([View(team, actor)], replyNotice.Body);
                        }
                        var stillOpen = team.Inbox.Any(n => n.Delivery == "ask" && n.From == actor && n.Id == callId);
                        if (!stillOpen)
                        {
                            completed = true;
                            return new([View(team, actor)], "问题已关闭或已由对方答复。");
                        }
                        if (CannotAct(asker))
                        {
                            completed = true;
                            throw new InvalidOperationException("成员已停止，阻塞提问已结束。");
                        }
                        changed = _changed.Task;
                    }
                    await AwaitChangedWithTimeoutAsync(changed, start, command.TimeoutSeconds, "等待问题答复超时。", cancellationToken)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                if (!completed && !_shutdown.IsCancellationRequested)
                {
                    lock (_gate)
                    {
                        if (_store.Get(teamId) is { } current)
                        {
                            var asker = current.Members.FirstOrDefault(m => m.Id == actor);
                            var nextInbox = current.Inbox.Where(n => !(n.Delivery == "ask" && n.From == actor && n.Id == callId)).ToArray();
                            var nextTeam = current with { Inbox = nextInbox };
                            if (asker != null && asker.WaitCall == callId)
                                nextTeam = Replace(nextTeam, asker with { State = IsTerminated(asker) ? asker.State : "running", WaitingFor = null, WaitCall = null, WaitDeadline = null });
                            if (nextInbox.Length != current.Inbox.Length || asker?.WaitCall == callId)
                                Save(nextTeam, "interaction-closed");
                        }
                    }
                }
            }
        }
        finally
        {
            if (command.Blocking) _externalAskWaiters.TryRemove(callId, out _);
        }
    }

    private static async Task AwaitChangedWithTimeoutAsync(
        Task changed,
        long startTicks,
        int? timeoutSeconds,
        string timeoutMessage,
        CancellationToken cancellationToken)
    {
        if (timeoutSeconds is not { } seconds)
        {
            await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }
        var remaining = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(startTicks);
        if (remaining <= TimeSpan.Zero) throw new TimeoutException(timeoutMessage);
        var slice = TimeSpan.FromMilliseconds(int.MaxValue);
        try { await changed.WaitAsync(remaining > slice ? slice : remaining, cancellationToken).ConfigureAwait(false); }
        catch (TimeoutException) when (remaining > slice) { }
    }

    private sealed class MemberMcpLease(Action dispose) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) dispose();
        }
    }
}
