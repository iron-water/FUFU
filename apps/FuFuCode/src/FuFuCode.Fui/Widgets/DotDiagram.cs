using System.Text;
using static FuFuCode.Rendering.DotDiagram;

namespace FuFuCode.Fui;

internal static class DotDiagram
{
    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error) =>
        SkiaDiagramRaster.TryRender("dot", source, availableColumns, cell, isDark, out raster, out error);

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error) =>
        Rendering.DotDiagram.TryRenderPng(source, isDark, out error);

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParse(TerminalText.Clean(source ?? ""), out var graph, out error) || graph is null)
            return false;

        var isHorizontal = graph.RankDir is "LR" or "RL";
        var primary = isHorizontal
            ? RenderTextHorizontal(graph, reversed: graph.RankDir == "RL", width)
            : RenderTextVertical(graph, reversed: graph.RankDir == "BT", width);

        var primaryMax = primary.Length == 0 ? 0 : primary.Max(s => TerminalText.Width(s));
        var chosen = primary;
        if (isHorizontal && primaryMax > width)
        {
            var vert = RenderTextVertical(graph, reversed: false, width);
            var vertMax = vert.Length == 0 ? 0 : vert.Max(s => TerminalText.Width(s));
            if (vertMax <= width || vertMax < primaryMax)
                chosen = vert;
        }

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(graph.Title))
            rows.Add("  ◆ " + TerminalText.Clip(graph.Title, Math.Max(4, width - 4)));
        rows.AddRange(chosen);
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    // ───────────────────────── Unicode Text Fallback ─────────────────────────

    private sealed record TextBox(DotNode Node, int Layer, int X, int Y, int W, int H, string DisplayText);

    private static string[] RenderTextHorizontal(DotGraph graph, bool reversed, int maxWidth)
    {
        var (layerMap, forward, back, self) = PartitionEdges(graph.Nodes, graph.Edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in graph.Nodes) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var cols = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<DotNode>()).ToArray();
        foreach (var n in graph.Nodes) cols[layerMap[n.Id]].Add(n);

        var labels = graph.Nodes.ToDictionary(n => n.Id, FormatTextLabel, StringComparer.Ordinal);
        var boxWidths = graph.Nodes.ToDictionary(n => n.Id, n => Math.Max(6, TerminalText.Width(labels[n.Id]) + 4), StringComparer.Ordinal);
        var colWidths = cols.Select(c => c.Count == 0 ? 6 : c.Max(n => boxWidths[n.Id])).ToArray();

        var colGaps = new int[Math.Max(0, maxLayer)];
        for (var c = 0; c < colGaps.Length; c++)
        {
            var maxLbl = forward
                .Where(e => Math.Min(layerMap[e.From], layerMap[e.To]) <= c && Math.Max(layerMap[e.From], layerMap[e.To]) > c && e.Label.Length > 0)
                .Select(e => TerminalText.Width(e.Label)).DefaultIfEmpty(0).Max();
            colGaps[c] = Math.Max(5, maxLbl + 4);
        }

        var colX = new int[maxLayer + 1];
        var cx = 0;
        for (var c = 0; c <= maxLayer; c++)
        {
            colX[c] = cx;
            cx += colWidths[c] + (c < colGaps.Length ? colGaps[c] : 0);
        }

        const int boxH = 3;
        var rowGap = self.Count > 0 ? 3 : 2;
        var maxRows = cols.Max(c => c.Count);
        var totalH = maxRows * boxH + Math.Max(0, maxRows - 1) * rowGap;

        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        for (var c = 0; c <= maxLayer; c++)
        {
            var col = cols[c];
            var colH = col.Count * boxH + Math.Max(0, col.Count - 1) * rowGap;
            var sy = (totalH - colH) / 2;
            for (var r = 0; r < col.Count; r++)
            {
                var n = col[r];
                var w = boxWidths[n.Id];
                boxes[n.Id] = new TextBox(n, c, colX[c] + (colWidths[c] - w) / 2, sy + r * (boxH + rowGap), w, boxH, labels[n.Id]);
            }
        }

        var backRows = back.Count > 0 ? back.Count * 3 + 1 : 0;
        var canvasW = Math.Max(1, cx + 2);
        var canvasH = Math.Max(1, totalH + backRows + (self.Count > 0 ? 2 : 0) + 1);
        var buf = new TextCanvas(canvasW, canvasH);

        foreach (var b in boxes.Values) DrawTextBox(buf, b);

        foreach (var e in forward)
        {
            var a = boxes[e.From];
            var b = boxes[e.To];
            var y1 = a.Y + 1;
            var y2 = b.Y + 1;
            var goingRight = b.X >= a.X;
            var x1 = goingRight ? a.X + a.W : a.X - 1;
            var x2 = goingRight ? b.X - 1 : b.X + b.W;
            var hChar = e.Dashed || e.Dotted ? '┄' : '─';
            var vChar = e.Dashed || e.Dotted ? '┆' : '│';

            if (y1 == y2)
            {
                buf.DrawHLine(x1, x2, y1, hChar);
                if (e.Directed) buf.Put(x2, y2, goingRight ? '▶' : '◀');
                if (e.Label.Length > 0)
                    buf.PutText(Math.Max(0, (x1 + x2 - TerminalText.Width(e.Label)) / 2), Math.Max(0, y1 - 1), e.Label);
            }
            else
            {
                var gapL = Math.Min(x1, x2);
                var gapR = Math.Max(x1, x2);
                var midX = goingRight
                    ? Math.Clamp(a.X + a.W + 1, gapL + 1, Math.Max(gapL + 1, gapR - 2))
                    : Math.Clamp(a.X - 2, gapL + 2, Math.Max(gapL + 2, gapR - 1));
                buf.DrawHOrdered(Math.Min(x1, midX), Math.Max(x1, midX), y1, hChar);
                buf.DrawVOrdered(midX, Math.Min(y1, y2) + 1, Math.Max(y1, y2) - 1, vChar);
                buf.Put(midX, y1, y2 > y1 ? (goingRight ? '╮' : '╭') : (goingRight ? '╯' : '╰'));
                buf.Put(midX, y2, y2 > y1 ? (goingRight ? '╰' : '╯') : (goingRight ? '╭' : '╮'));
                buf.DrawHOrdered(Math.Min(midX, x2) + (midX <= x2 ? 1 : 0), Math.Max(midX, x2) - (midX > x2 ? 1 : 0), y2, hChar);
                if (e.Directed) buf.Put(x2, y2, goingRight ? '▶' : '◀');
                if (e.Label.Length > 0)
                {
                    var segStart = Math.Min(midX, x2) + 1;
                    var segLen = Math.Abs(x2 - midX) - 1;
                    var lx = segStart + Math.Max(1, (segLen - TerminalText.Width(e.Label)) / 2);
                    buf.PutText(lx, Math.Max(0, y2 - 1), e.Label);
                }
            }
        }

        for (var i = 0; i < back.Count; i++)
        {
            var e = back[i];
            var a = boxes[e.From];
            var b = boxes[e.To];
            var chY = totalH + 1 + i * 3;
            var sx = a.X + a.W / 2;
            var ex = b.X + b.W / 2;
            buf.DrawVLine(sx, a.Y + a.H, chY, '│');
            buf.DrawHLine(sx, ex, chY, e.Dashed ? '┄' : '─');
            buf.DrawVLine(ex, chY, b.Y + b.H, '│');
            if (e.Directed) buf.Put(ex, b.Y + b.H, '▲');
            if (e.Label.Length > 0)
                buf.PutText(Math.Max(0, (sx + ex - TerminalText.Width(e.Label)) / 2), chY + 1, e.Label);
        }

        return buf.ToLines();
    }

    private static string[] RenderTextVertical(DotGraph graph, bool reversed, int maxWidth)
    {
        var (layerMap, forward, back, self) = PartitionEdges(graph.Nodes, graph.Edges);
        var maxLayer = layerMap.Values.DefaultIfEmpty(0).Max();
        if (reversed)
            foreach (var n in graph.Nodes) layerMap[n.Id] = maxLayer - layerMap[n.Id];

        var rows = Enumerable.Range(0, maxLayer + 1).Select(_ => new List<DotNode>()).ToArray();
        foreach (var n in graph.Nodes) rows[layerMap[n.Id]].Add(n);

        var leftMargin = back.Count > 0 ? back.Select(b => TerminalText.Width(b.Label) + 3).Sum() + 1 : 0;
        var labels = graph.Nodes.ToDictionary(n => n.Id, FormatTextLabel, StringComparer.Ordinal);
        var maxBoxW = Math.Max(10, maxWidth - leftMargin - 6);
        var boxWidths = graph.Nodes.ToDictionary(n => n.Id, n => Math.Clamp(TerminalText.Width(labels[n.Id]) + 4, 6, maxBoxW), StringComparer.Ordinal);

        const int boxH = 3;
        const int colGap = 3;
        const int rowGap = 3;
        var rowWidths = rows.Select(r => r.Sum(n => boxWidths[n.Id]) + Math.Max(0, r.Count - 1) * colGap).ToArray();
        var gridW = Math.Max(12, rowWidths.DefaultIfEmpty(12).Max());

        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        for (var l = 0; l <= maxLayer; l++)
        {
            var r = rows[l];
            var cx = leftMargin + Math.Max(0, (gridW - rowWidths[l]) / 2);
            var y = l * (boxH + rowGap);
            foreach (var n in r)
            {
                var w = boxWidths[n.Id];
                boxes[n.Id] = new TextBox(n, l, cx, y, w, boxH, labels[n.Id]);
                cx += w + colGap;
            }
        }

        var maxLblRight = forward.Where(e => e.Label.Length > 0).Select(e => TerminalText.Width(e.Label) + 4).DefaultIfEmpty(2).Max();
        var canvasW = Math.Max(leftMargin + gridW + maxLblRight, 12);
        var canvasH = (maxLayer + 1) * boxH + maxLayer * rowGap + (self.Count > 0 ? 2 : 0) + 1;
        var buf = new TextCanvas(canvasW, canvasH);

        foreach (var b in boxes.Values) DrawTextBox(buf, b);

        foreach (var e in forward)
        {
            var a = boxes[e.From];
            var b = boxes[e.To];
            var x1 = a.X + a.W / 2;
            var x2 = b.X + b.W / 2;
            var goingDown = b.Y >= a.Y;
            var y1 = goingDown ? a.Y + a.H : a.Y - 1;
            var y2 = goingDown ? b.Y - 1 : b.Y + b.H;
            var vChar = e.Dashed || e.Dotted ? '┆' : '│';
            var hChar = e.Dashed || e.Dotted ? '┄' : '─';

            if (x1 == x2 && !boxes.Values.Any(bx => bx != a && bx != b && bx.Layer > Math.Min(a.Layer, b.Layer) && bx.Layer < Math.Max(a.Layer, b.Layer) && x1 >= bx.X - 1 && x1 <= bx.X + bx.W))
            {
                buf.DrawVLine(x1, y1, y2, vChar);
                if (e.Directed) buf.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0) buf.PutText(x1 + 2, (y1 + y2) / 2, e.Label);
            }
            else
            {
                var midY = goingDown ? a.Y + a.H + 1 : a.Y - 2;
                buf.DrawVLine(x1, y1, midY, vChar);
                buf.DrawHLine(x1, x2, midY, hChar);
                buf.DrawVLine(x2, midY, y2, vChar);
                if (e.Directed) buf.Put(x2, y2, goingDown ? '▼' : '▲');
                if (e.Label.Length > 0)
                    buf.PutText(Math.Max(0, (x1 + x2 - TerminalText.Width(e.Label)) / 2), midY, " " + e.Label + " ");
            }
        }

        var cursorX = 0;
        for (var i = back.Count - 1; i >= 0; i--)
        {
            var e = back[i];
            var a = boxes[e.From];
            var b = boxes[e.To];
            var lblW = TerminalText.Width(e.Label);
            var chX = cursorX + (lblW > 0 ? lblW + 1 : 0);
            cursorX = chX + 2;
            var y1 = a.Y + 1;
            var y2 = b.Y + 1;
            buf.DrawHOrdered(chX + 1, a.X - 1, y1, e.Dashed ? '┄' : '─');
            buf.DrawVOrdered(chX, Math.Min(y1, y2) + 1, Math.Max(y1, y2) - 1, e.Dashed ? '┆' : '│');
            buf.Put(chX, y1, y1 >= y2 ? '╰' : '╭');
            buf.Put(chX, y2, y1 >= y2 ? '╭' : '╰');
            buf.DrawHOrdered(chX + 1, b.X - 2, y2, e.Dashed ? '┄' : '─');
            if (e.Directed) buf.Put(b.X - 1, y2, '▶');
            if (lblW > 0) buf.PutText(Math.Max(0, chX - 1 - lblW), (y1 + y2) / 2, e.Label);
        }

        return buf.ToLines();
    }

    private static string FormatTextLabel(DotNode n)
    {
        var single = string.Join(" / ", FormatDotNodeLines(n));
        return n.Shape switch
        {
            DotShape.Diamond => "◇ " + single,
            DotShape.Circle or DotShape.DoubleCircle => "● " + single,
            _ => single
        };
    }

    private static void DrawTextBox(TextCanvas canvas, TextBox box)
    {
        var rounded = box.Node.Rounded || box.Node.Shape is DotShape.Ellipse or DotShape.Diamond or DotShape.Circle or DotShape.DoubleCircle;
        var (tl, tr, bl, br) = rounded ? ('╭', '╮', '╰', '╯') : ('┌', '┐', '└', '┘');
        var inner = Math.Max(1, box.W - 2);
        var hChar = box.Node.Dashed ? '┄' : '─';
        var vChar = box.Node.Dashed ? '┆' : '│';

        canvas.Put(box.X, box.Y, tl);
        for (var dx = 1; dx <= inner; dx++) canvas.Put(box.X + dx, box.Y, hChar);
        canvas.Put(box.X + box.W - 1, box.Y, tr);

        canvas.Put(box.X, box.Y + 1, vChar);
        var text = TerminalText.Clip(box.DisplayText, inner);
        var padL = Math.Max(0, (inner - TerminalText.Width(text)) / 2);
        canvas.PutText(box.X + 1 + padL, box.Y + 1, text);
        canvas.Put(box.X + box.W - 1, box.Y + 1, vChar);

        canvas.Put(box.X, box.Y + 2, bl);
        for (var dx = 1; dx <= inner; dx++) canvas.Put(box.X + dx, box.Y + 2, hChar);
        canvas.Put(box.X + box.W - 1, box.Y + 2, br);
    }

    private sealed class TextCanvas
    {
        private readonly int _w;
        private readonly int _h;
        private readonly string[,] _cells;
        private readonly bool[,] _wideTrail;

        public TextCanvas(int w, int h)
        {
            _w = Math.Max(1, w);
            _h = Math.Max(1, h);
            _cells = new string[_h, _w];
            _wideTrail = new bool[_h, _w];
            for (var y = 0; y < _h; y++)
                for (var x = 0; x < _w; x++)
                    _cells[y, x] = " ";
        }

        private static bool IsBoxDrawing(char c) =>
            c is '─' or '┄' or '│' or '┆' or '┌' or '┐' or '└' or '┘' or '╭' or '╮' or '╰' or '╯' or '├' or '┤' or '┬' or '┴' or '┼';

        public void Put(int x, int y, char ch)
        {
            if ((uint)x >= (uint)_w || (uint)y >= (uint)_h) return;
            var existing = _cells[y, x];
            if (existing.Length == 1 && IsBoxDrawing(existing[0]) && IsBoxDrawing(ch))
                ch = MergeBox(existing[0], ch);
            _cells[y, x] = ch.ToString();
            _wideTrail[y, x] = false;
        }

        private static char MergeBox(char a, char b)
        {
            if (a == b) return a;
            if ((a is '─' or '┄' && b is '│' or '┆') || (b is '─' or '┄' && a is '│' or '┆')) return '┼';
            if ((a is '╮' && b is '╯') || (b is '╮' && a is '╯')) return '┤';
            if ((a is '╭' && b is '╰') || (b is '╭' && a is '╰')) return '├';
            if ((a is '╭' && b is '╮') || (b is '╭' && a is '╮')) return '┬';
            if ((a is '╰' && b is '╯') || (b is '╰' && a is '╯')) return '┴';
            return b;
        }

        public void PutText(int x, int y, string text)
        {
            if ((uint)y >= (uint)_h || string.IsNullOrEmpty(text)) return;
            var col = x;
            foreach (var rune in text.EnumerateRunes())
            {
                var s = rune.ToString();
                var rw = Math.Max(1, TerminalText.GlyphWidth(s));
                if (col + rw > _w) break;
                if (col >= 0)
                {
                    _cells[y, col] = s;
                    _wideTrail[y, col] = false;
                    for (var k = 1; k < rw; k++) { _cells[y, col + k] = ""; _wideTrail[y, col + k] = true; }
                }
                col += rw;
            }
        }

        public void DrawHLine(int x1, int x2, int y, char ch)
        {
            if ((uint)y >= (uint)_h) return;
            for (var x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++) Put(x, y, ch);
        }

        public void DrawHOrdered(int x1, int x2, int y, char ch)
        {
            if ((uint)y >= (uint)_h || x1 > x2) return;
            for (var x = x1; x <= x2; x++) Put(x, y, ch);
        }

        public void DrawVLine(int x, int y1, int y2, char ch)
        {
            if ((uint)x >= (uint)_w) return;
            for (var y = Math.Min(y1, y2); y <= Math.Max(y1, y2); y++) Put(x, y, ch);
        }

        public void DrawVOrdered(int x, int y1, int y2, char ch)
        {
            if ((uint)x >= (uint)_w || y1 > y2) return;
            for (var y = y1; y <= y2; y++) Put(x, y, ch);
        }

        public string[] ToLines()
        {
            var list = new List<string>(_h);
            var sb = new StringBuilder(_w);
            for (var y = 0; y < _h; y++)
            {
                sb.Clear();
                for (var x = 0; x < _w; x++)
                {
                    if (_wideTrail[y, x]) continue;
                    var cell = _cells[y, x];
                    if (cell.Length > 0) sb.Append(cell);
                }
                list.Add(sb.ToString().TrimEnd());
            }
            while (list.Count > 0 && list[^1].Length == 0) list.RemoveAt(list.Count - 1);
            while (list.Count > 0 && list[0].Length == 0) list.RemoveAt(0);
            return list.ToArray();
        }


    }
}
