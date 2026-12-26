using Fumo.Kernel;
using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Fumo.Coding.Reading;
using FuFuCode.Imaging;
using SkiaSharp;

namespace FuFuCode.Fui.Tests;

internal static class AdaptiveCapsAndMechanismTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateDirectory(Path.Combine(
            Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT") ?? Path.GetTempPath(),
            "fui-adaptive-caps-" + Guid.NewGuid().ToString("N")));
        try
        {
            await TestUnlimitedFolderAttachmentsAndPasteAsync(root.FullName);
            await TestMultiRootFairBfsCompletionAndLargeDirBrowseAsync(root.FullName);
            TestModelImagePixelAreaBudget();
            TestPasteCacheComposerHistoryAndSkillPreview(root.FullName);
        }
        finally
        {
            try { root.Delete(true); } catch { }
        }
    }

    private static async Task TestUnlimitedFolderAttachmentsAndPasteAsync(string root)
    {
        var project = Directory.CreateDirectory(Path.Combine(root, "proj-multi")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "data-multi")).FullName;
        var externalRoot = Directory.CreateDirectory(Path.Combine(root, "ext-folders")).FullName;
        var folderPaths = new List<string>();
        for (var i = 1; i <= 8; i++)
        {
            var dir = Directory.CreateDirectory(Path.Combine(externalRoot, $"folder-{i:D2}")).FullName;
            await File.WriteAllTextAsync(Path.Combine(dir, $"item-{i}.txt"), $"content-{i}");
            folderPaths.Add(dir);
        }

        // Pure newline-separated paste of 8 folders: all 8 must be detected as attachable entities (no 4-item wall).
        var pasted = string.Join('\n', folderPaths);
        var analysis = SmartPasteRouter.AnalyzePaste(pasted, project);
        Check(analysis.HasEntities, "AnalyzePaste recognizes 8 pasted folders");
        var entitySegs = analysis.Segments.Where(s => s.Kind == PasteSegmentKind.LocalPath && s.IsDirectory).ToArray();
        Check(entitySegs.Length == 8, $"expected 8 folder segments, got {entitySegs.Length}");

        // PrepareAsync accepts all 8 folders cleanly within the real wire-transport ceiling.
        var files = new ProjectFiles(project, data);
        var attachments = new List<FileAttachment>();
        foreach (var dir in folderPaths)
            attachments.Add(await files.ReadExternalAttachmentAsync(dir, CancellationToken.None));
        var prompt = await files.PrepareAsync("compare all 8 folders", attachments, CancellationToken.None);
        for (var i = 1; i <= 8; i++)
            Check(prompt.Text.Contains($"folder-{i:D2}", StringComparison.Ordinal),
                $"prepared prompt contains folder-{i:D2}");

        // ParseFileUriList with default unlimited cap extracts all 8 URIs.
        var uriList = string.Join("\r\n", folderPaths.Select(p => new Uri(p).AbsoluteUri));
        var parsedUris = SmartPasteRouter.ParseFileUriList(uriList);
        Check(parsedUris.Count == 8, $"ParseFileUriList extracted all 8 folder URIs (got {parsedUris.Count})");
    }

    private static async Task TestMultiRootFairBfsCompletionAndLargeDirBrowseAsync(string root)
    {
        var primary = Directory.CreateDirectory(Path.Combine(root, "proj-bfs")).FullName;
        var extra = Directory.CreateDirectory(Path.Combine(root, "proj-extra")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "data-bfs")).FullName;

        // Create >1050 files in a single directory so old ProjectFiles.List (>1000 throws IOException) would have crashed.
        var bigDir = Directory.CreateDirectory(Path.Combine(primary, "many")).FullName;
        for (var i = 0; i < 1050; i++)
            await File.WriteAllTextAsync(Path.Combine(bigDir, $"f{i:D4}.txt"), "x");

        await File.WriteAllTextAsync(Path.Combine(extra, "extra-root-target.cs"), "class Extra {}");

        var files = new ProjectFiles(primary, data, additionalDirs: [new SessionDirectoryBinding(extra, SessionDirectoryAccess.ReadOnly, "extra")]);
        var listed = files.List("many/", CancellationToken.None);
        Check(listed.Items.Count >= 1050, $"ProjectFiles.List handles >1000 entries without throwing (got {listed.Items.Count})");

        var completions = files.CompletionPaths(CancellationToken.None);
        Check(completions.Any(p => p.EndsWith("extra-root-target.cs", StringComparison.OrdinalIgnoreCase)),
            "Fair multi-root BFS CompletionPaths includes files from bound additional directories");
    }

    private static void TestModelImagePixelAreaBudget()
    {
        // 1. Tall scrollable screenshot 1200x3200 (3.84 MP <= 4.19 MP, edge <= 4096): must stay full resolution!
        var tallReadable = MakePng(1200, 3200);
        var (w1Bytes, w1Mime) = ModelImage.PrepareModelImage("tall.png", tallReadable, "image/png", null, ModelImage.MaxModelImageBytes);
        Check(ModelImage.TryInspect(w1Bytes, w1Mime, out var w1, out var h1, out _, out _), "tall 1200x3200 output inspects cleanly");
        Check(w1 == 1200 && h1 == 3200, $"1200x3200 screenshot preserved without unnecessary crush (got {w1}x{h1})");

        // 2. Very tall screenshot 1200x6000 (7.2 MP): pixel-area + 4096 long-edge keeps width >= 800 (old 2048 single-edge crushed width to 410!).
        var ultraTall = MakePng(1200, 6000);
        var (w2Bytes, w2Mime) = ModelImage.PrepareModelImage("ultratall.png", ultraTall, "image/png", null, ModelImage.MaxModelImageBytes);
        Check(ModelImage.TryInspect(w2Bytes, w2Mime, out var w2, out var h2, out _, out _), "1200x6000 output inspects cleanly");
        Check(w2 >= 800 && h2 <= ModelImage.MaxModelImageLongEdge && (long)w2 * h2 <= ModelImage.MaxModelImagePixels + 8192,
            $"1200x6000 screenshot scaled by pixel-area preserving readability (got {w2}x{h2})");
    }

    private static void TestPasteCacheComposerHistoryAndSkillPreview(string root)
    {
        // 1. PasteCacheStore byte-budget LRU retains >32 small entries without wiping on #33.
        var cache = new PasteCacheStore(null);
        var hashes = new List<string>();
        for (var i = 0; i < 40; i++)
            hashes.Add(cache.Store($"paste-payload-{i:D3}-" + new string('a', 120)));
        Check(cache.TryGet(hashes[0], out var first) && first.StartsWith("paste-payload-000-", StringComparison.Ordinal),
            "PasteCacheStore byte-budget LRU keeps entry #0 alive after 40 small stores");

        // 2. Composer memory history retains >100 short entries within 4M char budget.
        var composer = new Composer();
        for (var i = 0; i < 150; i++)
        {
            composer.Replace($"prompt-{i:D3}");
            _ = composer.Take();
        }
        Check(composer.History.Count == 150 && composer.History[0] == "prompt-000",
            $"Composer history retains >100 short prompts (got {composer.History.Count})");

        // 3. FuiInputHistoryStore preserves >64 KiB prompt without silent truncation.
        var histData = Directory.CreateDirectory(Path.Combine(root, "hist-data")).FullName;
        var store = FuiInputHistoryStore.OpenOrNull(histData)!;
        var longPrompt = "LONG-START-" + new string('L', 90_000) + "-LONG-END";
        store.Record(longPrompt, root, "s1");
        var recent = store.Recent(10);
        Check(recent.Count == 1 && recent[0] == longPrompt,
            "FuiInputHistoryStore stores >64 KiB prompt without silent truncation");

        // 4. Skill preview reads beyond 24 lines / 4 KiB without premature truncation.
        var skillDir = Directory.CreateDirectory(Path.Combine(root, "my-skill")).FullName;
        var skillPath = Path.Combine(skillDir, "SKILL.md");
        var skillText = string.Join('\n', Enumerable.Range(1, 60).Select(i => $"Line {i:D2}: " + new string('s', 120)));
        File.WriteAllText(skillPath, skillText, new UTF8Encoding(false));
        var entry = new StaticSkillEntry("my-skill", "project", root, skillDir, skillPath, "desc", false, "active", null, false);
        var preview = FuiStaticCapabilitiesWorkbench.ReadSkillPreview(entry, out var truncated);
        Check(preview is not null && !truncated && preview.Contains("Line 60:", StringComparison.Ordinal),
            "Skill preview renders full 60-line (~7.5 KB) SKILL.md without 24-line / 4 KB cliff");
    }

    private static byte[] MakePng(int width, int height)
    {
        using var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        bmp.Erase(new SKColor(28, 36, 48, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
