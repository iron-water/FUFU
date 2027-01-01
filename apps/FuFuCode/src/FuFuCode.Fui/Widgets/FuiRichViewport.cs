using System.Globalization;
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

internal enum FuiInspectorPromptMode
{
    None,
    Search,
    GotoLine
}

/// <summary>
/// Unified fullscreen & right-docked interactive pan/zoom/review viewport shared by ALL rich transcript
/// objects: images, Mermaid, 9 built-in Skia charts, extension diagrams, LaTeX/TikZ/Typst formulas,
/// wide Markdown tables, code blocks, untruncated tool calls (stdout/stderr/full unified diff), and local files.
/// </summary>
internal sealed class FuiRichViewport
{
    internal const int MinZoomPercent = 50;
    internal const int MaxZoomPercent = 400;
    private const double MaxAutoFitUpscale = 3.0;

    internal FuiRichBlock Block { get; }
    internal FuiRichViewportMode Mode { get; private set; }
    internal bool Docked { get; private set; }
    internal bool WrapLines { get; private set; }
    internal int ActiveTabIndex { get; private set; }
    internal int ZoomPercent { get; private set; } = 100;
    internal bool AutoFit { get; private set; } = true;
    internal int PanX { get; private set; }
    internal int PanY { get; private set; }
    internal string? StatusMessage { get; set; }

    // Interactive search & go-to-line prompt state
    internal FuiInspectorPromptMode PromptMode { get; private set; }
    internal string PromptInput { get; private set; } = "";
    internal string SearchQuery { get; private set; } = "";
    internal int SearchMatchCount => _searchMatchRows.Count;
    internal int ActiveSearchMatchIndex { get; private set; } = -1;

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
    private int _lastBodyRows = 20;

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

    // Plain/rich non-inspector text cache
    private string[]? _cachedTextLines;
    private StyledSpanList?[]? _cachedTextSpans;
    private int _cachedTextWidth;
    private string? _lastRenderError;

    // Inspector syntax-highlighted logical line cache (per active tab)
    private sealed record VisualLine(int LogicalLine1Based, bool IsContinuation, string Text, StyledSpanList? Spans);
    private int _cachedTabIdx = -1;
    private string[]? _tabRawLines;
    private StyledSpanList?[]? _tabHighlightedSpans;
    private int _tabNaturalMaxWidth;

    // Visual row cache (depends on tab, wrap, columns)
    private List<VisualLine>? _visualRows;
    private int _visualCacheTab = -1;
    private bool _visualCacheWrap;
    private int _visualCacheCols = -1;

    // Search match visual row indices
    private readonly List<int> _searchMatchRows = [];
    private string _searchCacheQuery = "";
    private int _searchCacheTab = -1;
    private bool _searchCacheWrap;
    private int _searchCacheCols = -1;

    private int? _pendingJumpToLine;
    private int? _tempHighlightLine;

    internal FuiRichViewport(FuiRichBlock block, bool preferImage = true, bool docked = false)
    {
        Block = block ?? throw new ArgumentNullException(nameof(block));
        Docked = docked;
        Mode = preferImage && block.SupportsImageMode
            ? FuiRichViewportMode.Image
            : block.SupportsTextMode
                ? FuiRichViewportMode.Text
                : FuiRichViewportMode.Source;

        if (ActiveTab is { } tab)
        {
            WrapLines = tab.DefaultWrap;
            if (tab.FocusStartLine is > 0)
                _pendingJumpToLine = tab.FocusStartLine.Value;
        }
    }

    internal bool HasInspector => Block.Inspector is { Tabs.Count: > 0 };
    internal IReadOnlyList<FuiInspectorTab> Tabs => Block.Inspector?.Tabs ?? [];
    internal FuiInspectorTab? ActiveTab =>
        Block.Inspector is { Tabs.Count: > 0 } doc && (uint)ActiveTabIndex < (uint)doc.Tabs.Count
            ? doc.Tabs[ActiveTabIndex]
            : null;

    internal FuiRichViewportMode[] AvailableModes
    {
        get
        {
            if (HasInspector) return [FuiRichViewportMode.Text];
            var list = new List<FuiRichViewportMode>(3);
            if (Block.SupportsImageMode) list.Add(FuiRichViewportMode.Image);
            if (Block.SupportsTextMode) list.Add(FuiRichViewportMode.Text);
            if (!string.IsNullOrEmpty(Block.Source)) list.Add(FuiRichViewportMode.Source);
            if (list.Count == 0) list.Add(FuiRichViewportMode.Text);
            return list.ToArray();
        }
    }

    internal bool HasCopyTarget =>
        ActiveTab is { Content.Length: > 0 } ||
        !string.IsNullOrEmpty(Block.Source) ||
        !string.IsNullOrEmpty(Block.LocalFilePath);

    internal bool CanOpenExternally =>
        !string.IsNullOrEmpty(ActiveExternalTarget) ||
        ActiveTab is { Content.Length: > 0 } ||
        !string.IsNullOrEmpty(Block.Source);

    internal string? ActiveCopyContent =>
        ActiveTab is { Content.Length: > 0 } tab
            ? tab.Content
            : !string.IsNullOrEmpty(Block.Source)
                ? Block.Source
                : Block.LocalFilePath;

    internal string? ActiveExternalTarget
    {
        get
        {
            if (ActiveTab is { ExternalFilePath.Length: > 0 } tab && File.Exists(tab.ExternalFilePath))
            {
                return FuiFileLinks.BuildFileUri(tab.ExternalFilePath, tab.FocusStartLine, null, tab.FocusEndLine);
            }
            if (!string.IsNullOrEmpty(Block.Inspector?.DefaultExternalTarget))
                return Block.Inspector.DefaultExternalTarget;
            if (!string.IsNullOrEmpty(Block.LocalFilePath) &&
                (File.Exists(Block.LocalFilePath) || Directory.Exists(Block.LocalFilePath)))
                return FuiFileLinks.BuildFileUri(Block.LocalFilePath);
            return null;
        }
    }

    internal string ActiveTempExtension =>
        Block.Inspector?.TempFileExtension is { Length: > 0 } ext
            ? ext
            : ActiveTab?.Language switch
            {
                "diff" => ".diff",
                "csharp" => ".cs",
                "typescript" => ".ts",
                "javascript" => ".js",
                "json" => ".json",
                "python" => ".py",
                "powershell" => ".ps1",
                "bash" => ".sh",
                "rust" => ".rs",
                "go" => ".go",
                "sql" => ".sql",
                _ => ".txt"
            };

    internal void SetDocked(bool docked)
    {
        if (Docked == docked) return;
        Docked = docked;
        InvalidateRasterCache();
    }

    internal void ToggleDocked() => SetDocked(!Docked);

    internal void SelectTab(int index)
    {
        var count = Tabs.Count;
        if (count == 0) return;
        var next = ((index % count) + count) % count;
        if (next == ActiveTabIndex) return;
        ActiveTabIndex = next;
        PanX = 0;
        PanY = 0;
        _tempHighlightLine = null;
        var tab = Tabs[next];
        WrapLines = tab.DefaultWrap;
        _pendingJumpToLine = tab.FocusStartLine is > 0 ? tab.FocusStartLine.Value : null;
        InvalidateVisualAndSearchCache();
    }

    internal void CycleTab(int delta) => SelectTab(ActiveTabIndex + delta);

    internal void ToggleWrap()
    {
        if (Mode == FuiRichViewportMode.Image) return;
        WrapLines = !WrapLines;
        PanX = 0;
        InvalidateVisualAndSearchCache();
        StatusMessage = WrapLines ? "已开启自动折行" : "已关闭折行（可左右平移）";
    }

    internal void BeginSearch()
    {
        if (Mode == FuiRichViewportMode.Image) return;
        PromptMode = FuiInspectorPromptMode.Search;
        PromptInput = SearchQuery;
        StatusMessage = null;
    }

    internal void BeginGotoLine()
    {
        if (Mode == FuiRichViewportMode.Image) return;
        PromptMode = FuiInspectorPromptMode.GotoLine;
        PromptInput = "";
        StatusMessage = null;
    }

    internal void CancelPrompt()
    {
        if (PromptMode == FuiInspectorPromptMode.Search)
        {
            SearchQuery = "";
            ActiveSearchMatchIndex = -1;
            _searchMatchRows.Clear();
            _searchCacheQuery = "";
        }
        PromptMode = FuiInspectorPromptMode.None;
        PromptInput = "";
        StatusMessage = null;
    }

    internal bool HandlePromptKey(ConsoleKeyInfo key)
    {
        if (PromptMode == FuiInspectorPromptMode.None) return false;
        if (key.Key == ConsoleKey.Escape)
        {
            CancelPrompt();
            return true;
        }
        if (key.Key == ConsoleKey.Enter)
        {
            if (PromptMode == FuiInspectorPromptMode.GotoLine)
            {
                if (int.TryParse(PromptInput.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var lineNum) &&
                    lineNum > 0)
                {
                    JumpToLine(lineNum);
                    StatusMessage = $"已定位至第 {lineNum} 行";
                }
                else
                {
                    StatusMessage = "请输入有效行号（正整数）";
                }
                PromptMode = FuiInspectorPromptMode.None;
                PromptInput = "";
                return true;
            }
            SearchQuery = PromptInput;
            PromptMode = FuiInspectorPromptMode.None;
            InvalidateSearchCache();
            if (!string.IsNullOrEmpty(SearchQuery))
                JumpToMatch(0);
            return true;
        }
        if (key.Key == ConsoleKey.Backspace)
        {
            if (PromptInput.Length > 0)
            {
                PromptInput = PromptInput[..^1];
                if (PromptMode == FuiInspectorPromptMode.Search)
                {
                    SearchQuery = PromptInput;
                    InvalidateSearchCache();
                    if (!string.IsNullOrEmpty(SearchQuery))
                        JumpToMatch(0);
                }
            }
            else
            {
                CancelPrompt();
            }
            return true;
        }
        if (key.KeyChar >= ' ' && !char.IsControl(key.KeyChar))
        {
            if (PromptMode == FuiInspectorPromptMode.GotoLine && !char.IsAsciiDigit(key.KeyChar))
                return true;
            if (PromptInput.Length < 120)
            {
                PromptInput += key.KeyChar;
                if (PromptMode == FuiInspectorPromptMode.Search)
                {
                    SearchQuery = PromptInput;
                    InvalidateSearchCache();
                    JumpToMatch(0);
                }
            }
            return true;
        }
        return true;
    }

    internal void JumpToLine(int line1Based)
    {
        if (line1Based <= 0) return;
        _tempHighlightLine = line1Based;
        _pendingJumpToLine = line1Based;
    }

    internal void NextMatch(int delta)
    {
        if (string.IsNullOrEmpty(SearchQuery))
        {
            StatusMessage = "请先按 / 输入搜索词";
            return;
        }
        EnsureSearchMatchesForCurrentCache();
        if (_searchMatchRows.Count == 0)
        {
            StatusMessage = $"未找到 \"{SearchQuery}\"";
            return;
        }
        var nextIdx = ActiveSearchMatchIndex < 0
            ? (delta >= 0 ? 0 : _searchMatchRows.Count - 1)
            : ((ActiveSearchMatchIndex + delta) % _searchMatchRows.Count + _searchMatchRows.Count) % _searchMatchRows.Count;
        JumpToMatch(nextIdx);
    }

    private void JumpToMatch(int matchIndex)
    {
        EnsureSearchMatchesForCurrentCache();
        if (_searchMatchRows.Count == 0)
        {
            ActiveSearchMatchIndex = -1;
            return;
        }
        ActiveSearchMatchIndex = Math.Clamp(matchIndex, 0, _searchMatchRows.Count - 1);
        var visualRow = _searchMatchRows[ActiveSearchMatchIndex];
        PanY = Math.Max(0, visualRow - Math.Max(1, _lastBodyRows / 3));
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
        InvalidateRasterCache();
        InvalidateVisualAndSearchCache();
    }

    internal void SetZoom(int zoomPercent)
    {
        var nextZoom = Math.Clamp(zoomPercent, MinZoomPercent, MaxZoomPercent);
        var prevFactor = AutoFit ? 1.0 : ZoomPercent / 100.0;
        var nextFactor = nextZoom / 100.0;

        if (Mode == FuiRichViewportMode.Image && _lastViewPxW > 0 && _lastViewPxH > 0 &&
            LastVirtualWidthPx > 0 && LastVirtualHeightPx > 0 && prevFactor > 0)
        {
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
        _tempHighlightLine = null;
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
            PanX = WrapLines ? 0 : Math.Max(0, PanX + dxCells);
            PanY = Math.Max(0, PanY + dyCells);
        }
    }

    private void InvalidateRasterCache()
    {
        _cachedRaster = null;
        _cachedRasterKey = null;
        _lastRenderError = null;
    }

    private void InvalidateVisualAndSearchCache()
    {
        _visualRows = null;
        _visualCacheCols = -1;
        InvalidateSearchCache();
    }

    private void InvalidateSearchCache()
    {
        _searchCacheQuery = "\0";
        _searchMatchRows.Clear();
    }

    internal ScreenRow[] RenderRegion(int columns, int height, bool isDark, ImageCells? cell,
        out int barRowOffset, out MouseZone[] barZones, out int contentTopOffset, out int contentBottomOffset) =>
        RenderRegion(columns, height, isDark, cell, out barRowOffset, out barZones,
            out _, out _, out contentTopOffset, out contentBottomOffset);

    internal ScreenRow[] RenderRegion(int columns, int height, bool isDark, ImageCells? cell,
        out int barRowOffset, out MouseZone[] barZones,
        out int tabRowOffset, out MouseZone[] tabZones,
        out int contentTopOffset, out int contentBottomOffset)
    {
        columns = Math.Max(1, columns);
        height = Math.Max(3, height);
        var rows = new ScreenRow[height];
        Array.Fill(rows, new(""));

        var hasTabBar = Mode != FuiRichViewportMode.Image && Tabs.Count > 1 && height >= 4;
        barRowOffset = 0;
        tabRowOffset = hasTabBar ? 1 : -1;
        tabZones = [];
        contentTopOffset = hasTabBar ? 2 : 1;
        var statusRowIndex = height - 1;
        contentBottomOffset = Math.Max(contentTopOffset, statusRowIndex - 1);
        var bodyRows = Math.Max(1, statusRowIndex - contentTopOffset);
        _lastBodyRows = bodyRows;

        var modeLabel = Mode switch
        {
            FuiRichViewportMode.Image => cell is not null ? "高清图片" : "半块图片",
            FuiRichViewportMode.Text => HasInspector ? (ActiveTab?.Label ?? "审阅") : "字符排版",
            _ => "源码"
        };

        var extraStatus = "";
        if (Mode == FuiRichViewportMode.Image)
        {
            extraStatus = RenderImageBody(rows, columns, contentTopOffset, bodyRows, statusRowIndex, isDark, cell);
        }
        else if (HasInspector || Block.Kind == FuiRichBlockKind.Code || Mode == FuiRichViewportMode.Source)
        {
            extraStatus = RenderInspectorTextBody(rows, columns, contentTopOffset, bodyRows);
        }
        else
        {
            extraStatus = RenderLegacyTextBody(rows, columns, contentTopOffset, bodyRows);
        }

        rows[0] = BuildTopBar(columns, modeLabel, out barZones);
        if (hasTabBar)
            rows[1] = BuildTabBar(columns, out tabZones);

        rows[statusRowIndex] = BuildStatusRow(columns, extraStatus);
        return rows;
    }

    private string RenderImageBody(ScreenRow[] rows, int columns, int contentTop, int bodyRows, int statusRowIndex,
        bool isDark, ImageCells? cell)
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
            var yStart = contentTop + Math.Max(0, (bodyRows - raster.Strips.Count) / 2);
            for (var i = 0; i < raster.Strips.Count && yStart + i < statusRowIndex; i++)
            {
                var strip = raster.Strips[i];
                if (strip.Length > 0)
                    rows[yStart + i] = new("", Ink.Plain, [new ImageStrip(xCol, strip)]);
            }

            return AutoFit
                ? $"{srcW}×{srcH}px · 适应 ({virtW}×{virtH}px)"
                : $"{srcW}×{srcH}px · {ZoomPercent}% ({virtW}×{virtH}px) · 视口 ({PanX},{PanY})";
        }

        LastRenderedColumns = 0;
        LastRenderedRows = 0;
        var err = _lastRenderError ?? "当前内容不支持图像模式，可按 M 切换字符/源码视图";
        rows[contentTop] = new(TerminalText.Clip("  " + err, columns), Ink.Error);
        return "图像不可用";
    }

    private string RenderInspectorTextBody(ScreenRow[] rows, int columns, int contentTop, int bodyRows)
    {
        EnsureInspectorTabCache();
        var showNums = ActiveTab?.ShowLineNumbers ?? true;
        var totalLogical = Math.Max(1, _tabRawLines?.Length ?? 1);
        var digits = Math.Max(3, totalLogical.ToString(CultureInfo.InvariantCulture).Length);
        var gutterW = showNums && columns >= digits + 10 ? digits + 3 : 0; // " 120 │ "
        var codeBudget = Math.Max(1, columns - gutterW);

        var visuals = EnsureVisualRows(codeBudget);
        EnsureSearchMatchesForCurrentCache();

        if (_pendingJumpToLine is { } jumpLine)
        {
            _pendingJumpToLine = null;
            var targetIdx = visuals.FindIndex(v => v.LogicalLine1Based >= jumpLine);
            if (targetIdx >= 0)
                PanY = Math.Max(0, targetIdx - Math.Max(1, bodyRows / 3));
        }

        var maxPanY = Math.Max(0, visuals.Count - bodyRows);
        var maxPanX = WrapLines ? 0 : Math.Max(0, _tabNaturalMaxWidth - codeBudget);
        PanY = Math.Clamp(PanY, 0, maxPanY);
        PanX = Math.Clamp(PanX, 0, maxPanX);

        var focusStart = _tempHighlightLine ?? ActiveTab?.FocusStartLine;
        var focusEnd = _tempHighlightLine ?? ActiveTab?.FocusEndLine ?? focusStart;
        var activeMatchRow = ActiveSearchMatchIndex >= 0 && ActiveSearchMatchIndex < _searchMatchRows.Count
            ? _searchMatchRows[ActiveSearchMatchIndex]
            : -1;

        for (var i = 0; i < bodyRows && PanY + i < visuals.Count; i++)
        {
            var vIdx = PanY + i;
            var vLine = visuals[vIdx];
            var isFocused = focusStart is > 0 && vLine.LogicalLine1Based >= focusStart.Value &&
                vLine.LogicalLine1Based <= (focusEnd ?? focusStart.Value);
            var isSearchHit = !string.IsNullOrEmpty(SearchQuery) &&
                vLine.Text.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase);

            var rowSpans = new List<StyledSpan>(10);
            if (gutterW > 0)
            {
                if (vLine.IsContinuation)
                {
                    rowSpans.Add(new(new string(' ', digits + 1) + "┆ ", Ink.ToolBorder));
                }
                else
                {
                    var marker = isFocused ? "▶" : (vIdx == activeMatchRow ? "◆" : " ");
                    var numStr = vLine.LogicalLine1Based.ToString(CultureInfo.InvariantCulture).PadLeft(digits);
                    var numInk = isFocused ? Ink.BorderActive : (vIdx == activeMatchRow ? Ink.ToolWarn : Ink.Quiet);
                    rowSpans.Add(new(marker + numStr, numInk));
                    rowSpans.Add(new("│ ", isFocused ? Ink.BorderActive : Ink.ToolBorder));
                }
            }

            StyledSpanList? bodySpans;
            string bodyText;
            if (WrapLines)
            {
                bodySpans = vLine.Spans;
                bodyText = vLine.Text;
            }
            else if (vLine.Spans is { Count: > 0 } sp)
            {
                bodySpans = TerminalText.SliceSpans(sp, PanX, codeBudget, out bodyText);
            }
            else
            {
                bodyText = TerminalText.SliceColumns(vLine.Text, PanX, codeBudget, out _, out _);
                bodySpans = bodyText.Length > 0 ? StyledSpanList.From([new(bodyText, Ink.Code)]) : null;
            }

            if (isSearchHit && !string.IsNullOrEmpty(SearchQuery))
                bodySpans = ApplySearchHighlight(bodySpans, bodyText, SearchQuery);

            if (bodySpans is { Count: > 0 })
                rowSpans.AddRange(bodySpans);
            else if (bodyText.Length > 0)
                rowSpans.Add(new(bodyText, isFocused ? Ink.Assistant : Ink.Code));

            var finalSpans = rowSpans.Count > 0 ? StyledSpanList.From(rowSpans) : null;
            var fullText = finalSpans?.Text ?? "";
            rows[contentTop + i] = new(fullText, Ink.Code, Spans: finalSpans);
        }

        var firstLog = visuals.Count > 0 && PanY < visuals.Count ? visuals[PanY].LogicalLine1Based : 1;
        var lastVis = Math.Min(visuals.Count - 1, PanY + bodyRows - 1);
        var lastLog = visuals.Count > 0 && lastVis >= 0 ? visuals[lastVis].LogicalLine1Based : totalLogical;
        var status = $"行 {firstLog}–{lastLog}/{totalLogical}";
        if (!WrapLines && _tabNaturalMaxWidth > codeBudget)
            status += $" · 列 {PanX + 1}–{Math.Min(_tabNaturalMaxWidth, PanX + codeBudget)}/{_tabNaturalMaxWidth}";
        else if (WrapLines)
            status += " · 折行";
        if (!string.IsNullOrEmpty(SearchQuery))
        {
            status += _searchMatchRows.Count > 0
                ? $" · /{SearchQuery} ({Math.Max(1, ActiveSearchMatchIndex + 1)}/{_searchMatchRows.Count})"
                : $" · /{SearchQuery} (0命中)";
        }
        return status;
    }

    private string RenderLegacyTextBody(ScreenRow[] rows, int columns, int contentTop, int bodyRows)
    {
        var lines = EnsureTextLines(columns, out var spanLines);
        var maxPanX = WrapLines ? 0 : Math.Max(0, _cachedTextWidth - columns);
        var maxPanY = Math.Max(0, lines.Length - bodyRows);
        PanX = Math.Clamp(PanX, 0, maxPanX);
        PanY = Math.Clamp(PanY, 0, maxPanY);
        for (var i = 0; i < bodyRows && PanY + i < lines.Length; i++)
        {
            var srcIdx = PanY + i;
            if (spanLines is not null && (uint)srcIdx < (uint)spanLines.Length && spanLines[srcIdx] is { } sp)
            {
                var slicedSpans = TerminalText.SliceSpans(sp, PanX, columns, out var spanText);
                rows[contentTop + i] = new(spanText, Ink.Assistant, Spans: slicedSpans);
            }
            else
            {
                var line = TerminalText.SliceColumns(lines[srcIdx], PanX, columns, out _, out _);
                rows[contentTop + i] = new(line, Ink.Assistant);
            }
        }
        var endCol = Math.Min(_cachedTextWidth, PanX + columns);
        var endRow = Math.Min(lines.Length, PanY + bodyRows);
        return $"列 {Math.Min(_cachedTextWidth, PanX + 1)}–{endCol}/{Math.Max(1, _cachedTextWidth)} · 行 {Math.Min(lines.Length, PanY + 1)}–{endRow}/{Math.Max(1, lines.Length)}";
    }

    private ScreenRow BuildTopBar(int columns, string modeLabel, out MouseZone[] zones)
    {
        var compact = columns < 74;
        var spans = new List<StyledSpan>(20);
        var zoneList = new List<MouseZone>(10);
        var col = 0;

        void Add(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0) return;
            var w = TerminalText.Width(text);
            if (col + w > columns) return;
            spans.Add(new(text, ink));
            if (action is not null && w > 0)
                zoneList.Add(new(col, col + w, action));
            col += w;
        }

        // Reserve space on the right for essential action chips before clipping the title.
        var reservedChips = Mode == FuiRichViewportMode.Image
            ? (compact ? 24 : 38)
            : (compact ? 28 : 44);
        var titleMax = Math.Max(8, columns - reservedChips);
        Add("◈ " + TerminalText.Clip(Block.Title, titleMax), Ink.Header);

        if (!compact && (!HasInspector || Tabs.Count <= 1))
            Add($" [{modeLabel}]", Ink.Info);

        if (Mode == FuiRichViewportMode.Image)
        {
            Add($" {(AutoFit ? "适应" : $"{ZoomPercent}%")}", Ink.Quiet);
            Add(" ", Ink.Plain);
            Add("[−]", Ink.Link, "rv:zoom-out");
            Add(" ", Ink.Plain);
            Add("[+]", Ink.Link, "rv:zoom-in");
            if (!compact)
            {
                Add(" ", Ink.Plain);
                Add("[适应]", Ink.Link, "rv:fit");
            }
        }
        else
        {
            Add(" ", Ink.Plain);
            Add(compact ? (WrapLines ? "[折✓]" : "[折]") : (WrapLines ? "[折行✓]" : "[折行]"), Ink.Link, "rv:wrap");
            Add(" ", Ink.Plain);
            Add(compact ? "[/]" : "[搜索]", Ink.Link, "rv:search");
        }

        if (AvailableModes.Length > 1)
        {
            Add(" ", Ink.Plain);
            Add(compact ? "[切]" : "[切换视图]", Ink.Info, "rv:mode");
        }
        if (CanOpenExternally)
        {
            Add(" ", Ink.Plain);
            Add(compact ? "[外开]" : "[外部打开]", Ink.Info, "rv:open");
        }
        if (HasCopyTarget && !compact)
        {
            Add(" ", Ink.Plain);
            Add("[复制]", Ink.Quiet, "rv:copy");
        }
        Add(" ", Ink.Plain);
        Add(Docked ? (compact ? "[全]" : "[全屏]") : (compact ? "[靠]" : "[停靠]"), Ink.Link, "rv:dock");
        Add(" ", Ink.Plain);
        Add(compact ? "[×]" : "[×关闭]", Ink.ToolWarn, "rv:close");

        var full = string.Concat(spans.Select(s => s.Text));
        zones = zoneList.ToArray();
        return new(full, Ink.Header, Spans: StyledSpanList.From(spans));
    }

    private ScreenRow BuildTabBar(int columns, out MouseZone[] zones)
    {
        var spans = new List<StyledSpan>(Tabs.Count * 3 + 2);
        var zoneList = new List<MouseZone>(Tabs.Count);
        var col = 0;

        void Add(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0) return;
            var w = TerminalText.Width(text);
            if (col + w > columns) return;
            spans.Add(new(text, ink));
            if (action is not null && w > 0)
                zoneList.Add(new(col, col + w, action));
            col += w;
        }

        Add(" ", Ink.Plain);
        for (var i = 0; i < Tabs.Count; i++)
        {
            var tab = Tabs[i];
            var active = i == ActiveTabIndex;
            var label = string.IsNullOrEmpty(tab.Badge) ? tab.Label : $"{tab.Label} ({tab.Badge})";
            var chip = active ? $"● {label}" : label;
            if (i > 0) Add("  ", Ink.ToolBorder);
            Add(chip, active ? Ink.BorderActive : Ink.Quiet, $"rv:tab:{i}");
        }
        if (!string.IsNullOrWhiteSpace(Block.Inspector?.Subtitle))
        {
            var sub = "  · " + Block.Inspector.Subtitle;
            if (col + TerminalText.Width(sub) <= columns)
                Add(sub, Ink.ToolPath);
        }

        var full = string.Concat(spans.Select(s => s.Text));
        zones = zoneList.ToArray();
        return new(full, Ink.ToolBorder, Spans: StyledSpanList.From(spans));
    }

    private ScreenRow BuildStatusRow(int columns, string extraStatus)
    {
        if (PromptMode == FuiInspectorPromptMode.Search)
        {
            var countStr = string.IsNullOrEmpty(PromptInput)
                ? "输入关键词实时搜索"
                : _searchMatchRows.Count > 0
                    ? $"{Math.Max(1, ActiveSearchMatchIndex + 1)}/{_searchMatchRows.Count} 命中"
                    : "0 命中";
            var promptText = $" /{PromptInput}█  ({countStr} · Enter 确认 · Esc 取消)";
            return new(TerminalText.Clip(promptText, columns), Ink.Info);
        }
        if (PromptMode == FuiInspectorPromptMode.GotoLine)
        {
            var total = Math.Max(1, _tabRawLines?.Length ?? 1);
            var promptText = $" :行号 {PromptInput}█  (1–{total} · Enter 跳转 · Esc 取消)";
            return new(TerminalText.Clip(promptText, columns), Ink.Info);
        }

        string status;
        if (!string.IsNullOrWhiteSpace(StatusMessage))
        {
            status = StatusMessage!;
        }
        else
        {
            var hints = new List<string>(8) { extraStatus };
            if (Mode == FuiRichViewportMode.Image)
            {
                hints.Add("拖拽/方向键平移");
                hints.Add("Ctrl+滚轮/±缩放");
                if (AvailableModes.Length > 1) hints.Add("M 切模式");
                hints.Add("0 适应");
            }
            else
            {
                if (Tabs.Count > 1) hints.Add("Tab 切页");
                hints.Add("/ 搜索 · : 跳行 · W 折行");
                if (AvailableModes.Length > 1) hints.Add("M 切模式");
            }
            if (CanOpenExternally) hints.Add("O 外开");
            if (HasCopyTarget) hints.Add("C 复制");
            hints.Add(Docked ? "D 全屏" : "D 停靠");
            hints.Add("Esc 返回");
            status = string.Join(" · ", hints);
        }
        return new(TerminalText.Clip(" " + status, columns), Ink.Quiet);
    }

    // ─── Inspector Syntax, Wrap & Search Caching ─────────────────────────────

    private void EnsureInspectorTabCache()
    {
        var keyIdx = HasInspector ? ActiveTabIndex : -2;
        if (_tabRawLines is not null && _cachedTabIdx == keyIdx)
            return;

        _cachedTabIdx = keyIdx;
        var content = ActiveTab?.Content ?? Block.Source ?? "";
        var lang = ActiveTab?.Language ?? (Block.Kind == FuiRichBlockKind.Code ? Block.Language : "");
        var rawLines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var highlighted = new StyledSpanList?[rawLines.Length];
        var maxW = 0;

        for (var i = 0; i < rawLines.Length; i++)
        {
            var line = rawLines[i];
            var w = TerminalText.Width(line);
            if (w > maxW) maxW = w;
            if (line.Length == 0) continue;
            var spans = SyntaxHighlighter.Highlight(line, lang);
            if (spans.Count > 0)
                highlighted[i] = StyledSpanList.From(spans);
        }

        _tabRawLines = rawLines;
        _tabHighlightedSpans = highlighted;
        _tabNaturalMaxWidth = maxW;
        InvalidateVisualAndSearchCache();
    }

    private List<VisualLine> EnsureVisualRows(int codeBudget)
    {
        if (_visualRows is not null &&
            _visualCacheTab == _cachedTabIdx &&
            _visualCacheWrap == WrapLines &&
            _visualCacheCols == codeBudget)
            return _visualRows;

        var raw = _tabRawLines ?? [];
        var hl = _tabHighlightedSpans ?? [];
        var list = new List<VisualLine>(raw.Length);

        if (!WrapLines)
        {
            for (var i = 0; i < raw.Length; i++)
                list.Add(new VisualLine(i + 1, false, raw[i], hl[i]));
        }
        else
        {
            for (var i = 0; i < raw.Length; i++)
            {
                var line = raw[i];
                var sp = hl[i];
                if (line.Length == 0 || TerminalText.Width(line) <= codeBudget)
                {
                    list.Add(new VisualLine(i + 1, false, line, sp));
                    continue;
                }
                if (sp is { Count: > 0 })
                {
                    var wrapped = StyledText.Wrap(sp, codeBudget);
                    for (var wi = 0; wi < wrapped.Count; wi++)
                        list.Add(new VisualLine(i + 1, wi > 0, wrapped[wi].Text, wrapped[wi].Spans));
                }
                else
                {
                    var slices = new List<TerminalText.Slice>();
                    TerminalText.Wrap(line, codeBudget, 0, slices);
                    for (var wi = 0; wi < slices.Count; wi++)
                        list.Add(new VisualLine(i + 1, wi > 0, slices[wi].Text, null));
                }
            }
        }

        _visualRows = list;
        _visualCacheTab = _cachedTabIdx;
        _visualCacheWrap = WrapLines;
        _visualCacheCols = codeBudget;
        return list;
    }

    private void EnsureSearchMatchesForCurrentCache()
    {
        if (string.IsNullOrEmpty(SearchQuery))
        {
            _searchMatchRows.Clear();
            _searchCacheQuery = "";
            ActiveSearchMatchIndex = -1;
            return;
        }
        if (_visualRows is null) return;
        if (string.Equals(_searchCacheQuery, SearchQuery, StringComparison.Ordinal) &&
            _searchCacheTab == _visualCacheTab &&
            _searchCacheWrap == _visualCacheWrap &&
            _searchCacheCols == _visualCacheCols)
            return;

        _searchMatchRows.Clear();
        for (var i = 0; i < _visualRows.Count; i++)
        {
            if (_visualRows[i].Text.Contains(SearchQuery, StringComparison.OrdinalIgnoreCase))
                _searchMatchRows.Add(i);
        }
        _searchCacheQuery = SearchQuery;
        _searchCacheTab = _visualCacheTab;
        _searchCacheWrap = _visualCacheWrap;
        _searchCacheCols = _visualCacheCols;
        if (_searchMatchRows.Count == 0) ActiveSearchMatchIndex = -1;
        else if (ActiveSearchMatchIndex >= _searchMatchRows.Count) ActiveSearchMatchIndex = 0;
    }

    private static StyledSpanList? ApplySearchHighlight(StyledSpanList? sourceSpans, string text, string query)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query)) return sourceSpans;
        var baseSpans = sourceSpans is { Count: > 0 } && string.Equals(sourceSpans.Text, text, StringComparison.Ordinal)
            ? (IReadOnlyList<StyledSpan>)sourceSpans
            : [new StyledSpan(text, Ink.Code)];

        // Find all case-insensitive match char ranges in text.
        var ranges = new List<(int Start, int End)>();
        var idx = 0;
        while ((idx = text.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            ranges.Add((idx, idx + query.Length));
            idx += query.Length;
        }
        if (ranges.Count == 0) return sourceSpans;

        var result = new List<StyledSpan>(baseSpans.Count + ranges.Count * 2);
        var charPos = 0;
        var rIdx = 0;
        foreach (var sp in baseSpans)
        {
            var spStart = charPos;
            var spEnd = charPos + sp.Text.Length;
            var cur = spStart;
            while (rIdx < ranges.Count && ranges[rIdx].End <= spStart) rIdx++;
            var probe = rIdx;
            while (probe < ranges.Count && ranges[probe].Start < spEnd)
            {
                var mStart = Math.Max(cur, ranges[probe].Start);
                var mEnd = Math.Min(spEnd, ranges[probe].End);
                if (mStart > cur)
                    result.Add(sp with { Text = sp.Text[(cur - spStart)..(mStart - spStart)] });
                if (mEnd > mStart)
                    result.Add(new StyledSpan(sp.Text[(mStart - spStart)..(mEnd - spStart)], Ink.Selection));
                cur = mEnd;
                if (ranges[probe].End <= spEnd) probe++;
                else break;
            }
            if (cur < spEnd)
                result.Add(sp with { Text = sp.Text[(cur - spStart)..] });
            charPos = spEnd;
        }
        return result.Count == 0 ? sourceSpans : StyledSpanList.From(result);
    }

    // ─── Image Decoding & Viewport Resampling ────────────────────────────────

    private DecodedImage? EnsureSourceBitmap(bool isDark, int viewW, int viewH)
    {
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
