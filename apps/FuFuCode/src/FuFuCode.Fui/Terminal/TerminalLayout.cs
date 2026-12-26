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
    private readonly List<MessageBlock> _blocks = [];
    private readonly List<int> _timelineUserIndices = [];
    private readonly List<bool> _assistantRails = [];
    private readonly List<int> _toolRunScratch = [];
    private readonly List<ScreenRow> _blockScratchRows = [];
    private readonly MarkdownLines _composerPreviewMarkdown = new();
    internal int? HotBlockCountOverrideForTesting { get; set; }

    internal (int TotalBlocks, int BlocksWithMarkdown, int BlocksWithRich, int BlocksWithPieces, int ScratchCapacity)
        CacheStatsForTesting()
    {
        var withMd = 0;
        var withRich = 0;
        var withPieces = 0;
        foreach (var block in _blocks)
        {
            if (block.HasMarkdownCache) withMd++;
            if (block.HasRichCache) withRich++;
            if (block.HasPiecesCache) withPieces++;
        }
        return (_blocks.Count, withMd, withRich, withPieces, _blockScratchRows.Capacity);
    }
    private int _columns;
    private ImageCells? _cell;
    private bool _cards;
    private string? _project;
    private string[]? _additionalRoots;
    private MarkdownRenderOptions _markdownOptions = MarkdownRenderOptions.Default;
    private FormulaRenderOptions _mathOptions = FormulaRenderOptions.Default;
    private int _total, _bodyRows, _transcriptTopRow, _viewportFirst;
    private const long MaxCardThumbCacheBytes = 4L * 1024 * 1024;
    private sealed record CardThumbCacheEntry(string Key, string Row0, string Row1, long EstimatedBytes);
    private readonly Dictionary<string, LinkedListNode<CardThumbCacheEntry>> _cardThumbCache = new(StringComparer.Ordinal);
    private readonly LinkedList<CardThumbCacheEntry> _cardThumbLru = new();
    private long _cardThumbCacheBytes;
}
