using global::Fumo;
using global::Fumo.Kernel;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Memory;
using Fumo.Coding;
using Fumo.Coding.Reading;
using Fumo.Shell;

namespace FuFuCode.Fumo.Tests;

internal static class AdaptiveMechanismsTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fumo-adaptive-" + Guid.NewGuid().ToString("N")));
        try
        {
            TestBfsDirectoryExtraction(checks, root.FullName);
            TestBudgetDrivenDocumentExtractors(checks);
            TestSessionImageStoreByteBudgetLru(checks, root.FullName);
            TestRunCommandCharBudgetWithoutLineWalls(checks);
            TestCompactionAdaptiveInstructionBudget(checks);
            TestMemoryNotebookAndMcpConcurrency(checks, root.FullName);
            TestGrepSpillAndEventSummaryMemoryBounds(checks, root.FullName);
            await TestCoordinatorAdaptiveBudgetAndImageSteerAsync(checks);
        }
        finally
        {
            try { root.Delete(true); } catch { }
        }
    }

    private static void TestBfsDirectoryExtraction(Checks checks, string root)
    {
        // 1. Narrow deep hierarchy (depth 8): BFS budget must expand beyond legacy MaxDirectoryDepth=4!
        var deepRoot = Directory.CreateDirectory(Path.Combine(root, "deep")).FullName;
        var cur = deepRoot;
        for (var d = 1; d <= 8; d++)
            cur = Directory.CreateDirectory(Path.Combine(cur, $"lvl{d}")).FullName;
        File.WriteAllText(Path.Combine(cur, "leaf-at-depth-8.cs"), "class Deep {}");

        var deepRes = DocumentExtractors.ExtractDirectory("deep", deepRoot, _ => true, CancellationToken.None);
        checks.Check(deepRes.Text.Contains("leaf-at-depth-8.cs", StringComparison.Ordinal) && !deepRes.IsTruncated,
            "ExtractDirectory BFS expands narrow deep trees beyond depth 4 without artificial depth cap");

        // 2. Massive flat sibling folder (500 files in assets/) must NOT starve sibling src/core/engine.cs!
        var wideRoot = Directory.CreateDirectory(Path.Combine(root, "wide")).FullName;
        var assetsDir = Directory.CreateDirectory(Path.Combine(wideRoot, "assets")).FullName;
        for (var i = 0; i < 500; i++)
            File.WriteAllText(Path.Combine(assetsDir, $"icon-{i:D4}.png"), "p");
        var coreDir = Directory.CreateDirectory(Path.Combine(wideRoot, "src", "core")).FullName;
        File.WriteAllText(Path.Combine(coreDir, "engine.cs"), "class Engine {}");

        var wideRes = DocumentExtractors.ExtractDirectory("wide", wideRoot, _ => true, CancellationToken.None);
        checks.Check(wideRes.Text.Contains("engine.cs", StringComparison.Ordinal),
            "ExtractDirectory fair BFS keeps sibling src/core/engine.cs visible despite 500-file assets/ folder");
        checks.Check(wideRes.Text.Contains("icon-0000.png", StringComparison.Ordinal) &&
                     wideRes.Text.Contains("icon-0499.png", StringComparison.Ordinal),
            "ExtractDirectory Pass-2 water-filling backfills deferred files when char budget has room");
    }

    private static void TestBudgetDrivenDocumentExtractors(Checks checks)
    {
        // 1. Large CSV (>64 KiB, 1500 rows) uses char budget (~56K) instead of stopping at 120 rows!
        var csvSb = new StringBuilder("id,name,val\n");
        for (var i = 1; i <= 1500; i++)
            csvSb.Append(i).Append(",item-").Append(i).Append(',').Append(new string('v', 40)).Append('\n');
        var csvBytes = Encoding.UTF8.GetBytes(csvSb.ToString());
        var csvRes = DocumentExtractors.ExtractFile("big.csv", csvBytes, csvBytes.Length);
        checks.Check(csvRes.Text.Contains("item-300", StringComparison.Ordinal) &&
                     csvRes.Text.Contains("item-1500", StringComparison.Ordinal),
            "ExtractFile CSV fills full char budget (>300 head rows + tail) instead of stopping at 120 rows");

        // 2. XLSX with 15 sheets & 120 rows: extracts >12 sheets AND supports sheet/row selection (?pages / :rows)
        var xlsxBytes = BuildSyntheticXlsx(sheetCount: 15, rowsPerSheet: 120);
        var xlsxAll = DocumentExtractors.ExtractFile("report.xlsx", xlsxBytes, xlsxBytes.Length);
        checks.Check(xlsxAll.Text.Contains("## Sheet: Sheet15", StringComparison.Ordinal),
            "ExtractFile XLSX extracts beyond legacy 12-sheet cap via water-filling");
        var xlsxSlice = DocumentExtractors.ExtractFile("report.xlsx", xlsxBytes, xlsxBytes.Length,
            lineSelector: ":105-115", pageSelector: "?pages=Sheet15");
        checks.Check(xlsxSlice.Text.Contains("## Sheet: Sheet15", StringComparison.Ordinal) &&
                     xlsxSlice.Text.Contains("S15R110", StringComparison.Ordinal) &&
                     !xlsxSlice.Text.Contains("## Sheet: Sheet1\n", StringComparison.Ordinal),
            "ExtractFile XLSX supports sheet (?pages=Sheet15) and row (:105-115) selection beyond row 80");

        // 3. ZIP with 300 entries lists beyond legacy 200-entry cap within char budget
        var zipBytes = BuildSyntheticZip(300);
        var zipRes = DocumentExtractors.ExtractFile("bundle.zip", zipBytes, zipBytes.Length);
        checks.Check(zipRes.Text.Contains("entry-299.txt", StringComparison.Ordinal) && !zipRes.IsTruncated,
            "ExtractFile ZIP lists all 300 entries within char budget without 200-entry wall");

        // 4. Jupyter Notebook cell with 3000-char stream output is NOT clipped at legacy 1500 chars
        var nbJson = "{\"cells\":[{\"cell_type\":\"code\",\"source\":[\"print('ok')\"],\"outputs\":[{\"output_type\":\"stream\",\"text\":[\"" +
                     new string('A', 2800) + "TAIL_MARKER\"]}]}]}";
        var nbBytes = Encoding.UTF8.GetBytes(nbJson);
        var nbRes = DocumentExtractors.ExtractFile("analysis.ipynb", nbBytes, nbBytes.Length);
        checks.Check(nbRes.Text.Contains("TAIL_MARKER", StringComparison.Ordinal) && !nbRes.IsTruncated,
            "ExtractFile IPYNB uses remaining char budget instead of clipping single cell at 1500 chars");

        // 5. PDF with 200 text streams reaches page 198 via ?pages=198-200 (not cut off at 160 streams!)
        var pdfBytes = BuildSyntheticMultiStreamPdf(200);
        var pdfRes = DocumentExtractors.ExtractFile("manual.pdf", pdfBytes, pdfBytes.Length, pageSelector: "?pages=198-200");
        checks.Check(pdfRes.Text.Contains("PDF_PAGE_198", StringComparison.Ordinal) &&
                     pdfRes.Text.Contains("PDF_PAGE_200", StringComparison.Ordinal),
            "ExtractFile PDF extracts beyond 160 streams so ?pages=198-200 works on long PDFs");
    }

    private static void TestSessionImageStoreByteBudgetLru(Checks checks, string root)
    {
        var sessionFile = Path.Combine(root, "lru-session.jsonl");
        var resetMethod = typeof(SessionImageStore).GetMethod("ResetCacheForTests", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cachedCountProp = typeof(SessionImageStore).GetProperty("CachedCount", BindingFlags.Static | BindingFlags.NonPublic)!;
        var isCachedMethod = typeof(SessionImageStore).GetMethod("IsCachedForTests", BindingFlags.Static | BindingFlags.NonPublic)!;
        var computeBudgetMethod = typeof(SessionImageStore).GetMethod("ComputeAdaptiveBudgetBytes",
            BindingFlags.Static | BindingFlags.NonPublic, [typeof(long), typeof(long), typeof(long)])!;
        try
        {
            // Budget holds ~10 images (~2000 bytes each base64 in UTF-16): resolving 12 images must evict ONLY the oldest LRU,
            // never wiping the entire cache on image #9!
            resetMethod.Invoke(null, [(long?)20_000L]);
            var paths = new List<string>();
            for (var i = 0; i < 12; i++)
            {
                var raw = new byte[700];
                raw[0] = (byte)(i + 1);
                var b64 = Convert.ToBase64String(raw);
                var saved = SessionImageStore.Save(sessionFile, b64, "image/png")!;
                paths.Add(saved);
                var resolved = SessionImageStore.Resolve(new PureImageAttachment("", "image/png", saved));
                checks.Equal(b64, resolved, $"SessionImageStore resolves image #{i}");
            }
            var cachedCount = (int)cachedCountProp.GetValue(null)!;
            var latestCached = (bool)isCachedMethod.Invoke(null, [paths[^1]])!;
            var secondLatestCached = (bool)isCachedMethod.Invoke(null, [paths[^2]])!;
            var oldestCached = (bool)isCachedMethod.Invoke(null, [paths[0]])!;
            checks.Check(cachedCount >= 8 && latestCached && secondLatestCached && !oldestCached,
                $"SessionImageStore evicts only oldest LRU entries instead of wiping all (cached={cachedCount})");

            // Adaptive budget scales with available RAM & memory pressure.
            const long giB = 1024L * 1024 * 1024;
            var lowPressure = (long)computeBudgetMethod.Invoke(null, [32 * giB, 8 * giB, 28 * giB])!;
            var highPressure = (long)computeBudgetMethod.Invoke(null, [32 * giB, 25 * giB, 28 * giB])!;
            checks.Check(lowPressure > highPressure && highPressure >= 8 * 1024 * 1024,
                $"SessionImageStore budget adapts to memory pressure (low={lowPressure}, high={highPressure})");
        }
        finally
        {
            resetMethod.Invoke(null, [(long?)null]);
        }
    }

    private static void TestRunCommandCharBudgetWithoutLineWalls(Checks checks)
    {
        var truncateOut = typeof(ProductionToolDispatcher).GetMethod("TruncateOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        var formatCaptured = typeof(ProductionToolDispatcher).GetMethod("FormatCapturedOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        var capturedType = typeof(ProductionToolDispatcher).GetNestedType("CapturedOutput", BindingFlags.NonPublic)!;

        // 3000 short lines (~60 KB total): previously capped at 40 head + 120 tail = 160 lines (~3 KB), wasting 92% of 40 KB budget!
        var lines = Enumerable.Range(1, 3000).Select(i => $"line-{i:D4}: ok").ToArray();
        var bigText = string.Join('\n', lines);
        var truncated = (string)truncateOut.Invoke(null, [bigText, 40 * 1024])!;
        checks.Check(truncated.Length > 35_000,
            $"TruncateOutput fills char budget (~40 KB) on short-line output instead of stopping at 160 lines (got {truncated.Length} chars)");
        checks.Check(truncated.Contains("line-0500: ok", StringComparison.Ordinal) &&
                     truncated.Contains("line-2500: ok", StringComparison.Ordinal),
            "TruncateOutput preserves hundreds of head and tail lines within char budget");

        // Same for FormatCapturedOutput when streaming buffer dropped the middle (provide >32 KB in both head and tail).
        var longLines = Enumerable.Range(1, 5000).Select(i => $"line-{i:D4}: ok").ToArray();
        var headPart = string.Join('\n', longLines.Take(2200)) + "\n";
        var tailPart = string.Join('\n', longLines.Skip(2800)) + "\n";
        var captured = Activator.CreateInstance(capturedType, headPart, tailPart, true, 200_000L)!;
        var formatted = (string)formatCaptured.Invoke(null, [captured, 40 * 1024])!;
        checks.Check(formatted.Length > 38_000 &&
                     formatted.Contains("line-0500: ok", StringComparison.Ordinal) &&
                     formatted.Contains("line-4500: ok", StringComparison.Ordinal),
            $"FormatCapturedOutput fills full 40 KB budget without 40/120 line walls (got {formatted.Length} chars)");
    }

    private static void TestCompactionAdaptiveInstructionBudget(Checks checks)
    {
        var computeBudget = typeof(PureCSharpAgentEngine).GetMethod("ComputeInstructionBudgetChars", BindingFlags.Static | BindingFlags.NonPublic)!;
        var applyBudget = typeof(PureCSharpAgentEngine).GetMethod("ApplyInstructionBudget", BindingFlags.Static | BindingFlags.NonPublic)!;

        var unknownBudget = (int)computeBudget.Invoke(null, [(long?)null])!;
        var budget200k = (int)computeBudget.Invoke(null, [(long?)200_000L])!;
        var budget1m = (int)computeBudget.Invoke(null, [(long?)1_000_000L])!;
        checks.Equal(8_000, unknownBudget, "ComputeInstructionBudgetChars uses 8000 baseline when window unknown");
        checks.Check(budget200k > 20_000 && budget1m == 64_000,
            $"ComputeInstructionBudgetChars scales proportionally with context window (200k={budget200k}, 1M={budget1m})");

        // With 200k budget (~24,500 chars), two 6,000-char user instructions are BOTH preserved verbatim!
        var candidates = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "FIRST-" + new string('1', 6_000)),
            new(PureAgentRole.User, "SECOND-" + new string('2', 6_000)),
        };
        var kept = (List<PureAgentMessage>)applyBudget.Invoke(null, [candidates, budget200k])!;
        checks.Equal(2, kept.Count, "ApplyInstructionBudget keeps both 6000-char instructions under 200k budget");
        checks.Check(!kept[0].Content.Contains("已截断") && !kept[1].Content.Contains("已截断"),
            "ApplyInstructionBudget preserves full text without premature 1500/3000 truncation on large context windows");
    }

    private static void TestMemoryNotebookAndMcpConcurrency(Checks checks, string root)
    {
        var dataRoot = Directory.CreateDirectory(Path.Combine(root, "mem-data")).FullName;
        var notebook = new MemoryNotebook(dataRoot);
        var longEntry = "PREFERENCE: " + new string('M', 900);
        var added = notebook.Add(longEntry);
        checks.Equal(longEntry, added.Text, "MemoryNotebook.Add accepts >500-char entry without arbitrary rejection");

        var section = notebook.BuildPromptSection(budgetChars: 400);
        checks.Check(section is not null && section.Contains("完整内容见上述文件", StringComparison.Ordinal),
            "MemoryNotebook.BuildPromptSection respects explicit budgetChars while pointing to full file");

        var concProp = typeof(McpGatewayDispatcher).GetProperty("DefaultConcurrency", BindingFlags.Static | BindingFlags.NonPublic)!;
        var conc = (int)concProp.GetValue(null)!;
        checks.Check(conc >= 4 && conc <= 16 && conc == Math.Clamp(Environment.ProcessorCount, 4, 16),
            $"McpGatewayDispatcher.DefaultConcurrency scales with CPU cores ({conc})");
    }

    private static async Task TestCoordinatorAdaptiveBudgetAndImageSteerAsync(Checks checks)
    {
        // 1. AdaptiveResourceProfile.ToolCardResultBudgetBytes scales by hardware tier and memory pressure.
        const long giB = 1024L * 1024 * 1024;
        var workstationLow = AdaptiveResourceProfile.ToolCardResultBudgetBytes(
            new AdaptiveResourceSnapshot(64 * giB, 10 * giB, 56 * giB, 16));
        var constrainedHigh = AdaptiveResourceProfile.ToolCardResultBudgetBytes(
            new AdaptiveResourceSnapshot(8 * giB, 7 * giB, 7 * giB, 4));
        checks.Check(workstationLow == 32 * 1024 * 1024 && constrainedHigh == 2 * 1024 * 1024,
            $"ToolCardResultBudgetBytes adapts across hardware & pressure (ws={workstationLow}, low={constrainedHigh})");

        // 2. NativeSessionCoordinator forwards images when SendPromptAsync(..., PromptDelivery.Steer, images) runs during an active turn!
        var turnStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<PureImageAttachment>? seenSteerImages = null;
        var step = 0;

        var model = new DelegateModelClient(async (req, ct) =>
        {
            var curStep = Interlocked.Increment(ref step);
            if (curStep == 1)
            {
                turnStarted.TrySetResult();
                await releaseFirstCall.Task.WaitAsync(ct);
                return new PureModelResponse("", [new PureToolCall("c1", "noop", "{}")]);
            }
            seenSteerImages = req.Messages
                .Where(m => m.Role == PureAgentRole.User && m.Images is { Count: > 0 })
                .SelectMany(m => m.Images!)
                .ToList();
            return new PureModelResponse("done", []);
        });
        var dispatcher = new DelegateToolDispatcher(call => Task.FromResult(new PureToolResult(call.Id, true, "ok")));
        var engine = new PureCSharpAgentEngine(dispatcher, model);
        await using var session = new NativeCSharpChatSession(engine, "steer-img-test", "test-model");
        await using var coordinator = new NativeSessionCoordinator(session);
        await coordinator.StartAsync();

        var firstTurn = coordinator.SendPromptAsync("start");
        await turnStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await coordinator.SendPromptAsync("look at this image", PromptDelivery.Steer,
            images: [new PiPromptImage("iVBORw0KGgo=", "image/png")]);
        releaseFirstCall.TrySetResult();
        await firstTurn.WaitAsync(TimeSpan.FromSeconds(5));

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (seenSteerImages is null && DateTime.UtcNow < deadline)
            await Task.Delay(15);

        checks.Check(seenSteerImages is { Count: 1 } &&
                     seenSteerImages[0].Base64Data == "iVBORw0KGgo=" &&
                     seenSteerImages[0].MimeType == "image/png",
            "NativeSessionCoordinator forwards images through SteerWithImagesAsync on active-turn steer");
    }

    private sealed class DelegateModelClient(Func<PureModelRequest, CancellationToken, Task<PureModelResponse>> handler) : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            handler(request, cancellationToken);
    }

    private sealed class DelegateToolDispatcher(Func<PureToolCall, Task<PureToolResult>> handler) : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            handler(call);
    }

    private static void TestGrepSpillAndEventSummaryMemoryBounds(Checks checks, string root)
    {
        const long GiB = 1024L * 1024 * 1024;
        var lowState = new CodingResourceCaches.MemoryState(32 * GiB, 8 * GiB, 28 * GiB, 16);
        var elevatedState = new CodingResourceCaches.MemoryState(32 * GiB, 21 * GiB, 28 * GiB, 16);
        var highState = new CodingResourceCaches.MemoryState(32 * GiB, 25 * GiB, 28 * GiB, 16);
        var smallHost = new CodingResourceCaches.MemoryState(8 * GiB, 2 * GiB, 7 * GiB, 8);

        // S1: Scratch buffer stays strictly below LOH (85 KB) and adaptive worker/pool limits scale by static hardware x dynamic load.
        checks.Equal(64 * 1024, GrepFileScanner.Scratch.IoChunkSize, "S1：GrepFileScanner.Scratch.IoChunkSize 为 64 KiB SOH");
        checks.Equal(32 * 1024, GrepFileScanner.Scratch.PooledCharLength, "S1：GrepFileScanner.Scratch 常驻解码缓冲不超过 32K chars (64 KiB SOH)");

        var workersSingle = CodingResourceCaches.ComputeGrepWorkerCount(lowState, activePipelines: 1);
        var workersFour = CodingResourceCaches.ComputeGrepWorkerCount(lowState, activePipelines: 4);
        var workersHigh = CodingResourceCaches.ComputeGrepWorkerCount(highState, activePipelines: 1);
        checks.Check(workersFour < workersSingle && workersFour >= 1 && workersHigh < workersSingle,
            $"S1：GrepPipeline 并发 worker 随并发管线数与内存压力自适应收敛 (single={workersSingle}, four={workersFour}, high={workersHigh})");

        checks.Check(CodingResourceCaches.ComputeScratchPoolCapacity(smallHost) < CodingResourceCaches.ComputeScratchPoolCapacity(lowState) &&
                     CodingResourceCaches.ComputeScratchPoolCapacity(highState) < CodingResourceCaches.ComputeScratchPoolCapacity(elevatedState),
            "S1：Scratch 暂存池容量按主机配置与实时内存压力自适应");

        // S1: Long single line (>128 KiB) uses transient char buffer and drops it on Dispose; bounded pool obeys Trim.
        var grepDir = Directory.CreateDirectory(Path.Combine(root, "grep-loh")).FullName;
        var longLineFile = Path.Combine(grepDir, "long.txt");
        var longLine = new string('a', 70_000) + "NEEDLE_SOH_BOUND" + new string('b', 70_000) + "\n";
        File.WriteAllText(longLineFile, longLine, new UTF8Encoding(false));
        CodingResourceCaches.Trim(aggressive: true);
        var scanMatcher = new GrepMatcher(new GrepQuery("NEEDLE_SOH_BOUND", IgnoreCase: false, Literal: true, Multiline: false));
        using (var scratch = new GrepFileScanner.Scratch())
        {
            var scanRes = GrepFileScanner.Scan(longLineFile, scanMatcher,
                new GrepScanOptions(GrepOutputMode.Content, 0, 5 * 1024 * 1024, 10, 8192),
                startAfter: 0, stop: () => false, CancellationToken.None, scratch, knownSize: -1, isReparsePoint: false);
            checks.Check(scanRes.Blocks is { Count: 1 } &&
                         scanRes.Blocks[0].Rows.Any(r => r.Text.Contains("NEEDLE_SOH_BOUND", StringComparison.Ordinal)),
                "S1：超长单行（>128 KiB）在 64 KiB SOH 分块扫描与临时解码缓冲下准确命中");
        }
        var poolCapNow = CodingResourceCaches.ComputeScratchPoolCapacity(CodingResourceCaches.MemoryState.Capture());
        checks.Check(GrepFileScanner.PooledScratchCountForTesting <= poolCapNow,
            $"S1：Scratch 归还受自适应上限约束 (pooled={GrepFileScanner.PooledScratchCountForTesting}, cap={poolCapNow})");

        // S2: NonBacktracking regex cache is bounded by adaptive LRU and cleared on aggressive Trim.
        checks.Check(CodingResourceCaches.ComputeRegexCacheCapacity(smallHost) < CodingResourceCaches.ComputeRegexCacheCapacity(lowState) &&
                     CodingResourceCaches.ComputeRegexCacheCapacity(highState) < CodingResourceCaches.ComputeRegexCacheCapacity(elevatedState) &&
                     CodingResourceCaches.ComputeRegexIdleTtl(highState) < CodingResourceCaches.ComputeRegexIdleTtl(lowState),
            "S2：NonBacktracking 正则缓存容量与空闲 TTL 按硬件档位与实时内存压力自适应");

        CodingResourceCaches.Trim(aggressive: true);
        checks.Equal(0, GrepMatcher.CachedRegexCountForTesting, "S2：aggressive Trim 立即清空正则自动机缓存");
        var regexCapNow = CodingResourceCaches.ComputeRegexCacheCapacity(CodingResourceCaches.MemoryState.Capture());
        for (var i = 0; i < regexCapNow + 12; i++)
            _ = new GrepMatcher(new GrepQuery($"pattern_{i:D3}_[0-9]+", IgnoreCase: false, Literal: false, Multiline: false));
        checks.Check(GrepMatcher.CachedRegexCountForTesting <= regexCapNow,
            $"S2：编译超量正则后缓存受 LRU 容量约束 (cached={GrepMatcher.CachedRegexCountForTesting}, cap={regexCapNow})");
        var trimmed = CodingResourceCaches.Trim(aggressive: true);
        checks.Check(trimmed > 0 && GrepMatcher.CachedRegexCountForTesting == 0 && GrepFileScanner.PooledScratchCountForTesting == 0,
            $"S2：CodingResourceCaches.Trim(aggressive: true) 清空正则与扫描暂存池 (trimmed={trimmed})");

        // S1: CommandOutputSpill streams >64 KiB single write in SOH chunks without corrupting multi-byte UTF-8.
        var spillDir = Directory.CreateDirectory(Path.Combine(root, "spill")).FullName;
        var bigUnicode = string.Concat(Enumerable.Repeat("中文边界测试-AlphaBeta1234567890\n", 4_500)); // >130K chars / >180 KiB UTF-8
        using var capture = new CommandStreamCapture(headLimit: 512, tailLimit: 512, streamLabel: "stdout", spillDirectory: spillDir);
        capture.Append(bigUnicode.AsSpan());
        var captured = capture.Finish(keepSpill: true);
        checks.Check(captured.Spill is { } spillInfo && File.Exists(spillInfo.Path) &&
                     File.ReadAllText(spillInfo.Path, Encoding.UTF8) == bigUnicode,
            "S1：CommandOutputSpill 单次写入 >130K 多字节字符时按 SOH 分块流式落盘且内容完全无损");

        // S1: KernelEventLog.InspectSummary handles >64 KiB single JSONL line cleanly without LOH pool retention.
        var bigEventPath = Path.Combine(root, "big-event.jsonl");
        var hugePayload = new string('Z', 110_000);
        File.WriteAllText(bigEventPath,
            $$"""
            {"Kind":"message","Sequence":1,"Generation":1,"Detail":"{{hugePayload}}"}
            {"Kind":"message","Sequence":2,"Generation":1,"Detail":"ok"}
            """,
            new UTF8Encoding(false));
        using var eventStream = File.OpenRead(bigEventPath);
        var summary = KernelEventLog.InspectSummary(eventStream);
        checks.Check(summary.EventCount == 2 && summary.MessageCount == 2,
            $"S1：KernelEventLog.InspectSummary 正确扫描含 >100 KiB 超长行的事件日志 (events={summary.EventCount}, messages={summary.MessageCount})");
    }

    private static byte[] BuildSyntheticXlsx(int sheetCount, int rowsPerSheet)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var wb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
            var rels = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
            for (var s = 1; s <= sheetCount; s++)
            {
                wb.Append($"""<sheet name="Sheet{s}" sheetId="{s}" r:id="rId{s}"/>""");
                rels.Append($"""<Relationship Id="rId{s}" Target="worksheets/sheet{s}.xml"/>""");
                var sheetXml = new StringBuilder("""<?xml version="1.0" encoding="UTF-8"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>""");
                for (var r = 1; r <= rowsPerSheet; r++)
                    sheetXml.Append($"""<row r="{r}"><c t="inlineStr"><is><t>S{s}R{r}</t></is></c><c><v>{r}</v></c></row>""");
                sheetXml.Append("</sheetData></worksheet>");
                WriteZipEntry(zip, $"xl/worksheets/sheet{s}.xml", sheetXml.ToString());
            }
            wb.Append("</sheets></workbook>");
            rels.Append("</Relationships>");
            WriteZipEntry(zip, "xl/workbook.xml", wb.ToString());
            WriteZipEntry(zip, "xl/_rels/workbook.xml.rels", rels.ToString());
        }
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticZip(int entryCount)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            for (var i = 0; i < entryCount; i++)
                WriteZipEntry(zip, $"entry-{i:D3}.txt", "ok");
        }
        return ms.ToArray();
    }

    private static byte[] BuildSyntheticMultiStreamPdf(int pageCount)
    {
        var sb = new StringBuilder("%PDF-1.4\n");
        for (var p = 1; p <= pageCount; p++)
        {
            sb.Append($"{p} 0 obj\n<< /Type /Page /Length 32 >>\nstream\nBT (PDF_PAGE_{p}) Tj ET\nendstream\nendobj\n");
        }
        sb.Append("%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }

    private static void WriteZipEntry(ZipArchive zip, string path, string content)
    {
        var entry = zip.CreateEntry(path);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
