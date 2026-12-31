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
    Code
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
    Func<int, int, bool, DecodedImage?>? DynamicBitmapProvider = null)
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
        var sourceText = block.UnclippedTextLines is { } lines && (uint)lineIndex < (uint)lines.Length
            ? lines[lineIndex]
            : row.Text;
        var (_, clamped, _) = ComputeHorizontalRange(block.NaturalTextWidth, viewportWidth, panX);
        var sliced = TerminalText.SliceColumns(sourceText, clamped, viewportWidth, out _, out _);
        return new ScreenRow(sliced, row.Ink, Rich: row.Rich);
    }

    internal static ScreenRow SliceTextRowWithPrefix(ScreenRow row, FuiRichBlock block, int lineIndex,
        int panX, int viewportWidth, string prefix, Ink prefixInk)
    {
        var prefixW = TerminalText.Width(prefix);
        var innerW = Math.Max(1, viewportWidth - prefixW);
        var sourceText = block.UnclippedTextLines is { } lines && (uint)lineIndex < (uint)lines.Length
            ? lines[lineIndex]
            : row.Text;
        var (_, clamped, _) = ComputeHorizontalRange(block.NaturalTextWidth, innerW, panX);
        var sliced = TerminalText.SliceColumns(sourceText, clamped, innerW, out _, out _);
        var spans = prefixW > 0
            ? StyledSpanList.From([new StyledSpan(prefix, prefixInk), new StyledSpan(sliced, row.Ink)])
            : null;
        return new ScreenRow(prefix + sliced, row.Ink, Spans: spans, Rich: row.Rich);
    }
}

internal sealed record FuiRichRowMeta(
    FuiRichBlock Block,
    int LineIndex = -1,
    bool IsActionHeader = false,
    string? BandPrefix = null,
    Ink BandPrefixInk = Ink.ToolBorder);

internal sealed record RichBlockHit(
    int RowStart,
    int RowEnd,
    FuiRichBlock Block,
    int HeaderRow = -1,
    MouseZone[]? HeaderZones = null);
