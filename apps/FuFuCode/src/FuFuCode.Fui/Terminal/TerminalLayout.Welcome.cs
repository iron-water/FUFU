using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    private static IReadOnlyList<ScreenRow> WelcomeRows(TuiView view, int columns, int rows,
        out int hintRowIndex, out MouseZone[]? hintZones)
    {
        hintRowIndex = -1;
        hintZones = null;
        if (rows <= 0 || columns <= 0) return [];
        var content = columns >= 54
            ? new[]
            {
                "███████╗██╗   ██╗██╗",
                "██╔════╝██║   ██║██║",
                "█████╗  ██║   ██║██║",
                "██╔══╝  ██║   ██║██║",
                "██║     ╚██████╔╝██║",
                "╚═╝      ╚═════╝ ╚═╝"
            }
            : new[] { "FUI" };
        var commandKey = TerminalText.SingleLine(view.CommandKey);
        var hints = columns >= 44
            ? $"/ 命令   @ 文件   {commandKey} 面板   F1 帮助"
            : columns >= 20 ? $"{commandKey} · @ · F1" : "";
        var result = new List<ScreenRow>(content.Length + 4);
        var top = Math.Max(0, (rows - content.Length - (hints.Length == 0 ? 2 : 3)) / 2);
        for (var i = 0; i < top; i++) result.Add(new(""));
        for (var i = 0; i < content.Length; i++)
            result.Add(CenteredGradient(content[i], columns, i));
        result.Add(Centered("FUMO", columns, Ink.Assistant));
        result.Add(new(""));
        if (hints.Length != 0)
        {
            var centeredHint = Centered(hints, columns, Ink.Quiet);
            hintRowIndex = result.Count;
            result.Add(centeredHint);
            var z = new List<MouseZone>(4);
            void AddToken(string label, string action)
            {
                var (s, e) = TextRange(centeredHint.Text, label);
                if (s >= 0 && e > s) z.Add(new(s, e, action));
            }
            if (columns >= 44)
            {
                AddToken("/ 命令", "commands");
                AddToken("@ 文件", "attach");
                AddToken($"{commandKey} 面板", "commands");
                AddToken("F1 帮助", "help");
            }
            else
            {
                AddToken(commandKey, "commands");
                AddToken("@", "attach");
                AddToken("F1", "help");
            }
            if (z.Count > 0) hintZones = z.ToArray();
        }
        return result.Take(rows).ToArray();
    }

    private static ScreenRow Centered(string text, int columns, Ink ink)
    {
        text = TerminalText.Clip(TerminalText.SingleLine(text), columns);
        var left = Math.Max(0, (columns - TerminalText.Width(text)) / 2);
        return new(new string(' ', left) + text, ink);
    }

    private static ScreenRow CenteredGradient(string text, int columns, int phase)
    {
        text = TerminalText.Clip(TerminalText.SingleLine(text), columns);
        var left = Math.Max(0, (columns - TerminalText.Width(text)) / 2);
        var spans = new List<StyledSpan>();
        if (left != 0) spans.Add(new(new string(' ', left), Ink.Quiet));
        Ink[] palette = [Ink.Header, Ink.User, Ink.Heading, Ink.Tool, Ink.Link, Ink.Assistant];
        for (var i = 0; i < text.Length; i++)
        {
            var ink = text[i] == ' ' ? Ink.Quiet : palette[(i / 3 + phase) % palette.Length];
            if (spans.Count != 0 && spans[^1].Ink == ink)
                spans[^1] = spans[^1] with { Text = spans[^1].Text + text[i] };
            else spans.Add(new(text[i].ToString(), ink));
        }
        return new(string.Concat(spans.Select(span => span.Text)), Ink.Header, Spans: StyledSpanList.From(spans));
    }
}
