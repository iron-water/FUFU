using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal enum Ink
{
    Plain, Header, User, Assistant, Tool, Quiet, Error, Status, Approval, Composer, PanelTitle, Selection,
    Heading, Code, CodeFence, Thinking, Info,
    SyntaxKeyword, SyntaxType, SyntaxString, SyntaxNumber, SyntaxComment, SyntaxFunction, SyntaxProperty,
    SyntaxOperator, DiffAdded, DiffRemoved, DiffMeta, Link, MarkdownStrong, MarkdownEmphasis, MarkdownStrike,
    QuoteBar, Quote, ToolSuccess, ToolRunning,
    ToolBorder, ToolTitle, ToolTarget, ToolPath, ToolWarn, ToolError,
    AnimDim, AnimLow, AnimMid, AnimBright, AnimPeak, AnimNoteLow, AnimNotePeak,
    MarkdownStrongEmphasis, MarkdownUnderline, MarkdownHighlight, MarkdownKbd, MarkdownScript, MarkdownAbbr,
    Heading1, Heading2, Heading3, Heading4, Heading5, Heading6,
    AlertNote, AlertTip, AlertImportant, AlertWarning, AlertCaution,
    CodeLineNumber, CodeHighlight, BorderActive, GroupHeader
}

internal readonly record struct TranscriptScrollAnchor(
    int BlockIndex,
    int RowOffsetInBlock,
    int ViewportRowOffset,
    int TranscriptTopRow = -1);

internal readonly record struct StyledSpan(
    string Text,
    Ink Ink = Ink.Plain,
    string? Link = null,
    int? FgRgb = null,
    int? BgRgb = null);
internal readonly record struct ImageStrip(int Column, string Sixel);
internal readonly record struct ScreenRow(string Text, Ink Ink = Ink.Plain, IReadOnlyList<ImageStrip>? Images = null,
    int ImageIndent = 0, StyledSpanList? Spans = null, FuiRichRowMeta? Rich = null);
internal sealed record PaneColumnsSnapshot(
    ScreenRow[]? LeftRows, int LeftWidth, bool LeftFocused, bool LeftDragging,
    ScreenRow[] ChatRows, int ChatOffsetX, int ChatWidth,
    ScreenRow[]? RightRows, int RightStartCol, int RightWidth, bool RightFocused, bool RightDragging);
internal sealed record TranscriptScrollbarSnapshot(
    int Column, int TopRow, int BottomRow, int ThumbStart, int ThumbEnd, bool Dragging);
internal sealed record TerminalFrame(int Width, ScreenRow[] Rows, int CursorRow, int CursorColumn, int ViewportRows, int MaxScroll,
    int PickerRows = 0, bool CanApprove = false, MouseRegions? Mouse = null, PaneColumnsSnapshot? Panes = null,
    TranscriptScrollbarSnapshot? Scrollbar = null, Func<int, string?>? ReadLogicalTranscriptRow = null);
