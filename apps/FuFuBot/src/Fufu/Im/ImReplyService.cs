using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fufu.Im;

/// <summary>
/// Text-only remote conversations. Intentionally bypasses NativeSessionFactory: that factory
/// discovers skills/MCP/subagents. Here there is no agent engine, dispatcher, approval, or memory API.
/// </summary>
public sealed class ImReplyService : IDisposable
{
    private const int MaxConversations = 128;
    private const int MaxHistoryMessages = 12;
    private const int MaxReplyLength = 8_000;
    private const string SystemPrompt = "你是 FUFU 的远程文字聊天助手。此渠道没有任何工具、文件访问、" +
        "命令执行、任务调度或本地记忆权限。不要声称执行了操作。桌面聊天和本地记忆不在此上下文中。";
    private readonly IPureModelClient? _client;
    private readonly string? _modelId;
    private readonly HttpClient? _ownedHttp;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<(string Platform, string Conversation, string Sender), History> _histories = [];

    /// <summary>Production settings snapshot; endpoint changes take effect on restart.</summary>
    public ImReplyService(AppSettingsStore settings)
    {
        var current = settings.Current;
        if (current.Endpoint is not { } endpoint) return;
        _modelId = string.IsNullOrWhiteSpace(endpoint.ModelId) ? current.SelectedModel : endpoint.ModelId;
        _ownedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(80) };
        _client = new OpenAiCompatibleModelClient(endpoint.BaseUrl,
            Environment.GetEnvironmentVariable(endpoint.ApiKeyEnvironmentVariable),
            _modelId ?? "", httpClient: _ownedHttp);
    }

    /// <summary>Offline-test seam. The caller owns the supplied client.</summary>
    public ImReplyService(IPureModelClient client, string? modelId = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _modelId = modelId;
    }

    public async Task<string> ReplyAsync(ImMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (string.IsNullOrWhiteSpace(message.Text) || message.Text.Length > ImHost.MaxTextLength)
            throw new ArgumentException("Invalid IM text", nameof(message));
        if (_client is null) return "FUFU 尚未配置模型端点，请在本机配置后重启。";
        // Globally serializes model calls, bounding concurrent model spending and history mutation.
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var key = (message.Platform, message.ConversationId, message.SenderId);
            if (!_histories.TryGetValue(key, out var history))
            {
                if (_histories.Count >= MaxConversations)
                    _histories.Remove(_histories.MinBy(pair => pair.Value.LastUsed).Key);
                _histories[key] = history = new History();
            }
            history.LastUsed = Environment.TickCount64;
            var user = new PureAgentMessage(PureAgentRole.User, message.Text);
            var messages = new List<PureAgentMessage> { new(PureAgentRole.System, SystemPrompt) };
            messages.AddRange(history.Messages);
            messages.Add(user);
            // Empty advertised capabilities, and no path to execute even a malicious unsolicited call.
            var response = await _client.GenerateAsync(new PureModelRequest(messages,
                Array.Empty<string>(), _modelId, ToolDefinitions: Array.Empty<PureToolDefinition>()), ct)
                .ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (response.ToolCalls is { Count: > 0 }) return "远程 IM 渠道不允许工具调用或修改本地记忆。";
            var text = response.Text?.Trim() ?? "";
            if (text.Length == 0) return "";
            if (text.Length > MaxReplyLength)
            {
                var length = char.IsHighSurrogate(text[MaxReplyLength - 1]) ? MaxReplyLength - 1 : MaxReplyLength;
                text = text[..length] + "\n[回复已截断]";
            }
            history.Messages.Add(user);
            history.Messages.Add(new PureAgentMessage(PureAgentRole.Assistant, text));
            while (history.Messages.Count > MaxHistoryMessages) history.Messages.RemoveRange(0, 2);
            return text;
        }
        finally { _gate.Release(); }
    }

    // Call after ImHost.StopAsync has drained/cancelled its tasks.
    public void Dispose() => _ownedHttp?.Dispose();

    private sealed class History
    {
        public long LastUsed { get; set; }
        public List<PureAgentMessage> Messages { get; } = [];
    }
}
