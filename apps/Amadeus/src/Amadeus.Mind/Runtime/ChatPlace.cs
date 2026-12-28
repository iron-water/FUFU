namespace Amadeus.Mind;

/// <summary>她说话或听话所在的场合种类。</summary>
public enum PlaceKind
{
    Private,
    Group,
}

/// <summary>一个具体的对话场合（与主人的私聊，或某个群聊）。</summary>
public sealed record ChatPlace(string Id, PlaceKind Kind, string Name)
{
    /// <summary>群聊可见人数（可选，用于提示她有多少人看得到）。</summary>
    public int? MemberCount { get; init; }
}

/// <summary>一句要发到指定场合的话。</summary>
public sealed record Utterance(string Text, ChatPlace Place);

/// <summary>场合文案与名称解析。</summary>
public static class ChatPlaceRules
{
    public static readonly ChatPlace DefaultOwnerPlace = new("owner", PlaceKind.Private, "私聊");

    /// <summary>生成“眼前：……”提示行；私聊标出主人称呼，群聊标出群名与可见人数。</summary>
    public static string FormatEyeLine(ChatPlace place, string ownerName = "他")
    {
        ArgumentNullException.ThrowIfNull(place);
        if (place.Kind == PlaceKind.Private)
            return $"眼前：和{ownerName}私聊";

        return place.MemberCount is > 0 and var count
            ? $"眼前：群「{place.Name}」，{count} 个人都看得到"
            : $"眼前：群「{place.Name}」";
    }

    /// <summary>解析 &lt;say to="名字"&gt;：名字为空回当前场合，非空则只按名字精确匹配（忽略大小写），绝不改发到别处。</summary>
    public static ChatPlace? ResolveTarget(
        string? targetName,
        ChatPlace currentPlace,
        IReadOnlyList<ChatPlace> knownPlaces)
    {
        ArgumentNullException.ThrowIfNull(currentPlace);
        if (string.IsNullOrWhiteSpace(targetName))
            return currentPlace;

        var trimmed = targetName.Trim();
        if (string.Equals(currentPlace.Name, trimmed, StringComparison.OrdinalIgnoreCase))
            return currentPlace;

        foreach (var place in knownPlaces)
        {
            if (string.Equals(place.Name, trimmed, StringComparison.OrdinalIgnoreCase))
                return place;
        }

        return null;
    }

    public static string FormatMissingTargetNotice(string targetName) =>
        $"没发出去：找不到「{targetName.Trim()}」";
}
