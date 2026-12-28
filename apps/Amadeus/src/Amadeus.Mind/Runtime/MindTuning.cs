namespace Amadeus.Mind;

/// <summary>
/// Amadeus 全部可调参数起步值（集中管理，等真实对话后再调）。
/// </summary>
public sealed record MindTuning
{
    public static MindTuning Default { get; } = new();

    /// <summary>安静多久换代（默认 30 分钟）。</summary>
    public TimeSpan QuietSwitchDuration { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>一代最多多少轮（默认 40）。</summary>
    public int MaxTurnsPerGeneration { get; init; } = 40;

    /// <summary>换代时还在聊，带上最近几轮（默认 3）。</summary>
    public int CarryRecentTurnsOnSwitch { get; init; } = 3;

    /// <summary>自己醒来的默认间隔（默认 10 分钟）。</summary>
    public TimeSpan DefaultAlarmInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>她能调的最短闹钟间隔（默认 2 分钟）。</summary>
    public TimeSpan MinAlarmInterval { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>她能调的最长闹钟间隔（默认 4 小时）。</summary>
    public TimeSpan MaxAlarmInterval { get; init; } = TimeSpan.FromHours(4);

    /// <summary>隔多久没说话才提时间（默认 30 分钟）。</summary>
    public TimeSpan TimeMentionGap { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>钉住的事上限（默认 20 件）。</summary>
    public int MaxPinnedThings { get; init; } = 20;

    /// <summary>一代最多写几件事（默认 8 件）。</summary>
    public int MaxThingsPerGeneration { get; init; } = 8;

    /// <summary>每件事最多字数（默认 200 字）。</summary>
    public int MaxThingLength { get; init; } = 200;

    /// <summary>前缀带最近几代的事（默认 3 代）。</summary>
    public int PrefixRecentGenerations { get; init; } = 3;

    /// <summary>到期的事提前多久放到眼前（默认 24 小时）。</summary>
    public TimeSpan DueSoonHorizon { get; init; } = TimeSpan.FromHours(24);

    /// <summary>浮现分数门槛（默认 3）。</summary>
    public double SurfacingThreshold { get; init; } = 3.0;

    /// <summary>放下的事权重惩罚（默认 -3）。</summary>
    public double LetGoWeight { get; init; } = -3.0;

    /// <summary>相关度系数 m 的缩放倍数（默认 8）。</summary>
    public double RelevanceScale { get; init; } = 8.0;

    /// <summary>算“用上了”的罕见词门槛（默认 4）。</summary>
    public double UsedRareTokenThreshold { get; init; } = 4.0;

    /// <summary>私聊连发合并：最后一句之后等 2 秒。</summary>
    public TimeSpan PrivateMergeDebounce { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>私聊连发合并：最多等 10 秒。</summary>
    public TimeSpan PrivateMergeMaxWait { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>群里没人叫时看一眼：群里停下来 90 秒。</summary>
    public TimeSpan GroupQuietDuration { get; init; } = TimeSpan.FromSeconds(90);

    /// <summary>群里没人叫时看一眼：至少攒 5 句未读。</summary>
    public int GroupMinUnreadMessages { get; init; } = 5;

    /// <summary>群里没人叫时看一眼：离上次看至少 10 分钟。</summary>
    public TimeSpan GroupMinLookInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>群里有人叫她时：等 2 秒合并。</summary>
    public TimeSpan GroupDirectMergeDebounce { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>群里一次最多看多少句（默认 40 句）。</summary>
    public int GroupMaxBatchMessages { get; init; } = 40;

    /// <summary>没人叫时主动说话上限（默认 10 分钟内最多 3 条）。</summary>
    public int GroupMaxProactiveSpeaks { get; init; } = 3;

    /// <summary>没人叫时主动说话统计窗口（默认 10 分钟）。</summary>
    public TimeSpan GroupProactiveWindow { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>正在输入状态续期间隔（默认 4 秒）。</summary>
    public TimeSpan TypingRefreshInterval { get; init; } = TimeSpan.FromSeconds(4);

    /// <summary>消息发送失败最大重试次数（默认 3 次）。</summary>
    public int SendMaxRetries { get; init; } = 3;

    /// <summary>断网或换代写事失败后的退避时长（默认 1 分钟）。</summary>
    public TimeSpan ErrorBackoff { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>重建 memory.db 时每次按序号分段读取的条数（默认 2000）。</summary>
    public int RebuildChunkSize { get; init; } = 2000;

    /// <summary>换代写事时附上最多多少件相关旧事（默认 10 件）。</summary>
    public int MemoryWriteMaxCandidateOldThings { get; init; } = 10;

    /// <summary>换代时问她写“事”的指令初稿。</summary>
    public string MemoryWriteInstruction { get; init; } = """
这一代要结束了。把以后还值得记得的写成几件事，用你自己的话，每件一两句：
发生了什么，你怎么看，还有什么没完。没有就只回 {"none":true}。
下面的旧事如果和今天对不上了，就写一件新的取代它；
如果几件旧事放在一起让你看明白了什么，也写成一件，注明是从哪几件看出来的。
一行一件，只写 JSON：
{"what":"","from":起始序号,"to":结束序号,"due":"时间或 null","replaces":旧事编号或 null,"refs":[旧事编号],"pin":false}
""";

    public AlarmBounds ToAlarmBounds() => new(MinAlarmInterval, MaxAlarmInterval, DefaultAlarmInterval);

    public GenerationTriggerPolicy ToGenerationPolicy() => new(
        QuietSwitchDuration,
        MaxTurnsPerGeneration,
        CarryRecentTurnsOnSwitch,
        PrefixRecentGenerations);
}
