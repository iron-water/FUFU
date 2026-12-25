namespace FuFuCode.Fufu.Im;

public sealed record ImMessage(string Platform, string ConversationId, string SenderId, string MessageId,
    string Text, string? ReplyToId = null);

public interface IImAdapter
{
    string Platform { get; }
    Task RunAsync(Func<ImMessage, CancellationToken, Task> onMessage, CancellationToken ct);
    Task SendAsync(ImMessage message, string text, CancellationToken ct);
}

public sealed class ImChannelOptions
{
    public bool Enabled { get; set; }
    public Dictionary<string, string> Settings { get; set; } = new();
    public List<string> AllowedSenders { get; set; } = [];
}
