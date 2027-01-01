using Fumo.Kernel.Services;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace Fumo.Kernel;

public sealed record KernelEvent(string Kind, PureAgentMessage? Message = null, PureToolCall? Call = null,
    PureToolResult? Result = null, string? Detail = null, int? ProcessId = null, bool ExternalEffects = false)
{
    public KernelInbound? Inbound { get; init; }
    public string? ConsumedInboundId { get; init; }
    public string? BatchId { get; init; }
    public long Sequence { get; init; }
    public long Generation { get; init; }
    public string? Checkpoint { get; init; }
    public WorkspaceRewind? Rewind { get; init; }
    /// <summary>主工作区热切换事件载荷（记录切出与切入的工作区根路径）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public WorkspaceSwitchRecord? WorkspaceSwitch { get; init; }
    /// <summary>游牧主体迁出/迁入的来源房间锚点（participant-departed / participant-arrived / adopt generation）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ParticipantMindSource? AdoptedFrom { get; init; }
    /// <summary>Historical context from a parent. Never count an inherited assistant reply as a new request.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Inherited { get; init; }
    /// <summary>本事件依据的原始事件序号；内核只保存，不解释。</summary>
    public IReadOnlyList<long>? Refs { get; init; }
    /// <summary>宿主自定义内容；内核只保存，不解释。</summary>
    public System.Text.Json.JsonElement? Payload { get; init; }
    /// <summary>仅 generation 行：换代时的未了事项。</summary>
    public GenerationCarry? Carry { get; init; }
    public ToolEffect? Effects { get; init; }
    public string RulesVersion { get; init; } = "1";
    public string ToolsVersion { get; init; } = "1";
    public PureUsage? Usage { get; init; }
    public RequestContext? Request { get; init; }
    public decimal? Cost { get; init; }
    public GenerationFrame? Frame { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AgentIdentity? Agent { get; init; }
    public SessionSelection? Selection { get; init; }
    public IReadOnlyList<PureAgentMessage>? View { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Timestamp { get; init; }
}

public sealed record GenerationFrame(string? Model, string? Reasoning, IReadOnlyList<string> Names,
    IReadOnlyList<PureToolDefinition>? Tools, bool NativeWebSearch = false);
public sealed record SessionSelection(string? Model, string Thinking, string Mode, ApprovalLevel Approval);

/// <summary>会话内无状态子推理（<c>inference-usage</c>）的累计用量，供会话账单与宿主资源池实时汇总。</summary>
public readonly record struct StatelessUsageTotals(int Count, long UncachedInput, long Output, long CacheRead, long CacheWrite)
{
    public bool IsEmpty => Count <= 0;
}

public interface IKernelEventLog
{
    KernelEvent Append(KernelEvent entry);
    IReadOnlyList<KernelEvent> Read(long after = 0);
    IReadOnlyList<KernelEvent> ReadFull(long after = 0) => Read(after);
    IAsyncEnumerable<KernelEvent> Subscribe(long after = 0, CancellationToken token = default);
}
/// <summary>换代时交给渲染策略的材料。Prefix 是新一代的系统前缀，Current 是当前代视图。</summary>
public sealed record RenderContext(string Reason, PureAgentMessage? Prefix, IReadOnlyList<PureAgentMessage> Current, IReadOnlyList<KernelEvent> Events, string? Summary = null);
public interface IContextRenderer
{
    IReadOnlyList<PureAgentMessage> Render(RenderContext context);
    /// <summary>入站来源的措辞；返回 null 用内核默认标签。来源核验仍由内核完成。</summary>
    string? LabelInbound(KernelInbound input) => null;
    /// <summary>只投影入站正文。角色、来源、权威标签、关联和附件由内核封装，重放使用落盘消息。</summary>
    string RenderInbound(KernelInbound input) => input.Body;
}

/// <summary>订阅从指定序号无缝追到实时尾部；不依赖宿主拉取进度才允许内核继续。</summary>
public sealed partial class KernelEventLog : IKernelEventLog
{
    private readonly Lock _gate = new();
    private readonly List<KernelEvent> _events = [];
    private readonly HashSet<ChannelWriter<KernelEvent>> _listeners = [];
    public Services.KernelEventBus Notifications { get; } = new();
    /// <summary>事件落盘并写入内存后在锁外触发的轻量同步通知（零后台线程开销，供宿主资源池实时记账）。</summary>
    public event Action<KernelEvent>? Appended;
    /// <summary>当前会话累计的无状态子推理（<c>inference-usage</c>）用量，跨换代窗口与冷重启保持准确。</summary>
    public StatelessUsageTotals StatelessInferenceTotals
    {
        get
        {
            lock (_gate)
                return new(_statelessCount, _statelessUncachedInput, _statelessOutput, _statelessCacheRead, _statelessCacheWrite);
        }
    }
    public IDisposable Observe(Services.KernelServices services)
    {
        void Save(Type type, object value) => Append(new("notification", Detail: System.Text.Json.JsonSerializer.Serialize(new
            { Contract = type.FullName, Value = System.Text.Json.JsonSerializer.SerializeToElement(value, type) })));
        services.Events.PersistentEvent += Save;
        return new Subscription(() => services.Events.PersistentEvent -= Save);
    }
    private sealed class Subscription(Action stop) : IDisposable
    { private Action? _stop = stop; public void Dispose() => Interlocked.Exchange(ref _stop, null)?.Invoke(); }
    public KernelEvent Append(KernelEvent entry)
    {
        lock (_gate)
        {
            var clearCheckpoint = string.Equals(entry.Kind, WorkspaceSwitchEventKind, StringComparison.Ordinal) ||
                entry.WorkspaceSwitch is not null;
            entry = entry with { Sequence = Count + 1L, Generation = entry.Generation != 0 ? entry.Generation : CurrentGeneration,
                Checkpoint = clearCheckpoint ? entry.Checkpoint : (entry.Checkpoint ?? CurrentCheckpoint), RulesVersion = RulesStamp?.Invoke() ?? entry.RulesVersion,
                ToolsVersion = ToolVersion(entry), Usage = entry.Usage ?? entry.Message?.Usage,
                Cost = entry.Cost ?? entry.Usage?.Cost ?? entry.Message?.Usage?.Cost,
                Refs = entry.Refs is null ? null : Array.AsReadOnly(entry.Refs.ToArray()),
                Payload = entry.Payload is { ValueKind: not System.Text.Json.JsonValueKind.Undefined } payload ? payload.Clone() : null,
                Timestamp = entry.Timestamp ?? DateTimeOffset.UtcNow };
            if (CurrentGenerationOnly && _file is not null && entry.Kind == "generation") entry = entry with { Carry = CaptureCarryLocked(entry) };
            var offset = _length;
            Persist(entry);
            AddToMemoryLocked(entry);
            if (_base == entry.Sequence - 1 && entry.Carry is not null) _windowOffset = offset;
            foreach (var listener in _listeners) listener.TryWrite(entry);
            Notifications.Publish(entry);
        }
        Appended?.Invoke(entry);
        return entry;
    }
    public IReadOnlyList<KernelEvent> Read(long after = 0)
    {
        lock (_gate)
        {
            if (after >= _base + _events.Count) return [];
            return after < _base ? ReadDisk(after) : _events.Skip((int)Math.Clamp(after - _base, 0, _events.Count)).ToArray();
        }
    }
    /// <summary>无分配逆序统计 <paramref name="afterSequence"/> 之后尚未结算的可计费 token 用量，与 TeamRuntime.ChargeUsage 口径严格一致。</summary>
    public (long Tokens, int UnknownMessages) CountBillableUsageAfter(long afterSequence)
    {
        lock (_gate)
        {
            if (afterSequence >= _base + _events.Count) return (0, 0);
            long tokens = 0;
            var unknown = 0;
            var source = afterSequence < _base ? Read(afterSequence) : _events;
            for (var i = source.Count - 1; i >= 0; i--)
            {
                var entry = source[i];
                if (entry.Sequence <= afterSequence) break;
                if (entry.Inherited) continue;
                if (!(entry.Kind == "message" && entry.Message?.Role == PureAgentRole.Assistant) &&
                    !(entry.Kind == "request-failed" && entry.Usage != null) &&
                    !(entry.Kind == "inference-usage" && entry.Usage != null)) continue;
                if ((entry.Usage ?? entry.Message?.Usage)?.TotalTokens is >= 0 and long total) tokens += total;
                else ++unknown;
            }
            return (tokens, unknown);
        }
    }
    public IReadOnlyList<KernelEvent> ReadFull(long after = 0)
    {
        lock (_gate)
        {
            if (after >= _base + _events.Count) return [];
            if (!_hasPrunedEntries || _file is null || !File.Exists(_file))
                return _events.Skip((int)Math.Clamp(after - _base, 0, _events.Count)).ToArray();
            return ReadDisk(after);
        }
    }
    public async IAsyncEnumerable<KernelEvent> Subscribe(long after = 0, [EnumeratorCancellation] CancellationToken token = default)
    {
        var channel = Channel.CreateUnbounded<KernelEvent>(new() { SingleReader = true });
        lock (_gate)
        {
            foreach (var entry in Read(after)) channel.Writer.TryWrite(entry);
            _listeners.Add(channel.Writer);
        }
        try { await foreach (var entry in channel.Reader.ReadAllAsync(token)) yield return entry; }
        finally { lock (_gate) _listeners.Remove(channel.Writer); }
    }
}
