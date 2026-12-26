using static FuFuCode.Rendering.MindmapDiagram;

namespace FuFuCode.Fui;

internal static class MindmapDiagram
{
    internal static bool TryRender(string source, int availableColumns, ImageCells? cell, bool isDark,
        out ImageRaster? raster, out string error) =>
        SkiaDiagramRaster.TryRender("mindmap", source, availableColumns, cell, isDark, out raster, out error);

    internal static byte[]? TryRenderPng(string source, bool isDark, out string error) =>
        Rendering.MindmapDiagram.TryRenderPng(source, isDark, out error);

    internal static bool TryRenderText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12)
        {
            error = "窗口宽度不足";
            return false;
        }
        if (!TryParse(source, out var doc, out error) || doc is null)
            return false;

        var rows = new List<string>();
        var root = doc.Root;
        var rootLabel = TerminalText.SingleLine(root.Label);
        var rootInner = Math.Clamp(TerminalText.Width(rootLabel) + 2, 4, Math.Max(4, width - 4));
        var clippedRoot = TerminalText.Clip(rootLabel, rootInner - 2);
        var padL = Math.Max(0, (rootInner - TerminalText.Width(clippedRoot)) / 2);

        if (!string.IsNullOrWhiteSpace(doc.Title) && !doc.Title.Equals(root.Label, StringComparison.Ordinal))
            rows.Add("  ◆ " + TerminalText.Clip(TerminalText.SingleLine(doc.Title), Math.Max(4, width - 4)));

        rows.Add("  ╭" + new string('─', rootInner) + "╮");
        rows.Add("  │" + PadRight(new string(' ', padL) + clippedRoot, rootInner) + "│");
        rows.Add(root.Children.Count > 0
            ? "  ╰─┬" + new string('─', Math.Max(0, rootInner - 2)) + "╯"
            : "  ╰" + new string('─', rootInner) + "╯");

        void Emit(List<MindmapNode> children, string prefix)
        {
            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                var isLast = i == children.Count - 1;
                var branch = isLast ? "└── " : "├── ";
                rows.Add(TerminalText.Clip(prefix + branch + TerminalText.SingleLine(child.Label), width));
                if (child.Children.Count > 0)
                    Emit(child.Children, prefix + (isLast ? "    " : "│   "));
            }
        }

        Emit(root.Children, "    ");
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    private static string PadRight(string text, int width)
    {
        var clipped = TerminalText.Clip(text, width);
        return clipped + new string(' ', Math.Max(0, width - TerminalText.Width(clipped)));
    }
}
