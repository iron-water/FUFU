using System.Text.Json;

namespace Fumo.Kernel;

/// <summary>换代时随 generation 行落盘的未了事项。有了它，重启只需从最近一次换代读起。</summary>
public sealed record GenerationCarry(long PriorOffset, long PriorSequence)
{
    /// <summary>已收到未处理的入站、仍在等答复的挂起；保留原事件。</summary>
    public IReadOnlyList<KernelEvent>? Open { get; init; }
    public IReadOnlyList<string>? Unseen { get; init; }
    public IReadOnlyDictionary<string, bool>? Instructions { get; init; }
    public IReadOnlyList<string>? NonHuman { get; init; }
    /// <summary>最近收到过的入站编号，跨代和重启后仍能识别重复投递。</summary>
    public IReadOnlyDictionary<string, long>? Received { get; init; }
    public SessionSelection? Selection { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool HasWorkspaceSwitch { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ActiveWorkspace { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public StatelessUsageTotals? StatelessUsage { get; init; }
}

public sealed partial class KernelEventLog
{
    private const int RememberedInbound = 256;

    /// <summary>
    /// 内存只留当前代，旧代留在同一个文件里按序号读取。给常年不停的宿主用；默认关闭，行为与从前一致。
    /// 序号仍全局连续：<see cref="Read"/> 问到更早的序号时自动回到磁盘。
    /// </summary>
    public bool CurrentGenerationOnly { get; init; }
    private long _base;
    private long _windowOffset;
    private Dictionary<string, long> _remembered = new(StringComparer.Ordinal);
    private SessionSelection? _carriedSelection;
    private bool _hasWorkspaceSwitch;
    private string? _activeWorkspace;
    private int _statelessCount;
    private long _statelessUncachedInput;
    private long _statelessOutput;
    private long _statelessCacheRead;
    private long _statelessCacheWrite;

    /// <summary>内存窗口之前的最后一个序号；未开窗口时为 0。</summary>
    public long WindowStart { get { lock (_gate) return _base; } }
    internal long PriorWindowStart { get { lock (_gate) return Carried is { } carry ? carry.PriorSequence - 1 : 0; } }
    private GenerationCarry? Carried => _base > 0 ? _events[0].Carry : null;

    /// <summary>只看内存窗口，不回磁盘。换代、渲染等热路径用。</summary>
    public IReadOnlyList<KernelEvent> ReadWindow(long after = 0) { lock (_gate) return Read(Math.Max(after, _base)); }

    /// <summary>按序号取一段原文，两端都包含。</summary>
    public IReadOnlyList<KernelEvent> ReadRange(long from, long to)
    {
        if (to < 1 || from > to) return [];
        lock (_gate)
            return _file is null || !File.Exists(_file)
                ? _events.Where(e => e.Sequence >= from && e.Sequence <= to).ToArray()
                : ReadDisk(Math.Max(from, 1) - 1, to);
    }

    // 沿每代记下的上一代位置往回跳，跳到包含目标序号的那一代再顺读。
    private KernelEvent[] ReadDisk(long after, long until = long.MaxValue)
    {
        using var stream = new FileStream(_file!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var (offset, start, carry) = (_windowOffset, _base, Carried);
        while (after < start && offset > 0)
        {
            (offset, start) = carry is null ? (0, 0) : (carry.PriorOffset, carry.PriorSequence - 1);
            if (after >= start || offset == 0) break;
            stream.Position = offset;
            carry = ParseLines(stream, start, null, start + 1) is [{ Kind: "generation" } head] ? head.Carry : null;
        }
        stream.Position = offset;
        return ParseLines(stream, start, _file, until).SkipWhile(e => e.Sequence <= after).ToArray();
    }

    private GenerationCarry CaptureCarryLocked(KernelEvent generation)
    {
        var visible = (generation.View ?? []).Select(m => m.EntryId).ToHashSet(StringComparer.Ordinal);
        var open = _queuedInbound.Select(m => _received[m.Id]).Concat(_suspensions.Entries).OrderBy(e => e.Sequence).ToArray();
        var received = _remembered.Concat(_received.Select(r => KeyValuePair.Create(r.Key, r.Value.Sequence)))
            .DistinctBy(r => r.Key).OrderByDescending(r => r.Value).Take(RememberedInbound).ToDictionary(StringComparer.Ordinal);
        return new(_windowOffset, _base + 1)
        {
            Open = open.Length == 0 ? null : open,
            Unseen = _unseenReplies.Count == 0 ? null : [.. _unseenReplies],
            Instructions = _inboundInstructions.Where(i => visible.Contains(i.Key)).ToDictionary(StringComparer.Ordinal) is { Count: > 0 } kept ? kept : null,
            NonHuman = _nonHumanInbound.Where(visible.Contains).ToArray() is { Length: > 0 } others ? others : null,
            Received = received.Count == 0 ? null : received,
            Selection = LastSelection,
            HasWorkspaceSwitch = _hasWorkspaceSwitch,
            ActiveWorkspace = _activeWorkspace,
            StatelessUsage = _statelessCount > 0
                ? new StatelessUsageTotals(_statelessCount, _statelessUncachedInput, _statelessOutput, _statelessCacheRead, _statelessCacheWrite)
                : null,
        };
    }

    // 运行中换代与重启加载走同一条路，两边的状态不会各长各的。
    private void OpenWindowLocked(KernelEvent generation, GenerationCarry carry)
    {
        _events.Clear();
        _base = generation.Sequence - 1;
        _events.Add(generation);
        _latestGenerationIndex = 0;
        _hasPrunedEntries = true;
        _received.Clear(); _queuedInbound.Clear(); _suspensions.Clear(); _unseenReplies.Clear(); _inboundInstructions.Clear(); _nonHumanInbound.Clear();
        foreach (var entry in carry.Open ?? [])
        {
            if (entry.Inbound is { } input) { _received[input.Id] = entry; _queuedInbound.Add(input); }
            else if (entry is { Kind: "suspended", Call: not null }) _suspensions.Add(entry);
        }
        _unseenReplies.UnionWith(carry.Unseen ?? []);
        _nonHumanInbound.UnionWith(carry.NonHuman ?? []);
        foreach (var (id, instruction) in carry.Instructions ?? new Dictionary<string, bool>()) _inboundInstructions[id] = instruction;
        _remembered = (carry.Received ?? new Dictionary<string, long>()).ToDictionary(StringComparer.Ordinal);
        _carriedSelection = carry.Selection;
        _hasWorkspaceSwitch = carry.HasWorkspaceSwitch;
        _activeWorkspace = carry.ActiveWorkspace;
        if (carry.StatelessUsage is { Count: > 0 } carriedStateless)
        {
            _statelessCount = carriedStateless.Count;
            _statelessUncachedInput = carriedStateless.UncachedInput;
            _statelessOutput = carriedStateless.Output;
            _statelessCacheRead = carriedStateless.CacheRead;
            _statelessCacheWrite = carriedStateless.CacheWrite;
        }
        else
        {
            _statelessCount = 0;
            _statelessUncachedInput = 0;
            _statelessOutput = 0;
            _statelessCacheRead = 0;
            _statelessCacheWrite = 0;
        }
    }

    // 首次打开时从文件尾往回找最近一次换代。那一行没有未了事项（旧日志或未开窗口时写的）就整份读，下次换代后自然变短。
    private List<KernelEvent>? TryParseWindow(FileStream stream, long end)
    {
        if (!CurrentGenerationOnly || _length != 0 || FindLastGeneration(stream, end) is not (> 0 and var offset)) return null;
        stream.Position = offset;
        using var window = new LogPrefixStream(stream, end);
        var parsed = ParseLines(window, -1, _file);
        return parsed is [{ Carry: not null }, ..] ? parsed : null;
    }

    private static long FindLastGeneration(FileStream stream, long end)
    {
        var mark = "\n{\"Kind\":\"generation\""u8;
        var buffer = new byte[256 * 1024];
        while (end > mark.Length)
        {
            var count = (int)Math.Min(buffer.Length, end);
            stream.Position = end - count;
            stream.ReadExactly(buffer, 0, count);
            var index = buffer.AsSpan(0, count).LastIndexOf(mark);
            if (index >= 0) return end - count + index + 1;
            if (count == end) break;
            end -= count - (mark.Length - 1);
        }
        return 0;
    }
}
