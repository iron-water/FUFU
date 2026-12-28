using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>一条不可变的换代交接记录（一旦写完永不修改、永不合并）。</summary>
public sealed record HandoverRecord(
    long Sequence,
    long Generation,
    DateTimeOffset Timestamp,
    string Text);

/// <summary>
/// 管理换代交接事件（Kind = "handover"）：
/// - 换代前借用当前代前缀通过 ForkAsync 写出，命中同一份 KV 缓存；
/// - 写完后永不改写、永不把旧交接合并成新交接；
/// - 新一代前缀只放最近 N 份（默认 3 份），更早的靠浮现与回想。
/// </summary>
public static class HandoverStore
{
    public const string EventKind = "handover";

    public const string DefaultHandoverInstruction =
        "这一代对话即将结束并切换至新一代。请用你自己的话写一份简短交接，只写这一代里发生了什么、没说完的话题和你自己的判断；" +
        "不要重复或合并更早的交接，不要写成客服或工程报告，不要使用 <say> 标签。写完后这份交接不会再被改写。";

    public static IReadOnlyList<HandoverRecord> ReadAll(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var list = new List<HandoverRecord>();
        foreach (var entry in log.Read())
        {
            if (entry.Kind != EventKind || string.IsNullOrWhiteSpace(entry.Detail)) continue;
            list.Add(new HandoverRecord(
                entry.Sequence,
                entry.Generation,
                entry.Timestamp ?? DateTimeOffset.UtcNow,
                entry.Detail.Trim()));
        }
        return list;
    }

    public static IReadOnlyList<HandoverRecord> ReadRecent(KernelEventLog log, int maxCount = 3)
    {
        if (maxCount <= 0) return [];
        var all = ReadAll(log);
        if (all.Count <= maxCount) return all;
        return all.Skip(all.Count - maxCount).ToArray();
    }

    public static async Task<HandoverRecord?> WriteViaForkAsync(
        PureCSharpAgentEngine engine,
        string? instruction = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        if (engine.Events.Frame is null) return null;

        var response = await engine.ForkAsync(
            string.IsNullOrWhiteSpace(instruction) ? DefaultHandoverInstruction : instruction,
            EventKind,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(response.Text)) return null;
        return ReadAll(engine.Events).LastOrDefault();
    }
}
