using System.Runtime.InteropServices;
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
    private const double MaxAutoFitUpscale = 3.0;

    internal FuiRichBlock Block { get; }
    internal FuiRichViewportMode Mode { get; private set; }
    internal int ZoomPercent { get; private set; } = 100;
    internal bool AutoFit { get; private set; } = true;
    internal int PanX { get; private set; }
    internal int PanY { get; private set; }
    internal string? StatusMessage { get; set; }

    // Last rendered image viewport geometry (used for center-preserving zoom and 1:1 cell-to-pixel pan).
    internal int LastSourceWidthPx { get; private set; }
    internal int LastSourceHeightPx { get; private set; }
    internal int LastVirtualWidthPx { get; private set; }
    internal int LastVirtualHeightPx { get; private set; }
    internal int LastRenderedColumns { get; private set; }
    internal int LastRenderedRows { get; private set; }

    private int _lastCellW = 9;
    private int _lastCellH = 18;
    private bool _lastIsHalfBlock;
    private int _lastViewPxW;
    private int _lastViewPxH;

    // Source bitmap cache (kept independent of pan/crop so zooming and dragging never re-decode PNG/JPEG).
    private DecodedImage? _cachedSource;
    private bool _cachedSourceDark;
    private int _cachedSourceBucketW = -1;
    private int _cachedSourceBucketH = -1;

    // Encoded terminal strip cache (avoids re-sampling & re-encoding SIXEL on idle frames).
    private ImageRaster? _cachedRaster;
    private string? _cachedRasterKey;
    private int _cachedRasterSrcW;
    private int _cachedRasterSrcH;
    private int _cachedRasterVirtW;
    private int _cachedRasterVirtH;
    private int _cachedRasterPanX;
    private int _cachedRasterPanY;

    private string[]? _cachedTextLines;
    private StyledSpanList?[]? _cachedTextSpans;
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

    internal bool HasCopyTarget =>
        !string.IsNullOrEmpty(Block.Source) || !string.IsNullOrEmpty(Block.LocalFilePath);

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
        InvalidateRasterCache();
    }

    internal void SetZoom(int zoomPercent)
    {
        var nextZoom = Math.Clamp(zoomPercent, MinZoomPercent, MaxZoomPercent);
        var prevFactor = AutoFit ? 1.0 : ZoomPercent / 100.0;
        var nextFactor = nextZoom / 100.0;

        if (Mode == FuiRichViewportMode.Image && _lastViewPxW > 0 && _lastViewPxH > 0 &&
            LastVirtualWidthPx > 0 && LastVirtualHeightPx > 0 && prevFactor > 0)
        {
            // Keep the currently centered point anchored in view as zoom changes.
            var cx = LastVirtualWidthPx > _lastViewPxW
                ? (PanX + _lastViewPxW * 0.5) / LastVirtualWidthPx
                : 0.5;
            var cy = LastVirtualHeightPx > _lastViewPxH
                ? (PanY + _lastViewPxH * 0.5) / LastVirtualHeightPx
                : 0.5;
            var ratio = nextFactor / prevFactor;
            var predW = Math.Max(1.0, LastVirtualWidthPx * ratio);
            var predH = Math.Max(1.0, LastVirtualHeightPx * ratio);
            PanX = Math.Max(0, (int)Math.Round(cx * predW - _lastViewPxW * 0.5));
            PanY = Math.Max(0, (int)Math.Round(cy * predH - _lastViewPxH * 0.5));
        }

        AutoFit = false;
        ZoomPercent = nextZoom;
        InvalidateRasterCache();
    }

    internal void ZoomBy(int deltaPercent) => SetZoom(ZoomPercent + deltaPercent);

    internal void ResetFit()
    {
        AutoFit = true;
        ZoomPercent = 100;
        PanX = 0;
        PanY = 0;
        InvalidateRasterCache();
    }

    internal void ResetPan()
    {
        PanX = 0;
        PanY = 0;
        InvalidateRasterCache();
    }

    /// <summary>
    /// Pans the viewport by terminal cell increments (1:1 pixel-accurate in Image mode, 1:1 col/row in Text/Source mode).
    /// </summary>
    internal void PanBy(int dxCells, int dyCells)
    {
        if (Mode == FuiRichViewportMode.Image)
        {
            var pxPerCol = _lastIsHalfBlock ? 1 : Math.Max(4, _lastCellW);
            var pxPerRow = _lastIsHalfBlock ? 2 : Math.Max(8, _lastCellH);
            PanX = Math.Max(0, PanX + dxCells * pxPerCol);
            PanY = Math.Max(0, PanY + dyCells * pxPerRow);
            InvalidateRasterCache();
        }
        else
        {
            PanX = Math.Max(0, PanX + dxCells);
            PanY = Math.Max(0, PanY + dyCells);
        }
    }

    private void InvalidateRasterCache()
    {
        _cachedRaster = null;
        _cachedRasterKey = null;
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
            var isHalfBlock = cell is null;
            var cellW = cell?.Width ?? 1;
            var cellH = cell?.Height ?? 2;
            var viewPxW = isHalfBlock
                ? Math.Clamp(columns, 16, ImageRaster.MaxViewportHalfBlockCols)
                : Math.Clamp((int)Math.Min(ImageRaster.MaxViewportWidth, columns * (long)cellW), 64, ImageRaster.MaxViewportWidth);
            var viewPxH = isHalfBlock
                ? Math.Clamp(bodyRows * 2, 16, ImageRaster.MaxViewportHalfBlockCols * 2)
                : Math.Clamp((int)Math.Min(ImageRaster.MaxViewportHeight, bodyRows * (long)cellH), 48, ImageRaster.MaxViewportHeight);

            _lastIsHalfBlock = isHalfBlock;
            _lastCellW = cellW;
            _lastCellH = cellH;
            _lastViewPxW = viewPxW;
            _lastViewPxH = viewPxH;

            var rasterKey = $"{isDark}|{AutoFit}|{ZoomPercent}|{PanX}|{PanY}|{columns}|{bodyRows}|{cellW}|{cellH}|{isHalfBlock}|{cell?.Background ?? 0}";
            ImageRaster? raster = null;
            int srcW = 0, srcH = 0, virtW = 0, virtH = 0;

            if (_cachedRaster is not null && string.Equals(_cachedRasterKey, rasterKey, StringComparison.Ordinal))
            {
                raster = _cachedRaster;
                srcW = _cachedRasterSrcW;
                srcH = _cachedRasterSrcH;
                virtW = _cachedRasterVirtW;
                virtH = _cachedRasterVirtH;
                PanX = _cachedRasterPanX;
                PanY = _cachedRasterPanY;
            }
            else
            {
                DecodedImage? slice = null;
                if (Block.Kind == FuiRichBlockKind.Mermaid && Block.DynamicBitmapProvider is null)
                {
                    if (MermaidSkiaRenderer.TryRenderViewportSlice(
                            Block.Source, isDark, ZoomPercent, AutoFit, PanX, PanY, viewPxW, viewPxH,
                            preferredLayoutWidthPx: Math.Max(640f, isHalfBlock ? 960f : viewPxW),
                            out slice, out srcW, out srcH, out virtW, out virtH,
                            out var clampedX, out var clampedY, out var merErr))
                    {
                        PanX = clampedX;
                        PanY = clampedY;
                    }
                    else
                    {
                        _lastRenderError = merErr;
                    }
                }
                else
                {
                    var source = EnsureSourceBitmap(isDark, viewPxW, viewPxH);
                    if (source is not null && source.Width > 0 && source.Height > 0)
                    {
                        srcW = source.Width;
                        srcH = source.Height;
                        var fitScale = Math.Min((double)viewPxW / srcW, (double)viewPxH / srcH);
                        fitScale = Math.Min(fitScale, MaxAutoFitUpscale);
                        var zoomFactor = AutoFit ? 1.0 : Math.Clamp(ZoomPercent, MinZoomPercent, MaxZoomPercent) / 100.0;
                        var effectiveScale = Math.Max(0.05, fitScale * zoomFactor);
                        slice = ResampleViewportCrop(source, effectiveScale, PanX, PanY, viewPxW, viewPxH,
                            out virtW, out virtH, out var clampedX, out var clampedY);
                        if (slice is not null)
                        {
                            PanX = clampedX;
                            PanY = clampedY;
                        }
                        else
                        {
                            _lastRenderError = "图像缩放切片失败";
                        }
                    }
                }

                if (slice is not null)
                {
                    raster = cell is { } c
                        ? ImageRaster.Create([], null, columns, c, bodyRows, predecoded: slice,
                            maxDisplayWidth: viewPxW, maxDisplayHeight: viewPxH)
                        : ImageRaster.CreateHalfBlock([], null, columns, bodyRows,
                            isDark ? 0x121622 : 0xF8FAFC, predecoded: slice, maxColumns: columns);

                    if (raster is not null)
                    {
                        _cachedRaster = raster;
                        _cachedRasterKey = $"{isDark}|{AutoFit}|{ZoomPercent}|{PanX}|{PanY}|{columns}|{bodyRows}|{cellW}|{cellH}|{isHalfBlock}|{cell?.Background ?? 0}";
                        _cachedRasterSrcW = srcW;
                        _cachedRasterSrcH = srcH;
                        _cachedRasterVirtW = virtW;
                        _cachedRasterVirtH = virtH;
                        _cachedRasterPanX = PanX;
                        _cachedRasterPanY = PanY;
                    }
                }
            }

            if (raster is not null)
            {
                LastSourceWidthPx = srcW;
                LastSourceHeightPx = srcH;
                LastVirtualWidthPx = virtW;
                LastVirtualHeightPx = virtH;
                LastRenderedColumns = raster.Columns;
                LastRenderedRows = raster.Strips.Count;

                var xCol = Math.Max(0, (columns - raster.Columns) / 2);
                var yStart = 1 + Math.Max(0, (bodyRows - raster.Strips.Count) / 2);
                for (var i = 0; i < raster.Strips.Count && yStart + i < statusRowIndex; i++)
                {
                    var strip = raster.Strips[i];
                    if (strip.Length > 0)
                        rows[yStart + i] = new("", Ink.Plain, [new ImageStrip(xCol, strip)]);
                }

                extraStatus = AutoFit
                    ? $"{srcW}×{srcH}px · 适应 ({virtW}×{virtH}px)"
                    : $"{srcW}×{srcH}px · {ZoomPercent}% ({virtW}×{virtH}px) · 视口 ({PanX},{PanY})";
            }
            else
            {
                LastRenderedColumns = 0;
                LastRenderedRows = 0;
                var err = _lastRenderError ?? "当前内容不支持图像模式，可按 M 切换字符/源码视图";
                rows[1] = new(TerminalText.Clip("  " + err, columns), Ink.Error);
                extraStatus = "图像不可用";
            }
        }
        else
        {
            var lines = EnsureTextLines(columns, out var spanLines);
            var maxPanX = Math.Max(0, _cachedTextWidth - columns);
            var maxPanY = Math.Max(0, lines.Length - bodyRows);
            PanX = Math.Clamp(PanX, 0, maxPanX);
            PanY = Math.Clamp(PanY, 0, maxPanY);
            var rowInk = Mode == FuiRichViewportMode.Source ? Ink.Code : Ink.Assistant;
            for (var i = 0; i < bodyRows && PanY + i < lines.Length; i++)
            {
                var srcIdx = PanY + i;
                if (spanLines is not null && (uint)srcIdx < (uint)spanLines.Length && spanLines[srcIdx] is { } sp)
                {
                    var slicedSpans = TerminalText.SliceSpans(sp, PanX, columns, out var spanText);
                    rows[1 + i] = new(spanText, rowInk, Spans: slicedSpans);
                }
                else
                {
                    var line = TerminalText.SliceColumns(lines[srcIdx], PanX, columns, out _, out _);
                    rows[1 + i] = new(line, rowInk);
                }
            }
            var endCol = Math.Min(_cachedTextWidth, PanX + columns);
            var endRow = Math.Min(lines.Length, PanY + bodyRows);
            extraStatus = $"列 {Math.Min(_cachedTextWidth, PanX + 1)}–{endCol}/{Math.Max(1, _cachedTextWidth)} · 行 {Math.Min(lines.Length, PanY + 1)}–{endRow}/{Math.Max(1, lines.Length)}";
        }

        // Top action bar with clickable chips
        rows[0] = BuildTopBar(columns, modeLabel, out barZones);

        // Bottom hint/status bar (only advertise shortcuts that actually apply to this block)
        string status;
        if (!string.IsNullOrWhiteSpace(StatusMessage))
        {
            status = StatusMessage!;
        }
        else
        {
            var hints = new List<string>(6) { extraStatus };
            hints.Add(Mode == FuiRichViewportMode.Image ? "拖拽/方向键平移" : "拖拽/方向键/Shift+滚轮平移");
            if (Mode == FuiRichViewportMode.Image) hints.Add("Ctrl+滚轮/±缩放");
            if (AvailableModes.Length > 1) hints.Add("M 切模式");
            hints.Add(Mode == FuiRichViewportMode.Image ? "0 适应" : "0 复位");
            if (HasCopyTarget) hints.Add("C 复制");
            hints.Add("Esc 返回");
            status = string.Join(" · ", hints);
        }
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
        if (HasCopyTarget && col + 8 <= columns)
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

    private DecodedImage? EnsureSourceBitmap(bool isDark, int viewW, int viewH)
    {
        // For static raster images and Skia diagrams, decode/render once per theme at high resolution;
        // for SVG / Formula / Typst / PluginDiagram / DynamicBitmapProvider, bucket target size gently so
        // zooming in re-rasterizes vector sources crisply without thrashing on every pan tick.
        var isVectorReRender = Block.DynamicBitmapProvider is not null ||
            Block.Kind is FuiRichBlockKind.PluginDiagram or FuiRichBlockKind.Formula or FuiRichBlockKind.TypstDoc ||
            (Block.Kind == FuiRichBlockKind.Image && IsSvgImageHint(Block));

        var zoomBoost = isVectorReRender && !AutoFit ? Math.Clamp(ZoomPercent / 100.0, 1.0, 2.0) : 1.0;
        var reqW = isVectorReRender
            ? Math.Clamp((int)Math.Round(Math.Max(960, viewW) * zoomBoost), 480, 2400)
            : 0;
        var reqH = isVectorReRender
            ? Math.Clamp((int)Math.Round(Math.Max(540, viewH) * zoomBoost), 320, 1600)
            : 0;

        if (_cachedSource is not null && _cachedSourceDark == isDark &&
            (!isVectorReRender || (_cachedSourceBucketW == reqW && _cachedSourceBucketH == reqH)))
            return _cachedSource;

        _cachedSourceDark = isDark;
        _cachedSourceBucketW = reqW;
        _cachedSourceBucketH = reqH;
        _lastRenderError = null;

        DecodedImage? decoded = null;
        if (Block.DynamicBitmapProvider is { } provider)
        {
            decoded = provider(reqW, reqH, isDark);
        }
        else if (Block.Kind == FuiRichBlockKind.Diagram)
        {
            var img = DiagramRenderer.TryRender(Block.Language, Block.Source, isDark, out var err, 1600, 1200);
            if (img is not null) decoded = new(img.Rgba, img.Width, img.Height, Block.Language.ToUpperInvariant());
            else _lastRenderError = err;
        }
        else if (Block.Kind == FuiRichBlockKind.PluginDiagram)
        {
            var payload = !string.IsNullOrEmpty(Block.LocalFilePath)
                ? FuiDiagramHost.Default.RenderFilePayload(Block.LocalFilePath, isDark, reqW, reqH)
                : !string.IsNullOrEmpty(Block.Source)
                    ? FuiDiagramHost.Default.RenderFencePayload(Block.Language, Block.Source, isDark, reqW, reqH)
                    : null;
            if (payload?.Payload is { Data.Length: > 0 } data)
                decoded = ImageDecoder.TryDecode(data.Data, data.MediaType, reqW, reqH);
            else if ((Block.ImageBytes ?? Block.LoadImageBytes?.Invoke()) is { Length: > 0 } fallbackBytes)
                decoded = ImageDecoder.TryDecode(fallbackBytes, Block.ImageMime, reqW, reqH);
            else
                _lastRenderError = string.IsNullOrWhiteSpace(payload?.Notice) ? "插件图表渲染失败" : payload.Notice;
        }
        else if (Block.Kind is FuiRichBlockKind.Formula or FuiRichBlockKind.TypstDoc)
        {
            var opts = (Block.MathOptions ?? FormulaRenderOptions.Default) with
            {
                IsDark = isDark,
                MaxWidthPxOverride = Math.Clamp(reqW, 64, FormulaRaster.MaxWidthPx),
                MaxHeightPxOverride = Math.Clamp(reqH, 64, FormulaRaster.MaxHeightPx)
            };
            if (Block.Kind == FuiRichBlockKind.TypstDoc)
            {
                if (TypstRaster.TryRenderDocumentBitmap(Block.Source, reqW, reqH, opts, out var tImg, out var diag))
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
                if (TypstRaster.TryRenderMathBitmap(Block.Source, Block.DisplayMath, reqW, reqH, opts, out var tmImg, out var err))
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
            var rawBytes = Block.ImageBytes;
            if (rawBytes is null or { Length: 0 } && Block.LoadImageBytes is { } loader)
                rawBytes = loader();
            if (rawBytes is { Length: > 0 })
            {
                decoded = ImageDecoder.TryDecode(rawBytes, Block.ImageMime, reqW, reqH);
            }
            else if (!string.IsNullOrEmpty(Block.LocalFilePath) && File.Exists(Block.LocalFilePath))
            {
                try
                {
                    decoded = ImageDecoder.TryDecode(File.ReadAllBytes(Block.LocalFilePath), Block.ImageMime, reqW, reqH);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _lastRenderError = "无法读取本地图片：" + ex.Message;
                }
            }
            if (decoded is null && _lastRenderError is null)
                _lastRenderError = "图片解码失败";
        }

        _cachedSource = decoded;
        return decoded;
    }

    private static bool IsSvgImageHint(FuiRichBlock block) =>
        string.Equals(block.ImageMime, "image/svg+xml", StringComparison.OrdinalIgnoreCase) ||
        (block.LocalFilePath is { Length: > 0 } p &&
         (p.EndsWith(".svg", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".svgz", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Samples only the visible viewport window from <paramref name="src"/> at <paramref name="scale"/>
    /// in premultiplied RGBA space (O(viewport) memory even at 400% zoom on 4K images, zero alpha fringe).
    /// </summary>
    internal static DecodedImage? ResampleViewportCrop(
        DecodedImage src,
        double scale,
        int panX,
        int panY,
        int viewPxW,
        int viewPxH,
        out int virtW,
        out int virtH,
        out int clampedPanX,
        out int clampedPanY)
    {
        virtW = Math.Max(1, (int)Math.Round(src.Width * scale));
        virtH = Math.Max(1, (int)Math.Round(src.Height * scale));
        clampedPanX = Math.Clamp(panX, 0, Math.Max(0, virtW - viewPxW));
        clampedPanY = Math.Clamp(panY, 0, Math.Max(0, virtH - viewPxH));

        var outW = Math.Clamp(Math.Min(viewPxW, virtW - clampedPanX), 1, ImageRaster.MaxViewportWidth);
        var outH = Math.Clamp(Math.Min(viewPxH, virtH - clampedPanY), 1, ImageRaster.MaxViewportHeight);

        // Exact 1:1 unscaled fast path: direct row slice with zero Skia allocation.
        if (virtW == src.Width && virtH == src.Height)
            return CropRgba(src, clampedPanX, clampedPanY, outW, outH);

        try
        {
            var srcBytes = checked(src.Width * src.Height * 4);
            if (src.Rgba.Length < srcBytes) return null;

            using var premulSrc = new SKBitmap(new SKImageInfo(src.Width, src.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
            var srcPtr = premulSrc.GetPixels();
            if (srcPtr == nint.Zero || premulSrc.ByteCount < srcBytes) return null;
            unsafe
            {
                var dst = new Span<byte>((void*)srcPtr, srcBytes);
                var rgba = src.Rgba;
                for (var i = 0; i < srcBytes; i += 4)
                {
                    var a = rgba[i + 3];
                    if (a == 255)
                    {
                        dst[i] = rgba[i];
                        dst[i + 1] = rgba[i + 1];
                        dst[i + 2] = rgba[i + 2];
                        dst[i + 3] = 255;
                    }
                    else if (a == 0)
                    {
                        dst[i] = dst[i + 1] = dst[i + 2] = dst[i + 3] = 0;
                    }
                    else
                    {
                        dst[i] = (byte)((rgba[i] * a + 127) / 255);
                        dst[i + 1] = (byte)((rgba[i + 1] * a + 127) / 255);
                        dst[i + 2] = (byte)((rgba[i + 2] * a + 127) / 255);
                        dst[i + 3] = a;
                    }
                }
            }

            var sx0 = (float)(clampedPanX / scale);
            var sy0 = (float)(clampedPanY / scale);
            var sx1 = (float)Math.Min(src.Width, (clampedPanX + outW) / scale);
            var sy1 = (float)Math.Min(src.Height, (clampedPanY + outH) / scale);
            if (sx1 <= sx0) sx1 = Math.Min(src.Width, sx0 + 1f);
            if (sy1 <= sy0) sy1 = Math.Min(src.Height, sy0 + 1f);

            using var skImage = SKImage.FromBitmap(premulSrc);
            using var dstBitmap = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(dstBitmap))
            {
                canvas.Clear(SKColors.Transparent);
                var sampling = new SKSamplingOptions(SKCubicResampler.Mitchell);
                canvas.DrawImage(skImage, new SKRect(sx0, sy0, sx1, sy1), new SKRect(0, 0, outW, outH), sampling);
                canvas.Flush();
            }

            var outRgba = new byte[checked(outW * outH * 4)];
            var unpremul = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            var handle = GCHandle.Alloc(outRgba, GCHandleType.Pinned);
            try
            {
                using var pixmap = dstBitmap.PeekPixels();
                if (pixmap is null || !pixmap.ReadPixels(unpremul, handle.AddrOfPinnedObject(), outW * 4, 0, 0))
                    return null;
                return new DecodedImage(outRgba, outW, outH, src.FormatLabel);
            }
            finally
            {
                handle.Free();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private string[] EnsureTextLines(int columns, out StyledSpanList?[]? spanLines)
    {
        if (Mode == FuiRichViewportMode.Source)
        {
            spanLines = null;
            var raw = Block.Source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            _cachedTextWidth = raw.Length == 0 ? 0 : raw.Max(l => TerminalText.Width(l));
            return raw;
        }
        if (_cachedTextLines is not null)
        {
            spanLines = _cachedTextSpans;
            return _cachedTextLines;
        }
        if (Block.UnclippedTextLines is { Length: > 0 } pre)
        {
            _cachedTextLines = pre;
            _cachedTextSpans = Block.UnclippedTextSpans;
            _cachedTextWidth = Math.Max(Block.NaturalTextWidth, pre.Max(l => TerminalText.Width(l)));
            spanLines = _cachedTextSpans;
            return pre;
        }
        if (Block.Kind == FuiRichBlockKind.Mermaid &&
            MermaidDiagram.TryRenderUnclipped(Block.Source, Math.Max(120, columns), out var mer, out var mw, out _))
        {
            _cachedTextLines = mer;
            _cachedTextSpans = null;
            _cachedTextWidth = mw;
            spanLines = null;
            return mer;
        }
        if (Block.Kind == FuiRichBlockKind.Diagram &&
            FuiRichDiagramDispatcher.TryRenderTextOnly(Block.Language, Block.Source, Math.Max(120, columns), out var diag, out _) &&
            diag is { Length: > 0 })
        {
            _cachedTextLines = diag;
            _cachedTextSpans = null;
            _cachedTextWidth = diag.Max(l => TerminalText.Width(l));
            spanLines = null;
            return diag;
        }
        var fallback = Block.Source.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        _cachedTextLines = fallback;
        _cachedTextSpans = null;
        _cachedTextWidth = fallback.Length == 0 ? 0 : fallback.Max(l => TerminalText.Width(l));
        spanLines = null;
        return fallback;
    }

    private static DecodedImage CropRgba(DecodedImage src, int x, int y, int w, int h)
    {
        if (x == 0 && y == 0 && w == src.Width && h == src.Height) return src;
        var dst = new byte[checked(w * h * 4)];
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
