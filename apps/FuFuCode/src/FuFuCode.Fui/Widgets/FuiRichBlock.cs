using System.Security.Cryptography;
using System.Text;

namespace FuFuCode.Fui;

internal enum FuiRichBlockKind
{
    Mermaid,
    Diagram,
    PluginDiagram,
    Formula,
    TypstDoc,
    Table,
    Image,
    Code,
    Tool,
    File
}

/// <summary>
/// Unified immutable descriptor for any rich rendered block inside the transcript (Mermaid, Skia charts,
/// extension diagrams, LaTeX/TikZ/Typst formulas, wide tables, images, and code blocks).
/// Shared between inline horizontal panning and the fullscreen pan/zoom viewport.
/// </summary>
internal sealed record FuiRichBlock(
    string Key,
    FuiRichBlockKind Kind,
    string Title,
    string Language,
    string Source,
    bool SupportsImageMode,
    bool SupportsTextMode,
    string[]? UnclippedTextLines = null,
    int NaturalTextWidth = 0,
    bool AllowInlinePan = false,
    bool IsCurrentlyImage = false,
    byte[]? ImageBytes = null,
    string? ImageMime = null,
    string? LocalFilePath = null,
    FormulaRenderOptions? MathOptions = null,
    bool DisplayMath = true,
    string? HintOverride = null,
    int? SourceWidthPx = null,
    int? SourceHeightPx = null,
    Func<int, int, bool, DecodedImage?>? DynamicBitmapProvider = null,
    Func<byte[]?>? LoadImageBytes = null,
    StyledSpanList?[]? UnclippedTextSpans = null,
    FuiInspectorDocument? Inspector = null)
{
    internal static string ComputeKey(FuiRichBlockKind kind, string language, string source)
    {
        Span<byte> hash = stackalloc byte[32];
        var payload = $"{(int)kind}|{language}|{source}";
        SHA256.HashData(Encoding.UTF8.GetBytes(payload), hash);
        return Convert.ToHexString(hash[..6]).ToLowerInvariant();
    }

    internal static (int MaxPanX, int StartCol, int EndCol) ComputeHorizontalRange(int naturalWidth, int viewportWidth, int panX)
    {
        var vw = Math.Max(1, viewportWidth);
        var maxPan = Math.Max(0, naturalWidth - vw);
        var clamped = Math.Clamp(panX, 0, maxPan);
        var endCol = Math.Min(naturalWidth, clamped + vw);
        return (maxPan, clamped, endCol);
    }

    internal ScreenRow BuildActionHeaderRow(int viewportWidth, int panX, bool canToggleImageText, out MouseZone[] zones)
    {
        var spans = new List<StyledSpan>(10);
        var zoneList = new List<MouseZone>(4);
        var col = 0;

        void Append(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0) return;
            var w = TerminalText.Width(text);
            spans.Add(new StyledSpan(text, ink));
            if (action is not null && w > 0)
                zoneList.Add(new MouseZone(col, col + w, action));
            col += w;
        }

        Append("◆ " + Title, Ink.Heading);
        if (AllowInlinePan && NaturalTextWidth > viewportWidth && viewportWidth > 8)
        {
            var (_, start, end) = ComputeHorizontalRange(NaturalTextWidth, viewportWidth, panX);
            var rangeText = $" · {start + 1}–{end}/{NaturalTextWidth}列";
            if (col + TerminalText.Width(rangeText) + 18 <= viewportWidth)
                Append(rangeText, Ink.Quiet);
        }
        else if (!string.IsNullOrWhiteSpace(HintOverride))
        {
            var hint = " · " + HintOverride;
            if (col + TerminalText.Width(hint) + 14 <= viewportWidth)
                Append(hint, Ink.Quiet);
        }

        if (col + 8 <= viewportWidth)
        {
            Append("  ", Ink.Plain);
            Append("[展开]", Ink.Link, $"rich:expand:{Key}");
        }
        if (canToggleImageText && col + 8 <= viewportWidth)
        {
            Append(" ", Ink.Plain);
            Append(IsCurrentlyImage ? "[字符]" : "[图片]", Ink.Info, $"rich:mode:{Key}");
        }
        if (!string.IsNullOrEmpty(Source) && col + 8 <= viewportWidth)
        {
            Append(" ", Ink.Plain);
            Append("[复制]", Ink.Quiet, $"rich:copy:{Key}");
        }
        if (AllowInlinePan && NaturalTextWidth > viewportWidth && col + 14 <= viewportWidth)
        {
            Append("  ⇄ Shift+滚轮", Ink.Quiet);
        }

        var fullText = string.Concat(spans.Select(s => s.Text));
        if (TerminalText.Width(fullText) > viewportWidth)
        {
            var clipped = TerminalText.Clip(fullText, viewportWidth);
            zones = zoneList.Where(z => z.End <= viewportWidth).ToArray();
            return new ScreenRow(clipped, Ink.Quiet);
        }
        zones = zoneList.ToArray();
        return new ScreenRow(fullText, Ink.Quiet, Spans: StyledSpanList.From(spans));
    }

    internal static ScreenRow SliceTextRow(ScreenRow row, FuiRichBlock block, int lineIndex, int panX, int viewportWidth)
    {
        var (_, clamped, _) = ComputeHorizontalRange(block.NaturalTextWidth, viewportWidth, panX);
        if (block.UnclippedTextSpans is { } spanLines && (uint)lineIndex < (uint)spanLines.Length &&
            spanLines[lineIndex] is { } richSpans)
        {
            var slicedSpans = TerminalText.SliceSpans(richSpans, clamped, viewportWidth, out var spanText);
            return new ScreenRow(spanText, row.Ink, Spans: slicedSpans, Rich: row.Rich);
        }
        var sourceText = block.UnclippedTextLines is { } lines && (uint)lineIndex < (uint)lines.Length
            ? lines[lineIndex]
            : row.Text;
        var sliced = TerminalText.SliceColumns(sourceText, clamped, viewportWidth, out _, out _);
        return new ScreenRow(sliced, row.Ink, Rich: row.Rich);
    }

    internal static ScreenRow SliceTextRowWithFrame(ScreenRow row, FuiRichBlock block, int lineIndex,
        int panX, int innerWidth, string prefix, Ink prefixInk, string? suffix = null, int padInnerTo = -1)
    {
        var effInner = Math.Max(1, innerWidth);
        var (_, clamped, _) = ComputeHorizontalRange(block.NaturalTextWidth, effInner, panX);
        string bodyText;
        StyledSpanList? bodySpans = null;
        if (block.UnclippedTextSpans is { } spanLines && (uint)lineIndex < (uint)spanLines.Length &&
            spanLines[lineIndex] is { } richSpans)
        {
            bodySpans = TerminalText.SliceSpans(richSpans, clamped, effInner, out bodyText);
        }
        else
        {
            var sourceText = block.UnclippedTextLines is { } lines && (uint)lineIndex < (uint)lines.Length
                ? lines[lineIndex]
                : row.Text;
            bodyText = TerminalText.SliceColumns(sourceText, clamped, effInner, out _, out _);
        }

        var suf = suffix ?? "";
        var pad = padInnerTo >= 0 ? Math.Max(0, padInnerTo - TerminalText.Width(bodyText)) : 0;
        var fullText = prefix + bodyText + (pad > 0 ? new string(' ', pad) : "") + suf;

        if (prefix.Length == 0 && suf.Length == 0 && pad == 0)
            return new ScreenRow(fullText, row.Ink, Spans: bodySpans, Rich: row.Rich);

        var spans = new List<StyledSpan>((bodySpans?.Count ?? 1) + 3);
        if (prefix.Length > 0) spans.Add(new StyledSpan(prefix, prefixInk));
        if (bodySpans is { Count: > 0 })
            spans.AddRange(bodySpans);
        else if (bodyText.Length > 0)
            spans.Add(new StyledSpan(bodyText, row.Ink));
        if (pad > 0) spans.Add(new StyledSpan(new string(' ', pad), prefixInk));
        if (suf.Length > 0) spans.Add(new StyledSpan(suf, prefixInk));
        return new ScreenRow(fullText, row.Ink, Spans: StyledSpanList.From(spans), Rich: row.Rich);
    }
}

internal sealed record FuiRichRowMeta(
    FuiRichBlock Block,
    int LineIndex = -1,
    bool IsActionHeader = false,
    string? BandPrefix = null,
    Ink BandPrefixInk = Ink.ToolBorder,
    string? BandSuffix = null,
    int FramedInnerWidth = -1);

internal sealed record RichBlockHit(
    int RowStart,
    int RowEnd,
    FuiRichBlock Block,
    int HeaderRow = -1,
    MouseZone[]? HeaderZones = null);
