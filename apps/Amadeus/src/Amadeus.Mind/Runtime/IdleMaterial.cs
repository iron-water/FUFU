using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>没人说话时放在她眼前的一样东西（惦记的事、没读完的文章、一件往事等）。</summary>
public sealed record ExternalMaterial(
    string Source,
    string Title,
    string Content,
    DateTimeOffset Timestamp,
    string? Id = null)
{
    /// <summary>内容本来就在日志里（一件往事）时的原事件序号；日志只记引用，不再抄一遍。</summary>
    public long? Ref { get; init; }
    internal string Key => Id ?? $"{Source}\n{Title}";
}

public sealed record IdleContext(
    DateTimeOffset Timestamp,
    IReadOnlyList<MindNote> AlwaysRemember,
    IReadOnlyList<MindNote> PendingReminders,
    KernelEventLog Events);

public interface IIdleMaterialProvider
{
    ValueTask<ExternalMaterial?> PickMaterialAsync(IdleContext context, CancellationToken cancellationToken = default);
}
