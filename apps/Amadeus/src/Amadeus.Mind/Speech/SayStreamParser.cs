using System.Text;

namespace Amadeus.Mind;

/// <summary>一条完整回复拆分后的内心独白与说出口的 &lt;say&gt; 片段。</summary>
public sealed record ParsedUtterance(
    string Raw,
    string InnerThought,
    IReadOnlyList<string> SpokenSegments)
{
    public bool IsSilent => SpokenSegments.Count == 0;
    public string SpokenText => string.Join("\n", SpokenSegments);
}

/// <summary>
/// 增量流式 &lt;say&gt;...&lt;/say&gt; 分流解析器：
/// - 标签外内容一律归内心独白，不送往宿主语音/对话出口；
/// - 标签内内容边生成边回调 OnSayDelta，不等待整段写完；
/// - 任意字符边界切片（含把 &lt;say&gt; / &lt;/say&gt; 拆成单字符）都不会泄露标签碎片。
/// </summary>
public sealed class SayStreamParser
{
    private const string OpenTag = "<say>";
    private const string CloseTag = "</say>";

    private readonly Action<int, string>? _onSayDelta;
    private readonly Action<int, string>? _onSayCompleted;
    private readonly Action<string>? _onInnerDelta;

    private readonly StringBuilder _raw = new();
    private readonly StringBuilder _inner = new();
    private readonly StringBuilder _pending = new();
    private readonly StringBuilder _currentSay = new();
    private readonly List<string> _completedSays = [];
    private bool _insideSay;
    private int _segmentIndex;

    public SayStreamParser(
        Action<int, string>? onSayDelta = null,
        Action<int, string>? onSayCompleted = null,
        Action<string>? onInnerDelta = null)
    {
        _onSayDelta = onSayDelta;
        _onSayCompleted = onSayCompleted;
        _onInnerDelta = onInnerDelta;
    }

    public bool HasSpoken => _completedSays.Count > 0 || _currentSay.Length > 0;

    public string SpokenSoFar
    {
        get
        {
            if (_completedSays.Count == 0 && _currentSay.Length == 0) return string.Empty;
            var parts = new List<string>(_completedSays.Count + 1);
            parts.AddRange(_completedSays);
            if (_currentSay.Length > 0) parts.Add(_currentSay.ToString());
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
        _insideSay = false;
        _segmentIndex = 0;
    }

    /// <summary>说话中途被打断后重置缓冲准备接续下一轮，但保持已发出片段编号递增不冲突。</summary>
    public void ResetAfterInterrupt()
    {
        if (_insideSay && _currentSay.Length > 0)
            _segmentIndex++;
        _raw.Clear();
        _inner.Clear();
        _pending.Clear();
        _currentSay.Clear();
        _completedSays.Clear();
        _insideSay = false;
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
        }
        return new ParsedUtterance(
            _raw.ToString(),
            _inner.ToString().Trim(),
            _completedSays.ToArray());
    }

    public static ParsedUtterance Parse(string? raw)
    {
        var parser = new SayStreamParser();
        parser.Feed(raw);
        return parser.Complete();
    }

    /// <summary>
    /// 生成被打断时，构造应落盘的助手半句：
    /// - 若宿主提供了实际说出口的定位器（如语音播放进度），优先使用宿主裁决；
    /// - 否则若尚在内心独白阶段（未进入 &lt;say&gt;），返回空串（开口前被打断）；
    /// - 若已在说出口，按已说出的 &lt;say&gt; 片段闭合落盘，便于下一轮无缝接上。
    /// </summary>
    public static string BuildInterruptedContent(
        string generatedRaw,
        Func<string, string, string?>? resolveSpokenByHost = null)
    {
        var parsed = Parse(generatedRaw);
        if (resolveSpokenByHost is not null)
        {
            var resolved = resolveSpokenByHost(generatedRaw, parsed.SpokenText);
            if (resolved is not null) return resolved.Trim();
        }
        if (parsed.IsSilent) return string.Empty;
        return string.Join("\n", parsed.SpokenSegments.Select(s => $"<say>{s}</say>"));
    }

    private void Drain(bool final)
    {
        while (_pending.Length > 0)
        {
            var targetTag = _insideSay ? CloseTag : OpenTag;
            var text = _pending.ToString();
            var idx = text.IndexOf(targetTag, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                if (idx > 0) EmitContent(text[..idx]);
                _pending.Remove(0, idx + targetTag.Length);
                if (_insideSay)
                {
                    FinishCurrentSay();
                    _insideSay = false;
                }
                else
                {
                    _currentSay.Clear();
                    _insideSay = true;
                }
                continue;
            }

            if (final)
            {
                EmitContent(text);
                _pending.Clear();
                return;
            }

            var hold = TrailingTagPrefixLength(text, targetTag);
            var safeLen = text.Length - hold;
            if (safeLen <= 0) return;
            EmitContent(text[..safeLen]);
            _pending.Remove(0, safeLen);
            return;
        }
    }

    private void EmitContent(string chunk)
    {
        if (chunk.Length == 0) return;
        if (_insideSay)
        {
            _currentSay.Append(chunk);
            _onSayDelta?.Invoke(_segmentIndex, chunk);
        }
        else
        {
            _inner.Append(chunk);
            _onInnerDelta?.Invoke(chunk);
        }
    }

    private void FinishCurrentSay()
    {
        var segment = _currentSay.ToString();
        _currentSay.Clear();
        if (!string.IsNullOrWhiteSpace(segment))
        {
            var trimmed = segment.Trim();
            _completedSays.Add(trimmed);
            _onSayCompleted?.Invoke(_segmentIndex, trimmed);
            _segmentIndex++;
        }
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
