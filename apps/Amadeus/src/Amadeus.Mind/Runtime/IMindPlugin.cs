using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>换代前后的插件上下文（日记、定期自述等插件挂载点）。</summary>
public sealed record GenerationSwitchContext(
    long PreviousGeneration,
    long CurrentGeneration,
    string Reason,
    HandoverRecord? Handover,
    KernelEventLog Events,
    DateTimeOffset Timestamp);

/// <summary>开口前的插件上下文（锚定等插件挂载点）。</summary>
public sealed record BeforeSpeakContext(
    string TurnId,
    long Generation,
    IncomingMessage Incoming,
    MemorySearchHit? SurfacedMemory,
    DateTimeOffset Timestamp);

/// <summary>开口后的插件上下文（旁观检测等插件挂载点）。</summary>
public sealed record AfterSpeakContext(
    MindTurnResult Turn,
    KernelEventLog Events,
    DateTimeOffset Timestamp);

/// <summary>独处时的插件上下文（兴趣插件如读论文、看动态等挂载点）。</summary>
public sealed record SolitudeHookContext(
    DateTimeOffset Timestamp,
    IReadOnlyList<MindNote> AlwaysRemember,
    IReadOnlyList<MindNote> PendingReminders,
    KernelEventLog Events);

/// <summary>
/// Amadeus 核心预留的四类插件接口（换代前后、开口前、开口后、独处时）。
/// 后续插件实现此接口即可扩展，无需修改内核。
/// </summary>
public interface IMindPlugin
{
    string Id { get; }

    ValueTask OnBeforeGenerationSwitchAsync(GenerationSwitchContext context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    ValueTask OnAfterGenerationSwitchAsync(GenerationSwitchContext context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    /// <summary>开口前锚定钩子；返回非空文本时将随本轮 OriginKernelNote 附带（不改写用户原话）。</summary>
    ValueTask<string?> OnBeforeSpeakAsync(BeforeSpeakContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<string?>(null);

    ValueTask OnAfterSpeakAsync(AfterSpeakContext context, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    /// <summary>独处时提供外部兴趣材料；返回 null 表示本次不提供。</summary>
    ValueTask<ExternalMaterial?> OnSolitudeAsync(SolitudeHookContext context, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<ExternalMaterial?>(null);
}
