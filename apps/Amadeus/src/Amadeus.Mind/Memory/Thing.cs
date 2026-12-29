namespace Amadeus.Mind;

/// <summary>一件事的权重：钉住（一直放眼前）、普通、放下（降低权重但不删）。</summary>
public enum Weight
{
    Pinned,
    Normal,
    LetGo,
}

/// <summary>
/// 一件记忆里的“事”（由日志里不可变的 memory 事件 + 后续 memory-mark / memory-use 事件投影得出）。
/// </summary>
public sealed record Thing(
    long Id,              // 就是那条 memory 事件的序号
    string What,          // 一两句话（写完不改）
    Weight Weight,
    bool ByOwner,         // 主人钉的，她取不下来
    DateTimeOffset At,
    long From, long To,   // 对应的原话范围
    ChatPlace Place,      // 从哪个场合来的
    DateTimeOffset? Due,  // 办完了就是 null
    bool Fired,           // 到点已经提醒过
    long? ReplacedBy,     // 已经过时，被哪件取代
    long[] Refs)          // 从哪几件事看出来的
{
    /// <summary>写下这件事时所在的代。</summary>
    public long Generation { get; init; }
}

/// <summary>写入一件新“事”时的草稿参数。</summary>
public sealed record ThingDraft(
    string What,
    Weight Weight,
    long From,
    long To,
    ChatPlace Place,
    DateTimeOffset? Due = null,
    long? Replaces = null,
    long[]? Refs = null,
    string By = "self",
    long? InsteadOfPinId = null,
    DateTimeOffset? Timestamp = null);

/// <summary>一条 memory-use 投影记录（每件事每天最多一条）。</summary>
public sealed record ThingUse(long ThingId, DateOnly Day, string Why);

/// <summary>写事或标记操作的结果（失败时返回清晰说明，不自动挤掉已钉住的事）。</summary>
public sealed record MemoryOpResult(bool Success, string Message, Thing? Thing = null)
{
    public static MemoryOpResult Ok(Thing thing, string message) => new(true, message, thing);
    public static MemoryOpResult Fail(string message) => new(false, message, null);
}
