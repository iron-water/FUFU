using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Fumo.Acp;

/// <summary>ACP 协议子进程启动配置（仅走官方未修改 CLI 的 stdio JSON-RPC 2.0 通道）。</summary>
public sealed record AcpClientOptions(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string>? EnvironmentVariables = null,
    string ClientName = "fufucode",
    string ClientVersion = "1.0.0",
    TimeSpan? RequestTimeout = null,
    TimeSpan? ShutdownTimeout = null)
{
    public bool OwnProcessTree { get; init; }
}

public sealed class AcpProtocolException : Exception
{
    public int? ErrorCode { get; }
    public string? RawData { get; }

    public AcpProtocolException(string message, int? errorCode = null, string? rawData = null, Exception? inner = null)
        : base(message, inner)
    {
        ErrorCode = errorCode;
        RawData = rawData;
    }
}

public sealed record AcpConfigOptionValue(
    string Value,
    string? Name = null,
    string? Description = null);

public sealed record AcpConfigOption(
    string Id,
    string? Name,
    string? Category,
    string? Type,
    string? CurrentValue,
    IReadOnlyList<AcpConfigOptionValue> Values);

public sealed record AcpSessionSummary(
    string SessionId,
    string? Cwd,
    string? Title = null);

public sealed record AcpSessionListResult(
    IReadOnlyList<AcpSessionSummary> Sessions,
    string? NextCursor);

public sealed record AcpInitializeResult(
    int ProtocolVersion,
    string? AgentName,
    string? AgentVersion,
    bool SupportsLoadSession,
    bool SupportsResume,
    bool SupportsClose,
    bool SupportsAdditionalDirectories,
    JsonElement? AgentMeta,
    IReadOnlyList<ExternalAgentAuthMethod> AuthMethods,
    JsonElement Raw)
{
    public bool SupportsListSessions { get; init; }
    public bool SupportsFork { get; init; }
    public bool SupportsDelete { get; init; }
    public bool SupportsConfigOptions { get; init; }
    public bool SupportsHttpMcp { get; init; }
    public bool SupportsSseMcp { get; init; }
    public bool SupportsAcpMcp { get; init; }
    public bool SupportsSteering { get; init; }
    public bool SupportsImagePrompt { get; init; }
    public bool SupportsEmbeddedContext { get; init; }
}

public sealed record AcpSessionInfo(
    string SessionId,
    string? CurrentModel,
    string? CurrentMode,
    JsonElement Raw)
{
    public IReadOnlyList<AcpConfigOption> ConfigOptions { get; init; } = [];
}

public sealed record AcpPromptOutcome(
    string? StopReason,
    ExternalAgentUsage? Usage,
    JsonElement Raw);

/// <summary>
/// 供应商无关的 Agent Client Protocol（ACP）stdio JSON-RPC 2.0 客户端。
/// 单写者 stdin、有界 stderr 环、请求/通知/双向审批回调分离、退出前整树回收。
/// 适用于 `agy acp --stdio` 及未来任意 ACP 兼容 CLI。
/// </summary>
public sealed class AcpJsonRpcClient : IAsyncDisposable
{
    private const int StderrTailLimit = 64 * 1024;
    private readonly ExternalAgentProcess _process;
    private readonly AcpClientOptions _options;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<long, (string Method, TaskCompletionSource<JsonElement> Waiter)> _pending = new();
    private readonly StringBuilder _stderr = new();
    private readonly Lock _stderrLock = new();
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly Task _exitTask;
    private long _nextId;
    private Exception? _failure;
    private int _disposed;
    private volatile Action<string, JsonElement>? _notificationHandler;
    private volatile Func<ExternalAgentPermissionRequest, CancellationToken, Task<ExternalAgentPermissionDecision>>? _permissionHandler;
    private readonly CancellationTokenSource _lifetime = new();

    public string StderrTail { get { lock (_stderrLock) return _stderr.ToString(); } }
    public bool HasExited => _process.HasExited;
    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;
    public int ProcessId => _process.Id;

    private AcpJsonRpcClient(ExternalAgentProcess process, AcpClientOptions options)
    {
        _process = process;
        _options = options;
        _stdoutTask = Task.Run(ReadStdoutAsync);
        _stderrTask = Task.Run(ReadStderrAsync);
        _exitTask = Task.Run(WatchExitAsync);
    }

    public static AcpJsonRpcClient Start(AcpClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ExecutablePath))
            throw new ArgumentException("缺少 ACP 可执行文件路径。", nameof(options));
        if (!File.Exists(options.ExecutablePath))
            throw new FileNotFoundException("ACP 可执行文件不存在。", options.ExecutablePath);
        if (!Directory.Exists(options.WorkingDirectory))
            throw new DirectoryNotFoundException($"ACP 工作目录不存在：{options.WorkingDirectory}");

        var (file, args) = ResolveLaunch(options.ExecutablePath, options.Arguments);
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = options.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (options.EnvironmentVariables is { } env)
        {
            foreach (var (key, value) in env)
            {
                if (!string.IsNullOrEmpty(key)) start.Environment[key] = value;
            }
        }
        ExternalAgentProcess? process = null;
        try
        {
            process = ExternalAgentProcess.Start(start, options.OwnProcessTree);
            return new AcpJsonRpcClient(process, options);
        }
        catch (Exception ex)
        {
            process?.Dispose();
            throw new AcpProtocolException($"无法启动 ACP 进程：{ex.Message}", inner: ex);
        }
    }

    /// <summary>拦截 Windows .cmd/.bat shim 的换行/NUL 注入；对标准 npm node shim 直接解析为 node.exe，避开 cmd.exe 8191 字符 PATH 截断与转义风险。</summary>
    private static (string File, IReadOnlyList<string> Args) ResolveLaunch(string executablePath, IReadOnlyList<string> arguments)
    {
        if (executablePath.IndexOfAny(['\0', '\r', '\n']) >= 0)
            throw new ArgumentException("ACP 可执行文件路径包含非法控制字符。");
        foreach (var arg in arguments)
            if (arg.IndexOfAny(['\0', '\r', '\n']) >= 0)
                throw new ArgumentException("ACP 参数包含非法控制字符。");

        if (OperatingSystem.IsWindows() &&
            (executablePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             executablePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            if (TryResolveNpmNodeShim(executablePath, out var nodeExe, out var scriptPath))
                return (nodeExe, [scriptPath, .. arguments]);
            var comSpec = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            return (comSpec, ["/d", "/s", "/c", executablePath, .. arguments]);
        }
        return (executablePath, arguments);
    }

    private static bool TryResolveNpmNodeShim(string shimPath, out string nodeExe, out string scriptPath)
    {
        nodeExe = "";
        scriptPath = "";
        try
        {
            var info = new FileInfo(shimPath);
            if (!info.Exists || info.Length > 16 * 1024) return false;
            var content = File.ReadAllText(shimPath);
            if (!content.Contains("\"_prog=node\"", StringComparison.OrdinalIgnoreCase) &&
                !content.Contains("_prog=node", StringComparison.OrdinalIgnoreCase))
                return false;
            var match = System.Text.RegularExpressions.Regex.Match(
                content,
                "\"%_prog%\"\\s+\"%dp0%\\\\([^\"\\r\\n\\0]+\\.(?:m|c)?js)\"\\s+%\\*",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!match.Success) return false;
            var shimDir = Path.GetFullPath(Path.GetDirectoryName(shimPath)!);
            var shimDirPrefix = shimDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var candidateScript = Path.GetFullPath(Path.Combine(shimDir, match.Groups[1].Value));
            if (!candidateScript.StartsWith(shimDirPrefix, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(candidateScript) ||
                candidateScript.IndexOfAny(['\0', '\r', '\n']) >= 0)
                return false;
            var resolvedNode = FindNodeExecutable(shimDir);
            if (resolvedNode is null) return false;
            nodeExe = resolvedNode;
            scriptPath = candidateScript;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? FindNodeExecutable(string shimDir)
    {
        var beside = Path.Combine(shimDir, "node.exe");
        if (File.Exists(beside)) return Path.GetFullPath(beside);
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var rawDir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (dir.Length == 0) continue;
            var candidate = Path.Combine(dir, "node.exe");
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            var fallback = Path.Combine(programFiles, "nodejs", "node.exe");
            if (File.Exists(fallback)) return Path.GetFullPath(fallback);
        }
        return null;
    }

    public void SetHandlers(
        Action<string, JsonElement>? onNotification,
        Func<ExternalAgentPermissionRequest, CancellationToken, Task<ExternalAgentPermissionDecision>>? onPermission)
    {
        _notificationHandler = onNotification;
        _permissionHandler = onPermission;
    }

    public async Task<AcpInitializeResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject
        {
            ["protocolVersion"] = 1,
            ["clientCapabilities"] = new JsonObject
            {
                ["fs"] = new JsonObject { ["readTextFile"] = false, ["writeTextFile"] = false },
                ["terminal"] = false,
            },
            ["clientInfo"] = new JsonObject
            {
                ["name"] = _options.ClientName,
                ["version"] = _options.ClientVersion,
            },
        };
        var raw = await RequestAsync("initialize", payload, _options.RequestTimeout ?? TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        var caps = raw.TryGetProperty("agentCapabilities", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var sessCaps = TryObject(caps, "sessionCapabilities") ?? TryObject(caps, "session_capabilities");
        var mcpCaps = TryObject(caps, "mcpCapabilities") ?? TryObject(caps, "mcp_capabilities");
        var promptCaps = TryObject(caps, "promptCapabilities") ?? TryObject(caps, "prompt_capabilities");
        var meta = TryObject(caps, "_meta");
        var rootMeta = TryObject(raw, "_meta");
        var steering = TryObject(rootMeta, "steering") ?? TryObject(meta, "steering");
        var agentInfo = TryObject(raw, "agentInfo");

        var authMethods = new List<ExternalAgentAuthMethod>();
        if (raw.TryGetProperty("authMethods", out var methods) && methods.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in methods.EnumerateArray())
            {
                var id = OptionalString(item, "id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                authMethods.Add(new(id, OptionalString(item, "name") ?? id, OptionalString(item, "description")));
            }
        }

        return new AcpInitializeResult(
            ProtocolVersion: OptionalInt(raw, "protocolVersion") ?? 1,
            AgentName: OptionalString(agentInfo, "name"),
            AgentVersion: OptionalString(agentInfo, "version"),
            SupportsLoadSession: OptionalBool(caps, "loadSession") == true || OptionalBool(caps, "load_session") == true || HasProperty(sessCaps, "load"),
            SupportsResume: HasProperty(sessCaps, "resume"),
            SupportsClose: HasProperty(sessCaps, "close"),
            SupportsAdditionalDirectories: HasProperty(sessCaps, "additionalDirectories"),
            AgentMeta: meta?.Clone(),
            AuthMethods: authMethods,
            Raw: raw.Clone())
        {
            SupportsListSessions = HasProperty(sessCaps, "list"),
            SupportsFork = HasProperty(sessCaps, "fork"),
            SupportsDelete = HasProperty(sessCaps, "delete"),
            SupportsConfigOptions = HasProperty(sessCaps, "options"),
            SupportsHttpMcp = OptionalBool(mcpCaps, "http") == true,
            SupportsSseMcp = OptionalBool(mcpCaps, "sse") == true,
            SupportsAcpMcp = OptionalBool(mcpCaps, "acp") == true,
            SupportsSteering = OptionalBool(steering, "supported") == true,
            SupportsImagePrompt = OptionalBool(promptCaps, "image") == true,
            SupportsEmbeddedContext = OptionalBool(promptCaps, "embeddedContext") == true,
        };
    }

    public async Task<AcpSessionInfo> NewSessionAsync(
        string workingDirectory,
        IReadOnlyList<ExternalMcpServerSpec>? mcpServers = null,
        IReadOnlyList<string>? additionalDirs = null,
        JsonObject? meta = null,
        CancellationToken cancellationToken = default)
    {
        var payload = BuildSessionParams(workingDirectory, mcpServers, additionalDirs, meta);
        var raw = await RequestAsync("session/new", payload, _options.RequestTimeout ?? TimeSpan.FromSeconds(45), cancellationToken)
            .ConfigureAwait(false);
        return ParseSessionInfo(raw);
    }

    public async Task<AcpSessionInfo> LoadSessionAsync(
        string sessionId,
        string workingDirectory,
        IReadOnlyList<ExternalMcpServerSpec>? mcpServers = null,
        IReadOnlyList<string>? additionalDirs = null,
        JsonObject? meta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var payload = BuildSessionParams(workingDirectory, mcpServers, additionalDirs, meta);
        payload["sessionId"] = sessionId;
        var raw = await RequestAsync("session/load", payload, _options.RequestTimeout ?? TimeSpan.FromSeconds(45), cancellationToken)
            .ConfigureAwait(false);
        return ParseSessionInfo(raw, fallbackSessionId: sessionId);
    }

    public async Task<AcpSessionInfo> ResumeSessionAsync(
        string sessionId,
        string workingDirectory,
        IReadOnlyList<ExternalMcpServerSpec>? mcpServers = null,
        IReadOnlyList<string>? additionalDirs = null,
        JsonObject? meta = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var payload = BuildSessionParams(workingDirectory, mcpServers, additionalDirs, meta);
        payload["sessionId"] = sessionId;
        var raw = await RequestAsync("session/resume", payload, _options.RequestTimeout ?? TimeSpan.FromSeconds(45), cancellationToken)
            .ConfigureAwait(false);
        return ParseSessionInfo(raw, fallbackSessionId: sessionId);
    }

    public async Task<AcpSessionListResult> ListSessionsAsync(
        string? workingDirectory = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var payload = new JsonObject();
        if (!string.IsNullOrWhiteSpace(workingDirectory)) payload["cwd"] = workingDirectory;
        if (!string.IsNullOrWhiteSpace(cursor)) payload["cursor"] = cursor;
        var raw = await RequestAsync("session/list", payload, _options.RequestTimeout ?? TimeSpan.FromSeconds(30), cancellationToken)
            .ConfigureAwait(false);
        var items = new List<AcpSessionSummary>();
        if (raw.TryGetProperty("sessions", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var id = OptionalString(item, "sessionId") ?? OptionalString(item, "session_id");
                if (string.IsNullOrWhiteSpace(id)) continue;
                items.Add(new(id, OptionalString(item, "cwd"), OptionalString(item, "title")));
            }
        }
        return new AcpSessionListResult(items, OptionalString(raw, "nextCursor") ?? OptionalString(raw, "next_cursor"));
    }

    public async Task<IReadOnlyList<AcpConfigOption>> SetConfigOptionAsync(
        string sessionId,
        string configId,
        string value,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(configId);
        ArgumentNullException.ThrowIfNull(value);
        var raw = await RequestAsync("session/set_config_option",
            new JsonObject { ["sessionId"] = sessionId, ["configId"] = configId, ["value"] = value },
            _options.RequestTimeout ?? TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
        return ParseConfigOptions(raw);
    }

    public async Task<AcpPromptOutcome> PromptAsync(
        string sessionId,
        string promptText,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(promptText);
        var payload = new JsonObject
        {
            ["sessionId"] = sessionId,
            ["prompt"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = promptText }),
        };
        var raw = await RequestAsync("session/prompt", payload, timeout, cancellationToken).ConfigureAwait(false);
        return new AcpPromptOutcome(
            StopReason: OptionalString(raw, "stopReason") ?? OptionalString(raw, "stop_reason"),
            Usage: ParseUsage(raw),
            Raw: raw.Clone());
    }

    public Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId }, cancellationToken);
    }

    public async Task SetModelAsync(string sessionId, string modelId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        await RequestAsync("session/set_model",
            new JsonObject { ["sessionId"] = sessionId, ["modelId"] = modelId },
            _options.RequestTimeout ?? TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    public async Task SetModeAsync(string sessionId, string modeId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modeId);
        await RequestAsync("session/set_mode",
            new JsonObject { ["sessionId"] = sessionId, ["modeId"] = modeId },
            _options.RequestTimeout ?? TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
    }

    public async Task CloseSessionAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        await RequestAsync("session/close",
            new JsonObject { ["sessionId"] = sessionId },
            TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }

    private static JsonObject BuildSessionParams(
        string workingDirectory,
        IReadOnlyList<ExternalMcpServerSpec>? mcpServers,
        IReadOnlyList<string>? additionalDirs,
        JsonObject? meta)
    {
        var servers = new JsonArray();
        if (mcpServers is { Count: > 0 })
        {
            foreach (var server in mcpServers)
            {
                var args = new JsonArray();
                foreach (var arg in server.Args) args.Add(arg);
                var env = new JsonArray();
                if (server.Env is { Count: > 0 })
                {
                    foreach (var (name, value) in server.Env)
                        env.Add(new JsonObject { ["name"] = name, ["value"] = value });
                }
                servers.Add(new JsonObject
                {
                    ["name"] = server.Name,
                    ["command"] = server.Command,
                    ["args"] = args,
                    ["env"] = env,
                });
            }
        }
        var payload = new JsonObject
        {
            ["cwd"] = workingDirectory,
            ["mcpServers"] = servers,
        };
        if (additionalDirs is { Count: > 0 })
        {
            var dirs = new JsonArray();
            foreach (var dir in additionalDirs)
                if (!string.IsNullOrWhiteSpace(dir)) dirs.Add(dir);
            if (dirs.Count > 0) payload["additionalDirectories"] = dirs;
        }
        if (meta is { Count: > 0 })
        {
            payload["_meta"] = meta.DeepClone();
        }
        return payload;
    }

    private static AcpSessionInfo ParseSessionInfo(JsonElement raw, string? fallbackSessionId = null)
    {
        var sessionId = OptionalString(raw, "sessionId") ?? OptionalString(raw, "session_id") ?? fallbackSessionId;
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new AcpProtocolException("ACP 会话响应缺少 sessionId。");
        var models = TryObject(raw, "models");
        var modes = TryObject(raw, "modes");
        var configOptions = ParseConfigOptions(raw);
        var currentModel = OptionalString(models, "currentModelId") ?? OptionalString(models, "current_model_id")
            ?? OptionalString(raw, "model")
            ?? configOptions.FirstOrDefault(o => string.Equals(o.Id, "model", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Category, "model", StringComparison.OrdinalIgnoreCase))?.CurrentValue;
        var currentMode = OptionalString(modes, "currentModeId") ?? OptionalString(modes, "current_mode_id")
            ?? OptionalString(raw, "mode")
            ?? configOptions.FirstOrDefault(o => string.Equals(o.Id, "mode", StringComparison.OrdinalIgnoreCase)
                || string.Equals(o.Category, "mode", StringComparison.OrdinalIgnoreCase))?.CurrentValue;
        return new AcpSessionInfo(sessionId, currentModel, currentMode, raw.Clone())
        {
            ConfigOptions = configOptions,
        };
    }

    public static IReadOnlyList<AcpConfigOption> ParseConfigOptions(JsonElement raw)
    {
        if (raw.ValueKind != JsonValueKind.Object) return [];
        if (!raw.TryGetProperty("configOptions", out var arr) && !raw.TryGetProperty("config_options", out arr))
            return [];
        if (arr.ValueKind != JsonValueKind.Array) return [];
        var result = new List<AcpConfigOption>();
        foreach (var item in arr.EnumerateArray())
        {
            var id = OptionalString(item, "id");
            if (string.IsNullOrWhiteSpace(id)) continue;
            var values = new List<AcpConfigOptionValue>();
            if (item.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                CollectConfigOptionValues(opts, values);
            result.Add(new AcpConfigOption(
                id,
                OptionalString(item, "name"),
                OptionalString(item, "category"),
                OptionalString(item, "type"),
                OptionalString(item, "currentValue") ?? OptionalString(item, "current_value"),
                values));
        }
        return result;
    }

    private static void CollectConfigOptionValues(JsonElement array, List<AcpConfigOptionValue> target)
    {
        foreach (var entry in array.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (entry.TryGetProperty("options", out var grouped) && grouped.ValueKind == JsonValueKind.Array)
            {
                CollectConfigOptionValues(grouped, target);
                continue;
            }
            var val = OptionalString(entry, "value");
            if (val is null) continue;
            target.Add(new AcpConfigOptionValue(val, OptionalString(entry, "name"), OptionalString(entry, "description")));
        }
    }

    /// <summary>解析 ACP session/update 通知为统一 ExternalAgentEvent（忽略未知扩展帧）。</summary>
    public static ExternalAgentEvent? MapSessionUpdate(JsonElement paramsElement)
    {
        var update = TryObject(paramsElement, "update") ?? paramsElement;
        var kind = OptionalString(update, "sessionUpdate") ?? OptionalString(update, "session_update") ?? OptionalString(update, "type");
        if (string.IsNullOrWhiteSpace(kind)) return null;
        switch (kind)
        {
            case "agent_message_chunk":
            {
                var text = ExtractChunkText(update);
                return string.IsNullOrEmpty(text) ? null : new ExternalAgentEvent.TextDelta(text);
            }
            case "agent_thought_chunk":
            {
                var text = ExtractChunkText(update);
                return string.IsNullOrEmpty(text) ? null : new ExternalAgentEvent.ThinkingDelta(text);
            }
            case "tool_call":
            case "tool_call_update":
            {
                var callId = OptionalString(update, "toolCallId") ?? OptionalString(update, "tool_call_id") ?? "";
                var title = OptionalString(update, "title") ?? OptionalString(update, "name") ?? "tool";
                var status = OptionalString(update, "status") ?? "running";
                var output = ExtractToolOutput(update);
                return new ExternalAgentEvent.ToolCallUpdated(callId, title, status, output);
            }
            case "current_mode_update":
            {
                var mode = OptionalString(update, "currentModeId") ?? OptionalString(update, "current_mode_id") ?? OptionalString(update, "mode");
                return string.IsNullOrWhiteSpace(mode) ? null : new ExternalAgentEvent.ModeChanged(mode);
            }
            case "usage_update":
            {
                var usage = ParseUsage(update);
                return usage is null ? null : new ExternalAgentEvent.UsageUpdated(usage);
            }
            default:
                return null;
        }
    }

    public static ExternalAgentUsage? ParseUsage(JsonElement obj)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        var usage = obj.TryGetProperty("usage", out var nested) && nested.ValueKind == JsonValueKind.Object ? nested : obj;
        var input = OptionalLong(usage, "inputTokens") ?? OptionalLong(usage, "input_tokens");
        var output = OptionalLong(usage, "outputTokens") ?? OptionalLong(usage, "output_tokens");
        var cached = OptionalLong(usage, "cachedTokens") ?? OptionalLong(usage, "cached_tokens")
            ?? OptionalLong(usage, "cachedReadTokens") ?? OptionalLong(usage, "cache_read_input_tokens");
        var total = OptionalLong(usage, "totalTokens") ?? OptionalLong(usage, "total_tokens");
        if (input is null && output is null && cached is null && total is null) return null;
        return new ExternalAgentUsage(input, output, cached, total);
    }

    private async Task<JsonElement> RequestAsync(string method, JsonObject paramsObject, TimeSpan? timeout, CancellationToken cancellationToken)
    {
        if (_failure is { } failed) throw new AcpProtocolException($"ACP 连接已断开：{failed.Message}", inner: failed);
        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = (method, tcs);
        try
        {
            var envelope = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["method"] = method,
                ["params"] = paramsObject,
            };
            await WriteLineAsync(envelope.ToJsonString(), cancellationToken).ConfigureAwait(false);
            if (timeout is { } limit && limit > TimeSpan.Zero)
                return await tcs.Task.WaitAsync(limit, cancellationToken).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private Task NotifyAsync(string method, JsonObject paramsObject, CancellationToken cancellationToken)
    {
        if (_failure is { } failed) throw new AcpProtocolException($"ACP 连接已断开：{failed.Message}", inner: failed);
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = paramsObject,
        };
        return WriteLineAsync(envelope.ToJsonString(), cancellationToken);
    }

    private async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_failure is { } failed) throw new AcpProtocolException($"ACP 连接已断开：{failed.Message}", inner: failed);
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            await _process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _process.StandardInput.BaseStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw new AcpProtocolException($"ACP 写入失败：{ex.Message}", inner: ex);
        }
        finally { _writeGate.Release(); }
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync(_lifetime.Token).ConfigureAwait(false)) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonDocument doc;
                try { doc = JsonDocument.Parse(line); }
                catch (JsonException) { continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;
                    var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind is JsonValueKind.Number or JsonValueKind.String;

                    if (hasMethod && hasId)
                    {
                        var requestId = idProp.Clone();
                        var method = methodProp.GetString()!;
                        var paramEl = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                        _ = Task.Run(() => HandleServerRequestAsync(requestId, method, paramEl));
                        continue;
                    }
                    if (hasMethod)
                    {
                        var method = methodProp.GetString()!;
                        var paramEl = root.TryGetProperty("params", out var p) ? p.Clone() : default;
                        try { _notificationHandler?.Invoke(method, paramEl); }
                        catch { /* 观察者异常不得中断传输 */ }
                        continue;
                    }
                    if (hasId && idProp.ValueKind == JsonValueKind.Number && idProp.TryGetInt64(out var responseId) &&
                        _pending.TryRemove(responseId, out var entry))
                    {
                        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                        {
                            var code = OptionalInt(error, "code");
                            var message = OptionalString(error, "message") ?? "ACP error";
                            var data = error.TryGetProperty("data", out var d) ? d.GetRawText() : null;
                            entry.Waiter.TrySetException(new AcpProtocolException(message, code, data));
                        }
                        else if (root.TryGetProperty("result", out var result))
                        {
                            entry.Waiter.TrySetResult(result.Clone());
                        }
                        else
                        {
                            entry.Waiter.TrySetResult(default);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) { Fail(ex); }
    }

    private async Task HandleServerRequestAsync(JsonElement requestId, string method, JsonElement paramEl)
    {
        try
        {
            if (method == "session/request_permission")
            {
                var decision = await DispatchPermissionAsync(paramEl).ConfigureAwait(false);
                var outcome = decision.Allow && !string.IsNullOrWhiteSpace(decision.OptionId)
                    ? new JsonObject { ["outcome"] = "selected", ["optionId"] = decision.OptionId }
                    : new JsonObject { ["outcome"] = "cancelled" };
                await SendResponseAsync(requestId, new JsonObject { ["outcome"] = outcome }).ConfigureAwait(false);
                return;
            }
            await SendErrorAsync(requestId, -32601, $"Unsupported ACP client method: {method}").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { await SendErrorAsync(requestId, -32000, ex.Message).ConfigureAwait(false); }
            catch { /* 连接已关闭 */ }
        }
    }

    private async Task<ExternalAgentPermissionDecision> DispatchPermissionAsync(JsonElement paramEl)
    {
        var handler = _permissionHandler;
        if (handler is null) return ExternalAgentPermissionDecision.Deny;
        var sessionId = OptionalString(paramEl, "sessionId") ?? OptionalString(paramEl, "session_id") ?? "";
        var toolCall = TryObject(paramEl, "toolCall") ?? TryObject(paramEl, "tool_call");
        var toolCallId = OptionalString(toolCall, "toolCallId") ?? OptionalString(toolCall, "tool_call_id");
        var title = OptionalString(toolCall, "title") ?? OptionalString(toolCall, "name") ?? "tool";
        var kind = OptionalString(toolCall, "kind");
        var rawInput = toolCall is { ValueKind: JsonValueKind.Object } tc && tc.TryGetProperty("rawInput", out var ri)
            ? ri.GetRawText() : null;
        var options = new List<ExternalAgentPermissionOption>();
        if (paramEl.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
        {
            foreach (var opt in opts.EnumerateArray())
            {
                var optionId = OptionalString(opt, "optionId") ?? OptionalString(opt, "option_id");
                if (string.IsNullOrWhiteSpace(optionId)) continue;
                options.Add(new(optionId, OptionalString(opt, "name") ?? optionId, OptionalString(opt, "kind")));
            }
        }
        var request = new ExternalAgentPermissionRequest(sessionId, toolCallId, title, kind, rawInput, options);
        return await handler(request, _lifetime.Token).ConfigureAwait(false);
    }

    private Task SendResponseAsync(JsonElement requestId, JsonObject result)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(requestId.GetRawText()),
            ["result"] = result,
        };
        return WriteLineAsync(envelope.ToJsonString(), _lifetime.Token);
    }

    private Task SendErrorAsync(JsonElement requestId, int code, string message)
    {
        var envelope = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(requestId.GetRawText()),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };
        return WriteLineAsync(envelope.ToJsonString(), _lifetime.Token);
    }

    private async Task ReadStderrAsync()
    {
        var chars = new char[4096];
        try
        {
            int count;
            while ((count = await _process.StandardError.ReadAsync(chars, _lifetime.Token).ConfigureAwait(false)) > 0)
            {
                lock (_stderrLock)
                {
                    _stderr.Append(chars, 0, count);
                    if (_stderr.Length > StderrTailLimit)
                        _stderr.Remove(0, _stderr.Length - StderrTailLimit);
                }
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch { /* 进程退出后流结束 */ }
    }

    private async Task WatchExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(_stdoutTask, _stderrTask).ConfigureAwait(false);
            var tail = StderrTail.Trim();
            var message = string.IsNullOrWhiteSpace(tail)
                ? $"ACP 进程已退出（退出码 {_process.ExitCode}）。"
                : $"ACP 进程已退出（退出码 {_process.ExitCode}）：{tail}";
            Fail(new AcpProtocolException(message));
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref _failure, error, null) is not null) return;
        foreach (var (id, _) in _pending)
        {
            if (_pending.TryRemove(id, out var entry))
                entry.Waiter.TrySetException(error);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _lifetime.CancelAsync().ConfigureAwait(false);
        try { _process.StandardInput.Close(); } catch { }
        var wait = _options.ShutdownTimeout ?? TimeSpan.FromSeconds(5);
        try
        {
            await _process.WaitForExitAsync().WaitAsync(wait).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _process.KillTree();
            await _process.WaitForExitAsync().WaitAsync(wait).ConfigureAwait(false);
        }
        finally { if (_options.OwnProcessTree) _process.KillTree(); }
        Fail(new AcpProtocolException("ACP 客户端已关闭。"));
        try { await _exitTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        _process.Dispose();
        _writeGate.Dispose();
        _lifetime.Dispose();
    }

    private static string? ExtractChunkText(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content))
        {
            if (content.ValueKind == JsonValueKind.Object) return OptionalString(content, "text");
            if (content.ValueKind == JsonValueKind.String) return content.GetString();
        }
        return OptionalString(update, "text");
    }

    private static string? ExtractToolOutput(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<string>();
            foreach (var item in content.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var inner = TryObject(item, "content");
                var text = OptionalString(inner, "text") ?? OptionalString(item, "text");
                if (!string.IsNullOrEmpty(text)) parts.Add(text);
            }
            if (parts.Count > 0) return string.Join("\n", parts);
        }
        return OptionalString(update, "output");
    }

    private static JsonElement? TryObject(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.Object } obj ? TryObject(obj, name) : null;

    private static JsonElement? TryObject(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value : null;

    private static bool HasProperty(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out _);

    private static string? OptionalString(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.Object } obj ? OptionalString(obj, name) : null;

    private static string? OptionalString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool? OptionalBool(JsonElement? el, string name) =>
        el is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(name, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean() : null;

    private static int? OptionalInt(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n)
            ? n : null;

    private static long? OptionalLong(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n)
            ? n : null;
}
