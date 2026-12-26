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
    var image = DiagramRenderer.TryRender(language, source, true, out error, 320, 180)
        ?? throw new InvalidOperationException($"{language} {error}");
    Require(error.Length == 0 && image.Width <= 320 && image.Height <= 180, $"{language} pixel limits");
    Require(image.Rgba.Length == image.Width * image.Height * 4, $"{language} RGBA stride");
    var png = image.TryEncodePng(out error);
    Require(CheckPng(png, error) == (image.Width, image.Height), $"{language} PNG dimensions");
}

Require(UnicodeMath.Format(@"\alpha^2 + \beta") == "α² + β", "Unicode math");
Require(LatexPreprocessor.ExpandChemistry(@"\ce{H2SO4}").Contains(@"\mathrm{SO}_{4}", StringComparison.Ordinal), "Chemistry");
var math = FormulaRenderer.TryRenderMath(@"\boxed{\frac{a}{b}}", true, out error)
    ?? throw new InvalidOperationException(error);
CheckPng(math.TryEncodePng(out error), error);
Require(FormulaRenderer.TryRenderMath(new string('{', 65) + "x", true, out error) is null && error.Length > 0,
    "Formula depth limit lost");
CheckPng(TikzRenderer.TryRenderPng(@"\draw[->, thick, blue] (0,0) -- (3,2) node[above] {$x^2$};", true, out error), error);
Require(TikzRenderer.TryRenderPng("", true, out error) is null && error.Length > 0, "Empty TikZ accepted");
var bounds = new FormulaOptions(MaxWidthPx: 80, MaxHeightPx: 48);
var small = TikzRenderer.TryRender(@"\draw (0,0) rectangle (40,20);", out error, bounds);
Require(small is { Width: <= 80, Height: <= 48 }, "TikZ pixel limits");
Require(!typeof(DiagramRenderer).Assembly.GetReferencedAssemblies().Any(a =>
    a.Name == "fui" || a.Name?.StartsWith("FuFuCode.", StringComparison.Ordinal) == true), "Unexpected host dependency");
Console.WriteLine("Rendering tests passed");
