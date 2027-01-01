using SkiaSharp;

namespace FuFuCode.Fui;

// Pure-C# 2× SSAA SkiaSharp vector renderer for Mermaid diagrams, sharing MermaidDiagram's exact AST/parser.
// Automatically stacks wide parallel subgraphs vertically and wraps CJK labels so inline SIXEL diagrams
// stay dense and legible instead of crushing text into tiny glyphs or clipping borders.
internal static class MermaidSkiaRenderer
{
    private const float FontSize = 13.5f;
    private const float TitleFontSize = 12.5f;
    private const float EdgeFontSize = 11.0f;
    private const float MinInlineReadableScale = 0.68f;
    private const int MaxCanvasEdge = 2400;

    private sealed record Palette(
        bool IsDark,
        int BackgroundRgb,
        SKColor Background,
        SKColor Surface,
        SKColor SubgraphFill,
        SKColor SubgraphBorder,
        SKColor Border,
        SKColor Accent,
        SKColor Text,
        SKColor Muted,
        SKColor Edge,
        SKColor LabelBg);

    private static Palette GetPalette(bool isDark) => isDark
        ? new(
            true,
            0x121622,
            new(0x12, 0x16, 0x22),
            new(0x1C, 0x24, 0x36),
            new(0x17, 0x1E, 0x2D, 0xDC),
            new(0x3B, 0x52, 0x78),
            new(0x47, 0x62, 0x8F),
            new(0x38, 0xBD, 0xF8),
            new(0xF1, 0xF5, 0xF9),
            new(0x94, 0xA3, 0xB8),
            new(0x7D, 0xA2, 0xCE),
            new(0x12, 0x16, 0x22, 0xEC))
        : new(
            false,
            0xF8FAFC,
            new(0xF8, 0xFA, 0xFC),
            new(0xFF, 0xFF, 0xFF),
            new(0xEE, 0xF2, 0xF7, 0xE6),
            new(0x94, 0xA3, 0xB8),
            new(0x64, 0x74, 0x8B),
            new(0x02, 0x84, 0xC7),
            new(0x0F, 0x17, 0x2A),
            new(0x47, 0x55, 0x69),
            new(0x47, 0x55, 0x69),
            new(0xF8, 0xFA, 0xFC, 0xF2));

    internal static int BackgroundRgb(bool isDark) => GetPalette(isDark).BackgroundRgb;

    private static readonly object FontGate = new();
    private static SKTypeface? _cjkTypeface;
    private static SKTypeface? _latinTypeface;

    private static bool ContainsCjk(string text)
    {
        foreach (var ch in text)
        {
            if (ch is >= '\u2e80' and <= '\u9fff' or >= '\uf900' and <= '\ufaff' or >= '\uff01' and <= '\uff60')
                return true;
        }
        return false;
    }

    private static SKTypeface ResolveTypeface(string text, bool bold)
    {
        var hasCjk = ContainsCjk(text);
        var hasNonAscii = hasCjk;
        if (!hasNonAscii)
        {
            foreach (var ch in text)
            {
                if (ch > 127) { hasNonAscii = true; break; }
            }
        }
        if (hasCjk || hasNonAscii)
        {
            lock (FontGate)
            {
                // Always match an actual CJK ideograph ('中') rather than the first non-ASCII symbol
                // (e.g. '·' or '→'), otherwise a Latin/symbol font gets permanently cached and renders CJK as tofu.
                _cjkTypeface ??= SKTypeface.FromFamilyName("Microsoft YaHei UI")
                    ?? SKTypeface.FromFamilyName("Microsoft YaHei")
                    ?? SKTypeface.FromFamilyName("Noto Sans CJK SC")
                    ?? SKFontManager.Default.MatchCharacter('中')
                    ?? SKTypeface.Default;
                if (hasCjk && _cjkTypeface.GetGlyph('中') == 0)
                    _cjkTypeface = SKFontManager.Default.MatchCharacter('中') ?? _cjkTypeface;
                return _cjkTypeface;
            }
        }
        lock (FontGate)
        {
            _latinTypeface ??= SKTypeface.FromFamilyName("Segoe UI")
                ?? SKTypeface.FromFamilyName("Inter")
                ?? SKTypeface.Default;
            return _latinTypeface;
        }
    }

    private static SKFont MakeFont(string text, float size, bool bold = false) =>
        new(ResolveTypeface(text, bold), size)
        {
            Edging = SKFontEdging.Antialias,
            Subpixel = true
        };

    private static float MeasureText(string text, float size)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        using var font = MakeFont(text, size);
        return font.MeasureText(text);
    }

    private static string[] WrapPx(string text, float size, float maxW, int maxLines = 3)
    {
        if (string.IsNullOrEmpty(text)) return [""];
        using var font = MakeFont(text, size);
        if (font.MeasureText(text) <= maxW) return [text];
        var lines = new List<string>(maxLines);
        var current = "";
        foreach (var rune in text.EnumerateRunes())
        {
            var next = current + rune.ToString();
            if (current.Length > 0 && font.MeasureText(next) > maxW)
            {
                lines.Add(current);
                current = rune.ToString();
                if (lines.Count == maxLines - 1)
                    break;
            }
            else
            {
                current = next;
            }
        }
        if (lines.Count < maxLines && current.Length > 0)
            lines.Add(current);
        else if (lines.Count == maxLines - 1)
            lines.Add(current);

        // If text still remained beyond break, append remaining runes onto last line clipped with ellipsis
        // without ever splitting UTF-16 surrogate pairs.
        var consumed = string.Concat(lines);
        if (consumed.Length < text.Length)
        {
            var last = text[string.Concat(lines.Take(lines.Count - 1)).Length..];
            var runes = last.EnumerateRunes().ToList();
            while (runes.Count > 1 && font.MeasureText(string.Concat(runes.Select(r => r.ToString())) + "…") > maxW)
                runes.RemoveAt(runes.Count - 1);
            lines[^1] = string.Concat(runes.Select(r => r.ToString())) + "…";
        }
        return lines.ToArray();
    }

    private sealed record VectorBox(
        MermaidDiagram.Node Node,
        int Band,
        float X,
        float Y,
        float W,
        float H,
        string[] Lines);

    private sealed record VectorScene(float Width, float Height, Action<SKCanvas, Palette> Draw);

    internal static bool CanVectorRender(string source) =>
        MermaidDiagram.TryParseSource(source, out var fc, out var sq, out _) && (fc is not null || sq is not null);

    internal static bool TryRenderInlineRaster(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string reason, int maxRows = 22)
    {
        raster = null;
        reason = "";
        if (availableColumns < 12 || maxRows < 4)
        {
            reason = "显示空间不足";
            return false;
        }
        var maxW = cell is { } c
            ? (int)Math.Min(ImageRaster.MaxDisplayWidth, availableColumns * (long)c.Width)
            : Math.Min(availableColumns, 72) * 8;
        var maxH = cell is { } c2
            ? (int)Math.Min(ImageRaster.MaxDisplayHeight, maxRows * (long)c2.Height)
            : Math.Min(maxRows, 18) * 16;

        if (!TryBuildScene(source, Math.Max(360f, maxW), out var scene, out reason) || scene is null)
            return false;

        var scale = Math.Min(1.0, Math.Min((double)maxW / scene.Width, (double)maxH / scene.Height));
        if (cell is not null && scale < MinInlineReadableScale)
        {
            // Too dense to shrink cleanly into inline box without blurring CJK glyphs.
            reason = "图表密度过高，建议展开查看";
            return false;
        }

        var decoded = RenderScene(scene, isDark, maxW, maxH, allowUpscale: false);
        if (decoded is null)
        {
            reason = "Skia 栅格化失败";
            return false;
        }
        raster = cell is { } pixels
            ? ImageRaster.Create([], null, availableColumns, pixels, maxRows, predecoded: decoded)
            : ImageRaster.CreateHalfBlock([], null, availableColumns, Math.Min(maxRows, 16), BackgroundRgb(isDark), predecoded: decoded);
        if (raster is null)
        {
            reason = "终端图形编码失败";
            return false;
        }
        return true;
    }

    internal static DecodedImage? TryRenderBitmap(string source, bool isDark, int maxWidthPx, int maxHeightPx,
        float preferredLayoutWidthPx = 1100f)
    {
        if (maxWidthPx < 32 || maxHeightPx < 32) return null;
        if (!TryBuildScene(source, Math.Clamp(preferredLayoutWidthPx, 420f, 1800f), out var scene, out _) || scene is null)
            return null;
        return RenderScene(scene, isDark, maxWidthPx, maxHeightPx, allowUpscale: true);
    }

    /// <summary>
    /// Renders only the visible viewport slice of a Mermaid vector scene at the requested zoom & pan
    /// with 2× SSAA so fullscreen zoom up to 400% stays razor-sharp in O(viewport) memory.
    /// </summary>
    internal static bool TryRenderViewportSlice(
        string source,
        bool isDark,
        int zoomPercent,
        bool autoFit,
        int panPxX,
        int panPxY,
        int viewPxW,
        int viewPxH,
        float preferredLayoutWidthPx,
        out DecodedImage? slice,
        out int sceneW,
        out int sceneH,
        out int virtW,
        out int virtH,
        out int clampedPanX,
        out int clampedPanY,
        out string error)
    {
        slice = null;
        sceneW = sceneH = virtW = virtH = clampedPanX = clampedPanY = 0;
        error = "";
        if (viewPxW < 16 || viewPxH < 16)
        {
            error = "视口尺寸过小";
            return false;
        }
        if (!TryBuildScene(source, Math.Clamp(preferredLayoutWidthPx, 480f, 1800f), out var scene, out error) || scene is null)
            return false;

        var lw = Math.Clamp(scene.Width, 64f, MaxCanvasEdge);
        var lh = Math.Clamp(scene.Height, 64f, MaxCanvasEdge);
        sceneW = (int)MathF.Ceiling(lw);
        sceneH = (int)MathF.Ceiling(lh);

        var fitScale = Math.Min((double)viewPxW / lw, (double)viewPxH / lh);
        fitScale = Math.Min(fitScale, 3.0);
        var zoomFactor = autoFit ? 1.0 : Math.Clamp(zoomPercent, 50, 400) / 100.0;
        var scale = Math.Max(0.1, fitScale * zoomFactor);

        virtW = Math.Max(16, (int)Math.Round(lw * scale));
        virtH = Math.Max(16, (int)Math.Round(lh * scale));
        var maxPanX = Math.Max(0, virtW - viewPxW);
        var maxPanY = Math.Max(0, virtH - viewPxH);
        clampedPanX = Math.Clamp(panPxX, 0, maxPanX);
        clampedPanY = Math.Clamp(panPxY, 0, maxPanY);

        var outW = Math.Clamp(Math.Min(viewPxW, virtW - clampedPanX), 16, ImageRaster.MaxViewportWidth);
        var outH = Math.Clamp(Math.Min(viewPxH, virtH - clampedPanY), 16, ImageRaster.MaxViewportHeight);
        var palette = GetPalette(isDark);
        var ssFactor = (outW <= 1600 && outH <= 1200) ? 2 : 1;
        var ssW = outW * ssFactor;
        var ssH = outH * ssFactor;

        using var hi = new SKBitmap(new SKImageInfo(ssW, ssH, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(hi))
        {
            canvas.Clear(palette.Background);
            canvas.Scale(ssFactor);
            canvas.Translate(-clampedPanX, -clampedPanY);
            canvas.Scale((float)scale);
            scene.Draw(canvas, palette);
            canvas.Flush();
        }

        SKBitmap target = hi;
        SKBitmap? resized = null;
        try
        {
            if (ssFactor > 1)
            {
                resized = hi.Resize(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKCubicResampler.Mitchell));
                if (resized is null) { error = "矢量切片缩放失败"; return false; }
                target = resized;
            }
            var outRgba = new byte[checked(outW * outH * 4)];
            var unpremul = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(outRgba, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                using var pixmap = target.PeekPixels();
                if (pixmap is null || !pixmap.ReadPixels(unpremul, handle.AddrOfPinnedObject(), outW * 4, 0, 0))
                {
                    error = "矢量像素读取失败";
                    return false;
                }
                slice = new DecodedImage(outRgba, outW, outH, "MERMAID");
                return true;
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static DecodedImage? RenderScene(VectorScene scene, bool isDark, int maxW, int maxH, bool allowUpscale)
    {
        var lw = Math.Clamp(scene.Width, 64f, MaxCanvasEdge);
        var lh = Math.Clamp(scene.Height, 64f, MaxCanvasEdge);
        var ratio = MathF.Min(maxW / lw, maxH / lh);
        if (!allowUpscale) ratio = MathF.Min(1f, ratio);
        var outW = Math.Clamp((int)Math.Round(lw * ratio), 16, MaxCanvasEdge);
        var outH = Math.Clamp((int)Math.Round(lh * ratio), 16, MaxCanvasEdge);

        var palette = GetPalette(isDark);
        var ssFactor = (outW <= 1200 && outH <= 1200) ? 2 : 1;
        var ssW = Math.Min(MaxCanvasEdge, outW * ssFactor);
        var ssH = Math.Min(MaxCanvasEdge, outH * ssFactor);

        var hiInfo = new SKImageInfo(ssW, ssH, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var hi = new SKBitmap(hiInfo);
        using (var canvas = new SKCanvas(hi))
        {
            canvas.Clear(palette.Background);
            canvas.Scale(ssW / lw, ssH / lh);
            scene.Draw(canvas, palette);
            canvas.Flush();
        }

        SKBitmap target = hi;
        SKBitmap? resized = null;
        try
        {
            if (ssW != outW || ssH != outH)
            {
                resized = hi.Resize(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKCubicResampler.Mitchell));
                if (resized is null) return null;
                target = resized;
            }
            var byteCount = checked(outW * outH * 4);
            var outRgba = new byte[byteCount];
            var unpremul = new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            var handle = System.Runtime.InteropServices.GCHandle.Alloc(outRgba, System.Runtime.InteropServices.GCHandleType.Pinned);
            try
            {
                using var pixmap = target.PeekPixels();
                var ok = pixmap is not null && pixmap.ReadPixels(unpremul, handle.AddrOfPinnedObject(), outW * 4, 0, 0);
                return ok ? new DecodedImage(outRgba, outW, outH, "MERMAID") : null;
            }
            finally
            {
                handle.Free();
            }
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static bool TryBuildScene(string source, float layoutBudgetW, out VectorScene? scene, out string reason)
    {
        scene = null;
        if (!MermaidDiagram.TryParseSource(source, out var fc, out var sq, out reason))
            return false;
        if (fc is not null)
        {
            scene = BuildFlowchartScene(fc, layoutBudgetW);
            return scene is not null;
        }
        if (sq is not null)
        {
            scene = BuildSequenceScene(sq, layoutBudgetW);
            return scene is not null;
        }
        reason = "不支持的 Mermaid 矢量类型";
        return false;
    }

    private static VectorScene BuildFlowchartScene(MermaidDiagram.FlowchartModel model, float layoutBudgetW)
    {
        var order = model.Order;
        var edges = model.Edges;
        var subgraphs = model.Subgraphs;
        var (layerMap, forward, back, selfLoops) = MermaidDiagram.AssignLayers(order, edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (model.Direction == "BT")
            foreach (var n in order) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var layers = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<MermaidDiagram.Node>()).ToArray();
        foreach (var n in order) layers[layerMap[n.Id]].Add(n);
        foreach (var l in layers)
        {
            if (l.Count <= 2) continue;
            var seen = new List<string?>();
            foreach (var n in l)
                if (!seen.Contains(n.Subgraph)) seen.Add(n.Subgraph);
            l.Sort((a, b) => seen.IndexOf(a.Subgraph).CompareTo(seen.IndexOf(b.Subgraph)));
        }

        const float padX = 24f;
        const float padY = 20f;
        const float nodePadX = 16f;
        const float nodePadY = 9f;
        const float lineH = 18f;
        const float colGap = 20f;
        const float sgGap = 34f;
        const float bandGap = 42f;
        const float sgPadX = 14f;
        const float sgPadTop = 26f;
        const float sgPadBottom = 14f;
        var usableW = Math.Max(320f, layoutBudgetW - padX * 2);

        var labelLines = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var nodeW = new Dictionary<string, float>(StringComparer.Ordinal);
        var nodeH = new Dictionary<string, float>(StringComparer.Ordinal);
        foreach (var n in order)
        {
            var raw = MermaidDiagram.FormatNodeLabel(n);
            var wrapped = WrapPx(raw, FontSize, Math.Min(210f, usableW * 0.45f), maxLines: 3);
            labelLines[n.Id] = wrapped;
            var maxLineW = wrapped.Max(line => MeasureText(line, FontSize));
            nodeW[n.Id] = MathF.Max(68f, maxLineW + nodePadX * 2 + (n.Shape == MermaidDiagram.NodeShape.Diamond ? 18f : 0f));
            nodeH[n.Id] = MathF.Max(36f, wrapped.Length * lineH + nodePadY * 2);
        }

        float MeasureRow(IReadOnlyList<MermaidDiagram.Node> list)
        {
            var total = 0f;
            for (var i = 0; i < list.Count; i++)
            {
                total += nodeW[list[i].Id];
                if (i < list.Count - 1)
                {
                    var cross = !string.Equals(list[i].Subgraph, list[i + 1].Subgraph, StringComparison.Ordinal) &&
                        (list[i].Subgraph is not null || list[i + 1].Subgraph is not null);
                    total += cross ? sgGap : colGap;
                }
            }
            return total;
        }

        // Pack layers into horizontal bands, splitting wide parallel subgraphs onto stacked rows automatically.
        var bands = new List<List<MermaidDiagram.Node>>();
        for (var l = 0; l <= maxLayer; l++)
        {
            var row = layers[l];
            if (row.Count == 0) continue;
            if (MeasureRow(row) <= usableW || row.Count == 1)
            {
                bands.Add(row);
                continue;
            }
            var groups = new List<List<MermaidDiagram.Node>>();
            foreach (var n in row)
            {
                if (groups.Count > 0 && string.Equals(groups[^1][0].Subgraph, n.Subgraph, StringComparison.Ordinal))
                    groups[^1].Add(n);
                else
                    groups.Add([n]);
            }
            var cur = new List<MermaidDiagram.Node>();
            foreach (var g in groups)
            {
                if (cur.Count > 0 && MeasureRow([.. cur, .. g]) > usableW)
                {
                    bands.Add(cur);
                    cur = [];
                }
                if (MeasureRow(g) <= usableW || g.Count == 1)
                {
                    cur.AddRange(g);
                }
                else
                {
                    foreach (var n in g)
                    {
                        if (cur.Count > 0 && MeasureRow([.. cur, n]) > usableW)
                        {
                            bands.Add(cur);
                            cur = [];
                        }
                        cur.Add(n);
                    }
                }
            }
            if (cur.Count > 0) bands.Add(cur);
        }

        var bandWidths = bands.Select(MeasureRow).ToArray();
        var bandHeights = bands.Select(b => b.Max(n => nodeH[n.Id])).ToArray();
        var leftBackMargin = back.Count > 0 ? 28f : 0f;
        var rightCorridorMargin = selfLoops.Count > 0 ? 32f : 0f;
        var hasSubgraphs = subgraphs.Count > 0 && order.Any(n => n.Subgraph is not null);
        var maxBandW = MathF.Max(180f, bandWidths.DefaultIfEmpty(180f).Max());
        var totalW = padX * 2 + leftBackMargin + maxBandW + rightCorridorMargin + (hasSubgraphs ? sgPadX * 2 : 0f);
        // Reserve enough horizontal space for long subgraph titles so cards never clip on the right edge.
        foreach (var sg in subgraphs)
        {
            if (string.IsNullOrWhiteSpace(sg.Title)) continue;
            var titleReq = padX * 2 + leftBackMargin + MeasureText(sg.Title, TitleFontSize) + 28f;
            if (titleReq > totalW) totalW = titleReq;
        }

        var nodeBand = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var bi = 0; bi < bands.Count; bi++)
            foreach (var n in bands[bi])
                nodeBand[n.Id] = bi;

        var sgMinBand = new Dictionary<string, int>(StringComparer.Ordinal);
        var sgMaxBand = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var n in order)
        {
            if (n.Subgraph is null) continue;
            var bi = nodeBand[n.Id];
            sgMinBand[n.Subgraph] = sgMinBand.TryGetValue(n.Subgraph, out var mn) ? Math.Min(mn, bi) : bi;
            sgMaxBand[n.Subgraph] = sgMaxBand.TryGetValue(n.Subgraph, out var mx) ? Math.Max(mx, bi) : bi;
        }

        var boxes = new Dictionary<string, VectorBox>(StringComparer.Ordinal);
        var curY = padY + (sgMinBand.Values.Any(v => v == 0) ? sgPadTop : 0f);
        var originX = padX + leftBackMargin + (hasSubgraphs ? sgPadX : 0f);
        for (var bi = 0; bi < bands.Count; bi++)
        {
            var b = bands[bi];
            var x = originX + (maxBandW - bandWidths[bi]) * 0.5f;
            for (var i = 0; i < b.Count; i++)
            {
                var n = b[i];
                var w = nodeW[n.Id];
                var h = nodeH[n.Id];
                var oy = (bandHeights[bi] - h) * 0.5f;
                boxes[n.Id] = new(n, bi, x, curY + oy, w, h, labelLines[n.Id]);
                x += w;
                if (i < b.Count - 1)
                {
                    var cross = !string.Equals(b[i].Subgraph, b[i + 1].Subgraph, StringComparison.Ordinal) &&
                        (b[i].Subgraph is not null || b[i + 1].Subgraph is not null);
                    x += cross ? sgGap : colGap;
                }
            }
            var extraBottom = sgMaxBand.Values.Any(v => v == bi) ? sgPadBottom : 0f;
            var extraNextTop = sgMinBand.Values.Any(v => v == bi + 1) ? sgPadTop : 0f;
            curY += bandHeights[bi] + (bi < bands.Count - 1 ? MathF.Max(bandGap, extraBottom + extraNextTop + 14f) : extraBottom);
        }

        var totalH = MathF.Max(100f, curY + padY);
        return new VectorScene(totalW, totalH, (canvas, p) =>
        {
            // 1. Subgraph cards
            foreach (var sg in subgraphs)
            {
                var members = boxes.Values.Where(bx => string.Equals(bx.Node.Subgraph, sg.Id, StringComparison.Ordinal)).ToList();
                if (members.Count == 0) continue;
                var minX = members.Min(m => m.X) - sgPadX;
                var maxX = members.Max(m => m.X + m.W) + sgPadX;
                var minY = members.Min(m => m.Y) - sgPadTop;
                var maxY = members.Max(m => m.Y + m.H) + sgPadBottom;
                var sgTitleW = MeasureText(sg.Title, TitleFontSize) + 20f;
                if (maxX - minX < sgTitleW) maxX = minX + sgTitleW;
                var rect = new SKRect(minX, minY, maxX, maxY);
                using var fill = new SKPaint { Color = p.SubgraphFill, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var stroke = new SKPaint { Color = p.SubgraphBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, IsAntialias = true };
                canvas.DrawRoundRect(rect, 10f, 10f, fill);
                canvas.DrawRoundRect(rect, 10f, 10f, stroke);
                using var titleFont = MakeFont(sg.Title, TitleFontSize);
                using var titlePaint = new SKPaint { Color = p.Accent, IsAntialias = true };
                canvas.DrawText(sg.Title, minX + 10f, minY + 17f, SKTextAlign.Left, titleFont, titlePaint);
            }

            // 2. Edges (smooth cubic curves / horizontal arrows / back-edges / self-loops)
            void DrawArrow(SKPoint from, SKPoint to, bool dashed, string label, bool curveLeft = false, bool horizontal = false)
            {
                using var dashEffect = dashed ? SKPathEffect.CreateDash([6f, 4f], 0f) : null;
                using var paint = new SKPaint
                {
                    Color = p.Edge,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.6f,
                    IsAntialias = true,
                    PathEffect = dashEffect
                };
                using var path = new SKPath();
                path.MoveTo(from);
                SKPoint mid;
                float angle;
                if (curveLeft)
                {
                    var cx = MathF.Min(from.X, to.X) - 22f;
                    path.CubicTo(cx, from.Y, cx, to.Y, to.X, to.Y);
                    mid = new(cx, (from.Y + to.Y) * 0.5f);
                    angle = 0f;
                }
                else if (horizontal || MathF.Abs(to.Y - from.Y) < 4f)
                {
                    var dx = to.X - from.X;
                    var cx1 = from.X + dx * 0.35f;
                    var cx2 = to.X - dx * 0.35f;
                    path.CubicTo(cx1, from.Y, cx2, to.Y, to.X, to.Y);
                    mid = new((from.X + to.X) * 0.5f, (from.Y + to.Y) * 0.5f - 10f);
                    angle = MathF.Atan2(to.Y - from.Y, dx == 0 ? 1f : dx);
                }
                else
                {
                    var dy = to.Y - from.Y;
                    var cy1 = from.Y + MathF.Sign(dy) * MathF.Max(18f, MathF.Abs(dy) * 0.45f);
                    var cy2 = to.Y - MathF.Sign(dy) * MathF.Max(18f, MathF.Abs(dy) * 0.45f);
                    path.CubicTo(from.X, cy1, to.X, cy2, to.X, to.Y);
                    mid = new((from.X + to.X) * 0.5f, (from.Y + to.Y) * 0.5f);
                    angle = MathF.Atan2(to.Y - cy2, 0f);
                }
                canvas.DrawPath(path, paint);

                // Arrowhead
                const float size = 7f;
                const float spread = 0.48f;
                var p1 = new SKPoint(to.X - size * MathF.Cos(angle - spread), to.Y - size * MathF.Sin(angle - spread));
                var p2 = new SKPoint(to.X - size * MathF.Cos(angle + spread), to.Y - size * MathF.Sin(angle + spread));
                using var head = new SKPath();
                head.MoveTo(to);
                head.LineTo(p1);
                head.LineTo(p2);
                head.Close();
                using var headPaint = new SKPaint { Color = p.Edge, Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawPath(head, headPaint);

                if (!string.IsNullOrWhiteSpace(label))
                {
                    var lw = MeasureText(label, EdgeFontSize);
                    var tagRect = new SKRect(mid.X - lw * 0.5f - 5f, mid.Y - 9f, mid.X + lw * 0.5f + 5f, mid.Y + 8f);
                    using var bgPaint = new SKPaint { Color = p.LabelBg, Style = SKPaintStyle.Fill, IsAntialias = true };
                    canvas.DrawRoundRect(tagRect, 4f, 4f, bgPaint);
                    using var lFont = MakeFont(label, EdgeFontSize);
                    using var lPaint = new SKPaint { Color = p.Muted, IsAntialias = true };
                    canvas.DrawText(label, mid.X, mid.Y + 4f, SKTextAlign.Center, lFont, lPaint);
                }
            }

            foreach (var e in forward)
            {
                var a = boxes[e.From.Id];
                var b = boxes[e.To.Id];
                if (a.Band == b.Band)
                {
                    var goRight = b.X >= a.X;
                    DrawArrow(
                        new(goRight ? a.X + a.W : a.X, a.Y + a.H * 0.5f),
                        new(goRight ? b.X : b.X + b.W, b.Y + b.H * 0.5f),
                        e.Dashed, e.Label, horizontal: true);
                }
                else
                {
                    var goDown = b.Y >= a.Y;
                    DrawArrow(
                        new(a.X + a.W * 0.5f, goDown ? a.Y + a.H : a.Y),
                        new(b.X + b.W * 0.5f, goDown ? b.Y : b.Y + b.H),
                        e.Dashed, e.Label);
                }
            }
            foreach (var e in back)
            {
                var a = boxes[e.From.Id];
                var b = boxes[e.To.Id];
                DrawArrow(new(a.X, a.Y + a.H * 0.5f), new(b.X, b.Y + b.H * 0.5f), e.Dashed, e.Label, curveLeft: true);
            }
            foreach (var e in selfLoops)
            {
                var a = boxes[e.From.Id];
                var sx = a.X + a.W;
                var sy = a.Y + a.H * 0.32f;
                var ey = a.Y + a.H * 0.72f;
                using var selfDash = e.Dashed ? SKPathEffect.CreateDash([5f, 3f], 0f) : null;
                using var path = new SKPath();
                path.MoveTo(sx, sy);
                path.CubicTo(sx + 28f, sy - 6f, sx + 28f, ey + 6f, sx + 2f, ey);
                using var paint = new SKPaint { Color = p.Edge, Style = SKPaintStyle.Stroke, StrokeWidth = 1.5f, IsAntialias = true, PathEffect = selfDash };
                canvas.DrawPath(path, paint);
                // Arrowhead pointing left back into the node box
                using var head = new SKPath();
                head.MoveTo(sx + 1f, ey);
                head.LineTo(sx + 8f, ey - 3.5f);
                head.LineTo(sx + 8f, ey + 3.5f);
                head.Close();
                using var headPaint = new SKPaint { Color = p.Edge, Style = SKPaintStyle.Fill, IsAntialias = true };
                canvas.DrawPath(head, headPaint);
                if (!string.IsNullOrWhiteSpace(e.Label))
                {
                    using var lf = MakeFont(e.Label, EdgeFontSize);
                    using var lp = new SKPaint { Color = p.Muted, IsAntialias = true };
                    canvas.DrawText(e.Label, sx + 26f, (sy + ey) * 0.5f + 4f, SKTextAlign.Left, lf, lp);
                }
            }

            // 3. Node boxes
            foreach (var bx in boxes.Values)
            {
                var rect = new SKRect(bx.X, bx.Y, bx.X + bx.W, bx.Y + bx.H);
                using var fill = new SKPaint { Color = p.Surface, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var stroke = new SKPaint
                {
                    Color = bx.Node.Shape == MermaidDiagram.NodeShape.Diamond ? p.Accent : p.Border,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.6f,
                    IsAntialias = true
                };
                if (bx.Node.Shape == MermaidDiagram.NodeShape.Diamond)
                {
                    using var dia = new SKPath();
                    dia.MoveTo(rect.MidX, rect.Top);
                    dia.LineTo(rect.Right, rect.MidY);
                    dia.LineTo(rect.MidX, rect.Bottom);
                    dia.LineTo(rect.Left, rect.MidY);
                    dia.Close();
                    canvas.DrawPath(dia, fill);
                    canvas.DrawPath(dia, stroke);
                }
                else
                {
                    var radius = bx.Node.Shape switch
                    {
                        MermaidDiagram.NodeShape.Stadium or MermaidDiagram.NodeShape.Circle => bx.H * 0.45f,
                        MermaidDiagram.NodeShape.Round => 10f,
                        _ => 6f
                    };
                    canvas.DrawRoundRect(rect, radius, radius, fill);
                    canvas.DrawRoundRect(rect, radius, radius, stroke);
                }

                var startY = rect.MidY - ((bx.Lines.Length - 1) * lineH) * 0.5f + FontSize * 0.35f;
                for (var li = 0; li < bx.Lines.Length; li++)
                {
                    var line = bx.Lines[li];
                    using var font = MakeFont(line, FontSize);
                    using var textPaint = new SKPaint { Color = p.Text, IsAntialias = true };
                    canvas.DrawText(line, rect.MidX, startY + li * lineH, SKTextAlign.Center, font, textPaint);
                }
            }
        });
    }

    private static VectorScene BuildSequenceScene(MermaidDiagram.SequenceModel model, float layoutBudgetW)
    {
        var participants = model.Participants;
        var steps = model.Steps;
        var count = participants.Count;
        var boxW = participants.Select(p => MathF.Max(82f, MeasureText(p.Label, FontSize) + 26f)).ToArray();
        const float boxH = 34f;
        const float padX = 24f;
        const float padY = 20f;
        var centers = new float[count];
        centers[0] = padX + boxW[0] * 0.5f;
        for (var i = 1; i < count; i++)
        {
            var gap = MathF.Max(110f, boxW[i - 1] * 0.5f + boxW[i] * 0.5f + 32f);
            foreach (var msg in steps.OfType<MermaidDiagram.SeqMsg>())
            {
                if (Math.Min(msg.From, msg.To) == i - 1 && Math.Max(msg.From, msg.To) == i)
                    gap = MathF.Max(gap, MeasureText(msg.Label, EdgeFontSize) + 32f);
            }
            centers[i] = centers[i - 1] + gap;
        }
        var totalW = MathF.Max(280f, centers[^1] + boxW[^1] * 0.5f + padX + 24f);
        var titleH = string.IsNullOrWhiteSpace(model.Title) ? 0f : 26f;
        var stepY = titleH + padY + boxH + 18f;
        var bodyH = steps.Sum(s => s switch
        {
            MermaidDiagram.SeqMsg m when m.From == m.To => 42f,
            MermaidDiagram.SeqMsg => 34f,
            MermaidDiagram.SeqNote => 30f,
            _ => 22f
        });
        var totalH = stepY + MathF.Max(40f, bodyH) + 24f + boxH + padY;

        return new VectorScene(totalW, totalH, (canvas, p) =>
        {
            if (!string.IsNullOrWhiteSpace(model.Title))
            {
                using var tf = MakeFont(model.Title, TitleFontSize + 1f);
                using var tp = new SKPaint { Color = p.Accent, IsAntialias = true };
                canvas.DrawText(model.Title, padX, padY + 14f, SKTextAlign.Left, tf, tp);
            }

            var lineTop = titleH + padY + boxH;
            var lineBot = totalH - padY - boxH;
            using var lifelineDash = SKPathEffect.CreateDash([4f, 4f], 0f);
            using var linePaint = new SKPaint
            {
                Color = p.SubgraphBorder,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.2f,
                PathEffect = lifelineDash
            };
            for (var i = 0; i < count; i++)
                canvas.DrawLine(centers[i], lineTop, centers[i], lineBot, linePaint);

            void DrawActor(int idx, float y)
            {
                var r = new SKRect(centers[idx] - boxW[idx] * 0.5f, y, centers[idx] + boxW[idx] * 0.5f, y + boxH);
                using var fill = new SKPaint { Color = p.Surface, Style = SKPaintStyle.Fill, IsAntialias = true };
                using var stroke = new SKPaint { Color = p.Border, Style = SKPaintStyle.Stroke, StrokeWidth = 1.4f, IsAntialias = true };
                canvas.DrawRoundRect(r, 6f, 6f, fill);
                canvas.DrawRoundRect(r, 6f, 6f, stroke);
                using var font = MakeFont(participants[idx].Label, FontSize);
                using var text = new SKPaint { Color = p.Text, IsAntialias = true };
                canvas.DrawText(participants[idx].Label, r.MidX, r.MidY + FontSize * 0.35f, SKTextAlign.Center, font, text);
            }

            for (var i = 0; i < count; i++)
            {
                DrawActor(i, titleH + padY);
                DrawActor(i, lineBot);
            }

            var y = stepY;
            var frameStack = new Stack<(float Top, string Label)>();
            foreach (var step in steps)
            {
                switch (step)
                {
                    case MermaidDiagram.SeqMsg msg:
                    {
                        var x1 = centers[msg.From];
                        var x2 = centers[msg.To];
                        using var msgDash = msg.Dashed ? SKPathEffect.CreateDash([5f, 4f], 0f) : null;
                        using var ep = new SKPaint
                        {
                            Color = p.Edge,
                            Style = SKPaintStyle.Stroke,
                            StrokeWidth = 1.5f,
                            IsAntialias = true,
                            PathEffect = msgDash
                        };
                        if (msg.From == msg.To)
                        {
                            using var path = new SKPath();
                            path.MoveTo(x1, y);
                            path.LineTo(x1 + 36f, y);
                            path.LineTo(x1 + 36f, y + 20f);
                            path.LineTo(x1 + 2f, y + 20f);
                            canvas.DrawPath(path, ep);
                            if (!string.IsNullOrEmpty(msg.Label))
                            {
                                using var lf = MakeFont(msg.Label, EdgeFontSize);
                                using var lp = new SKPaint { Color = p.Text, IsAntialias = true };
                                canvas.DrawText(msg.Label, x1 + 42f, y + 14f, SKTextAlign.Left, lf, lp);
                            }
                            y += 42f;
                        }
                        else
                        {
                            canvas.DrawLine(x1, y + 8f, x2, y + 8f, ep);
                            var dir = x2 > x1 ? 1f : -1f;
                            using var head = new SKPath();
                            head.MoveTo(x2, y + 8f);
                            head.LineTo(x2 - dir * 7f, y + 4f);
                            head.LineTo(x2 - dir * 7f, y + 12f);
                            head.Close();
                            using var hp = new SKPaint { Color = p.Edge, Style = SKPaintStyle.Fill, IsAntialias = true };
                            canvas.DrawPath(head, hp);
                            if (!string.IsNullOrEmpty(msg.Label))
                            {
                                using var lf = MakeFont(msg.Label, EdgeFontSize);
                                using var lp = new SKPaint { Color = p.Text, IsAntialias = true };
                                canvas.DrawText(msg.Label, (x1 + x2) * 0.5f, y + 2f, SKTextAlign.Center, lf, lp);
                            }
                            y += 34f;
                        }
                        break;
                    }
                    case MermaidDiagram.SeqNote note:
                    {
                        var nx1 = MathF.Min(centers[note.StartIdx], centers[note.EndIdx]) - 36f;
                        var nx2 = MathF.Max(centers[note.StartIdx], centers[note.EndIdx]) + 36f;
                        var nw = MathF.Max(MeasureText(note.Text, EdgeFontSize) + 18f, nx2 - nx1);
                        var nr = new SKRect((nx1 + nx2 - nw) * 0.5f, y - 4f, (nx1 + nx2 + nw) * 0.5f, y + 20f);
                        using var nf = new SKPaint { Color = p.SubgraphFill, Style = SKPaintStyle.Fill, IsAntialias = true };
                        using var ns = new SKPaint { Color = p.Accent, Style = SKPaintStyle.Stroke, StrokeWidth = 1f, IsAntialias = true };
                        canvas.DrawRoundRect(nr, 4f, 4f, nf);
                        canvas.DrawRoundRect(nr, 4f, 4f, ns);
                        using var lf = MakeFont(note.Text, EdgeFontSize);
                        using var lp = new SKPaint { Color = p.Text, IsAntialias = true };
                        canvas.DrawText(note.Text, nr.MidX, nr.MidY + 4f, SKTextAlign.Center, lf, lp);
                        y += 30f;
                        break;
                    }
                    case MermaidDiagram.SeqFrameStart fs:
                        frameStack.Push((y, $"{fs.Kind.ToUpperInvariant()} {fs.Label}".Trim()));
                        y += 22f;
                        break;
                    case MermaidDiagram.SeqFrameElse fe:
                    {
                        using var elseDash = SKPathEffect.CreateDash([4f, 3f], 0f);
                        using var lp = new SKPaint { Color = p.SubgraphBorder, StrokeWidth = 1f, PathEffect = elseDash };
                        canvas.DrawLine(padX, y, totalW - padX, y, lp);
                        if (!string.IsNullOrEmpty(fe.Label))
                        {
                            using var lf = MakeFont(fe.Label, EdgeFontSize);
                            using var tp = new SKPaint { Color = p.Muted, IsAntialias = true };
                            canvas.DrawText("[" + fe.Label + "]", padX + 8f, y + 13f, SKTextAlign.Left, lf, tp);
                        }
                        y += 22f;
                        break;
                    }
                    case MermaidDiagram.SeqFrameEnd:
                        if (frameStack.Count > 0)
                        {
                            var (top, lbl) = frameStack.Pop();
                            var fr = new SKRect(padX * 0.6f, top - 2f, totalW - padX * 0.6f, y + 6f);
                            using var fs = new SKPaint { Color = p.SubgraphBorder, Style = SKPaintStyle.Stroke, StrokeWidth = 1.2f, IsAntialias = true };
                            canvas.DrawRoundRect(fr, 6f, 6f, fs);
                            using var lf = MakeFont(lbl, EdgeFontSize);
                            using var tp = new SKPaint { Color = p.Accent, IsAntialias = true };
                            canvas.DrawText(lbl, fr.Left + 8f, fr.Top + 13f, SKTextAlign.Left, lf, tp);
                        }
                        y += 22f;
                        break;
                }
            }
        });
    }
}
