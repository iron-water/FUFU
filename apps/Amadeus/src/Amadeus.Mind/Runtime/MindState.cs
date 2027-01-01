using System.Text.Json;

namespace Amadeus.Mind;

/// <summary>派出去还没回来的手。</summary>
public sealed record OpenHand(string Id, string Task, bool Authorized = true);

/// <summary>
/// 换代时随 generation 行落盘的全部状态。日志只加载当前代，重启后先从这里恢复，再重放这一代的事件；
/// 它只是投影的快照，事实仍是日志里的原始事件。
/// </summary>
public sealed record MindState(
    double AlarmMinutes,
    DateTimeOffset GenerationStartedAt,
    DateTimeOffset? LastTalkAt,
    int Turns,
    bool Talked,
    IReadOnlyList<OpenHand> Hands,
    string? LastPlaceId = null,
    IReadOnlyList<long>? SurfacedIds = null,
    string? LastPersonaText = null,
    IReadOnlyList<SocialEntry>? BlockedUsers = null,
    IReadOnlyList<SocialEntry>? MutedPlaces = null,
    string? LastVoicesDigest = null)
{
    private const string Marker = "amadeus-mind";

    public JsonElement ToPayload() => JsonSerializer.SerializeToElement(new Dictionary<string, MindState> { [Marker] = this });

    public static MindState? FromPayload(JsonElement? payload) =>
        payload is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(Marker, out var state)
            ? state.Deserialize<MindState>()
            : null;
}
