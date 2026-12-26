using Latex = FuFuCode.Rendering.LatexPreprocessor;

namespace FuFuCode.Fui;

internal static class LatexPreprocessor
{
    internal static string PreprocessMath(string latex, FormulaRenderOptions options) =>
        Latex.PreprocessMath(latex, options.IsDark, options.ColorMode);

    internal static int? ResolveColorRgb(string colorSpec, string? model = null, bool isDark = true, bool isBackground = false) =>
        Latex.ResolveColorRgb(colorSpec, model, isDark, isBackground);

    internal static bool NeedsCompositeRendering(string latex) => Latex.NeedsCompositeRendering(latex);
    internal static bool IsMixedLatexDocument(string source) => Latex.IsMixedLatexDocument(source);
    internal static string ExpandMacros(string src) => Latex.ExpandMacros(src);
    internal static string ExpandChemistry(string src) => Latex.ExpandChemistry(src);
    internal static float ExtractLeadingSizeScale(string latex, out string stripped) =>
        Latex.ExtractLeadingSizeScale(latex, out stripped);
}
