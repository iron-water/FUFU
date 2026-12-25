using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Fufu.Integration;
using FuFuCode.Fufu.Integration.ComputerUse;
using FuFuCode.Fufu.Pet;
using FuFuCode.Fufu.Assistant;
using FuFuCode.Fufu.Applications;
using Avalonia.Threading;

namespace FuFuCode.Fufu.Bot;

/// <summary>
/// FUFU 自己的 FUMO 会话宿主：复用 <see cref="NativeSessionFactory"/>，但数据根/端点/会话文件全部独立。
/// 事件流 → <see cref="PetBehavior"/> 状态映射 + 聊天文本回调；权限门禁走会话内确认（见 <see cref="ApprovalRequested"/>）。
/// </summary>
public sealed class FufuSessionHost : IDisposable, IAsyncDisposable
{
    /// <summary>FUFU 会话的工程 id 与会话 id：持久化文件固定在 sessions/fufu/fumo/ 下。</summary>
    public const string ProjectId = "fufu";
    public const string SessionId = "fufu-main";

    private readonly Action<PetState>? _notifyState;
    private readonly Action<bool>? _holdAttention;
    private readonly AppDataLayout _layout;
    private readonly AppSettingsStore _settings;
    private readonly ResidentCore _resident;
    private readonly Func<string, string, NativeCSharpChatSession?> _createSession;
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _submissionGate = new(1, 1);
    private readonly AssistantRunTracker _runTracker;
    private NativeCSharpChatSession? _session;
    private bool _disposed;

    public FufuSessionHost(string dataRoot, PetBehavior behavior, FufuComputerUseRuntime computer,
        ResidentCore? resident = null, ApplicationToolCatalog? applications = null)
        : this(dataRoot, resident ?? new ResidentCore(dataRoot))
    {
        _notifyState = state => DispatchToUi(() => behavior.Notify(state));
        _holdAttention = held => DispatchToUi(() => behavior.HoldAttention(held));
        _createSession = (workspace, persist) => Endpoint is null ? null :
            FufuSessionFactory.Create(_settings, _layout, SessionId, workspace, persist,
                new ResidentPromptProvider(_resident), computer, applications);
    }

    /// <summary>Isolated execution seam; the host still owns real event tracking and approval lifetime.</summary>
    public FufuSessionHost(string dataRoot, ResidentCore resident,
        Func<string, string, NativeCSharpChatSession?> createSession) : this(dataRoot, resident)
    {
        _createSession = createSession ?? throw new ArgumentNullException(nameof(createSession));
    }

    private FufuSessionHost(string dataRoot, ResidentCore resident)
    {
        _layout = new AppDataLayout(dataRoot);
        _settings = new AppSettingsStore(_layout);
        _resident = resident;
        Runs = new AssistantRunStore(dataRoot);
        _runTracker = new AssistantRunTracker(Runs, SessionId);
        _createSession = (_, _) => null;
    }

    /// <summary>端点未配置时为 null —— UI 据此提示用户填写 settings.json，不伪造可用。</summary>
    public CompatibleEndpoint? Endpoint => _settings.Current.Endpoint;
    public AppSettingsStore Settings => _settings;
    public ResidentCore Resident => _resident;
    public AssistantRunStore Runs { get; }
    public IReadOnlyList<ExtensionUiRequest> PendingApprovals => _session?.PendingExtensionUiRequests ?? [];

    public string SettingsPath => Path.Combine(_layout.Root, "settings.json");

    public bool CanSend => _session?.CanSend == true;
    public bool CanStop => _session?.CanStop == true;

    /// <summary>会话事件（文本增量/消息完成/终态/错误/队列），统一在调用方线程派发 —— 由 UI 订阅自行封送。</summary>
    public event EventHandler<SessionEvent>? SessionEventReceived;

    /// <summary>工具审批请求：宠物进入 Attention，UI 出示允许/拒绝；应答经 <see cref="RespondToApprovalAsync"/> 回传。</summary>
    public event Action<ExtensionUiRequest>? ApprovalRequested;
    public event Action<ExtensionUiRequest>? ApprovalClosed;

    /// <summary>
    /// 确保会话存在。返回 null 表示端点未配置（此时不创建会话）。
    /// workspace 固定为 &lt;dataRoot&gt;/workspace —— 内置工具的真实工作目录。
    /// 上次会话的历史从 persist 文件恢复（复用 <see cref="PersistentSessionManager.LoadNativeMessages"/>）。
    /// </summary>
    public async Task<NativeCSharpChatSession?> EnsureSessionAsync()
    {
        await _sessionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return null;
            if (_session is not null) return _session;

        var workspace = Path.Combine(_layout.Root, "workspace");
        Directory.CreateDirectory(workspace);
        var persist = NativeSessionFactory.SessionFilePath(_layout, ProjectId, SessionId);
        var chat = _createSession(workspace, persist);
        if (chat is null) return null;
        // Read before SetExecutionModeAsync: changing mode persists the session, including
        // an empty history. Loading afterwards would overwrite the history we wanted to restore.
        var saved = File.Exists(persist) ? PersistentSessionManager.LoadNativeMessages(persist) : null;
        if (saved is { Messages.Count: > 0 })
        {
            // The configured endpoint is authoritative; an older history must not silently
            // restore a removed model over a newly configured one.
            chat.RestoreHistory(saved.Messages);
            FufuLog.Write($"FUMO history restored: {saved.Messages.Count} messages");
        }
        // 宠物默认 auto 档：普通编辑工具自动放行，run_command 仍需用户确认（权限门禁真实生效）。
        await chat.SetExecutionModeAsync("auto").ConfigureAwait(false);

        chat.ExtensionUiRequestReceived += OnApprovalReceived;
        chat.ExtensionUiRequestClosed += OnApprovalClosed;
        chat.Event += OnSessionEvent;
        _session = chat;
        FufuLog.Write($"FUMO session ready: model={chat.CurrentModel ?? "unknown"}");
        return _session;
        }
        finally { _sessionGate.Release(); }
    }

    /// <summary>
    /// 打开 FUFU 聊天窗时读取当前会话的历史正文。
    /// 工具调用与工具结果保留在 FUMO 上下文中，但不伪装成聊天气泡。
    /// </summary>
    public async Task<IReadOnlyList<ChatMessage>> LoadChatHistoryAsync()
    {
        var session = await EnsureSessionAsync().ConfigureAwait(false);
        if (session is null) return Array.Empty<ChatMessage>();

        var result = new List<ChatMessage>();
        var index = 0;
        foreach (var message in session.GetHistoryMessages())
        {
            var role = message.Role switch
            {
                PureAgentRole.User => MessageRole.User,
                PureAgentRole.Assistant => MessageRole.Assistant,
                _ => (MessageRole?)null,
            };
            if (role is null || string.IsNullOrWhiteSpace(message.Content)) continue;

            index++;
            result.Add(new ChatMessage(
                $"history-{index}",
                role.Value,
                role == MessageRole.Assistant ? session.CurrentModel : null,
                [new TextBlock(message.Content)],
                null,
                true));
        }

        return result;
    }

    /// <summary>
    /// 处理本地记忆指令，不把控制命令发送给模型。
    /// 支持 /memory [scope]、/remember &lt;scope&gt; &lt;text&gt;、/forget &lt;scope&gt; &lt;text&gt;。
    /// </summary>
    public bool TryHandleResidentCommand(string text, out string response)
    {
        response = string.Empty;
        var input = text.Trim();
        if (input.StartsWith("记住 ", StringComparison.Ordinal)) input = "/remember " + input[3..];
        else if (input.StartsWith("查看记忆", StringComparison.Ordinal)) input = "/memory" + input[4..];
        else if (input.StartsWith("忘记 ", StringComparison.Ordinal)) input = "/forget " + input[3..];
        if (!input.StartsWith('/')) return false;

        var parts = input.Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        var command = parts[0].ToLowerInvariant();
        if (command == "/memory")
        {
            if (parts.Length == 1)
            {
                response = "可用记忆：identity、user、project、agent。用 /memory user 查看某一类记忆。";
                return true;
            }
            if (!ResidentCore.TryParseScope(parts[1], out var scope))
            {
                response = "无法识别记忆作用域。可用：identity、user、project、agent。";
                return true;
            }
            response = _resident.ReadMemory(scope).Trim();
            if (string.IsNullOrWhiteSpace(response)) response = $"{scope} 记忆目前为空。";
            return true;
        }

        if (command is "/remember" or "/forget")
        {
            if (parts.Length < 3 || !ResidentCore.TryParseScope(parts[1], out var scope))
            {
                response = $"用法：{command} <identity|user|project|agent> <内容>";
                return true;
            }
            if (command == "/remember")
            {
                _resident.AppendMemory(scope, parts[2]);
                _resident.Observe("user", "memory.remembered", scope.ToString(), parts[2]);
                response = $"已记住到 {scope} 记忆。";
            }
            else
            {
                var removed = _resident.ForgetMemory(scope, parts[2]);
                _resident.Observe("user", "memory.forgotten", scope.ToString(), parts[2]);
                response = removed ? $"已从 {scope} 记忆中删除匹配内容。" : "没有找到匹配的记忆内容。";
            }
            return true;
        }

        return false;
    }

    public async Task SendAsync(string text, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        await _submissionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
        var session = await EnsureSessionAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("端点未配置");
        var runId = _runTracker.RegisterSubmission(text);
        try { await session.SendAsync(text, ct).ConfigureAwait(false); }
        catch (Exception ex)
        {
            _runTracker.RejectSubmission(runId, ex.Message);
            throw;
        }
        }
        finally { _submissionGate.Release(); }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_session is not null) await _session.StopAsync(ct).ConfigureAwait(false);
    }

    public Task RespondToApprovalAsync(ExtensionUiRequest request, bool approved)
    {
        if (_session is null) return Task.CompletedTask;
        return _session.RespondToExtensionUiAsync(request, PiExtensionUiResponse.Confirm(approved));
    }

    private void OnApprovalReceived(ExtensionUiRequest request)
    {
        _runTracker.OnApprovalOpened(request.Id);
        _holdAttention?.Invoke(true);
        _notifyState?.Invoke(PetState.Attention);
        ApprovalRequested?.Invoke(request);
    }

    private void OnApprovalClosed(ExtensionUiRequest request)
    {
        _runTracker.OnApprovalClosed(request.Id);
        _holdAttention?.Invoke(PendingApprovals.Count > 0);
        ApprovalClosed?.Invoke(request);
    }

    private void OnSessionEvent(object? sender, SessionEvent e)
    {
        _runTracker.OnSessionEvent(e);
        switch (e)
        {
            case SessionEvent.ActivityChanged activity:
                _notifyState?.Invoke(activity.Activity switch
                {
                    SessionActivity.Running or SessionActivity.Compacting or SessionActivity.Cancelling => PetState.Working,
                    SessionActivity.Retrying => PetState.Attention,
                    _ => PetState.Idle,
                });
                break;
            case SessionEvent.TurnSettled settled:
                _notifyState?.Invoke(settled.Outcome switch
                {
                    SessionOutcome.Completed => PetState.Success,
                    SessionOutcome.Failed => PetState.Error,
                    _ => PetState.Idle,
                });
                break;
            case SessionEvent.SessionError:
                _notifyState?.Invoke(PetState.Error);
                break;
            case SessionEvent.ThinkingAppended:
            case SessionEvent.ToolCallStatusChanged:
                _notifyState?.Invoke(PetState.Working);
                break;
        }
        SessionEventReceived?.Invoke(this, e);
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        await _submissionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await _sessionGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;
                _disposed = true;
            }
            finally { _sessionGate.Release(); }
            if (_session is { } session)
            {
                // Settle queued and active receipts before detaching, then release model/MCP resources.
                await session.StopAsync().ConfigureAwait(false);
                session.ExtensionUiRequestReceived -= OnApprovalReceived;
                session.ExtensionUiRequestClosed -= OnApprovalClosed;
                session.Event -= OnSessionEvent;
                await session.DisposeAsync().ConfigureAwait(false);
            }
            _holdAttention?.Invoke(false);
        }
        finally { _submissionGate.Release(); }
    }

    private static void DispatchToUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
