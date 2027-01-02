using System.Text;
using System.Text.Json.Nodes;
using Fumo.Acp;

namespace FuFuCode.Extensions.Acp;

/// <summary>
/// 供应商无关的标准 ACP v1 通用适配器。
/// 严格按 <c>initialize</c> 协商出的能力位裁剪调用（load/resume、additionalDirectories、configOptions/set_model、modes），
/// 不注入私有 <c>_meta</c>（除非 profile 显式声明 <c>SystemPromptMetaPath</c>），不伪造用量，不静默放行权限。
/// </summary>
public sealed class GenericAcpAdapter : IExternalAgentAdapter
{
    private readonly AcpProfile _profile;
    private readonly string? _explicitExecutable;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AcpJsonRpcClient? _client;
    private AcpInitializeResult? _init;
    private IReadOnlyList<AcpConfigOption> _lastConfigOptions = [];
    private string? _executable;
    private string? _activeWorkingDirectory;
    private bool _disposed;

    private volatile ExternalAgentCapabilities _capabilities = new(
        SupportsLiveSteer: false,
        SupportsInteractiveApproval: true,
        SupportsSessionResume: true,
        SupportsModelSwitch: true,
        SupportsMcpInjection: true,
        SupportsLogicalWorkspace: false,
        ReportsTokenUsage: true,
        ApprovalGranularity: ExternalAgentApprovalGranularity.CliSandbox);

    public GenericAcpAdapter(AcpProfile profile, string? explicitExecutable = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        _profile = profile;
        _explicitExecutable = explicitExecutable;
    }

    public string BackendId => _profile.Id;
    public string DisplayName => _profile.DisplayName;
    public ExternalAgentCapabilities Capabilities => _capabilities;

    public Task<ExternalAgentProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
        AcpProfileLoader.ProbeAsync(_profile, _explicitExecutable, cancellationToken);

    public async Task<ExternalAgentTurnResult> RunTurnAsync(
        ExternalAgentTurnRequest request,
        Action<ExternalAgentEvent>? onEvent = null,
        Func<ExternalAgentPermissionRequest, CancellationToken, Task<ExternalAgentPermissionDecision>>? onPermission = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = await EnsureClientAsync(request.WorkingDirectory, request.SlotEnvironment, cancellationToken)
                .ConfigureAwait(false);
            var text = new StringBuilder();
            ExternalAgentUsage? latestUsage = null;
            client.SetHandlers((method, payload) =>
            {
                if (method != "session/update") return;
                var mapped = AcpJsonRpcClient.MapSessionUpdate(payload);
                if (mapped is null) return;
                if (mapped is ExternalAgentEvent.TextDelta delta) text.Append(delta.Text);
                else if (mapped is ExternalAgentEvent.UsageUpdated usage) latestUsage = usage.Usage;
                onEvent?.Invoke(mapped);
            }, onPermission);

            var additionalDirs = _init?.SupportsAdditionalDirectories == true ? request.AdditionalDirs : null;
            var meta = BuildSystemPromptMeta(_profile.SystemPromptMetaPath, request.SystemPromptAppend);

            AcpSessionInfo session;
            try
            {
                if (!string.IsNullOrWhiteSpace(request.ExternalSessionId) && _init?.SupportsLoadSession == true)
                {
                    session = await client.LoadSessionAsync(request.ExternalSessionId, request.WorkingDirectory,
                        request.McpServers, additionalDirs, meta, cancellationToken).ConfigureAwait(false);
                }
                else if (!string.IsNullOrWhiteSpace(request.ExternalSessionId) && _init?.SupportsResume == true)
                {
                    session = await client.ResumeSessionAsync(request.ExternalSessionId, request.WorkingDirectory,
                        request.McpServers, additionalDirs, meta, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    session = await client.NewSessionAsync(request.WorkingDirectory,
                        request.McpServers, additionalDirs, meta, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (AcpProtocolException ex)
            {
                var status = ExternalAgentErrorClassifier.ClassifyFailure(ex.Message, ex.ErrorCode);
                var result = new ExternalAgentTurnResult(
                    status,
                    request.ExternalSessionId,
                    "",
                    ExternalAgentErrorClassifier.BuildUserMessage(status, ex.Message, _profile.LoginHint),
                    AuthMethods: status == ExternalAgentTurnStatus.AuthRequired ? _init?.AuthMethods : null);
                onEvent?.Invoke(new ExternalAgentEvent.Completed(result));
                return result;
            }

            _lastConfigOptions = session.ConfigOptions;
            onEvent?.Invoke(new ExternalAgentEvent.SessionReady(session.SessionId, session.CurrentModel, session.CurrentMode));

            await ApplyModelAndEffortAsync(client, session.SessionId, request.Model, request.Effort, onEvent, cancellationToken)
                .ConfigureAwait(false);
            await ApplyModeAsync(client, session, request.Mode, onEvent, cancellationToken)
                .ConfigureAwait(false);

            try
            {
                var outcome = await client.PromptAsync(session.SessionId, request.Prompt, request.Timeout, cancellationToken)
                    .ConfigureAwait(false);
                var finalUsage = outcome.Usage ?? latestUsage;
                var softDenied = ExternalAgentErrorClassifier.ExtractSoftDeniedTools(client.StderrTail);
                var completed = softDenied.Count > 0
                    ? new ExternalAgentTurnResult(
                        ExternalAgentTurnStatus.SoftDenied,
                        session.SessionId,
                        text.ToString(),
                        ExternalAgentErrorClassifier.BuildUserMessage(ExternalAgentTurnStatus.SoftDenied,
                            $"被软拒绝工具：{string.Join(", ", softDenied)}"),
                        outcome.StopReason,
                        finalUsage,
                        softDenied)
                    : new ExternalAgentTurnResult(
                        ExternalAgentTurnStatus.Completed,
                        session.SessionId,
                        text.ToString(),
                        StopReason: outcome.StopReason,
                        Usage: finalUsage);
                onEvent?.Invoke(new ExternalAgentEvent.Completed(completed));
                return completed;
            }
            catch (OperationCanceledException)
            {
                try { await client.CancelAsync(session.SessionId, CancellationToken.None).ConfigureAwait(false); } catch { }
                var cancelled = new ExternalAgentTurnResult(ExternalAgentTurnStatus.Cancelled, session.SessionId, text.ToString(), "已取消。");
                onEvent?.Invoke(new ExternalAgentEvent.Completed(cancelled));
                return cancelled;
            }
            catch (AcpProtocolException ex)
            {
                var status = ExternalAgentErrorClassifier.ClassifyFailure(ex.Message, ex.ErrorCode);
                var failed = new ExternalAgentTurnResult(
                    status,
                    session.SessionId,
                    text.ToString(),
                    ExternalAgentErrorClassifier.BuildUserMessage(status, ex.Message, _profile.LoginHint),
                    Usage: latestUsage,
                    AuthMethods: status == ExternalAgentTurnStatus.AuthRequired ? _init?.AuthMethods : null);
                onEvent?.Invoke(new ExternalAgentEvent.Completed(failed));
                return failed;
            }
        }
        finally
        {
            try
            {
                if (request.SlotEnvironment != null && _client is { } process)
                {
                    _client = null;
                    await process.DisposeAsync().ConfigureAwait(false);
                }
            }
            finally { _gate.Release(); }
        }
    }

    public async Task CancelAsync(string? externalSessionId, CancellationToken cancellationToken = default)
    {
        if (_client is { HasExited: false } client && !string.IsNullOrWhiteSpace(externalSessionId))
            await client.CancelAsync(externalSessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SwitchModelAsync(string externalSessionId, string model, string? effort = null, CancellationToken cancellationToken = default)
    {
        if (_client is not { HasExited: false } client || string.IsNullOrWhiteSpace(externalSessionId)) return false;
        var modelOpt = FindOption(_lastConfigOptions, "model", "model");
        if (modelOpt is not null)
            _lastConfigOptions = await client.SetConfigOptionAsync(externalSessionId, modelOpt.Id, model, cancellationToken).ConfigureAwait(false);
        else
            await client.SetModelAsync(externalSessionId, model, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(effort) && FindOption(_lastConfigOptions, "reasoning_effort", "thought_level") is { } effortOpt)
            _lastConfigOptions = await client.SetConfigOptionAsync(externalSessionId, effortOpt.Id, effort, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task CloseSessionAsync(string externalSessionId, CancellationToken cancellationToken = default)
    {
        if (_client is { HasExited: false } client && _init?.SupportsClose == true && !string.IsNullOrWhiteSpace(externalSessionId))
            await client.CloseSessionAsync(externalSessionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyModelAndEffortAsync(
        AcpJsonRpcClient client,
        string sessionId,
        string? model,
        string? effort,
        Action<ExternalAgentEvent>? onEvent,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(model))
        {
            try
            {
                if (FindOption(_lastConfigOptions, "model", "model") is { } modelOpt)
                    _lastConfigOptions = await client.SetConfigOptionAsync(sessionId, modelOpt.Id, model, cancellationToken).ConfigureAwait(false);
                else
                    await client.SetModelAsync(sessionId, model, cancellationToken).ConfigureAwait(false);
                onEvent?.Invoke(new ExternalAgentEvent.ModelChanged(model));
            }
            catch (AcpProtocolException ex)
            {
                onEvent?.Invoke(new ExternalAgentEvent.Diagnostic($"模型切换失败（保留原模型）：{ex.Message}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(effort) && FindOption(_lastConfigOptions, "reasoning_effort", "thought_level") is { } effortOpt)
        {
            try
            {
                _lastConfigOptions = await client.SetConfigOptionAsync(sessionId, effortOpt.Id, effort, cancellationToken).ConfigureAwait(false);
            }
            catch (AcpProtocolException ex)
            {
                onEvent?.Invoke(new ExternalAgentEvent.Diagnostic($"推理强度切换失败（保留原设置）：{ex.Message}"));
            }
        }
    }

    private async Task ApplyModeAsync(
        AcpJsonRpcClient client,
        AcpSessionInfo session,
        string? mode,
        Action<ExternalAgentEvent>? onEvent,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(mode)) return;
        // 仅在服务端明确宣告了 mode（传统 modes 或 configOptions）时切换，避免向最小 ACP 服务（如 dsh-acp）发非法请求。
        var modeOpt = FindOption(_lastConfigOptions, "mode", "mode");
        if (string.IsNullOrWhiteSpace(session.CurrentMode) && modeOpt is null) return;
        try
        {
            if (modeOpt is not null && string.IsNullOrWhiteSpace(session.CurrentMode))
                _lastConfigOptions = await client.SetConfigOptionAsync(session.SessionId, modeOpt.Id, mode, cancellationToken).ConfigureAwait(false);
            else
                await client.SetModeAsync(session.SessionId, mode, cancellationToken).ConfigureAwait(false);
            onEvent?.Invoke(new ExternalAgentEvent.ModeChanged(mode));
        }
        catch (AcpProtocolException ex)
        {
            onEvent?.Invoke(new ExternalAgentEvent.Diagnostic($"模式切换失败（保留原模式）：{ex.Message}"));
        }
    }

    private async Task<AcpJsonRpcClient> EnsureClientAsync(
        string workingDirectory,
        IReadOnlyDictionary<string, string>? slotEnvironment,
        CancellationToken cancellationToken)
    {
        if (slotEnvironment == null && _client is { HasExited: false } existing &&
            string.Equals(_activeWorkingDirectory, workingDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            return existing;
        }
        if (_client is { } stale)
        {
            _client = null;
            await stale.DisposeAsync().ConfigureAwait(false);
        }

        _executable ??= AcpProfileLoader.ResolveExplicitOrLocated(_profile, _explicitExecutable);
        if (_executable is null)
            throw new FileNotFoundException($"未找到 ACP 可执行文件（{_profile.Id}）。请安装 {string.Join(" / ", _profile.Executables)} 或设置 {_profile.ExecutableEnvVar}。");

        var env = AcpProfileLoader.BuildProcessEnvironment(_profile, slotEnvironment);
        var client = AcpJsonRpcClient.Start(new AcpClientOptions(
            _executable,
            _profile.Arguments,
            workingDirectory,
            EnvironmentVariables: env,
            ClientName: "fufucode-acp") { OwnProcessTree = slotEnvironment != null });
        try
        {
            var init = await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _init = init;
            _capabilities = new ExternalAgentCapabilities(
                SupportsLiveSteer: init.SupportsSteering,
                SupportsInteractiveApproval: true,
                SupportsSessionResume: init.SupportsLoadSession || init.SupportsResume,
                SupportsModelSwitch: true,
                SupportsMcpInjection: true,
                SupportsLogicalWorkspace: false,
                ReportsTokenUsage: true,
                ApprovalGranularity: ExternalAgentApprovalGranularity.CliSandbox);
            _client = client;
            _activeWorkingDirectory = workingDirectory;
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static AcpConfigOption? FindOption(IReadOnlyList<AcpConfigOption> options, string id, string category) =>
        options.FirstOrDefault(o => string.Equals(o.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? options.FirstOrDefault(o => string.Equals(o.Category, category, StringComparison.OrdinalIgnoreCase));

    private static JsonObject? BuildSystemPromptMeta(IReadOnlyList<string>? metaPath, string? append)
    {
        if (metaPath is not { Count: > 0 } || string.IsNullOrWhiteSpace(append)) return null;
        var root = new JsonObject();
        var cursor = root;
        for (var i = 0; i < metaPath.Count - 1; i++)
        {
            var next = new JsonObject();
            cursor[metaPath[i]] = next;
            cursor = next;
        }
        cursor[metaPath[^1]] = append;
        return root;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        if (_client is { } client)
        {
            _client = null;
            await client.DisposeAsync().ConfigureAwait(false);
        }
        _gate.Dispose();
    }
}
