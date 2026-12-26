using System.Text;
using static FuFuCode.Rendering.UnicodeMath;

namespace FuFuCode.Fui;

internal static class UnicodeMath
{
    internal static string Format(string latex, bool isDark = true) => Rendering.UnicodeMath.Format(latex, isDark);
    internal static string FormatTypstFallback(string typstMath) => Rendering.UnicodeMath.FormatTypstFallback(typstMath);
    internal static bool CanRenderCrispInline(string latex) => Rendering.UnicodeMath.CanRenderCrispInline(latex);

    // Format LaTeX math into FUI StyledSpans (for RichRows/StyledText.Wrap without raw ANSI bytes).
    internal static List<StyledSpan> FormatSpans(string latex, Ink defaultInk = Ink.Plain, bool isDark = true)
    {
        var runs = FormatRuns(latex, isDark);
        if (runs.Count == 0) return [];
        var spans = new List<StyledSpan>(runs.Count);
        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            var ink = defaultInk;
            if (run.Bold && run.Italic) ink = Ink.MarkdownStrongEmphasis;
            else if (run.Bold) ink = Ink.MarkdownStrong;
            else if (run.Italic) ink = Ink.MarkdownEmphasis;
            else if (run.ForegroundRgb is { } rgb) ink = MapRgbToInk(rgb, defaultInk);
            if (spans.Count > 0 && spans[^1].Ink == ink && spans[^1].FgRgb == run.ForegroundRgb && spans[^1].BgRgb == run.BackgroundRgb)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + run.Text };
            else
                spans.Add(new StyledSpan(run.Text, ink, FgRgb: run.ForegroundRgb, BgRgb: run.BackgroundRgb));
        }
        return spans;
    }

    // Format LaTeX math as a TrueColor 24-bit SGR ANSI string (preserving \color, \textcolor, \colorbox, \textbf, \textit).
    internal static string FormatAnsi(string latex, bool isDark = true)
    {
        var runs = FormatRuns(latex, isDark);
        if (runs.Count == 0) return "";
        var sb = new StringBuilder(latex.Length + 32);
        int? curFg = null, curBg = null;
        bool curBold = false, curItalic = false;

        foreach (var run in runs)
        {
            if (run.Text.Length == 0) continue;
            if (curBold != run.Bold) { sb.Append(run.Bold ? "\x1b[1m" : "\x1b[22m"); curBold = run.Bold; }
            if (curItalic != run.Italic) { sb.Append(run.Italic ? "\x1b[3m" : "\x1b[23m"); curItalic = run.Italic; }
            if (curFg != run.ForegroundRgb)
            {
                if (run.ForegroundRgb is { } fg)
                    sb.Append("\x1b[38;2;").Append((fg >> 16) & 255).Append(';').Append((fg >> 8) & 255).Append(';').Append(fg & 255).Append('m');
                else
                    sb.Append("\x1b[39m");
                curFg = run.ForegroundRgb;
            }
            if (curBg != run.BackgroundRgb)
            {
                if (run.BackgroundRgb is { } bg)
                    sb.Append("\x1b[48;2;").Append((bg >> 16) & 255).Append(';').Append((bg >> 8) & 255).Append(';').Append(bg & 255).Append('m');
                else
                    sb.Append("\x1b[49m");
                curBg = run.BackgroundRgb;
            }
            sb.Append(run.Text);
        }
        if (curBold) sb.Append("\x1b[22m");
        if (curItalic) sb.Append("\x1b[23m");
        if (curFg is not null) sb.Append("\x1b[39m");
        if (curBg is not null) sb.Append("\x1b[49m");
        return sb.ToString();
    }

    private static Ink MapRgbToInk(int rgb, Ink fallback)
    {
        var r = (rgb >> 16) & 255;
        var g = (rgb >> 8) & 255;
        var b = rgb & 255;
        if (r > 180 && r > g + 45 && r > b + 45) return Ink.Error;
        if (g > 160 && g > r + 35) return Ink.ToolSuccess;
        if (b > 170 && b > r + 35) return Ink.Link;
        if (r > 180 && g > 130 && b < 120) return Ink.SyntaxNumber;
        if (r > 140 && b > 140 && r > g + 20) return Ink.SyntaxKeyword;
        return fallback;
    }
}
