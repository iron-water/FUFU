namespace Amadeus.Telegram;

/// <summary>
/// Telegram 官方 ReactionTypeEmoji 73 项白名单与常用表情归一化：
/// - 逐字节核对自 Diana/jingmei 采集的官方白名单；
/// - 严格去除 6 个敏感表情上的 U+FE0F 变体选择符（❤、❤‍🔥、✍、☃、🤷‍♂、🤷‍♀）与肤色修饰符；
/// - 常见非法表情（如 😂、✨、✅、❌）自动映射为合法近似表情，避免 REACTION_INVALID。
/// </summary>
public static class TelegramReactions
{
    public static readonly IReadOnlySet<string> OfficialEmojis = new HashSet<string>(StringComparer.Ordinal)
    {
        "👍", "👎", "❤", "🔥", "🥰", "👏", "😁",
        "🤔", "🤯", "😱", "🤬", "😢", "🎉", "🤩",
        "🤮", "💩", "🙏", "👌", "🕊", "🤡", "🥱",
        "🥴", "😍", "🐳", "❤\u200d🔥", "🌚", "🌭", "💯",
        "🤣", "⚡", "🍌", "🏆", "💔", "🤨", "😐",
        "🍓", "🍾", "💋", "🖕", "😈", "😴", "😭",
        "🤓", "👻", "👨\u200d💻", "👀", "🎃", "🙈", "😇",
        "😨", "🤝", "✍", "🤗", "🫡", "🎅", "🎄",
        "☃", "💅", "🤪", "🗿", "🆒", "💘", "🙉",
        "🦄", "😘", "💊", "🙊", "😎", "👾", "🤷\u200d♂",
        "🤷", "🤷\u200d♀", "😡",
    };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.Ordinal)
    {
        ["♥"] = "❤",
        ["😂"] = "🤣",
        ["😆"] = "🤣",
        ["😅"] = "😁",
        ["😄"] = "😁",
        ["😊"] = "🥰",
        ["🙂"] = "😇",
        ["🤦"] = "🤯",
        ["🤦\u200d♂"] = "🤯",
        ["🤦\u200d♀"] = "🤯",
        ["❓"] = "🤔",
        ["❔"] = "🤔",
        ["✨"] = "🤩",
        ["⭐"] = "🤩",
        ["🌟"] = "🤩",
        ["🚀"] = "🔥",
        ["💪"] = "🔥",
        ["🫶"] = "❤",
        ["💀"] = "😭",
        ["☠"] = "😭",
        ["😮"] = "😱",
        ["😲"] = "😱",
        ["😳"] = "😱",
        ["🥺"] = "😢",
        ["😓"] = "😢",
        ["😤"] = "😡",
        ["😠"] = "😡",
        ["🙄"] = "🤨",
        ["😒"] = "😐",
        ["😶"] = "😐",
        ["😏"] = "😎",
        ["🤭"] = "🙈",
        ["🫠"] = "🥴",
        ["✅"] = "👍",
        ["❌"] = "👎",
    };

    /// <summary>剥离 U+FE0F 变体选择符与 Fitzpatrick 肤色修饰符（U+1F3FB..U+1F3FF）。</summary>
    public static string StripModifiers(string emoji)
    {
        if (string.IsNullOrEmpty(emoji)) return string.Empty;
        Span<char> buffer = emoji.Length <= 64 ? stackalloc char[emoji.Length] : new char[emoji.Length];
        var written = 0;
        foreach (var rune in emoji.EnumerateRunes())
        {
            if (rune.Value == 0xFE0F || rune.Value is >= 0x1F3FB and <= 0x1F3FF)
                continue;
            written += rune.EncodeToUtf16(buffer[written..]);
        }
        return new string(buffer[..written]);
    }

    public static bool IsOfficialEmoji(string? emoji) =>
        !string.IsNullOrWhiteSpace(emoji) && OfficialEmojis.Contains(StripModifiers(emoji.Trim()));

    /// <summary>归一化并校验是否为本群/官方允许的表情；若不允许返回 null，绝不硬发导致 400。</summary>
    public static string? Normalize(string? emoji, IReadOnlySet<string>? chatAllowed = null)
    {
        if (string.IsNullOrWhiteSpace(emoji)) return null;
        var stripped = StripModifiers(emoji.Trim());
        if (stripped.Length == 0) return null;

        if (IsAllowed(stripped, chatAllowed)) return stripped;
        if (Aliases.TryGetValue(stripped, out var mapped) && IsAllowed(mapped, chatAllowed))
            return mapped;
        return null;
    }

    private static bool IsAllowed(string stripped, IReadOnlySet<string>? chatAllowed) =>
        chatAllowed is not null
            ? chatAllowed.Contains(stripped)
            : OfficialEmojis.Contains(stripped);
}
