namespace Amadeus.Mind;

/// <summary>
/// 面向中英文混合对话的双字（Bigram）分词器：
/// - 连续汉字/假名/谚文按相邻两字切分（解决 SQLite trigram 搜不到「论文」「睡眠」「膝盖」等两字词的问题）；
/// - 连续拉丁字母/数字转小写按词切分（长度 >= 2）；
/// - TokenizeForMemory 额外过滤“两个字都是虚字”的词与 9 个常用停用词（只要有一字不是虚字就保留，如「过敏」「没事」）。
/// </summary>
public static class BigramTokenizer
{
    public const string StopCharsString =
        "一上下不与个么也了些什他们会你到去又吗吧呀呢和哦哪啊嗯嘛在地外多太她好它对少就很得怎想我把是有来样没的真着给能被要让说跟过还这那都里";

    private static readonly HashSet<char> StopChars = [.. StopCharsString];

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "事情", "今天", "昨天", "明天", "刚才", "现在", "时候", "知道", "觉得",
    };

    public static Dictionary<string, int> Tokenize(string? text)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return counts;

        var span = text.AsSpan();
        var i = 0;
        while (i < span.Length)
        {
            if (IsCjk(span[i]))
            {
                var start = i;
                while (i < span.Length && IsCjk(span[i])) i++;
                var len = i - start;
                if (len == 1)
                {
                    Add(counts, span.Slice(start, 1).ToString());
                }
                else
                {
                    for (var j = start; j < i - 1; j++)
                        Add(counts, span.Slice(j, 2).ToString());
                }
                continue;
            }

            if (char.IsLetterOrDigit(span[i]))
            {
                var start = i;
                while (i < span.Length && !IsCjk(span[i]) && (char.IsLetterOrDigit(span[i]) || span[i] is '_' or '-' or '#'))
                    i++;
                var word = span.Slice(start, i - start).ToString().Trim('-', '_').ToLowerInvariant();
                if (word.Length >= 2)
                    Add(counts, word);
                continue;
            }

            i++;
        }

        return counts;
    }

    /// <summary>记忆打分与浮现专用取词：丢掉“两个字都是虚字”的词、单字虚字，以及九个常用词。</summary>
    public static HashSet<string> TokenizeForMemory(string? text)
    {
        var raw = Tokenize(text);
        var filtered = new HashSet<string>(StringComparer.Ordinal);
        foreach (var token in raw.Keys)
        {
            if (!IsFilteredMemoryToken(token))
                filtered.Add(token);
        }
        return filtered;
    }

    public static bool IsFilteredMemoryToken(string token)
    {
        if (string.IsNullOrEmpty(token)) return true;
        if (StopWords.Contains(token)) return true;
        if (token.Length == 1 && StopChars.Contains(token[0])) return true;
        if (token.Length == 2 && StopChars.Contains(token[0]) && StopChars.Contains(token[1])) return true;
        return false;
    }

    private static void Add(Dictionary<string, int> counts, string token) =>
        counts[token] = counts.TryGetValue(token, out var existing) ? existing + 1 : 1;

    private static bool IsCjk(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF') // CJK Unified Ideographs
          or (>= '\u3400' and <= '\u4DBF') // CJK Extension A
          or (>= '\u3040' and <= '\u30FF') // Hiragana + Katakana
          or (>= '\uAC00' and <= '\uD7AF'); // Hangul Syllables
}
