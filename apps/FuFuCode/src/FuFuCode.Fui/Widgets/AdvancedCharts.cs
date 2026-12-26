using static FuFuCode.Rendering.AdvancedCharts;

namespace FuFuCode.Fui;

internal static class AdvancedCharts
{
    internal static bool TryRenderRelationText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseRelation(source, out var graph, out error) || graph is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(graph.Title)) rows.Add("  ◆ " + graph.Title);
        var byId = graph.Nodes.ToDictionary(n => n.Id, n => n.Label, StringComparer.Ordinal);
        foreach (var e in graph.Edges)
        {
            var arrow = e.Bidirectional ? "◀──▶" : e.Directed ? "───▶" : "────";
            var lbl = string.IsNullOrWhiteSpace(e.Label) ? "" : $" [{e.Label}]";
            rows.Add($"  {byId.GetValueOrDefault(e.From, e.From)} {arrow} {byId.GetValueOrDefault(e.To, e.To)}{lbl}");
        }
        if (graph.Edges.Count == 0)
            foreach (var n in graph.Nodes) rows.Add("  ● " + n.Label);
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryRenderDecisionText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseDecision(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) rows.Add("  ◆ " + doc.Title);

        void Emit(DecisionNode node, string prefix, bool isRoot, bool isLast)
        {
            var shape = node.Kind switch
            {
                DecisionKind.Decision => "◇ " + node.Label,
                DecisionKind.Outcome => "(" + node.Label + ")",
                _ => "[" + node.Label + "]"
            };
            var edge = string.IsNullOrWhiteSpace(node.EdgeLabel) ? "" : $"<{node.EdgeLabel}> ";
            rows.Add(isRoot
                ? TerminalText.Clip("  " + shape, width)
                : TerminalText.Clip(prefix + (isLast ? "└── " : "├── ") + edge + shape, width));
            var nextPrefix = isRoot ? "  " : prefix + (isLast ? "    " : "│   ");
            for (var i = 0; i < node.Children.Count; i++)
                Emit(node.Children[i], nextPrefix, false, i == node.Children.Count - 1);
        }

        Emit(doc.Root, "", true, true);
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryRenderVennText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseVenn(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) rows.Add("  ◆ " + doc.Title);
        foreach (var s in doc.Sets)
            rows.Add($"  ● {s.Label}{(s.TotalLabel is not null ? $" ({s.TotalLabel})" : "")}");
        foreach (var (key, val) in doc.Regions)
            rows.Add($"    {key.Replace("|", " ∩ ", StringComparison.Ordinal)}: {val}");
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }

    internal static bool TryRenderUpSetText(string source, int width, out string[] output, out string error)
    {
        output = [];
        error = "";
        if (width < 12) { error = "窗口宽度不足"; return false; }
        if (!TryParseUpSet(source, out var doc, out error) || doc is null) return false;

        var rows = new List<string>();
        if (!string.IsNullOrWhiteSpace(doc.Title)) rows.Add("  ◆ " + doc.Title);
        var maxSz = Math.Max(1e-9, doc.Intersections.Max(i => i.Size));
        foreach (var inter in doc.Intersections)
        {
            var names = string.Join(" ∩ ", inter.Members.OrderBy(i => i).Select(i => doc.Sets[i].Name));
            var barLen = Math.Max(1, (int)Math.Round(inter.Size / maxSz * 16));
            rows.Add($"  {names} │ {new string('█', barLen)} {inter.Size:0.##}");
        }
        output = rows.Select(r => TerminalText.Clip(r, width)).ToArray();
        return output.Length > 0;
    }
}
