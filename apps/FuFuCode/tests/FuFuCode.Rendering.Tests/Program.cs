using FuFuCode.Rendering;
using SkiaSharp;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static (int Width, int Height) CheckPng(byte[]? png, string error)
{
    if (png is null) throw new InvalidOperationException(error);
    Require(error.Length == 0, error);
    Require(png.AsSpan().StartsWith((ReadOnlySpan<byte>)[137, 80, 78, 71, 13, 10, 26, 10]), "Missing PNG signature");
    using var decoded = SKBitmap.Decode(png) ?? throw new InvalidOperationException("Invalid PNG");
    Require(decoded.Width > 0 && decoded.Height > 0, "Empty PNG");
    var first = decoded.GetPixel(0, 0);
    Require(decoded.Pixels.Any(pixel => pixel != first), "Blank PNG");
    return (decoded.Width, decoded.Height);
}

const string dot = """
    digraph G {
      rankdir=LR;
      subgraph cluster_main { label="流程"; a [label="开始", shape=box]; a -> b; }
      b -> c [label="通过"];
      c -> b [style=dashed];
    }
    """;

var cases = new (string Id, string Tag, Action Run)[]
{
    ("dot", "fast", () =>
    {
        var dark = DotDiagram.TryRenderPng(dot, true, out var error);
        var dimensions = CheckPng(dark, error);
        var light = DiagramRenderer.TryRenderPng(" GraphViz ", dot, false, out error);
        Require(CheckPng(light, error) == dimensions, "Changing the palette changed the layout");
        Require(!dark.AsSpan().SequenceEqual(light), "Dark and light palettes produced the same PNG");
        Require(DotDiagram.TryRenderPng("", true, out error) is null && error.Length > 0, "Empty DOT accepted");
        Require(DotDiagram.TryRenderPng(new string('{', 65) + "a" + new string('}', 65), true, out error) is null && error.Length > 0,
            "DOT nesting limit lost");
        Require(DotDiagram.TryRenderPng(new string('x', 24577), true, out error) is null && error.Length > 0, "Input limit lost");
        Require(DiagramRenderer.TryRenderPng("unknown", dot, true, out error) is null && error.Length > 0, "Unknown language accepted");
        Require(DiagramRenderer.TryRender("dot", dot, true, out error, 8, 10) is null && error.Length > 0, "Invalid bounds accepted");
    }),
    ("diagrams", "fast", () =>
    {
        (string Language, string Source)[] diagrams =
        [
            ("dot", dot),
            ("markmap", "# Root\n## Left\n## Right"),
            ("chart", "[[0, 1], [1, 4], [2, 9]]"),
            ("wave", """{"signal":[{"name":"clk","wave":"p..."},{"name":"data","wave":"0.1."}]}"""),
            ("network", "A -> B\nB -> C"),
            ("decision-tree", "? Ready?\n  [yes] -> (Done)\n  [no] -> [Retry]"),
            ("venn", "A: C# = 18\nB: Rust = 12\nA&B: 5"),
            ("upset-plot", "sets: UI=45, API=38, DB=29\nUI & API: 14\nUI & DB: 9")
        ];
        foreach (var (language, source) in diagrams)
        {
            var image = DiagramRenderer.TryRender(language, source, true, out var error, 320, 180)
                ?? throw new InvalidOperationException($"{language} {error}");
            Require(error.Length == 0 && image.Width <= 320 && image.Height <= 180, $"{language} pixel limits");
            Require(image.Rgba.Length == image.Width * image.Height * 4, $"{language} RGBA stride");
            var png = image.TryEncodePng(out error);
            Require(CheckPng(png, error) == (image.Width, image.Height), $"{language} PNG dimensions");
        }
    }),
    ("formula-tikz", "fast", () =>
    {
        Require(UnicodeMath.Format(@"\alpha^2 + \beta") == "α² + β", "Unicode math");
        Require(LatexPreprocessor.ExpandChemistry(@"\ce{H2SO4}").Contains(@"\mathrm{SO}_{4}", StringComparison.Ordinal), "Chemistry");
        var math = FormulaRenderer.TryRenderMath(@"\boxed{\frac{a}{b}}", true, out var error)
            ?? throw new InvalidOperationException(error);
        CheckPng(math.TryEncodePng(out error), error);
        Require(FormulaRenderer.TryRenderMath(new string('{', 65) + "x", true, out error) is null && error.Length > 0,
            "Formula depth limit lost");
        CheckPng(TikzRenderer.TryRenderPng(@"\draw[->, thick, blue] (0,0) -- (3,2) node[above] {$x^2$};", true, out error), error);
        Require(TikzRenderer.TryRenderPng("", true, out error) is null && error.Length > 0, "Empty TikZ accepted");
        var bounds = new FormulaOptions(MaxWidthPx: 80, MaxHeightPx: 48);
        var small = TikzRenderer.TryRender(@"\draw (0,0) rectangle (40,20);", out error, bounds);
        Require(small is { Width: <= 80, Height: <= 48 }, "TikZ pixel limits");
    }),
    ("boundary", "fast", () =>
    {
        Require(!typeof(DiagramRenderer).Assembly.GetReferencedAssemblies().Any(a =>
            a.Name == "fui" || a.Name?.StartsWith("FuFuCode.", StringComparison.Ordinal) == true), "Unexpected host dependency");
    })
};

var caseFilters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var tagFilters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var listOnly = false;

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg is "--list" or "-l") { listOnly = true; continue; }
    if (arg is "--all") { continue; }
    if (arg is "--parallel" && i + 1 < args.Length) { i++; continue; }
    if (arg.StartsWith("--parallel=", StringComparison.OrdinalIgnoreCase)) { continue; }
    if (arg is "--case" && i + 1 < args.Length)
    {
        foreach (var token in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            caseFilters.Add(token);
        continue;
    }
    if (arg.StartsWith("--case=", StringComparison.OrdinalIgnoreCase))
    {
        foreach (var token in arg[7..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            caseFilters.Add(token);
        continue;
    }
    if (arg is "--tag" && i + 1 < args.Length)
    {
        foreach (var token in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            tagFilters.Add(token);
        continue;
    }
    if (arg.StartsWith("--tag=", StringComparison.OrdinalIgnoreCase))
    {
        foreach (var token in arg[6..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            tagFilters.Add(token);
        continue;
    }
    Console.Error.WriteLine($"Unknown argument: {arg}");
    return 2;
}

if (listOnly)
{
    foreach (var c in cases)
        Console.WriteLine($"{c.Id}\t{c.Tag}\tparallel");
    return 0;
}

var unknownCases = caseFilters.Where(f => !cases.Any(c => string.Equals(c.Id, f, StringComparison.OrdinalIgnoreCase))).ToArray();
if (unknownCases.Length > 0)
{
    Console.Error.WriteLine($"Unknown --case id(s): {string.Join(", ", unknownCases)}");
    return 2;
}

var selected = cases.Where(c =>
    (caseFilters.Count == 0 || caseFilters.Contains(c.Id)) &&
    (tagFilters.Count == 0 || tagFilters.Contains(c.Tag))).ToArray();
if (selected.Length == 0)
{
    Console.Error.WriteLine("No rendering test cases matched filters.");
    return 2;
}

foreach (var c in selected)
{
    c.Run();
    Console.WriteLine($"PASS {c.Id}");
}
Console.WriteLine($"Rendering tests passed ({selected.Length}/{cases.Length})");
return 0;
