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
    private static ScreenRow ApprovalTopRow(string title, int columns)
    {
        if (columns <= 0) return new("", Ink.Approval);
        if (columns == 1) return new("╭", Ink.Approval);
        title = TerminalText.SingleLine(title);
        var spans = new List<StyledSpan>(4);
        var remaining = columns;
        void Push(string text, Ink ink, bool clip = false)
        {
            if (remaining <= 0 || text.Length == 0) return;
            var shown = clip ? TerminalText.Clip(text, remaining) : text;
            var w = TerminalText.Width(shown);
            if (w == 0 || w > remaining) return;
            spans.Add(new(shown, ink));
            remaining -= w;
        }
        Push("╭── ", Ink.ToolBorder);
        Push("! 需要许可", Ink.ToolWarn, clip: true);
        if (title.Length > 0 && remaining > 4)
        {
            Push(" · ", Ink.ToolBorder);
            Push(title, Ink.ToolTitle, clip: true);
        }
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.Approval, Spans: list);
    }

    private static ScreenRow ApprovalDividerRow(int columns)
    {
        if (columns <= 0) return new("", Ink.Approval);
        if (columns == 1) return new("╰", Ink.Approval);
        var text = TerminalText.Clip("╰──", columns);
        return new(text, Ink.Approval, Spans: StyledSpanList.From([new(text, Ink.ToolBorder)]));
    }

    private const string ApprovalOnceKey = "F2 仅本次允许";
    private const string ApprovalSessionKey = "F4 本会话允许在此启动命令";

    // Keys that must fit before an approval is armed. An outside command start directory can also be
    // granted for the rest of the session; that key follows F3 so a narrow bar clips it before reject.
    private static string ApprovalKeys(bool allowSession) =>
        allowSession ? $"! {ApprovalOnceKey} · F3 拒绝" : "! F2 允许 · F3 拒绝";

    private static ScreenRow ApprovalActionRow(bool canApprove, bool allowSession, int columns)
    {
        var text = !canApprove ? "! F3 拒绝 · 放大窗口查看请求"
            : allowSession ? $"{ApprovalKeys(true)} · {ApprovalSessionKey}" : ApprovalKeys(false);
        if (columns <= 0) return new("", Ink.Approval);
        if (columns < 8)
        {
            var clipped = TerminalText.Clip(text, columns);
            return new(clipped, Ink.Approval, Spans: StyledSpanList.From([new(clipped, Ink.ToolWarn)]));
        }

        var spans = new List<StyledSpan>(6);
        var remaining = columns;
        void Push(string part, Ink ink, bool clip = false)
        {
            if (remaining <= 0 || part.Length == 0) return;
            var shown = clip ? TerminalText.Clip(part, remaining) : part;
            var w = TerminalText.Width(shown);
            if (w == 0 || w > remaining) return;
            spans.Add(new(shown, ink));
            remaining -= w;
        }

        Push("╰── ", Ink.ToolBorder);
        if (!canApprove)
        {
            Push("! F3 拒绝", Ink.ToolWarn, clip: true);
            if (remaining >= 4)
            {
                Push(" · ", Ink.ToolBorder);
                Push("放大窗口查看请求", Ink.ToolPath, clip: true);
            }
        }
        else
        {
            Push("! " + (allowSession ? ApprovalOnceKey : "F2 允许"), Ink.ToolWarn, clip: true);
            if (remaining >= 6)
            {
                Push(" · ", Ink.ToolBorder);
                Push("F3 拒绝", Ink.ToolTarget, clip: true);
            }
            if (allowSession && remaining >= 6)
            {
                Push(" · ", Ink.ToolBorder);
                Push(ApprovalSessionKey, Ink.ToolPath, clip: true);
            }
        }

        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.Approval, Spans: list);
    }

    private static ScreenRow ApprovalContentRow(string text, int columns)
    {
        if (columns <= 0) return new("", Ink.Approval);
        var rail = columns >= 8 ? "│  " : "  ";
        var railW = TerminalText.Width(rail);
        var inner = Math.Max(1, columns - railW);
        var clean = TerminalText.Clean(text);
        var shown = TerminalText.Clip(clean, inner);
        if (columns < 8)
            return new(TerminalText.Clip(rail + shown, columns), Ink.Approval);

        var spans = new List<StyledSpan>(4) { new(rail, Ink.ToolBorder) };
        var sep = shown.IndexOfAny([':', '：']);
        if (sep > 0 && sep < 12 && sep + 1 < shown.Length)
        {
            var head = shown[..(sep + 1)];
            var tail = shown[(sep + 1)..];
            spans.Add(new(head, Ink.ToolPath));
            if (tail.Length > 0) spans.Add(new(tail, Ink.ToolTarget));
        }
        else if (shown.Length > 0)
        {
            spans.Add(new(shown, Ink.ToolTarget));
        }
        var list = StyledSpanList.From(spans);
        return new(TerminalText.Clip(list.Text, columns), Ink.Approval, Spans: list);
    }
}
