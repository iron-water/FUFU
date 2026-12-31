using System.Text;
using System.Text.Json.Nodes;
using Fumo.Acp;

namespace FuFuCode.Extensions.Antigravity;

/// <summary>
/// Google Antigravity CLI（`agy acp --stdio`）适配器。
/// 仅调用官方未修改二进制，由 agy 自己管理登录态、历史与工具循环；
/// 绝不读取 OAuth 文件、绝不自动切号、绝不作为 FUMO 的裸模型代理。
/// </summary>
public sealed class AntigravityAcpAdapter : IExternalAgentAdapter
{
    public const string Id = "antigravity";

    private readonly string? _explicitExecutable;
    private readonly bool _disableTelemetry;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AcpJsonRpcClient? _client;
    private AcpInitializeResult? _init;
    private string? _executable;
    private string? _activeWorkingDirectory;
    private bool _activeSandbox;
    private bool _disposed;

    public AntigravityAcpAdapter(string? explicitExecutable = null, bool disableTelemetry = false)
    {
        _explicitExecutable = explicitExecutable;
        _disableTelemetry = disableTelemetry;
    }

    public string BackendId => Id;
    public string DisplayName => "Antigravity CLI (ACP)";
    public ExternalAgentCapabilities Capabilities { get; } = new(
        SupportsLiveSteer: false,
        SupportsInteractiveApproval: true,
        SupportsSessionResume: true,
        SupportsModelSwitch: true,
        SupportsMcpInjection: true,
        SupportsLogicalWorkspace: false,
        ReportsTokenUsage: true,
        ApprovalGranularity: ExternalAgentApprovalGranularity.CliSandbox);

    public Task<ExternalAgentProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
        AntigravityLocator.ProbeAsync(_explicitExecutable, cancellationToken);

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
            var client = await EnsureClientAsync(request.WorkingDirectory, request.Sandbox, request.AdditionalDirs, request.SlotEnvironment, cancellationToken)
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

            JsonObject? meta = null;
            if (!string.IsNullOrWhiteSpace(request.SystemPromptAppend))
            {
                meta = new JsonObject
                {
                    ["antigravity"] = new JsonObject
                    {
                        ["systemPrompt"] = new JsonObject { ["append"] = request.SystemPromptAppend },
                    },
                };
            }

            AcpSessionInfo session;
            try
            {
                session = !string.IsNullOrWhiteSpace(request.ExternalSessionId) && _init?.SupportsLoadSession == true
                    ? await client.LoadSessionAsync(request.ExternalSessionId, request.WorkingDirectory,
                        request.McpServers, request.AdditionalDirs, meta, cancellationToken).ConfigureAwait(false)
                    : await client.NewSessionAsync(request.WorkingDirectory,
                        request.McpServers, request.AdditionalDirs, meta, cancellationToken).ConfigureAwait(false);
            }
            catch (AcpProtocolException ex)
            {
                var status = ExternalAgentErrorClassifier.ClassifyFailure(ex.Message, ex.ErrorCode);
                var result = new ExternalAgentTurnResult(
                    status,
                    request.ExternalSessionId,
                    "",
                    ExternalAgentErrorClassifier.BuildUserMessage(status, ex.Message, "agy acp --login"),
                    AuthMethods: status == ExternalAgentTurnStatus.AuthRequired ? _init?.AuthMethods : null);
                onEvent?.Invoke(new ExternalAgentEvent.Completed(result));
                return result;
            }

            onEvent?.Invoke(new ExternalAgentEvent.SessionReady(session.SessionId, session.CurrentModel, session.CurrentMode));

            if (!string.IsNullOrWhiteSpace(request.Model))
            {
                try
                {
                    await client.SetModelAsync(session.SessionId, request.Model, cancellationToken).ConfigureAwait(false);
                    onEvent?.Invoke(new ExternalAgentEvent.ModelChanged(request.Model));
                }
                catch (AcpProtocolException ex)
                {
                    onEvent?.Invoke(new ExternalAgentEvent.Diagnostic($"模型切换失败（保留原模型）：{ex.Message}"));
                }
            }

            if (!string.IsNullOrWhiteSpace(request.Mode))
            {
                try
                {
                    await client.SetModeAsync(session.SessionId, request.Mode, cancellationToken).ConfigureAwait(false);
                    onEvent?.Invoke(new ExternalAgentEvent.ModeChanged(request.Mode));
                }
                catch (AcpProtocolException ex)
                {
                    onEvent?.Invoke(new ExternalAgentEvent.Diagnostic($"模式切换失败（保留原模式）：{ex.Message}"));
                }
            }

            try
            {
                var outcome = await client.PromptAsync(session.SessionId, request.Prompt, request.Timeout, cancellationToken)
                    .ConfigureAwait(false);
                var finalUsage = outcome.Usage ?? latestUsage;
                var stderr = client.StderrTail;
                var softDenied = ExternalAgentErrorClassifier.ExtractSoftDeniedTools(stderr);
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
                    ExternalAgentErrorClassifier.BuildUserMessage(status, ex.Message, "agy acp --login"),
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
        await client.SetModelAsync(externalSessionId, model, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task CloseSessionAsync(string externalSessionId, CancellationToken cancellationToken = default)
    {
        if (_client is { HasExited: false } client && _init?.SupportsClose == true && !string.IsNullOrWhiteSpace(externalSessionId))
            await client.CloseSessionAsync(externalSessionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task<AcpJsonRpcClient> EnsureClientAsync(
        string workingDirectory,
        bool sandbox,
        IReadOnlyList<string>? additionalDirs,
        IReadOnlyDictionary<string, string>? slotEnvironment,
        CancellationToken cancellationToken)
    {
        if (slotEnvironment == null && _client is { HasExited: false } existing &&
            string.Equals(_activeWorkingDirectory, workingDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
            _activeSandbox == sandbox)
        {
            return existing;
        }
        if (_client is { } stale)
        {
            _client = null;
            await stale.DisposeAsync().ConfigureAwait(false);
        }
        _executable ??= !string.IsNullOrWhiteSpace(_explicitExecutable) && File.Exists(_explicitExecutable)
            ? Path.GetFullPath(_explicitExecutable)
            : AntigravityLocator.FindExecutable();
        if (_executable is null)
            throw new FileNotFoundException($"未找到官方 agy CLI。请安装 Antigravity CLI 或设置 {AntigravityLocator.ExecutableEnvVar}。");

        var args = new List<string> { "acp", "--stdio", "--process-per-session" };
        if (sandbox) args.Add("--sandbox");
        if (_disableTelemetry) args.Add("--disable-telemetry");
        if (additionalDirs is { Count: > 0 })
        {
            foreach (var dir in additionalDirs)
                if (!string.IsNullOrWhiteSpace(dir)) args.AddRange(["--add-dir", dir]);
        }

        var env = new Dictionary<string, string>
        {
            ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true",
        };
        if (slotEnvironment != null)
            foreach (var key in new[] { "FUMO_PORT_START", "FUMO_PORT_END" })
                if (slotEnvironment.TryGetValue(key, out var value)) env[key] = value;
        var client = AcpJsonRpcClient.Start(new AcpClientOptions(
            _executable,
            args,
            workingDirectory,
            EnvironmentVariables: env,
            ClientName: "fufucode-labmem") { OwnProcessTree = slotEnvironment != null });
        try
        {
            _init = await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            _client = client;
            _activeWorkingDirectory = workingDirectory;
            _activeSandbox = sandbox;
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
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
