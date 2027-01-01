using Fumo;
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
        if (kernel.Workspace is WorkspaceTimeline { HasActiveForegroundCommand: true })
            throw new InvalidOperationException("当前工作区存在前台命令执行，请等待结束后再迁出或停泊主体。");

        var snapshot = kernel.DetachMind(participantId, handle, goal, SessionId);
        PersistHistory(persistEmpty: true);
        return snapshot;
    }

    /// <summary>在目标 FUMO 原生会话接纳游牧主体思维快照（使用目标项目前缀与权限，不硬灌目标旧历史，并独立落地图片资产）。</summary>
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

        // 将跨会话迁入的图片资产独立外部化到目标会话自己的 .assets/ 目录，确保源会话删除后图片依然可读。
        var localizedSnapshot = LocalizeSnapshotImages(snapshot, _persistFilePath);
        var isFreshRoom = kernel.Events.Count == 0;

        InvalidateStablePrefix();
        var prefix = kernel.GenerationPrefix?.Invoke();
        var entry = kernel.AdoptMind(localizedSnapshot, prefix, arrivalNotice);

        // 仅在全新空房间且目标策略未锁定时沿用主体先前的思考强度偏好；既有房间尊重房间自身选择。
        if (isFreshRoom &&
            !string.IsNullOrWhiteSpace(localizedSnapshot.ReasoningEffort) &&
            Governance?.FindEntry("session.thinking")?.Locked != true)
        {
            SetThinkingLevel(localizedSnapshot.ReasoningEffort);
        }

        PersistHistory(persistEmpty: true);
        return entry;
    }

    private static ParticipantMindSnapshot LocalizeSnapshotImages(ParticipantMindSnapshot snapshot, string? destSessionFile)
    {
        if (string.IsNullOrWhiteSpace(destSessionFile) || snapshot.ContextView.Count == 0)
            return snapshot;

        var changed = false;
        var localized = new PureAgentMessage[snapshot.ContextView.Count];
        for (var i = 0; i < snapshot.ContextView.Count; i++)
        {
            var msg = snapshot.ContextView[i];
            if (msg.Images is not { Count: > 0 } images)
            {
                localized[i] = msg;
                continue;
            }
            var mappedImages = new PureImageAttachment[images.Count];
            var msgChanged = false;
            for (var j = 0; j < images.Count; j++)
            {
                var img = images[j];
                var base64 = SessionImageStore.Resolve(img);
                if (!string.IsNullOrEmpty(base64))
                {
                    var savedPath = SessionImageStore.Save(destSessionFile, base64, img.MimeType);
                    if (!string.IsNullOrEmpty(savedPath) &&
                        (!string.Equals(savedPath, img.FilePath, PlatformFs.PathComparison) || !string.IsNullOrEmpty(img.Base64Data)))
                    {
                        mappedImages[j] = img with { Base64Data = string.Empty, FilePath = savedPath };
                        msgChanged = true;
                        continue;
                    }
                }
                mappedImages[j] = img;
            }
            if (msgChanged)
            {
                localized[i] = msg with { Images = mappedImages };
                changed = true;
            }
            else
            {
                localized[i] = msg;
            }
        }
        return changed ? snapshot with { ContextView = localized } : snapshot;
    }
}
