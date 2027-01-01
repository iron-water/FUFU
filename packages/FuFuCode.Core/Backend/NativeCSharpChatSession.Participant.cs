using Fumo.Kernel;
using FuFuCode.App.Abstractions;

namespace FuFuCode.Core.Backend;

public sealed partial class NativeCSharpChatSession
{
    /// <summary>当前活跃代渲染后的模型上下文窗口（反映压缩、回退与主体迁入视图，区别于房间全量原始转录 GetHistoryMessages）。</summary>
    public IReadOnlyList<PureAgentMessage> GetActiveContextView() => _engine.GetState().History ?? [];

    /// <summary>从当前 FUMO 原生会话安全剥离游牧主体的思维快照（原会话历史与检查点原地保留）。</summary>
    public ParticipantMindSnapshot DetachParticipantMind(
        string participantId,
        string? handle = null,
        string? goal = null)
    {
        if (_engine is not PureCSharpAgentEngine kernel)
            throw new NotSupportedException("仅 FUMO 原生会话支持游牧主体思维剥离。");
        lock (_gate)
        {
            if (_activity is SessionActivity.Running or SessionActivity.Retrying or SessionActivity.Cancelling)
                throw new InvalidOperationException("当前会话正在运行回合，请在安全点停机后再迁出或停泊主体。");
            if (_backgroundCommands.Count > 0)
                throw new InvalidOperationException("当前会话仍有运行中的后台命令，请等待或停止后再迁出或停泊主体。");
        }
        var snapshot = kernel.DetachMind(participantId, handle, goal, SessionId);
        PersistHistory(persistEmpty: true);
        return snapshot;
    }

    /// <summary>在目标 FUMO 原生会话接纳游牧主体思维快照（使用目标项目前缀与权限，不硬灌目标旧历史）。</summary>
    public KernelEvent AdoptParticipantMind(
        ParticipantMindSnapshot snapshot,
        string? arrivalNotice = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (_engine is not PureCSharpAgentEngine kernel)
            throw new NotSupportedException("仅 FUMO 原生会话支持游牧主体迁入。");
        lock (_gate)
        {
            if (_activity is SessionActivity.Running or SessionActivity.Retrying or SessionActivity.Cancelling)
                throw new InvalidOperationException("目标会话正在运行回合，不能中途迁入主体。");
        }

        InvalidateStablePrefix();
        var prefix = kernel.GenerationPrefix?.Invoke();
        var entry = kernel.AdoptMind(snapshot, prefix, arrivalNotice);
        PersistHistory(persistEmpty: true);
        return entry;
    }
}
