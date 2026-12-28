using Amadeus.Mind;

namespace Amadeus.Host;

/// <summary>通用 IM 通道抽象；以后接 QQ、飞书只需新增一个实现。</summary>
public interface IChatChannel : IAsyncDisposable
{
    IAsyncEnumerable<ChatLine> ReceiveAsync(CancellationToken ct);
    Task SendAsync(ChatPlace place, string text, string? replyToId, CancellationToken ct);
    Task ShowTypingAsync(ChatPlace place, CancellationToken ct);
}

/// <summary>一条来自任意 IM 通道的归一化消息。</summary>
public sealed record ChatLine(
    string Id,
    ChatPlace Place,
    string SenderId,
    string SenderName,
    bool IsOwner,
    bool ToHer,
    string Text,
    DateTimeOffset At,
    string? ReplyToId);
