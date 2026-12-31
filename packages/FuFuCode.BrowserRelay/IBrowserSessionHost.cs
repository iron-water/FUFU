using FuFuCode.Core;
using Fumo.Kernel;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.BrowserRelay;

/// <summary>浏览器网关只借用宿主持有的会话。请求期间持有 Pin，事件订阅单独保活。</summary>
public interface IBrowserSessionHost
{
    Task<HostSessionInfo> CreateAsync(HostCreateArgs args, CancellationToken cancellationToken, bool focus);
    Task DeleteAsync(string sessionId);
    Task<HostForkResult> ForkAsync(HostForkArgs args, CancellationToken cancellationToken);
    Task<HostSwitchDirectoryResult> SwitchDirectoryAsync(HostSwitchDirectoryArgs args, CancellationToken cancellationToken);
    Task<(IBrowserSessionCommands Session, IDisposable Pin)> AcquireAsync(string sessionId, CancellationToken cancellationToken);
}

/// <summary>在同一宿主锁内读取消息、状态和对应的网关事件序号。</summary>
public sealed record BrowserSessionView(IReadOnlyList<ChatMessage> Messages, long Seq, HostSessionState? State = null);

/// <summary>同一条宿主会话的命令入口。生命周期结束时，网关必须丢弃这次装载的事件缓冲。</summary>
public interface IBrowserSessionCommands
{
    PersistentSession Session { get; }
    string Epoch { get; }
    CancellationToken Lifetime { get; }
    // 与时间线更新同锁。监听器只投递增量，不得反查聊天会话或执行 I/O。
    event Action<SessionEvent>? TimelineChanged;
    event Action<HostSessionState>? BrowserStateChanged;
    // 手机只接收失效信号。授权端另读宿主仍可应答的请求，不能直接使用浏览器的可见性判断。
    const string MobileClientPrefix = "mobile:";
    bool IsMobileTurn { get; }
    event Action? MobileUiChanged;
    IReadOnlyList<ExtensionUiRequest> ReadPendingMobileUi();
    BrowserSessionView ReadBrowserView(Func<long> readSequence);
    Task<IReadOnlyList<SessionForkPoint>> ForkPointsAsync(CancellationToken cancellationToken);
    IDisposable SubscribeBrowser();
    IDisposable SubscribeMobile(bool canApprove);
    Task SendAsync(string client, HostSendArgs args, CancellationToken admissionToken);
    Task<HostApprovalClosed> ApproveAsync(string client, string approvalId, string decision, CancellationToken cancellationToken);
    Task RespondDialogAsync(HostDialogArgs args, CancellationToken cancellationToken);
    Task SendBrowserAsync(HostSendArgs args);
    Task StopAsync();
    HostDequeued? DequeueLast();
    Task RenameAsync(string name, bool userSet, CancellationToken cancellationToken, bool clearUserSet = false);
    Task SetModeAsync(string mode, CancellationToken cancellationToken);
    IReadOnlyList<SessionDirectoryBinding> SetDirectories(IReadOnlyList<SessionDirectoryBinding> directories);
    SessionDirectoryBinding AddDirectory(string path, SessionDirectoryAccess access = SessionDirectoryAccess.ReadWrite, string? alias = null);
    bool RemoveDirectory(string pathOrAlias);
    Task SetModelAsync(string model, string? thinking, CancellationToken cancellationToken);
    Task SetThinkingAsync(string level, CancellationToken cancellationToken);
    Task<string> CompactAsync(bool aggressive, CancellationToken cancellationToken);
}
