namespace Amadeus.Mind;

/// <summary>
/// 面向中英文混合对话的双字（Bigram）分词器：
/// - 连续汉字/假名/谚文按相邻两字切分（解决 SQLite trigram 搜不到「论文」「睡眠」「膝盖」等两字词的问题）；
/// - 连续拉丁字母/数字转小写按词切分（长度 >= 2）。
/// </summary>
public static class BigramTokenizer
{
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

    private static void Add(Dictionary<string, int> counts, string token) =>
        counts[token] = counts.TryGetValue(token, out var existing) ? existing + 1 : 1;

    private static bool IsCjk(char c) =>
        c is (>= '\u4E00' and <= '\u9FFF') // CJK Unified Ideographs
          or (>= '\u3400' and <= '\u4DBF') // CJK Extension A
          or (>= '\u3040' and <= '\u30FF') // Hiragana + Katakana
          or (>= '\uAC00' and <= '\uD7AF'); // Hangul Syllables
}
