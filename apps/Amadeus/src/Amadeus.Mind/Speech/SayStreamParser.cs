using System.Text;

namespace Amadeus.Mind;

/// <summary>一条完整回复拆分后的内心独白、说出口的 &lt;say&gt; 片段与找不到目标的场合名。</summary>
public sealed record ParsedUtterance(
    string Raw,
    string InnerThought,
    IReadOnlyList<Utterance> SpokenSegments,
    IReadOnlyList<string>? FailedTargets = null)
{
    public bool IsSilent => SpokenSegments.Count == 0;
    public string SpokenText => string.Join("\n", SpokenSegments.Select(s => s.Text));
    public IReadOnlyList<string> UnresolvedTargets => FailedTargets ?? [];
}

/// <summary>
/// 增量流式 &lt;say&gt;...&lt;/say&gt; 与 &lt;say to="名字"&gt;...&lt;/say&gt; 分流解析器：
/// - 标签外内容一律归内心独白，不送往宿主语音/对话出口；
/// - 标签内内容边生成边回调 OnSayDelta，携带解析后的目标 ChatPlace；
/// - 任意字符边界切片（含把 &lt;say to="…"&gt; / &lt;/say&gt; 拆成单字符）都不会泄露标签碎片或 to 属性内容；
/// - 显式 to="名字" 找不到目标时整段不发，记录到 FailedTargets，绝不改发到别处。
/// </summary>
public sealed class SayStreamParser
{
    private const string OpenTagPrefix = "<say";
    private const string CloseTag = "</say>";
    private const int MaxOpenTagLength = 256;

    private readonly ChatPlace _defaultPlace;
    private readonly Func<string?, ChatPlace?> _resolvePlace;
    private readonly Action<int, Utterance>? _onSayDelta;
    private readonly Action<int, Utterance>? _onSayCompleted;
    private readonly Action<string>? _onInnerDelta;

    private readonly StringBuilder _raw = new();
    private readonly StringBuilder _inner = new();
    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _currentSay = new();
    private readonly List<Utterance> _completedSays = [];
    private readonly List<string> _completedRawTo = [];
    private readonly List<string> _failedTargets = [];

    private bool _insideSay;
    private ChatPlace? _currentTarget;
    private string? _currentRawTo;
    private int _segmentIndex;

    public SayStreamParser(
        Action<int, Utterance>? onSayDelta = null,
        Action<int, Utterance>? onSayCompleted = null,
        Action<string>? onInnerDelta = null,
        ChatPlace? defaultPlace = null,
        Func<string?, ChatPlace?>? resolvePlace = null)
    {
        _defaultPlace = defaultPlace ?? ChatPlaceRules.DefaultOwnerPlace;
        _resolvePlace = resolvePlace ?? (name => string.IsNullOrWhiteSpace(name) ? _defaultPlace : null);
        _onSayDelta = onSayDelta;
        _onSayCompleted = onSayCompleted;
        _onInnerDelta = onInnerDelta;
    }

    public bool HasSpoken => _completedSays.Count > 0 || (_currentSay.Length > 0 && _currentTarget is not null);

    public string SpokenSoFar
    {
        get
        {
            if (!HasSpoken) return string.Empty;
            var parts = new List<string>(_completedSays.Count + 1);
            foreach (var seg in _completedSays) parts.Add(seg.Text);
            if (_currentSay.Length > 0 && _currentTarget is not null) parts.Add(_currentSay.ToString());
            return string.Join("\n", parts);
        }
    }

    public void Reset()
    {
        _raw.Clear();
        _inner.Clear();
        _pending.Clear();
        _currentSay.Clear();
        _completedSays.Clear();
        _completedRawTo.Clear();
        _failedTargets.Clear();
        _insideSay = false;
        _currentTarget = null;
        _currentRawTo = null;
        _segmentIndex = 0;
    }

    /// <summary>说话中途被打断后重置缓冲准备接续下一轮，但保持已发出片段编号递增不冲突。</summary>
    public void ResetAfterInterrupt()
    {
        if (_insideSay && _currentSay.Length > 0 && _currentTarget is not null)
            _segmentIndex++;
        _raw.Clear();
        _inner.Clear();
        _pending.Clear();
        _currentSay.Clear();
        _completedSays.Clear();
        _completedRawTo.Clear();
        _failedTargets.Clear();
        _insideSay = false;
        _currentTarget = null;
        _currentRawTo = null;
    }

    public void Feed(string? delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        _raw.Append(delta);
        _pending.Append(delta);
        Drain(final: false);
    }

    public ParsedUtterance Complete()
    {
        Drain(final: true);
        if (_insideSay)
        {
            FinishCurrentSay();
            _insideSay = false;
            _currentTarget = null;
            _currentRawTo = null;
        }
        return new ParsedUtterance(
            _raw.ToString(),
            _inner.ToString().Trim(),
            _completedSays.ToArray(),
            _failedTargets.ToArray());
    }

    public static ParsedUtterance Parse(
        string? raw,
        ChatPlace? defaultPlace = null,
        Func<string?, ChatPlace?>? resolvePlace = null)
    {
        var parser = new SayStreamParser(defaultPlace: defaultPlace, resolvePlace: resolvePlace);
        parser.Feed(raw);
        return parser.Complete();
    }

    /// <summary>
    /// 生成被打断时，构造应落盘的助手半句：
    /// - 若宿主提供了实际说出口的定位器（如语音播放进度），优先使用宿主裁决；
    /// - 否则若尚在内心独白阶段（或目标不存在未发出去），返回空串；
    /// - 若已在说出口，按已说出的 &lt;say&gt; 片段闭合落盘，保留有效的 to 属性。
    /// </summary>
    public static string BuildInterruptedContent(
        string generatedRaw,
        Func<string, string, string?>? resolveSpokenByHost = null,
        ChatPlace? defaultPlace = null,
        Func<string?, ChatPlace?>? resolvePlace = null)
    {
        var parser = new SayStreamParser(defaultPlace: defaultPlace, resolvePlace: resolvePlace);
        parser.Feed(generatedRaw);
        var parsed = parser.Complete();
        if (resolveSpokenByHost is not null)
        {
            var resolved = resolveSpokenByHost(generatedRaw, parsed.SpokenText);
            if (resolved is not null) return resolved.Trim();
        }
        if (parsed.IsSilent) return string.Empty;
        var lines = new List<string>(parsed.SpokenSegments.Count);
        for (var i = 0; i < parsed.SpokenSegments.Count; i++)
        {
            var rawTo = parser._completedRawTo[i];
            var text = parsed.SpokenSegments[i].Text;
            lines.Add(string.IsNullOrEmpty(rawTo) ? $"<say>{text}</say>" : $"<say to=\"{EscapeAttr(rawTo)}\">{text}</say>");
        }
        return string.Join("\n", lines);
    }

    private void Drain(bool final)
    {
        while (_pending.Length > 0)
        {
            if (_insideSay)
            {
                if (!DrainInsideSay(final)) return;
            }
            else
            {
                if (!DrainOutsideSay(final)) return;
            }
        }
    }

    private bool DrainInsideSay(bool final)
    {
        var text = _pending.ToString();
        var idx = text.IndexOf(CloseTag, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            if (idx > 0) EmitSayContent(text[..idx]);
            _pending.Remove(0, idx + CloseTag.Length);
            FinishCurrentSay();
            _insideSay = false;
            _currentTarget = null;
            _currentRawTo = null;
            return true;
        }

        if (final)
        {
            EmitSayContent(text);
            _pending.Clear();
            return true;
        }

        var hold = TrailingTagPrefixLength(text, CloseTag);
        var safeLen = text.Length - hold;
        if (safeLen <= 0) return false;
        EmitSayContent(text[..safeLen]);
        _pending.Remove(0, safeLen);
        return false;
    }

    private bool DrainOutsideSay(bool final)
    {
        var text = _pending.ToString();
        var lt = text.IndexOf('<');
        if (lt < 0)
        {
            EmitInner(text);
            _pending.Clear();
            return true;
        }

        if (lt > 0)
        {
            EmitInner(text[..lt]);
            _pending.Remove(0, lt);
            text = _pending.ToString();
        }

        var status = InspectOpenTag(text.AsSpan(), final, out var consumed, out var toValue);
        switch (status)
        {
            case OpenTagStatus.NeedMore:
                return false;
            case OpenTagStatus.NotSayTag:
                EmitInner(text[..consumed]);
                _pending.Remove(0, consumed);
                return true;
            case OpenTagStatus.Matched:
                _pending.Remove(0, consumed);
                _currentSay.Clear();
                var trimmedTo = string.IsNullOrWhiteSpace(toValue) ? null : toValue.Trim();
                _currentRawTo = trimmedTo;
                _currentTarget = _resolvePlace(trimmedTo);
                if (_currentTarget is null && trimmedTo is not null)
                    _failedTargets.Add(trimmedTo);
                _insideSay = true;
                return true;
            default:
                return false;
        }
    }

    private enum OpenTagStatus
    {
        NeedMore,
        NotSayTag,
        Matched,
    }

    private static OpenTagStatus InspectOpenTag(
        ReadOnlySpan<char> span,
        bool final,
        out int consumed,
        out string? toValue)
    {
        consumed = 1;
        toValue = null;

        var prefixLen = Math.Min(span.Length, OpenTagPrefix.Length);
        if (!span[..prefixLen].Equals(OpenTagPrefix.AsSpan(0, prefixLen), StringComparison.OrdinalIgnoreCase))
            return OpenTagStatus.NotSayTag;

        if (span.Length < OpenTagPrefix.Length)
        {
            if (final)
            {
                consumed = span.Length;
                return OpenTagStatus.NotSayTag;
            }
            return OpenTagStatus.NeedMore;
        }

        if (span.Length == OpenTagPrefix.Length)
        {
            if (final)
            {
                consumed = span.Length;
                return OpenTagStatus.NotSayTag;
            }
            return OpenTagStatus.NeedMore;
        }

        var next = span[OpenTagPrefix.Length];
        if (next == '>')
        {
            consumed = OpenTagPrefix.Length + 1;
            return OpenTagStatus.Matched;
        }

        if (!char.IsWhiteSpace(next))
        {
            consumed = OpenTagPrefix.Length;
            return OpenTagStatus.NotSayTag;
        }

        // 属性扫描：支持 <say to="名字">、<say to='名字'>、<say to=名字> 与任意空白；禁止跨行或超长未闭合缓冲
        var limit = Math.Min(span.Length, MaxOpenTagLength);
        char quote = '\0';
        var closeIndex = -1;
        for (var i = OpenTagPrefix.Length; i < limit; i++)
        {
            var ch = span[i];
            if (quote != '\0')
            {
                if (ch is '\r' or '\n')
                {
                    consumed = OpenTagPrefix.Length;
                    return OpenTagStatus.NotSayTag;
                }
                if (ch == quote) quote = '\0';
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }
            if (ch == '>')
            {
                closeIndex = i;
                break;
            }
            if (ch is '\r' or '\n')
            {
                consumed = OpenTagPrefix.Length;
                return OpenTagStatus.NotSayTag;
            }
        }

        if (closeIndex < 0)
        {
            if (final || span.Length >= MaxOpenTagLength)
            {
                consumed = OpenTagPrefix.Length;
                return OpenTagStatus.NotSayTag;
            }
            return OpenTagStatus.NeedMore;
        }

        var attrSpan = span[OpenTagPrefix.Length..closeIndex];
        toValue = ExtractToAttribute(attrSpan);
        consumed = closeIndex + 1;
        return OpenTagStatus.Matched;
    }

    private static string? ExtractToAttribute(ReadOnlySpan<char> attrs)
    {
        var i = 0;
        while (i < attrs.Length)
        {
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length) break;

            var nameStart = i;
            while (i < attrs.Length && !char.IsWhiteSpace(attrs[i]) && attrs[i] != '=') i++;
            var attrName = attrs[nameStart..i];

            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length || attrs[i] != '=') continue;
            i++; // skip '='
            while (i < attrs.Length && char.IsWhiteSpace(attrs[i])) i++;
            if (i >= attrs.Length) break;

            string value;
            if (attrs[i] is '"' or '\'')
            {
                var q = attrs[i++];
                var valStart = i;
                while (i < attrs.Length && attrs[i] != q) i++;
                value = attrs[valStart..i].ToString();
                if (i < attrs.Length) i++;
            }
            else
            {
                var valStart = i;
                while (i < attrs.Length && !char.IsWhiteSpace(attrs[i])) i++;
                value = attrs[valStart..i].ToString();
            }

            if (attrName.Equals("to", StringComparison.OrdinalIgnoreCase))
                return UnescapeBasicEntities(value);
        }
        return null;
    }

    private static string UnescapeBasicEntities(string value) =>
        value.Contains('&')
            ? value.Replace("&quot;", "\"", StringComparison.Ordinal)
                .Replace("&apos;", "'", StringComparison.Ordinal)
                .Replace("&lt;", "<", StringComparison.Ordinal)
                .Replace("&gt;", ">", StringComparison.Ordinal)
                .Replace("&amp;", "&", StringComparison.Ordinal)
            : value;

    private static string EscapeAttr(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);

    private void EmitInner(string chunk)
    {
        if (chunk.Length == 0) return;
        _inner.Append(chunk);
        _onInnerDelta?.Invoke(chunk);
    }

    private void EmitSayContent(string chunk)
    {
        if (chunk.Length == 0 || _currentTarget is null) return;
        _currentSay.Append(chunk);
        _onSayDelta?.Invoke(_segmentIndex, new Utterance(chunk, _currentTarget));
    }

    private void FinishCurrentSay()
    {
        var segment = _currentSay.ToString();
        _currentSay.Clear();
        if (_currentTarget is null || string.IsNullOrWhiteSpace(segment)) return;

        var trimmed = segment.Trim();
        var utterance = new Utterance(trimmed, _currentTarget);
        _completedSays.Add(utterance);
        _completedRawTo.Add(_currentRawTo ?? string.Empty);
        _onSayCompleted?.Invoke(_segmentIndex, utterance);
        _segmentIndex++;
    }

    private static int TrailingTagPrefixLength(string text, string tag)
    {
        var max = Math.Min(text.Length, tag.Length - 1);
        for (var len = max; len >= 1; len--)
        {
            if (text.AsSpan(text.Length - len, len).Equals(tag.AsSpan(0, len), StringComparison.OrdinalIgnoreCase))
                return len;
        }
        return 0;
    }
}
