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
    private sealed partial class MessageBlock
    {
        private readonly List<TerminalText.Slice> Pieces = [];
        private readonly List<ScreenRow> _rows = [];
        private RichRows? _rich;
        private MarkdownLines? _markdown;
        private TuiLine? _line;
        private bool _plain, _hidden, _collapsed, _detailed, _cards, _suppressed, _spaced, _live, _hasRemoteImage,
            _hasDiagram, _showRoleHeader = true, _showAssistantRail;
        private long _imageGeneration;
        private long _diagramGeneration = -1;
        private long _richModeVersion = -1;
        private int _spinnerFrame = -1;
        private int _toolHeadRowIndex = -1;
        private int _toolFooterRowIndex = -1;
        private int _toolInspectStart = -1;
        private int _toolInspectEnd = -1;
        private ToolGroupContext _toolGroup;
        private TuiLine[]? _cachedRunMembers;
        private string? _cachedRunSummary;
        private bool _cachedRunHasError;
        private bool _cachedRunHasRunning;
        private int _cachedRunVerbWidth;
        private int _cachedRunAlertWidth;
        private int _cachedRunMetricWidth;
        private int _cachedRunDurationWidth;
        private TuiLine? _compactCardLine;
        private ToolCardView? _compactCard;
        private string _kind = "";
        private string? _projectRoot;
        private string[]? _additionalRoots;
        private Ink _roleInk;
        private int _columns;

        private static readonly (string Prefix, string CloseTag, string Icon, Ink AccentInk, string Category)[] AttachmentEnvelopes =
        [
            ("[项目文件：", "[文件结束]", "📄", Ink.ToolTitle, "文件"),
            ("[外部文件：", "[文件结束]", "📄", Ink.ToolTitle, "文件"),
            ("[文档附件：", "[文档结束]", "📑", Ink.ToolTitle, "文档"),
            ("[项目目录：", "[目录结束]", "📁", Ink.ToolTitle, "目录"),
            ("[外部目录：", "[目录结束]", "📁", Ink.ToolTitle, "目录"),
            ("[压缩包：", "[压缩包结束]", "📦", Ink.ToolTitle, "压缩包"),
            ("[二进制文件：", "[文件结束]", "⚙", Ink.ToolPath, "二进制")
        ];

        internal int RowCount => _hidden ? 0 : _rows.Count;
        internal int ContentRowOffset => _spaced ? 1 : 0;
        internal int ToolFooterRowIndex => _toolFooterRowIndex;
        internal int ToolInspectStart => _toolInspectStart;
        internal int ToolInspectEnd => _toolInspectEnd;
        internal string Kind => _kind;
        internal string SourceText => _line?.Text ?? "";
        internal bool HasImages => _line?.Images is { Count: > 0 };
        internal bool HasMarkdownCache => _markdown is not null;
        internal bool HasRichCache => _rich is not null;
        internal bool HasPiecesCache => Pieces.Count > 0;
        internal int First;

        /// <summary>
        /// 释放热尾窗口之外已完成消息块的增量 Markdown/Rich/分词缓存；
        /// 渲染完成的 <see cref="_rows"/> 完整保留以保证回滚零卡顿，仅终端改宽或重排时按需重建。
        /// </summary>
        internal void TrimColdCaches()
        {
            if (_live) return;
            if (_rich is { HasLoadingImage: true }) return;
            _markdown = null;
            _rich = null;
            _compactCard = null;
            _compactCardLine = null;
            if (Pieces.Count > 0)
            {
                Pieces.Clear();
                if (Pieces.Capacity > 16) Pieces.TrimExcess();
                _plain = false;
            }
        }

        internal ToolCardView GetOrProjectCompactCard(TuiLine line)
        {
            if (_compactCard is not null && ReferenceEquals(_compactCardLine, line))
                return _compactCard;
            var card = line.Tool is { } snapshot
                ? ToolCallProjection.Project(snapshot, includeSections: false)
                : ToolCallProjection.ProjectLegacy(line.Text, includeSections: false);
            _compactCardLine = line;
            _compactCard = card;
            return card;
        }

        internal string GetOrComputeToolRunSummary(IReadOnlyList<TuiLine> lines, List<int> indices,
            List<MessageBlock> blocks,
            out bool hasError, out bool hasRunning, out int verbWidth,
            out int alertWidth, out int metricWidth, out int durationWidth)
        {
            if (_cachedRunMembers is { } members && _cachedRunSummary is not null && members.Length == indices.Count)
            {
                var match = true;
                for (var k = 0; k < members.Length; k++)
                {
                    if (!ReferenceEquals(members[k], lines[indices[k]]))
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                {
                    hasError = _cachedRunHasError;
                    hasRunning = _cachedRunHasRunning;
                    verbWidth = _cachedRunVerbWidth;
                    alertWidth = _cachedRunAlertWidth;
                    metricWidth = _cachedRunMetricWidth;
                    durationWidth = _cachedRunDurationWidth;
                    return _cachedRunSummary;
                }
            }

            var snapshot = _cachedRunMembers?.Length == indices.Count
                ? _cachedRunMembers
                : new TuiLine[indices.Count];
            var summary = SummarizeToolRun(lines, indices, out hasError, out hasRunning, out verbWidth, snapshot);
            alertWidth = 0;
            metricWidth = 0;
            durationWidth = 0;
            for (var k = 0; k < indices.Count; k++)
            {
                var idx = indices[k];
                var card = blocks[idx].GetOrProjectCompactCard(lines[idx]);
                var cols = SplitCompactRightColumns(card.Stats);
                if (cols.AlertWidth > alertWidth)
                    alertWidth = Math.Min(ToolRunMaxAlignedAlertWidth, cols.AlertWidth);
                if (cols.MetricWidth > metricWidth)
                    metricWidth = Math.Min(ToolRunMaxAlignedMetricWidth, cols.MetricWidth);
                if (cols.DurationWidth > 0)
                    durationWidth = Math.Max(durationWidth, Math.Max(ToolRunMinDurationWidth, cols.DurationWidth));
            }
            _cachedRunMembers = snapshot;
            _cachedRunSummary = summary;
            _cachedRunHasError = hasError;
            _cachedRunHasRunning = hasRunning;
            _cachedRunVerbWidth = verbWidth;
            _cachedRunAlertWidth = alertWidth;
            _cachedRunMetricWidth = metricWidth;
            _cachedRunDurationWidth = durationWidth;
            return summary;
        }

        internal void ClearToolRunSummaryCache()
        {
            _cachedRunMembers = null;
            _cachedRunSummary = null;
            _cachedRunHasError = false;
            _cachedRunHasRunning = false;
            _cachedRunVerbWidth = 0;
            _cachedRunAlertWidth = 0;
            _cachedRunMetricWidth = 0;
            _cachedRunDurationWidth = 0;
        }

        internal ScreenRow Visible(int index, int columns) => columns == 0 ? new("") : _rows[index];

        internal void Update(TuiLine line, int columns, bool expandTools, bool detailedTools, bool showThinking, bool cards, bool suppressed,
            bool spaced, bool live, ImageCells? cell, Func<string, ResolvedImage?>? resolveImage, long imageGeneration = 0,
            ToolGroupContext toolGroup = default, bool showRoleHeader = true,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null,
            bool showAssistantRail = false, List<ScreenRow>? scratchRows = null, IReadOnlyList<string>? additionalRoots = null,
            int currentSpinnerFrame = -1, IReadOnlySet<string>? richTextModeKeys = null, long richModeVersion = 0)
        {
            scratchRows ??= [];
            var hidden = suppressed || line.Kind == "thinking" && !showThinking;
            var collapsed = line.Kind == "tool" && !expandTools;
            var detailed = line.Kind == "tool" && detailedTools;
            var toolRunning = line.Kind == "tool" && line.Tool?.Status == ToolCallStatus.Running;
            var spinnerFrame = toolRunning
                ? (currentSpinnerFrame >= 0 ? (currentSpinnerFrame & 7) : (int)(Environment.TickCount64 / 80 % 8))
                : -1;
            var diagramGen = FuiDiagramHost.Default.Generation;
            var sameLine = _line is not null &&
                (ReferenceEquals(line, _line) ||
                 (_line.Kind == line.Kind && ReferenceEquals(_line.Text, line.Text) &&
                  ReferenceEquals(_line.Tool, line.Tool) && ReferenceEquals(_line.Images, line.Images)));
            if (sameLine &&
                !(_hasRemoteImage && _imageGeneration != imageGeneration) &&
                !(_hasDiagram && _diagramGeneration != diagramGen) &&
                _richModeVersion == richModeVersion &&
                _spinnerFrame == spinnerFrame &&
                _toolGroup == toolGroup &&
                _showRoleHeader == showRoleHeader &&
                _showAssistantRail == showAssistantRail &&
                _cards == cards && _hidden == hidden && _collapsed == collapsed && _detailed == detailed &&
                _suppressed == suppressed && _spaced == spaced && _live == live &&
                string.Equals(_projectRoot, projectRoot, StringComparison.Ordinal) &&
                MarkdownLines.SameRoots(_additionalRoots, additionalRoots))
                return;

            if (!sameLine)
            {
                _hasRemoteImage = MarkdownImages.MayContainImage(line.Text) &&
                    (line.Text.Contains("http://", StringComparison.OrdinalIgnoreCase) ||
                     line.Text.Contains("https://", StringComparison.OrdinalIgnoreCase));
                _hasDiagram = RichRows.MayContainMermaid(line.Text) || RichRows.MayContainDiagramFile(line.Text) ||
                    (line.Tool?.Output is { Length: > 0 } toolOut &&
                     (RichRows.MayContainMermaid(toolOut) || RichRows.MayContainDiagramFile(toolOut)));
            }

            var old = _line;
            _line = line;
            _projectRoot = projectRoot;
            _additionalRoots = MarkdownLines.CopyRoots(additionalRoots);
            _cards = cards;
            _suppressed = suppressed;
            _spaced = spaced;
            _live = live;
            _showRoleHeader = showRoleHeader;
            _showAssistantRail = showAssistantRail;
            _columns = columns;
            _imageGeneration = imageGeneration;
            _diagramGeneration = diagramGen;
            _richModeVersion = richModeVersion;
            _spinnerFrame = spinnerFrame;
            _toolGroup = toolGroup;
            if (_hidden != hidden || _collapsed != collapsed || _detailed != detailed) _plain = false;
            (_hidden, _collapsed, _detailed) = (hidden, collapsed, detailed);
            _rows.Clear();
            _toolHeadRowIndex = -1;
            _toolFooterRowIndex = -1;
            _toolInspectStart = -1;
            _toolInspectEnd = -1;
            _kind = line.Kind;
            _roleInk = RoleInk(_kind);
            if (hidden)
            {
                Pieces.Clear();
                _markdown = null;
                _rich = null;
                _plain = false;
                return;
            }
            if (_spaced) _rows.Add(new(""));
            if (_kind == "tool")
            {
                Pieces.Clear();
                BuildTool(line, columns, collapsed, detailed, cell, resolveImage, toolGroup, markdownOptions, mathOptions, projectRoot, spinnerFrame);
                return;
            }

            var card = cards && _kind == "error";
            var band = cards && _kind is "user" or "assistant";
            var rail = cards && _kind == "thinking";
            var hasBandRail = band && (_kind == "user" || _showAssistantRail);
            // Reserve the rightmost column for the transcript overlay scrollbar whenever it can appear (columns >= 24).
            var safeCols = columns >= 24 ? columns - 1 : columns;
            var compactLabel = CompactLabel(_kind);
            var showCompactLabel = !card && !rail && TerminalText.Width(compactLabel) + 2 <= safeCols;
            var contentWidth = card ? Math.Max(1, safeCols - 4) :
                hasBandRail ? Math.Max(1, safeCols - 2) :
                band ? Math.Max(1, safeCols) :
                rail ? Math.Max(1, safeCols - 2) : Math.Max(1, safeCols - (showCompactLabel ? TerminalText.Width(compactLabel) : 0));

            if (_kind == "assistant" &&
                (RichRows.MayContainMath(line.Text) ||
                 RichRows.MayContainMermaid(line.Text) ||
                 MarkdownImages.MayContainImage(line.Text) ||
                 RichRows.MayContainDiagramFile(line.Text) ||
                 RichRows.MayContainWideTable(line.Text) ||
                 RichRows.MayContainInspectableCodeFence(line.Text, contentWidth) ||
                 line.Images is { Count: > 0 } ||
                 MarkdownImages.MayContainDataUri(line.Text)))
            {
                Pieces.Clear();
                _markdown = null;
                _rich ??= new();
                _rich.Project(line.Text, contentWidth, cell, allowMarkdown: true, allowMath: true, resolveImage, line.Images,
                    Ink.Assistant, markdownOptions, mathOptions, projectRoot, additionalRoots: _additionalRoots,
                    richTextModeKeys: richTextModeKeys, richModeVersion: richModeVersion);
                _plain = false;
                AddRows(_rich.Rows, card, band, rail, showCompactLabel, compactLabel);
                return;
            }

            if (_kind == "assistant")
            {
                Pieces.Clear();
                _rich = null;
                _markdown ??= new();
                _markdown.Project(line.Text, contentWidth, markdownOptions, projectRoot, _additionalRoots);
                _plain = false;
                scratchRows.Clear();
                if (scratchRows.Capacity < _markdown.Count) scratchRows.Capacity = _markdown.Count;
                for (var i = 0; i < _markdown.Count; i++)
                {
                    var item = _markdown[i];
                    scratchRows.Add(new(item.Text, item.Ink == Ink.Plain ? Ink.Assistant : item.Ink,
                        Spans: item.Spans));
                }
                AddRows(scratchRows, card, band, rail, showCompactLabel, compactLabel);
                scratchRows.Clear();
                return;
            }

            if (_kind == "user")
            {
                Pieces.Clear();
                var userSource = ExtractUserAttachments(line.Text, out var attachmentCards);
                if (attachmentCards.Count > 0 && IsRedundantAttachmentOnlyText(userSource, attachmentCards))
                    userSource = "";
                _plain = false;
                scratchRows.Clear();
                if (MarkdownImages.MayContainImage(userSource) || MarkdownImages.MayContainDataUri(userSource))
                {
                    _markdown = null;
                    _rich ??= new();
                    _rich.Project(userSource, contentWidth, cell, allowMarkdown: true, allowMath: false, resolveImage,
                        line.Images, _roleInk, markdownOptions, mathOptions, projectRoot, allowDiagrams: false, additionalRoots: _additionalRoots);
                    for (var i = 0; i < _rich.Rows.Count; i++)
                    {
                        var r = _rich.Rows[i];
                        var rowInk = r.Ink == Ink.Plain ? _roleInk : r.Ink;
                        var spans = RemapScreenRowSpansForUser(r, _roleInk);
                        scratchRows.Add(r with { Ink = rowInk, Spans = spans });
                    }
                    if (attachmentCards.Count > 0)
                        AppendUserAttachmentCards(scratchRows, attachmentCards, contentWidth, projectRoot, _additionalRoots);
                    AddRows(scratchRows, card, band, rail, showCompactLabel, compactLabel);
                    scratchRows.Clear();
                    return;
                }
                if (userSource.Length > 0 || (attachmentCards.Count == 0 && line.Images is not { Count: > 0 }))
                {
                    _markdown ??= new();
                    _markdown.Project(userSource, contentWidth, markdownOptions, projectRoot, _additionalRoots);
                    if (scratchRows.Capacity < _markdown.Count) scratchRows.Capacity = _markdown.Count;
                    for (var i = 0; i < _markdown.Count; i++)
                    {
                        var item = _markdown[i];
                        var rowInk = item.Ink == Ink.Plain ? _roleInk : item.Ink;
                        var spans = RemapMarkdownSpansForUser(item, _roleInk);
                        scratchRows.Add(new(item.Text, rowInk, Spans: spans));
                    }
                }
                else
                {
                    _markdown = null;
                }
                if (attachmentCards.Count > 0)
                    AppendUserAttachmentCards(scratchRows, attachmentCards, contentWidth, projectRoot, _additionalRoots);
                if (line.Images is { Count: > 0 })
                {
                    var monoNoGraphics = cell is null &&
                        string.Equals(mathOptions?.ColorMode, "mono", StringComparison.OrdinalIgnoreCase);
                    if (!monoNoGraphics)
                    {
                        _rich ??= new();
                        _rich.Project("", contentWidth, cell, allowMarkdown: false, allowMath: false,
                            resolveImage: null, line.Images, _roleInk, markdownOptions, mathOptions, projectRoot);
                        foreach (var imgRow in _rich.Rows)
                            scratchRows.Add(imgRow);
                    }
                    else if (!userSource.Contains("[图片 × ", StringComparison.Ordinal))
                    {
                        _rich = null;
                        foreach (var img in line.Images)
                            scratchRows.Add(new(TerminalText.Clip($"[图片：{img.Label}]", contentWidth), Ink.Quiet));
                    }
                    else
                    {
                        _rich = null;
                    }
                }
                else
                {
                    _rich = null;
                }
                AddRows(scratchRows, card, band, rail, showCompactLabel, compactLabel);
                scratchRows.Clear();
                return;
            }

            if (MarkdownImages.MayContainImage(line.Text) || RichRows.MayContainDiagramFile(line.Text) ||
                line.Images is { Count: > 0 } || MarkdownImages.MayContainDataUri(line.Text))
            {
                Pieces.Clear();
                _markdown = null;
                _rich ??= new();
                _rich.Project(line.Text, contentWidth, cell, allowMarkdown: false, allowMath: false, resolveImage, line.Images,
                    _roleInk, markdownOptions, mathOptions, projectRoot);
                _plain = false;
                AddRows(_rich.Rows, card, band, rail, showCompactLabel, compactLabel);
                return;
            }

            _rich = null;
            _markdown = null;
            if (_kind == "info" && TryBuildStructuredInfoRows(line.Text, safeCols, projectRoot))
                return;
            // A token may complete the previous grapheme. Reflow the final two rows, not the whole answer.
            // A control sequence split across chunks instead needs the full sanitizer state; never emit its suffix raw.
            if (_plain && old is not null && old.Kind == line.Kind && line.Text.StartsWith(old.Text, StringComparison.Ordinal))
            {
                var suffix = line.Text[old.Text.Length..];
                if (ReferenceEquals(TerminalText.Clean(suffix), suffix))
                {
                    var keep = Math.Max(0, Pieces.Count - 2);
                    var start = Pieces[keep].Start;
                    Pieces.RemoveRange(keep, Pieces.Count - keep);
                    TerminalText.Wrap(line.Text, contentWidth, start, Pieces);
                    AddPieces(scratchRows, card, band, rail, showCompactLabel, compactLabel);
                    return;
                }
            }
            var displaySource = _kind == "user" ? FormatUserTranscriptText(line.Text) : line.Text;
            var clean = TerminalText.Clean(displaySource);
            _plain = ReferenceEquals(clean, line.Text);
            Pieces.Clear();
            TerminalText.Wrap(clean, contentWidth, 0, Pieces);
            AddPieces(scratchRows, card, band, rail, showCompactLabel, compactLabel);
        }
    }
}
