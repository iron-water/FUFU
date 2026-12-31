using FuFuCode.Rendering;
using SkiaSharp;

namespace FuFuCode.Fui;

internal enum FuiRichViewportMode
{
    Image,
    Text,
    Source
}

/// <summary>
/// Fullscreen interactive pan/zoom viewer shared by ALL rich transcript blocks:
/// Mermaid, 9 built-in Skia charts, extension diagrams (PlantUML/Draw.io), LaTeX/TikZ/Typst formulas,
/// wide Markdown tables, embedded/attached images, and code blocks.
/// </summary>
internal sealed class FuiRichViewport
{
    internal const int MinZoomPercent = 50;
    internal const int MaxZoomPercent = 400;

    internal FuiRichBlock Block { get; }
    internal FuiRichViewportMode Mode { get; private set; }
    internal int ZoomPercent { get; private set; } = 100;
    internal bool AutoFit { get; private set; } = true;
    internal int PanX { get; private set; }
    internal int PanY { get; private set; }
    internal string? StatusMessage { get; set; }

    private int _cachedZoom = -1;
    private bool _cachedDark;
    private bool _cachedAutoFit;
    private int _cachedViewW = -1;
    private int _cachedViewH = -1;
    private DecodedImage? _cachedBitmap;
    private string[]? _cachedTextLines;
    private int _cachedTextWidth;
    private string? _lastRenderError;

    internal FuiRichViewport(FuiRichBlock block, bool preferImage = true)
    {
        Block = block ?? throw new ArgumentNullException(nameof(block));
        Mode = preferImage && block.SupportsImageMode
            ? FuiRichViewportMode.Image
            : block.SupportsTextMode
                ? FuiRichViewportMode.Text
                : FuiRichViewportMode.Source;
    }

    internal FuiRichViewportMode[] AvailableModes
    {
        get
        {
            var list = new List<FuiRichViewportMode>(3);
            if (Block.SupportsImageMode) list.Add(FuiRichViewportMode.Image);
            if (Block.SupportsTextMode) list.Add(FuiRichViewportMode.Text);
            if (!string.IsNullOrEmpty(Block.Source)) list.Add(FuiRichViewportMode.Source);
            if (list.Count == 0) list.Add(FuiRichViewportMode.Text);
            return list.ToArray();
        }
    }

    internal void CycleMode()
    {
        var modes = AvailableModes;
        if (modes.Length <= 1) return;
        var idx = Array.IndexOf(modes, Mode);
        Mode = modes[(idx + 1 + modes.Length) % modes.Length];
        PanX = 0;
        PanY = 0;
        AutoFit = true;
        ZoomPercent = 100;
        InvalidateCache();
    }

    internal void SetZoom(int zoomPercent)
    {
        AutoFit = false;
        ZoomPercent = Math.Clamp(zoomPercent, MinZoomPercent, MaxZoomPercent);
        InvalidateCache();
    }

    internal void ZoomBy(int deltaPercent) => SetZoom(ZoomPercent + deltaPercent);

    internal void ResetFit()
    {
        AutoFit = true;
        ZoomPercent = 100;
        PanX = 0;
        PanY = 0;
        InvalidateCache();
    }

    internal void PanBy(int dx, int dy)
    {
        PanX = Math.Max(0, PanX + dx);
        PanY = Math.Max(0, PanY + dy);
    }

    private void InvalidateCache()
    {
        _cachedBitmap = null;
        _cachedZoom = -1;
        _lastRenderError = null;
    }

    internal ScreenRow[] RenderRegion(int columns, int height, bool isDark, ImageCells? cell,
        out int barRowOffset, out MouseZone[] barZones, out int contentTopOffset, out int contentBottomOffset)
    {
        columns = Math.Max(1, columns);
        height = Math.Max(2, height);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        barRowOffset = 0;
        contentTopOffset = 1;
        contentBottomOffset = Math.Max(1, height - 2);
        var bodyRows = Math.Max(1, height - 2);
        var statusRowIndex = height - 1;

        var modeLabel = Mode switch
        {
            FuiRichViewportMode.Image => cell is not null ? "高清图片" : "半块图片",
            FuiRichViewportMode.Text => "字符排版",
            _ => "源码"
        };

        var extraStatus = "";
        if (Mode == FuiRichViewportMode.Image)
        {
            var cellW = cell?.Width ?? 9;
            var cellH = cell?.Height ?? 18;
            var viewPxW = Math.Max(64, columns * cellW);
            var viewPxH = Math.Max(48, bodyRows * (cell is not null ? cellH : 2));
            var bitmap = EnsureBitmap(isDark, viewPxW, viewPxH);
            if (bitmap is null)
            {
                var err = _lastRenderError ?? "当前内容不支持图像模式，可按 M 切换字符/源码视图";
                rows[1] = new(TerminalText.Clip("  " + err, columns), Ink.Error);
                extraStatus = "图像不可用";
            }
            else
            {
                var maxPanPxX = Math.Max(0, bitmap.Width - viewPxW);
                var maxPanPxY = Math.Max(0, bitmap.Height - (cell is not null ? bodyRows * cellH : bodyRows * 2));
                var stepPxX = Math.Max(12, cellW * 2);
                var stepPxY = Math.Max(12, cell is not null ? cellH : 4);
                var pxX = Math.Clamp(PanX * stepPxX, 0, maxPanPxX);
                var pxY = Math.Clamp(PanY * stepPxY, 0, maxPanPxY);
                PanX = maxPanPxX == 0 ? 0 : (pxX + stepPxX / 2) / stepPxX;
                PanY = maxPanPxY == 0 ? 0 : (pxY + stepPxY / 2) / stepPxY;

                var cropW = Math.Min(viewPxW, bitmap.Width - pxX);
                var cropH = Math.Min(cell is not null ? bodyRows * cellH : bodyRows * 2, bitmap.Height - pxY);
                var cropped = CropRgba(bitmap, pxX, pxY, cropW, cropH);
                var raster = cell is { } c
                    ? ImageRaster.Create([], null, columns, c, bodyRows, predecoded: cropped)
                    : ImageRaster.CreateHalfBlock([], null, columns, bodyRows,
                        isDark ? 0x121622 : 0xF8FAFC, predecoded: cropped);
                if (raster is not null)
                {
                    var yStart = 1 + Math.Max(0, (bodyRows - raster.Strips.Count) / 2);
                    for (var i = 0; i < raster.Strips.Count && yStart + i < statusRowIndex; i++)
                    {
                        var strip = raster.Strips[i];
                        if (strip.Length > 0)
                            rows[yStart + i] = new("", Ink.Plain, [new ImageStrip(0, strip)]);
                    }
                    extraStatus = $"{bitmap.Width}×{bitmap.Height}px · 视口 ({pxX},{pxY})";
                }
                else
                {
                    rows[1] = new(TerminalText.Clip("  视口切片编码失败", columns), Ink.Error);
                }
            }
        }
        else
        {
            var lines = EnsureTextLines(columns);
            var maxPanX = Math.Max(0, _cachedTextWidth - columns);
            var maxPanY = Math.Max(0, lines.Length - bodyRows);
            PanX = Math.Clamp(PanX, 0, maxPanX);
            PanY = Math.Clamp(PanY, 0, maxPanY);
            for (var i = 0; i < bodyRows && PanY + i < lines.Length; i++)
            {
                var line = TerminalText.SliceColumns(lines[PanY + i], PanX, columns, out _, out _);
                rows[1 + i] = new(line, Mode == FuiRichViewportMode.Source ? Ink.Code : Ink.Assistant);
            }
            var endCol = Math.Min(_cachedTextWidth, PanX + columns);
            var endRow = Math.Min(lines.Length, PanY + bodyRows);
            extraStatus = $"列 {Math.Min(_cachedTextWidth, PanX + 1)}–{endCol}/{Math.Max(1, _cachedTextWidth)} · 行 {Math.Min(lines.Length, PanY + 1)}–{endRow}/{Math.Max(1, lines.Length)}";
        }

        // Top action bar with clickable chips
        rows[0] = BuildTopBar(columns, modeLabel, out barZones);

        // Bottom hint/status bar
        var status = !string.IsNullOrWhiteSpace(StatusMessage)
            ? StatusMessage!
            : Mode == FuiRichViewportMode.Image
                ? $"{extraStatus} · 拖拽/方向键平移 · Ctrl+滚轮/±缩放 · M 切模式 · 0 适应 · C 复制 · Esc 返回"
                : $"{extraStatus} · 拖拽/方向键/Shift+滚轮平移 · M 切模式 · 0 复位 · C 复制 · Esc 返回";
        rows[statusRowIndex] = new(TerminalText.Clip("  " + status, columns), Ink.Quiet);
        return rows;
    }

    private ScreenRow BuildTopBar(int columns, string modeLabel, out MouseZone[] zones)
    {
        var spans = new List<StyledSpan>(16);
        var zoneList = new List<MouseZone>(8);
        var col = 0;

        void Add(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0) return;
            var w = TerminalText.Width(text);
            spans.Add(new(text, ink));
            if (action is not null && w > 0)
                zoneList.Add(new(col, col + w, action));
            col += w;
        }

        Add("◈ " + TerminalText.Clip(Block.Title, Math.Max(8, columns / 3)), Ink.Header);
        Add($" [{modeLabel}]", Ink.Info);
        if (Mode == FuiRichViewportMode.Image)
        {
            Add($" {(AutoFit ? "适应" : $"{ZoomPercent}%")}", Ink.Quiet);
            if (col + 14 <= columns)
            {
                Add("  ", Ink.Plain);
                Add("[−]", Ink.Link, "rv:zoom-out");
                Add(" ", Ink.Plain);
                Add("[+]", Ink.Link, "rv:zoom-in");
                Add(" ", Ink.Plain);
                Add("[适应]", Ink.Link, "rv:fit");
            }
        }
        else if (col + 8 <= columns)
        {
            Add("  ", Ink.Plain);
            Add("[复位]", Ink.Link, "rv:fit");
        }
        if (AvailableModes.Length > 1 && col + 10 <= columns)
        {
            Add(" ", Ink.Plain);
            Add("[切换视图]", Ink.Info, "rv:mode");
        }
        if (!string.IsNullOrEmpty(Block.Source) && col + 8 <= columns)
        {
            Add(" ", Ink.Plain);
            Add("[复制]", Ink.Quiet, "rv:copy");
        }
        if (col + 8 <= columns)
        {
            Add(" ", Ink.Plain);
            Add("[×关闭]", Ink.ToolWarn, "rv:close");
        }

        var full = string.Concat(spans.Select(s => s.Text));
        if (TerminalText.Width(full) > columns)
        {
            zones = zoneList.Where(z => z.End <= columns).ToArray();
            return new(TerminalText.Clip(full, columns), Ink.Header);
        }
        zones = zoneList.ToArray();
        return new(full, Ink.Header, Spans: StyledSpanList.From(spans));
    }

    private DecodedImage? EnsureBitmap(bool isDark, int viewW, int viewH)
    {
        if (_cachedBitmap is not null && _cachedDark == isDark && _cachedAutoFit == AutoFit &&
            _cachedZoom == ZoomPercent && (!AutoFit || (_cachedViewW == viewW && _cachedViewH == viewH)))
            return _cachedBitmap;

        _cachedDark = isDark;
        _cachedAutoFit = AutoFit;
        _cachedZoom = ZoomPercent;
        _cachedViewW = viewW;
        _cachedViewH = viewH;
        _lastRenderError = null;

        var scale = AutoFit ? 1.0 : ZoomPercent / 100.0;
        var targetW = AutoFit ? viewW : Math.Clamp((int)Math.Round(viewW * scale), 120, 2400);
        var targetH = AutoFit ? viewH : Math.Clamp((int)Math.Round(viewH * scale), 90, 2400);

        DecodedImage? decoded = null;
        if (Block.DynamicBitmapProvider is { } provider)
        {
            decoded = provider(targetW, targetH, isDark);
        }
        else if (Block.Kind == FuiRichBlockKind.Mermaid)
        {
            decoded = MermaidSkiaRenderer.TryRenderBitmap(Block.Source, isDark, targetW, targetH,
                preferredLayoutWidthPx: Math.Max(640f, viewW));
        }
        else if (Block.Kind == FuiRichBlockKind.Diagram)
        {
            var img = DiagramRenderer.TryRender(Block.Language, Block.Source, isDark, out var err, targetW, targetH);
            if (img is not null) decoded = new(img.Rgba, img.Width, img.Height, Block.Language.ToUpperInvariant());
            else _lastRenderError = err;
        }
        else if (Block.Kind == FuiRichBlockKind.PluginDiagram)
        {
            var payload = !string.IsNullOrEmpty(Block.LocalFilePath)
                ? FuiDiagramHost.Default.RenderFilePayload(Block.LocalFilePath, isDark, targetW, targetH)
                : FuiDiagramHost.Default.RenderFencePayload(Block.Language, Block.Source, isDark, targetW, targetH);
            if (payload.Payload is { Data.Length: > 0 } data)
                decoded = ImageDecoder.TryDecode(data.Data, data.MediaType, targetW, targetH);
            else
                _lastRenderError = payload.Notice;
        }
        else if (Block.Kind is FuiRichBlockKind.Formula or FuiRichBlockKind.TypstDoc)
        {
            var opts = (Block.MathOptions ?? FormulaRenderOptions.Default) with
            {
                IsDark = isDark,
                MaxWidthPxOverride = Math.Clamp(targetW, 64, FormulaRaster.MaxWidthPx),
                MaxHeightPxOverride = Math.Clamp(targetH, 64, FormulaRaster.MaxHeightPx)
            };
            if (Block.Kind == FuiRichBlockKind.TypstDoc)
            {
                if (TypstRaster.TryRenderDocumentBitmap(Block.Source, targetW, targetH, opts, out var tImg, out var diag))
                    decoded = tImg;
                else _lastRenderError = diag;
            }
            else if (Block.Language.Equals("tikz", StringComparison.OrdinalIgnoreCase))
            {
                if (TikzRaster.TryRenderBitmap(Block.Source, opts, out var tkImg, out var err))
                    decoded = tkImg;
                else _lastRenderError = err;
            }
            else if (Block.Language.StartsWith("typ", StringComparison.OrdinalIgnoreCase))
            {
                if (TypstRaster.TryRenderMathBitmap(Block.Source, Block.DisplayMath, targetW, targetH, opts, out var tmImg, out var err))
                    decoded = tmImg;
                else _lastRenderError = err;
            }
            else
            {
                if (FormulaRaster.TryRenderBitmap(Block.Source, Block.DisplayMath, opts, out var fImg))
                    decoded = fImg;
                else _lastRenderError = "公式渲染失败";
            }
        }
        else if (Block.Kind == FuiRichBlockKind.Image)
        {
            if (Block.ImageBytes is { Length: > 0 } bytes)
                decoded = ImageDecoder.TryDecode(bytes, Block.ImageMime, targetW, targetH);
            else if (!string.IsNullOrEmpty(Block.LocalFilePath) && File.Exists(Block.LocalFilePath))
                decoded = ImageDecoder.TryDecode(File.ReadAllBytes(Block.LocalFilePath), Block.ImageMime, targetW, targetH);
        }

        _cachedBitmap = decoded;
        return decoded;
    }

    private string[] EnsureTextLines(int columns)
    {
        if (Mode == FuiRichViewportMode.Source)
        {
            var raw = Block.Source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            _cachedTextWidth = raw.Length == 0 ? 0 : raw.Max(l => TerminalText.Width(l));
            return raw;
        }
        if (_cachedTextLines is not null) return _cachedTextLines;
        if (Block.UnclippedTextLines is { Length: > 0 } pre)
        {
            _cachedTextLines = pre;
            _cachedTextWidth = Math.Max(Block.NaturalTextWidth, pre.Max(l => TerminalText.Width(l)));
            return pre;
        }
        if (Block.Kind == FuiRichBlockKind.Mermaid &&
            MermaidDiagram.TryRenderUnclipped(Block.Source, Math.Max(120, columns), out var mer, out var mw, out _))
        {
            _cachedTextLines = mer;
            _cachedTextWidth = mw;
            return mer;
        }
        if (Block.Kind == FuiRichBlockKind.Diagram &&
            FuiRichDiagramDispatcher.TryRenderTextOnly(Block.Language, Block.Source, Math.Max(120, columns), out var diag, out _) &&
            diag is { Length: > 0 })
        {
            _cachedTextLines = diag;
            _cachedTextWidth = diag.Max(l => TerminalText.Width(l));
            return diag;
        }
        var fallback = Block.Source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        _cachedTextLines = fallback;
        _cachedTextWidth = fallback.Length == 0 ? 0 : fallback.Max(l => TerminalText.Width(l));
        return fallback;
    }

    private static DecodedImage CropRgba(DecodedImage src, int x, int y, int w, int h)
    {
        if (x == 0 && y == 0 && w == src.Width && h == src.Height) return src;
        var dst = new byte[w * h * 4];
        var srcStride = src.Width * 4;
        var dstStride = w * 4;
        for (var row = 0; row < h; row++)
        {
            var srcOffset = (y + row) * srcStride + x * 4;
            Buffer.BlockCopy(src.Rgba, srcOffset, dst, row * dstStride, dstStride);
        }
        return new DecodedImage(dst, w, h, src.FormatLabel);
    }
}
