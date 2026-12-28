using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>
/// 她所处的环境。整代不变的部分（所在的地方）进前缀；会变的部分（此刻）前缀放一份，
/// 之后每次醒来前比对，变了才在输入前补一句，没变就什么都不加。
/// </summary>
public static class MindEnvironment
{
    public const string SectionIdPlace = "amadeus:place";
    public const string SectionIdScene = "amadeus:scene";

    /// <summary>宿主没有提供所在地方时的兜底：只说这台机器本身。</summary>
    public static string DescribeMachine()
    {
        var offset = DateTimeOffset.Now.Offset;
        var zone = $"UTC{(offset < TimeSpan.Zero ? "-" : "+")}{offset.Duration().ToString(offset.Minutes == 0 ? "%h" : @"h\:mm", CultureInfo.InvariantCulture)}";
        return $"这台电脑叫 {Environment.MachineName}，{RuntimeInformation.OSDescription.Trim()}，时区 {zone}。";
    }

    /// <summary>与上下文里最近一次告诉她的「此刻」比对，返回差量注记；没有变化返回 null。</summary>
    public static PureAgentMessage? SceneDelta(IReadOnlyList<PureAgentMessage> history, string? scene) =>
        string.IsNullOrWhiteSpace(scene)
            ? null
            : PromptSectionEngine.DiffAndBuildTailNote(
                PromptSectionEngine.ReplayActiveSections(history),
                [Scene(scene, PromptSectionPhase.Live)],
                removableLiveIds: new HashSet<string>());

    internal static PromptSection Scene(string scene, PromptSectionPhase phase) =>
        new(SectionIdScene, scene.Trim(), PromptTrustRing.Workspace, phase, DisplayTitle: "此刻");
}
