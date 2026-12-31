using global::Fumo;
using global::Fumo.Coding;
using global::Fumo.Kernel;
using global::Fumo.Scripting;
using global::Fumo.Security;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;
using Fumo.Shell;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 输出侧与其他工具回归测试：
/// - CapabilityDescriptor.MaxResultChars 与 NativeAgentLoop.PruneToolResult（代理对安全、null sequence、recall 回读）
/// - write_file（无 BOM UTF-8、防双 BOM、CRLF/LF 与非 UTF-8 编码保持、overwrite diff、append、多文件 files[] 批写、符号链接保持、取消 .json 强拒、设备名拒绝）
/// - edit_file（去读前守卫、无限 edits[]/多文件 files[]、start_line/end_line 范围与纯行号替换、regex 正则、3 阶模糊容错与缩进自适应、非 UTF-8/符号链接/混合 EOL、行号前缀诊断）
/// - run_command（动态 40K stdout/stderr 池化、尾部优先、超长单行非空切片、InvocationDeadline 超时保留部分输出、TryReadExitCode 横幅兼容）
/// - escalate + justification + prefix_rule（CommandPrefixGrants 词元/大小写/复合命令/解释器防护、会话复用、审批载荷透出）
/// - read_file 图片 / update_plan / recall / workspace / kernel / script / mcp / skill
/// </summary>
internal static class OutputToolsTests
{
    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("output-tools");
        try
        {
            await TestPerToolResultLimitsAndPruneAsync(checks, root);
            await TestWriteFileAsync(checks, root);
            await TestEditFileAsync(checks, root);
            await TestWriteAndEditAdvancedAsync(checks, root);
            await TestEditFileResilienceAndDiagnosticsAsync(checks, root);
            await TestRunCommandAsync(checks, root);
            await TestPrefixRuleAndApprovalAsync(checks, root);
            await TestOtherToolsAsync(checks, root);
            await TestBatchReadListAndParallelCapabilitiesAsync(checks, root);
            await TestToolEngineeringAuditFixesAsync(checks, root);
        }
        finally
        {
            TestTemp.Delete(root);
        }
    }

    private static async Task TestPerToolResultLimitsAndPruneAsync(Checks checks, string root)
    {
        checks.Equal(100 * 1024, ProductionToolDispatcher.Describe("write_file").MaxResultChars, "write_file declares 100K MaxResultChars");
        checks.Equal(100 * 1024, ProductionToolDispatcher.Describe("edit_file").MaxResultChars, "edit_file declares 100K MaxResultChars");
        checks.Equal(48 * 1024, ProductionToolDispatcher.Describe("run_command").MaxResultChars, "run_command declares MaxResultChars");
        checks.Equal(8 * 1024, ProductionToolDispatcher.Describe("update_plan").MaxResultChars, "update_plan declares MaxResultChars");

        var text = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"row-{i:D3}-" + new string('x', 20)));
        var withSeq = NativeAgentLoop.PruneForTest(text, maxChars: 800, sequence: 42);
        checks.Check(withSeq.Contains("recall from=42 to=42", StringComparison.Ordinal) && withSeq.Length < text.Length,
            "PruneToolResult honors per-tool maxChars and emits recall sequence");

        var withoutSeq = NativeAgentLoop.PruneForTest(text, maxChars: 800, sequence: null);
        checks.Check(!withoutSeq.Contains("recall from= ", StringComparison.Ordinal) &&
                     !withoutSeq.Contains("recall from= to=", StringComparison.Ordinal),
            "PruneToolResult omits bogus empty recall pointer when sequence is null");

        var emojis = string.Concat(Enumerable.Repeat("😀", 400)); // 800 UTF-16 chars, every boundary is a surrogate pair
        var prunedEmoji = NativeAgentLoop.PruneForTest(emojis, maxChars: 201, sequence: 7);
        checks.Check(!HasUnpairedSurrogate(prunedEmoji), "PruneToolResult never splits UTF-16 surrogate pairs");

        // End-to-end: NativeAgentLoop prunes according to descriptor.MaxResultChars while event log preserves full text for recall.
        var log = new KernelEventLog();
        var fullPayload = "HEAD-MARKER\n" + string.Join('\n', Enumerable.Range(1, 120).Select(i => $"mid-{i:D3}-abcdefghij")) + "\nTAIL-MARKER";
        var model = new ScriptedModel([new("t1", "verbose_tool", "{}")]);
        var dispatcher = new InlineDispatcher((_, _) => Task.FromResult(new PureToolResult("t1", true, fullPayload)));
        var history = new List<PureAgentMessage> { new(PureAgentRole.User, "go") };
        var descriptor = new CapabilityDescriptor(new("verbose_tool", "", "{}"), ToolEffect.Read) { MaxResultChars = 300 };
        await new NativeAgentLoop(model, dispatcher).ExecuteLoopAsync(history, ["verbose_tool"], "offline", new LoopOptions
        {
            Describe = _ => descriptor,
            RecordEvent = e => log.Append(e).Sequence,
        });
        var toolMsg = history.Single(m => m.Role == PureAgentRole.Tool).Content;
        var match = System.Text.RegularExpressions.Regex.Match(toolMsg, @"recall from=(\d+) to=(\d+)");
        checks.Check(match.Success && toolMsg.Contains("HEAD-MARKER") && toolMsg.Contains("TAIL-MARKER") && !toolMsg.Contains("mid-060"),
            "NativeAgentLoop applies tool MaxResultChars with recall pointer");
        var seq = int.Parse(match.Groups[1].Value);
        var ws = Directory.CreateDirectory(Path.Combine(root, "prune-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "prune-data")).FullName;
        var recall = new WorkspaceTimeline(new(ws, data), log).Tools().Single(t => t.Descriptor.Name == "recall");
        var recalled = await recall.Execute(new("rc1", "recall", JsonSerializer.Serialize(new { from = seq, to = seq })), default);
        checks.Check(recalled.Success && recalled.Content.Contains("mid-060-abcdefghij"),
            "recall recovers full unpruned tool output from event log");
    }

    private static async Task TestWriteFileAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "write-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        var created = await Call(d, "write_file", new { path = "fresh.sh", content = "#!/bin/sh\necho ok\n" });
        checks.Check(created.Success && created.Content.Contains("新建") && created.Content.Contains("2 行"),
            "write_file reports create and accurate line count: " + created.Content);
        var freshBytes = await File.ReadAllBytesAsync(Path.Combine(ws, "fresh.sh"));
        checks.Check(!(freshBytes.Length >= 3 && freshBytes[0] == 0xEF && freshBytes[1] == 0xBB && freshBytes[2] == 0xBF),
            "write_file creates new files as UTF-8 without BOM");

        // Overwrite preserves UTF-8 BOM
        var bomPath = Path.Combine(ws, "with-bom.txt");
        await File.WriteAllTextAsync(bomPath, "old", new UTF8Encoding(true));
        var overBom = await Call(d, "write_file", new { path = "with-bom.txt", content = "a\nb\nc" });
        checks.Check(overBom.Success && overBom.Content.Contains("覆盖") && overBom.Content.Contains("原 1 行 → 3 行"),
            "write_file reports overwrite line delta: " + overBom.Content);
        var overBomBytes = await File.ReadAllBytesAsync(bomPath);
        checks.Check(overBomBytes is [0xEF, 0xBB, 0xBF, ..], "write_file preserves existing UTF-8 BOM");

        // Overwrite preserves UTF-32 LE BOM (not misidentified as UTF-16 LE!)
        var utf32Path = Path.Combine(ws, "utf32le.txt");
        await File.WriteAllTextAsync(utf32Path, "hello", new UTF32Encoding(false, true));
        var over32 = await Call(d, "write_file", new { path = "utf32le.txt", content = "世界" });
        checks.Check(over32.Success, "write_file overwrites UTF-32 LE file");
        var over32Bytes = await File.ReadAllBytesAsync(utf32Path);
        checks.Check(over32Bytes is [0xFF, 0xFE, 0x00, 0x00, ..], "write_file preserves 4-byte UTF-32 LE BOM");
        checks.Equal("世界", new UTF32Encoding(false, true).GetString(over32Bytes, 4, over32Bytes.Length - 4),
            "UTF-32 LE content decoded cleanly");

        // Unconstrained .json/.jsonc write + overwrite diff preview + real byte count + CRLF/BOM preservation + anti-double-BOM
        var badJsonc = await Call(d, "write_file", new { path = "settings.jsonc", content = "{ // template {{VAL}}\n \"a\": [ }" });
        checks.Check(badJsonc.Success, "write_file does not block non-standard .json/.jsonc syntax");
        var goodJsonc = await Call(d, "write_file", new { path = "settings.jsonc", content = "{ // ok\n \"a\": 1,\n}" });
        checks.Check(goodJsonc.Success && goodJsonc.Content.Contains("字节") && goodJsonc.Content.Contains("@@ 第 "),
            "write_file reports real byte count and overwrite diff: " + goodJsonc.Content);

        // CRLF preservation + anti-double-BOM on overwrite
        var crlfBomPath = Path.Combine(ws, "win-bom.txt");
        await File.WriteAllBytesAsync(crlfBomPath, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("alpha\r\nbeta\r\n")]);
        var crlfBomRes = await Call(d, "write_file", new { path = "win-bom.txt", content = "\uFEFFalpha\nBETA\n" });
        checks.Check(crlfBomRes.Success && crlfBomRes.Content.Contains("保留原") && crlfBomRes.Content.Contains("CRLF"),
            "write_file reports preserved BOM/CRLF conventions: " + crlfBomRes.Content);
        var crlfBomBytes = await File.ReadAllBytesAsync(crlfBomPath);
        checks.Check(crlfBomBytes is [0xEF, 0xBB, 0xBF, ..] &&
                     !(crlfBomBytes.Length >= 6 && crlfBomBytes[3] == 0xEF && crlfBomBytes[4] == 0xBB && crlfBomBytes[5] == 0xBF),
            "write_file strips duplicate U+FEFF so UTF-8 BOM is never doubled");
        checks.Equal("alpha\r\nBETA\r\n", Encoding.UTF8.GetString(crlfBomBytes, 3, crlfBomBytes.Length - 3),
            "write_file preserves existing CRLF line endings when content uses LF");

        // append: true preserves CRLF and does not inject second BOM
        var appRes = await Call(d, "write_file", new { path = "win-bom.txt", content = "\uFEFFgamma\n", append = true });
        checks.Check(appRes.Success && appRes.Content.Contains("追加"), "write_file append succeeds: " + appRes.Content);
        var appBytes = await File.ReadAllBytesAsync(crlfBomPath);
        checks.Equal("alpha\r\nBETA\r\ngamma\r\n", Encoding.UTF8.GetString(appBytes, 3, appBytes.Length - 3),
            "write_file append keeps CRLF and single BOM");

        // Whitespace path, wrong type, directory target
        checks.Check(!(await Call(d, "write_file", new { path = "   ", content = "x" })).Success, "write_file rejects whitespace path");
        checks.Check(!(await Call(d, "write_file", new { path = 42, content = "x" })).Success, "write_file rejects non-string path");
        Directory.CreateDirectory(Path.Combine(ws, "folder"));
        var dirRes = await Call(d, "write_file", new { path = "folder", content = "x" });
        checks.Check(!dirRes.Success && dirRes.Content.Contains("目录"), "write_file rejects directory target");
    }

    private static async Task TestEditFileAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "edit-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        var desc = ProductionToolDispatcher.Describe("edit_file").Definition.Description;
        checks.Check(desc.Contains("行号\\t", StringComparison.Ordinal), "edit_file description warns against read_file line prefixes");

        // Line-number prefix failure mode (§3)
        var target = Path.Combine(ws, "sample.cs");
        await File.WriteAllTextAsync(target, "line one\n    line two\n    line three\nline four\n");
        var paged = await Call(d, "read_file", new { path = "sample.cs", offset = 2, limit = 2 });
        checks.Check(paged.Success && paged.Content.Contains("2\t    line two"), "fixture read_file paged returns N\\t prefix");
        var linesOnlyPrefix = "2\t    line two\n3\t    line three";
        var withPrefix = await Call(d, "edit_file", new { path = "sample.cs", old_string = linesOnlyPrefix, new_string = "    LINE TWO\n    LINE THREE" });
        checks.Check(!withPrefix.Success && withPrefix.Content.Contains("未找到匹配") && withPrefix.Content.Contains("行号\\t"),
            "edit_file detects read_file line-number prefix copy: " + withPrefix.Content);
        var withFooter = await Call(d, "edit_file", new { path = "sample.cs", old_string = paged.Content, new_string = "    LINE TWO\n    LINE THREE" });
        checks.Check(!withFooter.Success && withFooter.Content.Contains("行号\\t") && withFooter.Content.Contains("续读提示"),
            "edit_file detects read_file full paged copy including continuation footer: " + withFooter.Content);

        // Uniform indentation shift matches cleanly and re-indents new_string; uneven mismatch hints near line
        var shiftTarget = Path.Combine(ws, "indent.cs");
        await File.WriteAllTextAsync(shiftTarget, "line one\n    line two\n    line three\nline four\n");
        var uniformShift = await Call(d, "edit_file", new { path = "indent.cs", old_string = "  line two\n  line three", new_string = "  LINE TWO\n  LINE THREE" });
        checks.Check(uniformShift.Success && (await File.ReadAllTextAsync(shiftTarget)).Contains("    LINE TWO\n    LINE THREE"),
            "edit_file uniform indent shift adapts replacement indentation cleanly: " + uniformShift.Content);
        var unevenIndent = await Call(d, "edit_file", new { path = "sample.cs", old_string = "  line two\n      line three", new_string = "x" });
        checks.Check(!unevenIndent.Success && unevenIndent.Content.Contains("第 2 行附近"),
            "edit_file hints line number on uneven indentation mismatch: " + unevenIndent.Content);

        // Single-line old_string + multi-line new_string on uniform CRLF file
        var crlfFile = Path.Combine(ws, "crlf.txt");
        await File.WriteAllTextAsync(crlfFile, "alpha\r\nbeta\r\ngamma\r\n");
        var crlfEdit = await Call(d, "edit_file", new { path = "crlf.txt", old_string = "beta", new_string = "beta1\nbeta2" });
        checks.Check(crlfEdit.Success, "single-line to multi-line CRLF edit succeeds");
        checks.Equal("alpha\r\nbeta1\r\nbeta2\r\ngamma\r\n", await File.ReadAllTextAsync(crlfFile),
            "single-line to multi-line edit preserves uniform CRLF without injecting bare LF");

        // Same for batch edit
        var crlfBatch = await Call(d, "edit_file", new
        {
            path = "crlf.txt",
            edits = new[] { new { old_string = "gamma", new_string = "g1\ng2" } }
        });
        checks.Check(crlfBatch.Success && (await File.ReadAllTextAsync(crlfFile)).EndsWith("g1\r\ng2\r\n", StringComparison.Ordinal),
            "batch single-line to multi-line edit preserves CRLF");

        // Both old_string and edits rejected; null edits allowed
        var both = await Call(d, "edit_file", new
        {
            path = "sample.cs",
            old_string = "line one",
            new_string = "LINE ONE",
            edits = new[] { new { old_string = "line four", new_string = "LINE FOUR" } }
        });
        checks.Check(!both.Success && both.Content.Contains("不能同时提供"), "edit_file rejects old_string + edits together");
        var nullEdits = await d.DispatchAsync(new("ne1", "edit_file",
            """{"path":"sample.cs","old_string":"line one","new_string":"LINE ONE","edits":null}"""));
        checks.Check(nullEdits.Success, "edit_file treats explicit null edits as omitted");

        // Long unchanged context trimmed in preview + long single line capped + surrogate safe
        var ctxFile = Path.Combine(ws, "ctx.txt");
        var ctxLines = Enumerable.Range(1, 15).Select(i => $"ctx-{i}").ToArray();
        await File.WriteAllTextAsync(ctxFile, string.Join('\n', ctxLines) + "\n");
        var oldBlock = string.Join('\n', ctxLines.Skip(1).Take(10)); // lines 2..11
        var newBlock = oldBlock.Replace("ctx-10", "CHANGED-10");
        var ctxRes = await Call(d, "edit_file", new { path = "ctx.txt", old_string = oldBlock, new_string = newBlock });
        checks.Check(ctxRes.Success && ctxRes.Content.Contains("- ctx-10") && ctxRes.Content.Contains("+ CHANGED-10") &&
                     ctxRes.Content.Contains("第 10 行附近") && !ctxRes.Content.Contains("ctx-2"),
            "BuildEditPreview trims leading unchanged context lines so actual change is shown: " + ctxRes.Content);

        var miniFile = Path.Combine(ws, "mini.js");
        var longEmojiLine = string.Concat(Enumerable.Repeat("😀", 1500));
        await File.WriteAllTextAsync(miniFile, "const a='" + longEmojiLine + "';");
        var miniRes = await Call(d, "edit_file", new { path = "mini.js", old_string = "const a='" + longEmojiLine, new_string = "const b='" + longEmojiLine });
        checks.Check(miniRes.Success && miniRes.Content.Length < 4600 && miniRes.Content.Contains("字符]") && !HasUnpairedSurrogate(miniRes.Content),
            "BuildEditPreview caps ultra-long line without splitting surrogate pairs");

        // Batch > 20 edits succeeds with full previews (no 20-item or Take(3) cutoff)
        var manyFile = Path.Combine(ws, "many.txt");
        await File.WriteAllTextAsync(manyFile, string.Join('\n', Enumerable.Range(1, 25).Select(i => $"key_{i:D2}")) + "\n");
        var manyRes = await Call(d, "edit_file", new
        {
            path = "many.txt",
            edits = Enumerable.Range(1, 25).Select(i => new { old_string = $"key_{i:D2}", new_string = $"val_{i:D2}" }).ToArray()
        });
        checks.Check(manyRes.Success && !manyRes.Content.Contains("已省略预览") &&
                     manyRes.Content.Contains("25 条编辑") && manyRes.Content.Contains("+ val_25"),
            "batch > 20 edits succeeds without 20-item or 3-hunk preview cap: " + manyRes.Content);

        var sameLineFile = Path.Combine(ws, "sameline.txt");
        await File.WriteAllTextAsync(sameLineFile, "x y x y x\n");
        var sameLineRes = await Call(d, "edit_file", new { path = "sameline.txt", old_string = "x", new_string = "Z", replace_all = true });
        checks.Check(sameLineRes.Success && sameLineRes.Content.Contains("共 3 处，位于第 1 行", StringComparison.Ordinal),
            "BuildEditPreview deduplicates repeated line numbers: " + sameLineRes.Content);

        // Binary NUL file, corrupted UTF-8 BOM file, UTF-32 LE edit, empty file, directory
        await File.WriteAllBytesAsync(Path.Combine(ws, "bin.dat"), [(byte)'a', 0, (byte)'b']);
        var binEdit = await Call(d, "edit_file", new { path = "bin.dat", old_string = "a", new_string = "c" });
        checks.Check(!binEdit.Success && binEdit.Content.Contains("NUL"), "edit_file rejects file with embedded NUL bytes");

        await File.WriteAllBytesAsync(Path.Combine(ws, "badbom.txt"), [0xEF, 0xBB, 0xBF, 0xFF, 0xFE]);
        var badBomEdit = await Call(d, "edit_file", new { path = "badbom.txt", old_string = "a", new_string = "b" });
        checks.Check(!badBomEdit.Success && badBomEdit.Content.Contains("拒绝编辑"), "edit_file cleanly rejects corrupt UTF-8 BOM bytes");

        var u32EditFile = Path.Combine(ws, "u32.txt");
        await File.WriteAllTextAsync(u32EditFile, "foo bar", new UTF32Encoding(false, true));
        var u32Edit = await Call(d, "edit_file", new { path = "u32.txt", old_string = "foo", new_string = "baz" });
        var u32Bytes = await File.ReadAllBytesAsync(u32EditFile);
        checks.Check(u32Edit.Success && u32Bytes is [0xFF, 0xFE, 0x00, 0x00, ..] &&
                     new UTF32Encoding(false, true).GetString(u32Bytes, 4, u32Bytes.Length - 4) == "baz bar",
            "edit_file edits UTF-32 LE BOM file without corruption");

        await File.WriteAllTextAsync(Path.Combine(ws, "empty.txt"), "");
        var emptyEdit = await Call(d, "edit_file", new { path = "empty.txt", old_string = "a", new_string = "b" });
        checks.Check(!emptyEdit.Success && emptyEdit.Content.Contains("为空"), "edit_file reports empty file");
        Directory.CreateDirectory(Path.Combine(ws, "subdir"));
        var dirEdit = await Call(d, "edit_file", new { path = "subdir", old_string = "a", new_string = "b" });
        checks.Check(!dirEdit.Success && dirEdit.Content.Contains("目录"), "edit_file reports directory target");
    }

    private static async Task TestWriteAndEditAdvancedAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "adv-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        // 1) No read-before-edit guard & no stale rejection on edit_file / write_file
        var directPath = Path.Combine(ws, "direct.txt");
        await File.WriteAllTextAsync(directPath, "v1\nv2\n");
        var directEdit = await Call(d, "edit_file", new { path = "direct.txt", old_string = "v1", new_string = "V1" });
        await File.WriteAllTextAsync(directPath, "ext\nv2\n");
        var extEdit = await Call(d, "edit_file", new { path = "direct.txt", old_string = "ext", new_string = "EXT" });
        var extWrite = await Call(d, "write_file", new { path = "direct.txt", content = "fresh\n" });
        checks.Check(directEdit.Success && extEdit.Success && extWrite.Success,
            "unread and externally modified files can be edited/overwritten directly without observation guard");

        // 2) Fuzzy matching: Unicode lookalikes + trailing whitespace + mixed-EOL local adaptation
        var fuzzyPath = Path.Combine(ws, "fuzzy.ts");
        await File.WriteAllTextAsync(fuzzyPath,
            "const msg = \u201Chello\u201D;\u00A0  \r\n" +
            "const dash = a \u2014 b;  \r\n" +
            "alpha\n" +
            "beta\r\ngamma\r\n");
        var fuzzyRes = await Call(d, "edit_file", new
        {
            path = "fuzzy.ts",
            edits = new[]
            {
                new { old_string = "const msg = \"hello\";\nconst dash = a - b;", new_string = "const msg = \"hi\";\nconst dash = a -- b;" },
                new { old_string = "beta", new_string = "beta1\nbeta2" },
            },
        });
        checks.Check(fuzzyRes.Success, "fuzzy Unicode/trailing-ws + mixed-EOL local edit succeeds: " + fuzzyRes.Content);
        var fuzzyDisk = await File.ReadAllTextAsync(fuzzyPath);
        checks.Check(fuzzyDisk.Contains("const msg = \"hi\";\r\nconst dash = a -- b;") &&
                     fuzzyDisk.Contains("alpha\nbeta1\r\nbeta2\r\ngamma\r\n"),
            "fuzzy edits adapt local CRLF cleanly while leaving bare LF untouched");

        // 3) start_line/end_line scope narrowing + pure line-range replace + delete lines + regex +$ on CRLF
        var scopedPath = Path.Combine(ws, "scoped.cs");
        await File.WriteAllTextAsync(scopedPath, "int X() => 1;\r\nint Y() => 1;\r\nint Z() => 1;\r\n");
        var scopedEdit = await Call(d, "edit_file", new { path = "scoped.cs", start_line = 2, end_line = 2, old_string = "=> 1;", new_string = "=> 2;" });
        checks.Check(scopedEdit.Success && (await File.ReadAllTextAsync(scopedPath)) == "int X() => 1;\r\nint Y() => 2;\r\nint Z() => 1;\r\n",
            "start_line/end_line narrows duplicate anchor uniquely");

        var rangeReplace = await Call(d, "edit_file", new { path = "scoped.cs", start_line = 1, end_line = 2, new_string = "int A() => 10;\nint B() => 20;" });
        checks.Check(rangeReplace.Success && (await File.ReadAllTextAsync(scopedPath)) == "int A() => 10;\r\nint B() => 20;\r\nint Z() => 1;\r\n",
            "pure line-range edit without old_string replaces specified lines cleanly");

        var regexEdit = await Call(d, "edit_file", new { path = "scoped.cs", regex = true, old_string = @"int (\w+)\(\) => (\d+);$", new_string = "long $1() => $2L;", replace_all = true });
        checks.Check(regexEdit.Success && (await File.ReadAllTextAsync(scopedPath)) == "long A() => 10L;\r\nlong B() => 20L;\r\nlong Z() => 1L;\r\n",
            "regex edit supports capture groups and $ line end on CRLF files: " + regexEdit.Content);

        // 4) Empty existing file with old_string: "" succeeds
        var emptyFill = Path.Combine(ws, "fill-empty.txt");
        await File.WriteAllTextAsync(emptyFill, "");
        var fillRes = await Call(d, "edit_file", new { path = "fill-empty.txt", old_string = "", new_string = "hello empty\n" });
        checks.Check(fillRes.Success && (await File.ReadAllTextAsync(emptyFill)) == "hello empty\n",
            "edit_file fills existing empty file when old_string is empty");

        // 5) Multi-file files[] batch write + atomic multi-file files[] batch edit + CustomClaims
        var mfWrite = await Call(d, "write_file", new
        {
            files = new[]
            {
                new { path = "m1.txt", content = "one\n" },
                new { path = "m2.txt", content = "two\n" },
            },
        });
        checks.Check(mfWrite.Success && File.Exists(Path.Combine(ws, "m1.txt")) && File.Exists(Path.Combine(ws, "m2.txt")),
            "write_file files[] creates multiple files in one call");
        var writeClaims = ProductionToolDispatcher.Describe("write_file").Claims(
            new("wc", "write_file", """{"files":[{"path":"m1.txt","content":"a"},{"path":"m2.txt","content":"b"}]}"""), ws);
        checks.Equal(2, writeClaims.Count, "CustomClaims emits distinct per-file write claims for multi-file write_file");

        var mfAtomicFail = await Call(d, "edit_file", new
        {
            files = new object[]
            {
                new { path = "m1.txt", old_string = "one", new_string = "ONE" },
                new { path = "m2.txt", old_string = "MISSING", new_string = "TWO" },
            },
        });
        checks.Check(!mfAtomicFail.Success && (await File.ReadAllTextAsync(Path.Combine(ws, "m1.txt"))) == "one\n",
            "multi-file edit_file fails atomically without partial writes");

        var mfEdit = await Call(d, "edit_file", new
        {
            files = new object[]
            {
                new { path = "m1.txt", old_string = "one", new_string = "ONE" },
                new { path = "m2.txt", old_string = "two", new_string = "TWO" },
            },
        });
        checks.Check(mfEdit.Success &&
                     (await File.ReadAllTextAsync(Path.Combine(ws, "m1.txt"))) == "ONE\n" &&
                     (await File.ReadAllTextAsync(Path.Combine(ws, "m2.txt"))) == "TWO\n",
            "multi-file edit_file commits across files atomically");

        // 6) Non-UTF-8 encoding (GB18030/GBK lossless roundtrip + Windows-1252 auto-upgrade to UTF-8 on Chinese insert)
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbkEnc = Encoding.GetEncoding(54936);
        var gbkPath = Path.Combine(ws, "gbk.txt");
        await File.WriteAllBytesAsync(gbkPath, gbkEnc.GetBytes("标题=旧值\r\n"));
        var gbkEdit = await Call(d, "edit_file", new { path = "gbk.txt", old_string = "旧值", new_string = "新值" });
        var gbkBytes = await File.ReadAllBytesAsync(gbkPath);
        checks.Check(gbkEdit.Success && gbkBytes.AsSpan().SequenceEqual(gbkEnc.GetBytes("标题=新值\r\n")),
            "edit_file decodes and writes back GB18030/GBK losslessly without corrupting bytes");

        var cp1252Enc = Encoding.GetEncoding(1252);
        var latinPath = Path.Combine(ws, "latin.txt");
        await File.WriteAllBytesAsync(latinPath, cp1252Enc.GetBytes("café=1\n"));
        var latinUpgrade = await Call(d, "edit_file", new { path = "latin.txt", old_string = "1", new_string = "中文" });
        var latinBytes = await File.ReadAllBytesAsync(latinPath);
        checks.Check(latinUpgrade.Success && latinUpgrade.Content.Contains("UTF-8") &&
                     Encoding.UTF8.GetString(latinBytes) == "café=中文\n",
            "edit_file automatically upgrades narrow Windows-1252 to UTF-8 without losing inserted Chinese text");

        // 7) Symlink target preserved when editing/writing through symlink (if OS permits symlink creation)
        var realTarget = Path.Combine(ws, "real.txt");
        var linkPath = Path.Combine(ws, "link.txt");
        await File.WriteAllTextAsync(realTarget, "symlink-v1\n");
        var linkCreated = false;
        try
        {
            File.CreateSymbolicLink(linkPath, realTarget);
            linkCreated = true;
        }
        catch (UnauthorizedAccessException)
        {
        }
        catch (IOException)
        {
        }
        if (linkCreated)
        {
            var symEdit = await Call(d, "edit_file", new { path = "link.txt", old_string = "symlink-v1", new_string = "symlink-v2" });
            var symInfo = new FileInfo(linkPath);
            checks.Check(symEdit.Success && symInfo.LinkTarget is not null &&
                         (await File.ReadAllTextAsync(realTarget)) == "symlink-v2\n",
                "edit_file updates real target through symlink without replacing the symlink itself");
        }
    }

    private static async Task TestEditFileResilienceAndDiagnosticsAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "edit-resilience")).FullName;
        var d = new ProductionToolDispatcher(ws);

        // --- Pillar 1: 参数容错、0 行号占位、空 old_string 按行替换、别名、严格 Schema 回显 ---
        var p1File = Path.Combine(ws, "p1.cs");
        await File.WriteAllTextAsync(p1File, "line1\nline2\nline3\nline4\nline5\n");

        // start_line: 0 / end_line: 0 在单条、edits[] 与 files[] 下均视为省略
        var zeroSingle = await Call(d, "edit_file", new { path = "p1.cs", start_line = 0, end_line = 0, old_string = "line1", new_string = "LINE1" });
        checks.Check(zeroSingle.Success, "start_line=0/end_line=0 ignored on single edit: " + zeroSingle.Content);

        var zeroBatch = await Call(d, "edit_file", new
        {
            path = "p1.cs",
            start_line = 0,
            end_line = 0,
            edits = new[] { new { start_line = 0, end_line = 0, old_string = "line2", new_string = "LINE2" } },
        });
        checks.Check(zeroBatch.Success, "start_line=0/end_line=0 ignored on edits[] top-level and item: " + zeroBatch.Content);

        var negStart = await Call(d, "edit_file", new { path = "p1.cs", start_line = -1, old_string = "line3", new_string = "X" });
        checks.Check(!negStart.Success && negStart.Content.Contains("start_line 必须是 >= 1"),
            "negative start_line still rejected: " + negStart.Content);

        // old_string: "" + start_line/end_line 自动视为纯行范围替换（单条与 edits[]）
        var emptyOldRange = await Call(d, "edit_file", new { path = "p1.cs", start_line = 3, end_line = 3, old_string = "", new_string = "LINE3" });
        checks.Check(emptyOldRange.Success && (await File.ReadAllTextAsync(p1File)).Contains("LINE3\n"),
            "old_string=\"\" with line bounds performs line-range replacement: " + emptyOldRange.Content);

        var emptyOldBatchRange = await Call(d, "edit_file", new
        {
            path = "p1.cs",
            edits = new[] { new { start_line = 4, end_line = 4, old_string = "", new_string = "LINE4" } },
        });
        checks.Check(emptyOldBatchRange.Success && (await File.ReadAllTextAsync(p1File)).Contains("LINE4\n"),
            "edits[] old_string=\"\" with line bounds succeeds: " + emptyOldBatchRange.Content);

        var emptyOldNoScope = await Call(d, "edit_file", new { path = "p1.cs", old_string = "", new_string = "BAD" });
        checks.Check(!emptyOldNoScope.Success && emptyOldNoScope.Content.Contains("old_string 不能为空"),
            "old_string=\"\" without line bounds on non-empty file still rejected: " + emptyOldNoScope.Content);

        // 完整别名支持：filePath / oldText / newText / replaceAll / startLine / endLine / search / replace
        var aliasFile = Path.Combine(ws, "alias.txt");
        await File.WriteAllTextAsync(aliasFile, "foo\nfoo\nbar\n");
        var alias1 = await d.DispatchAsync(new("al1", "edit_file",
            """{"filePath":"alias.txt","oldText":"foo","newText":"FOO","replaceAll":true}"""));
        checks.Check(alias1.Success && (await File.ReadAllTextAsync(aliasFile)) == "FOO\nFOO\nbar\n",
            "filePath/oldText/newText/replaceAll aliases work: " + alias1.Content);

        var alias2 = await d.DispatchAsync(new("al2", "edit_file",
            """{"filePath":"alias.txt","startLine":3,"endLine":3,"search":"bar","replace":"BAR"}"""));
        checks.Check(alias2.Success && (await File.ReadAllTextAsync(aliasFile)) == "FOO\nFOO\nBAR\n",
            "startLine/endLine/search/replace aliases work: " + alias2.Content);

        // 顶层 path + files[]（元素无 path）视为单文件 edits[]，且 CustomClaims 精准锁定目标文件
        var misnamedFiles = await Call(d, "edit_file", new
        {
            path = "alias.txt",
            files = new[]
            {
                new { old_string = "BAR", new_string = "BAZ" },
            },
        });
        checks.Check(misnamedFiles.Success && (await File.ReadAllTextAsync(aliasFile)) == "FOO\nFOO\nBAZ\n",
            "top-level path + files[] without item path disambiguated as edits[]: " + misnamedFiles.Content);
        var misnamedClaims = ProductionToolDispatcher.Describe("edit_file").Claims(
            new("mc1", "edit_file", """{"path":"alias.txt","files":[{"old_string":"a","new_string":"b"}]}"""), ws);
        checks.Check(misnamedClaims.Count == 1 && misnamedClaims[0].Key != "*",
            "CustomClaims locks exact top-level path when files[] carries pathless edit items");

        // 多文件 files[] 携带顶层惰性标量占位（start_line: 1, end_line: 1）不被误拒
        var f2File = Path.Combine(ws, "f2.txt");
        await File.WriteAllTextAsync(f2File, "hello\n");
        var filesWithPlaceholders = await Call(d, "edit_file", new
        {
            start_line = 1,
            end_line = 1,
            replace_all = false,
            files = new[]
            {
                new { path = "f2.txt", start_line = 0, end_line = 0, old_string = "hello", new_string = "world" },
            },
        });
        checks.Check(filesWithPlaceholders.Success && (await File.ReadAllTextAsync(f2File)) == "world\n",
            "files[] ignores inert top-level scalar placeholders and item 0 line bounds: " + filesWithPlaceholders.Content);

        // 严格 Schema 在顶层原样回显 edits[0] 时正常放行
        var echoEdit = await Call(d, "edit_file", new
        {
            path = "f2.txt",
            old_string = "world",
            new_string = "WORLD",
            edits = new[]
            {
                new { old_string = "world", new_string = "WORLD" },
                new { old_string = "WORLD", new_string = "EARTH" },
            },
        });
        checks.Check(echoEdit.Success && (await File.ReadAllTextAsync(f2File)) == "EARTH\n",
            "strict-schema top-level echo of edits[0] succeeds and executes edits[] sequentially: " + echoEdit.Content);

        // --- Pillar 2: edits[] 真按序原子执行 + 行号漂移自动跟踪 + 被消费重叠识别 ---
        var seqFile = Path.Combine(ws, "seq.cs");
        await File.WriteAllTextAsync(seqFile,
            "void A(out uint frame, out uint fd, out uint f)\n" +
            "{\n" +
            "    Call(out uint frame, out uint f);\n" +
            "}\n");
        var seqPrefix = await Call(d, "edit_file", new
        {
            path = "seq.cs",
            edits = new[]
            {
                new { old_string = "out uint frame", new_string = "out ulong frame", replace_all = true },
                new { old_string = "out uint f", new_string = "out ulong f", replace_all = true },
            },
        });
        var seqDisk = await File.ReadAllTextAsync(seqFile);
        checks.Check(seqPrefix.Success &&
                     seqDisk.Contains("void A(out ulong frame, out ulong fd, out ulong f)") &&
                     seqDisk.Contains("Call(out ulong frame, out ulong f);"),
            "sequential edits[] handles prefix-overlapping replace_all without false overlap error: " + seqPrefix.Content);

        // 链式编辑（edits[1] 消费 edits[0] 产出）
        var chainFile = Path.Combine(ws, "chain.ps1");
        await File.WriteAllTextAsync(chainFile, "function Get-Cmd {\n    return 1\n}\n");
        var chainRes = await Call(d, "edit_file", new
        {
            path = "chain.ps1",
            edits = new[]
            {
                new { old_string = "function Get-Cmd {\n", new_string = "function Get-Cmd\n{\n" },
                new { old_string = "function Get-Cmd\n{\n", new_string = "<# doc #>\nfunction Get-Cmd\n{\n" },
            },
        });
        checks.Check(chainRes.Success && (await File.ReadAllTextAsync(chainFile)).StartsWith("<# doc #>\nfunction Get-Cmd\n{\n", StringComparison.Ordinal),
            "sequential edits[] supports chained transformations: " + chainRes.Content);

        // 同批次 edits[0] 插行后，edits[1] 使用原文件行号做纯行范围替换仍精准命中
        var deltaFile = Path.Combine(ws, "delta.txt");
        await File.WriteAllTextAsync(deltaFile, "L1\nL2\nL3\nL4\nL5\n");
        var deltaRes = await Call(d, "edit_file", new
        {
            path = "delta.txt",
            edits = new object[]
            {
                new { old_string = "L1", new_string = "L1a\nL1b\nL1c\nL1d" },
                new { start_line = 4, end_line = 4, new_string = "L4-UPDATED" },
            },
        });
        checks.Equal("L1a\nL1b\nL1c\nL1d\nL2\nL3\nL4-UPDATED\nL5\n", await File.ReadAllTextAsync(deltaFile),
            "sequential edits[] projects subsequent line-range scope through earlier line deltas: " + deltaRes.Content);

        // 纯行范围重叠仍原子拒绝并报告重叠
        var rangeOverlap = await Call(d, "edit_file", new
        {
            path = "delta.txt",
            edits = new object[]
            {
                new { start_line = 1, end_line = 3, new_string = "X" },
                new { start_line = 2, end_line = 4, new_string = "Y" },
            },
        });
        checks.Check(!rangeOverlap.Success && rangeOverlap.Content.Contains("重叠") &&
                     (await File.ReadAllTextAsync(deltaFile)).StartsWith("L1a\n", StringComparison.Ordinal),
            "overlapping pure line-range edits fail atomically with overlap error: " + rangeOverlap.Content);

        // --- Pillar 3: 智能行范围定位（单处唯一漂移、跨结束行、±15 近邻唯一、多处安全拒、replace_all 严守边界） ---
        var scopeFile = Path.Combine(ws, "scope_smart.cs");
        var scopeLines = Enumerable.Range(1, 90).Select(i => $"// line {i}").ToArray();
        scopeLines[11] = "var dup = 1;";          // line 12
        scopeLines[15] = "void Multi() {";        // line 16
        scopeLines[16] = "    var a = 1;";        // line 17
        scopeLines[17] = "    var b = 2;";        // line 18
        scopeLines[18] = "}";                     // line 19
        scopeLines[24] = "const int Unique = 7;"; // line 25
        scopeLines[49] = "void Multi() {";        // line 50
        scopeLines[50] = "    var a = 1;";        // line 51
        scopeLines[51] = "    var b = 2;";        // line 52
        scopeLines[52] = "}";                     // line 53
        scopeLines[79] = "var dup = 1;";          // line 80
        await File.WriteAllTextAsync(scopeFile, string.Join('\n', scopeLines) + "\n");

        // 全文件唯一但模型给偏了行号（指定 30-35，实际在 25 行）
        var uniqueDrift = await Call(d, "edit_file", new
        {
            path = "scope_smart.cs",
            start_line = 30,
            end_line = 35,
            old_string = "const int Unique = 7;",
            new_string = "const int Unique = 8;",
        });
        checks.Check(uniqueDrift.Success && uniqueDrift.Content.Contains("全文件唯一匹配（第 25 行）") &&
                     (await File.ReadAllTextAsync(scopeFile)).Contains("const int Unique = 8;"),
            "smart scope resolves unique file match drifted outside start_line/end_line: " + uniqueDrift.Content);

        // 多处重复块，但仅一处始于指定范围 15-17 并跨越结束行（16-19）
        var spanPastEnd = await Call(d, "edit_file", new
        {
            path = "scope_smart.cs",
            start_line = 15,
            end_line = 17,
            old_string = "void Multi() {\n    var a = 1;\n    var b = 2;\n}",
            new_string = "void Multi() {\n    var a = 10;\n    var b = 20;\n}",
        });
        var afterSpan = await File.ReadAllTextAsync(scopeFile);
        checks.Check(spanPastEnd.Success && afterSpan.Contains("var a = 10;") && afterSpan.Contains("var a = 1;"),
            "smart scope matches block starting inside scope and extending past end_line without touching later duplicate: " + spanPastEnd.Content);

        // 两处重复（第 12 行与第 80 行），指定范围 18-20（偏移 6 行 vs 60 行）→ 唯一锁定第 12 行
        var nearDrift = await Call(d, "edit_file", new
        {
            path = "scope_smart.cs",
            start_line = 18,
            end_line = 20,
            old_string = "var dup = 1;",
            new_string = "var dup = 12;",
        });
        var afterNear = await File.ReadAllTextAsync(scopeFile);
        checks.Check(nearDrift.Success && afterNear.Contains("var dup = 12;") && afterNear.Contains("var dup = 1;"),
            "smart scope picks unique nearby candidate within drift window without touching distant copy: " + nearDrift.Content);

        // 两处邻近重复（第 1 行与第 4 行），指定第 2 行 → 不盲猜，报错并附两处原文预览
        var ambigScopeFile = Path.Combine(ws, "ambig_scope.cs");
        await File.WriteAllTextAsync(ambigScopeFile, "var x = 1; // first\n// mid\n// mid2\nvar x = 1; // second\n");
        var ambigScope = await Call(d, "edit_file", new
        {
            path = "ambig_scope.cs",
            start_line = 2,
            end_line = 2,
            old_string = "var x = 1;",
            new_string = "var x = 2;",
        });
        checks.Check(!ambigScope.Success && ambigScope.Content.Contains("第 1、4 行") && ambigScope.Content.Contains("// first") && ambigScope.Content.Contains("// second"),
            "smart scope refuses ambiguous nearby duplicates and reports previews: " + ambigScope.Content);

        // replace_all: true + 行范围严守边界，不外溢
        var boundedReplaceAll = await Call(d, "edit_file", new
        {
            path = "ambig_scope.cs",
            start_line = 2,
            end_line = 3,
            replace_all = true,
            old_string = "var x = 1;",
            new_string = "var x = 9;",
        });
        checks.Check(!boundedReplaceAll.Success && !(await File.ReadAllTextAsync(ambigScopeFile)).Contains("var x = 9;"),
            "replace_all with line scope never escapes bounds: " + boundedReplaceAll.Content);

        // --- Pillar 4: 五阶匹配升级（Tab↔空格、混排换行精确子串、EOF 尾换行、多行行中起止） ---
        var tabFile = Path.Combine(ws, "tabs.go");
        await File.WriteAllTextAsync(tabFile, "func main() {\n\tif ok {\n\t\treturn 1\n\t}\n}\n");
        var tabEdit = await Call(d, "edit_file", new
        {
            path = "tabs.go",
            old_string = "    if ok {\n        return 1\n    }",
            new_string = "    if ok {\n        if ready {\n            return 2\n        }\n    }",
        });
        checks.Equal("func main() {\n\tif ok {\n\t\tif ready {\n\t\t\treturn 2\n\t\t}\n\t}\n}\n", await File.ReadAllTextAsync(tabFile),
            "Tab-vs-Space structural indent shift matches and re-indents using file tabs: " + tabEdit.Content);

        var mixedEolFile = Path.Combine(ws, "mixed.txt");
        await File.WriteAllTextAsync(mixedEolFile, "head\r\nmid1\nmid2\r\ntail\n");
        var mixedEdit = await Call(d, "edit_file", new
        {
            path = "mixed.txt",
            old_string = "ead\nmid1\nmid2\nta",
            new_string = "EAD\nMID1\nMID2\nTA",
        });
        checks.Check(mixedEdit.Success && (await File.ReadAllTextAsync(mixedEolFile)).Contains("hEAD\r\nMID1\r\nMID2\r\nTAil"),
            "mixed-EOL mid-line multi-line substring match succeeds: " + mixedEdit.Content);

        var noEofNlFile = Path.Combine(ws, "noeof.txt");
        await File.WriteAllTextAsync(noEofNlFile, "first\nsecond");
        var eofEdit = await Call(d, "edit_file", new
        {
            path = "noeof.txt",
            old_string = "second\n",
            new_string = "SECOND\n",
        });
        checks.Equal("first\nSECOND", await File.ReadAllTextAsync(noEofNlFile),
            "EOF trailing-newline tolerance matches last line without trailing LF: " + eofEdit.Content);

        // Tier 5: 多行局部起止（行中起 + 续行缩进差 1 空格 + 行中止）
        var partialFile = Path.Combine(ws, "alu_diff.py");
        var spaces39 = new string(' ', 39);
        var spaces38 = new string(' ', 38);
        await File.WriteAllTextAsync(partialFile,
            "        self._assert_ok(\"foo\", (\"a\", \"b\",\n" +
            spaces39 + "\"c\", \"d\"))\n");
        var partialEdit = await Call(d, "edit_file", new
        {
            path = "alu_diff.py",
            old_string = "(\"a\", \"b\",\n" + spaces38 + "\"c\", \"d\")",
            new_string = "(\"a\", \"b\",\n" + spaces38 + "\"c\", \"e\")",
        });
        checks.Equal(
            "        self._assert_ok(\"foo\", (\"a\", \"b\",\n" + spaces39 + "\"c\", \"e\"))\n",
            await File.ReadAllTextAsync(partialFile),
            "Tier 5 partial multi-line match adapts continuation indent and preserves outer delimiter: " + partialEdit.Content);

        // --- Pillar 5: 上下文感知报错诊断（无 N\t 前缀的原文切片、regex 字面量提示、歧义预览） ---
        var diagFile = Path.Combine(ws, "diag.cs");
        await File.WriteAllTextAsync(diagFile,
            "namespace Demo;\n" +
            "public sealed class Worker\n" +
            "{\n" +
            "    [MethodImpl(MethodImplOptions.AggressiveInlining)]\n" +
            "    internal void CheckOpen()\n" +
            "    {\n" +
            "        var flag = CheckState(0);\n" +
            "    }\n" +
            "    void Dup() { Log(\"first\"); }\n" +
            "    void Dup2() { Log(\"second\"); }\n" +
            "}\n");

        // 漏了 [MethodImpl] 且签名写成 public CheckOpen(ct) → 应返回最相似原文切片（不含行号\t）
        var nearDiag = await Call(d, "edit_file", new
        {
            path = "diag.cs",
            old_string = "    public void CheckOpen(CancellationToken ct)\n    {\n        var flag = CheckState(0);\n    }",
            new_string = "x",
        });
        checks.Check(!nearDiag.Success &&
                     nearDiag.Content.Contains("最相似内容位于") &&
                     nearDiag.Content.Contains("internal void CheckOpen()") &&
                     nearDiag.Content.Contains("不含行号前缀") &&
                     !nearDiag.Content.Contains("5\t"),
            "no-match diagnostic embeds verbatim best-candidate lines without N\\t prefix: " + nearDiag.Content);

        // 误开 regex: true 匹配含括号字面量 → 提示存在字面量匹配
        var regexLitDiag = await Call(d, "edit_file", new
        {
            path = "diag.cs",
            regex = true,
            old_string = "CheckState(0)",
            new_string = "CheckState(1)",
        });
        checks.Check(!regexLitDiag.Success &&
                     regexLitDiag.Content.Contains("regex: true") &&
                     regexLitDiag.Content.Contains("字面量匹配") &&
                     regexLitDiag.Content.Contains("CheckState(0)"),
            "regex no-match diagnostic warns when literal match exists: " + regexLitDiag.Content);

        // 多处歧义匹配附带每处行原文预览
        var ambigDiag = await Call(d, "edit_file", new
        {
            path = "diag.cs",
            old_string = "Log(",
            new_string = "Trace(",
        });
        checks.Check(!ambigDiag.Success &&
                     ambigDiag.Content.Contains("各处匹配行原文") &&
                     ambigDiag.Content.Contains("第 9 行:") &&
                     ambigDiag.Content.Contains("第 10 行:"),
            "ambiguous multi-match error includes per-line previews: " + ambigDiag.Content);
    }

    private static async Task TestRunCommandAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "cmd-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        checks.Check(!(await Call(d, "run_command", new { command = "   " })).Success, "run_command rejects whitespace command");
        checks.Check(!(await Call(d, "run_command", new { command = "echo hi", timeout_seconds = 0 })).Success,
            "run_command rejects timeout_seconds=0");
        checks.Check(!(await Call(d, "run_command", new { command = "echo hi", timeout_seconds = "bad" })).Success,
            "run_command rejects non-integer timeout_seconds");

        // Dynamic 40K stdout/stderr pool: 35K stderr with empty stdout is NOT truncated (previously crushed to 10K).
        var capturedType = typeof(ProductionToolDispatcher).GetNestedType("CapturedOutput", BindingFlags.NonPublic)!;
        object Captured(string head, string tail, bool dropped, long total) => Activator.CreateInstance(capturedType, head, tail, dropped, total)!;
        var buildCmdOut = typeof(ProductionToolDispatcher).GetMethod("BuildCommandOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        var formatCaptured = typeof(ProductionToolDispatcher).GetMethod("FormatCapturedOutput", BindingFlags.Static | BindingFlags.NonPublic)!;
        var truncateOut = typeof(ProductionToolDispatcher).GetMethod("TruncateOutput", BindingFlags.Static | BindingFlags.NonPublic)!;

        var stderr35k = new string('E', 35 * 1024);
        var pooledErr = (string)buildCmdOut.Invoke(null, [1, Captured("", "", false, 0), Captured(stderr35k, "", false, stderr35k.Length)])!;
        checks.Check(pooledErr.Contains(stderr35k, StringComparison.Ordinal),
            "BuildCommandOutput gives unused stdout budget to stderr up to 40KB");

        // 50K stdout + 2K stderr: stderr preserved verbatim, stdout gets ~38K.
        var bigOut = string.Join('\n', Enumerable.Range(1, 1000).Select(i => $"out-{i:D4}-" + new string('a', 42)));
        var smallErr = "ERR-KEEP-" + new string('e', 2000);
        var pooledBoth = (string)buildCmdOut.Invoke(null, [0,
            Captured(bigOut[..32768], bigOut[^17000..], false, bigOut.Length),
            Captured(smallErr, "", false, smallErr.Length)])!;
        checks.Check(pooledBoth.Contains(smallErr, StringComparison.Ordinal) &&
                     pooledBoth.Contains("out-1000-", StringComparison.Ordinal),
            "BuildCommandOutput preserves small stderr and stdout tail");

        // Ultra-long single-line output (no newlines): head & tail MUST be non-empty and surrogate-safe!
        var singleHead = "H" + string.Concat(Enumerable.Repeat("😀", 16 * 1024));
        var singleTail = string.Concat(Enumerable.Repeat("🚀", 16 * 1024)) + "Z";
        var droppedSingle = (string)formatCaptured.Invoke(null, [Captured(singleHead, singleTail, true, 120_000), 3000])!;
        checks.Check(droppedSingle.StartsWith("H", StringComparison.Ordinal) &&
                     droppedSingle.TrimEnd().EndsWith("Z", StringComparison.Ordinal) &&
                     !HasUnpairedSurrogate(droppedSingle),
            "FormatCapturedOutput keeps non-empty head and tail on newline-free mega-lines");
        checks.Check(!droppedSingle.Contains("折叠 " + (120_000 - singleHead.Length - singleTail.Length), StringComparison.Ordinal),
            "FormatCapturedOutput reports total unshown chars including head/tail clipping");

        // Accurate omitted line count in TruncateOutput (not hardcoded lineCount - 150)
        var manyWideLines = string.Join('\n', Enumerable.Range(1, 200).Select(i => $"L{i:D3}-" + new string('w', 200)));
        var truncated = (string)truncateOut.Invoke(null, [manyWideLines, 4000])!;
        checks.Check(truncated.Contains("L001-", StringComparison.Ordinal) &&
                     truncated.Contains("L200-", StringComparison.Ordinal) &&
                     !truncated.Contains("中间 50 行", StringComparison.Ordinal),
            "TruncateOutput reports actual omitted lines rather than hardcoded lineCount-150");

        // Real KernelScheduler InvocationDeadline timeout preserves partial stdout!
        var shell = OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Cmd) is not null
            ? CommandShells.Cmd
            : CommandShells.Sh;
        var cmd = shell == CommandShells.Cmd
            ? "echo PARTIAL_MARKER_BEFORE_TIMEOUT & ping -n 10 127.0.0.1 >nul"
            : "echo PARTIAL_MARKER_BEFORE_TIMEOUT; sleep 10";
        var model = new ScriptedModel([new("cmd-timeout", "run_command", JsonSerializer.Serialize(new { command = cmd, shell, timeout_seconds = 1 }))]);
        var engine = new PureCSharpAgentEngine(d, model) { Primitives = d };
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var turn = await engine.RunTurnAsync(new([new(PureAgentRole.User, "run")], ["run_command"], "offline"), watchdog.Token);
        var res = turn.ToolResults.Single();
        checks.Check(!res.Success && res.Content.Contains("超时") && res.Content.Contains("PARTIAL_MARKER_BEFORE_TIMEOUT") &&
                     res.Content.Contains("ExitCode: aborted"),
            "KernelScheduler timeout preserves partial stdout and ExitCode: aborted: " + res.Content);

        // Compaction TryReadExitCode parses through write-isolation & timeout banners
        var tryReadExit = typeof(PureCSharpAgentEngine).GetMethod("TryReadExitCode", BindingFlags.Static | BindingFlags.NonPublic)!;
        checks.Equal("4", (string?)tryReadExit.Invoke(null, ["[此命令在写入隔离下执行]\nExitCode: 4\nSTDOUT:\n"]),
            "TryReadExitCode parses exit code under write-isolation banner");
        checks.Equal("aborted", (string?)tryReadExit.Invoke(null, ["[此命令在写入隔离下执行]\n命令执行超时（超过 5 秒）已被强行终止。\nExitCode: aborted\nSTDOUT:\n"]),
            "TryReadExitCode parses exit code under write-isolation + timeout banners");

        // Negative process exit codes preserve exact decimal+hex instead of 'aborted', ANSI escapes are stripped,
        // and dropped stream output no longer emits misleading 64KB label.
        var coloredBoom = "\x1B[91mboom\x1B[0m";
        var crashFormatted = (string)buildCmdOut.Invoke(null, [-532462766,
            Captured(coloredBoom, "", false, coloredBoom.Length),
            Captured(new string('A', 35_000), new string('Z', 35_000), true, 120_000)])!;
        checks.Check(crashFormatted.StartsWith("ExitCode: -532462766 (0xE0434352)", StringComparison.Ordinal) &&
                     !crashFormatted.Contains("aborted", StringComparison.Ordinal) &&
                     !crashFormatted.Contains("\x1B[", StringComparison.Ordinal) &&
                     crashFormatted.Contains("boom", StringComparison.Ordinal) &&
                     !crashFormatted.Contains("超过 64KB", StringComparison.Ordinal),
            "BuildCommandOutput preserves negative exit code, strips ANSI escapes, and avoids stale 64KB banner");
    }

    private static async Task TestPrefixRuleAndApprovalAsync(Checks checks, string root)
    {
        var grants = new CommandPrefixGrants();
        grants.Grant(["git", "branch", "-d"]);
        checks.Check(grants.Covers("git branch -d feat-1"), "prefix grant matches exact tokens");
        checks.Check(grants.Covers("GIT.exe branch -d feat-2"), "prefix grant matches token[0] case-insensitively and strips .exe");
        checks.Check(!grants.Covers("git branch -D feat-1"), "prefix grant compares flag tokens case-sensitively (-d != -D)");
        checks.Check(!grants.Covers("git branch -d feat-1 && rm -rf ."), "prefix grant rejects compound commands");
        checks.Check(!grants.Covers("git branch -d $(whoami)"), "prefix grant rejects command substitution");
        checks.Check(!grants.Covers("git branch -d \"unclosed"), "prefix grant rejects unclosed quotes");

        // Disallowed interpreters & mismatched prefix proposals
        using (var interp = JsonDocument.Parse("""{"command":"pwsh -c whoami","prefix_rule":["pwsh"]}"""))
        {
            CommandPrefixGrants.TryParseProposal(interp.RootElement, "pwsh -c whoami", out var rule, out _, out _);
            checks.Check(rule is null, "prefix_rule rejects nested shell interpreters");
        }
        using (var mismatch = JsonDocument.Parse("""{"command":"echo hi","prefix_rule":["git","push"],"justification":"need push"}"""))
        {
            CommandPrefixGrants.TryParseProposal(mismatch.RootElement, "echo hi", out var rule, out var just, out _);
            checks.Check(rule is null && just == "need push", "prefix_rule rejected when command does not start with proposed prefix");
        }

        // End-to-end evaluator + SecurityToolDispatcher + NativeCSharpChatSession confirm payload
        var ws = Directory.CreateDirectory(Path.Combine(root, "esc-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "esc-data")).FullName;
        var store = new SecurityPolicyStore(data);
        store.Update(s => s with { WriteIsolation = true });
        var sessionPrefixes = new CommandPrefixGrants();
        var evaluator = new SecurityPolicyEvaluator(store, ws) { CommandPrefixes = sessionPrefixes };
        var audit = new SecurityAuditStore(data);
        var execCount = 0;
        var permittedInside = new List<bool>();
        var inner = new InlineDispatcher((c, _) =>
        {
            execCount++;
            using var doc = JsonDocument.Parse(c.ArgumentsJson);
            var cmd = doc.RootElement.GetProperty("command").GetString()!;
            permittedInside.Add(sessionPrefixes.Permits(c, cmd));
            return Task.FromResult(new PureToolResult(c.Id, true, "ExitCode: 0\nSTDOUT:\nok\nSTDERR:"));
        });
        var guard = new SecurityToolDispatcher(inner, evaluator, audit);

        var firstCall = new PureToolCall("e1", "run_command", JsonSerializer.Serialize(new
        {
            command = "git pull origin main",
            description = "拉取远端最新代码",
            escalate = true,
            justification = "需要写入 .git/refs 外的凭证助手缓存",
            prefix_rule = new[] { "git", "pull" }
        }));
        var asks = 0;
        CommandEscalationApproval? seenApproval = null;
        var r1 = await guard.ExecuteCheckedAsync(firstCall, (_, _) =>
        {
            asks++;
            seenApproval = SecurityToolDispatcher.PendingEscalationApproval;
            seenApproval?.RequestSessionGrant();
            return Task.FromResult(true);
        }, ordinaryApproval: false, () => null, default);
        checks.Check(r1.Success && asks == 1 && seenApproval is { AllowsSession: true, FormattedPrefix: "git pull" } && permittedInside[0],
            "first escalate call asks approval with prefix_rule and records session grant");

        var secondCall = new PureToolCall("e2", "run_command", JsonSerializer.Serialize(new
        {
            command = "git pull --rebase",
            escalate = true,
        }));
        var r2 = await guard.ExecuteCheckedAsync(secondCall, (_, _) => { asks++; return Task.FromResult(true); },
            ordinaryApproval: false, () => null, default);
        checks.Check(r2.Success && asks == 1 && execCount == 2 && permittedInside[1],
            "subsequent simple command matching granted prefix_rule skips re-prompt and permits escalation");

        var compoundCall = new PureToolCall("e3", "run_command", JsonSerializer.Serialize(new
        {
            command = "git pull && echo extra",
            escalate = true,
            prefix_rule = new[] { "git", "pull" }
        }));
        CommandEscalationApproval? compoundApproval = null;
        var r3 = await guard.ExecuteCheckedAsync(compoundCall, (_, _) =>
        {
            asks++;
            compoundApproval = SecurityToolDispatcher.PendingEscalationApproval;
            return Task.FromResult(true);
        }, ordinaryApproval: false, () => null, default);
        checks.Check(r3.Success && asks == 2 && compoundApproval is { AllowsSession: false },
            "compound command never reuses prefix_rule and cannot request session grant");

        // Explicit Deny wins over granted prefix
        store.Update(s => s with { Enabled = true, WriteIsolation = true, BlockedPrograms = ["git"] });
        var denied = await guard.ExecuteCheckedAsync(secondCall, (_, _) => Task.FromResult(true), false, () => null, default);
        checks.Check(!denied.Success, "explicit BlockedPrograms deny wins over granted prefix_rule");

        // NativeCSharpChatSession confirm payload includes description, justification, prefixRule, allowSession
        store.Update(s => s with { Enabled = false, WriteIsolation = true, BlockedPrograms = [] });
        var freshPrefixes = new CommandPrefixGrants();
        var freshEval = new SecurityPolicyEvaluator(store, ws) { CommandPrefixes = freshPrefixes };
        var freshGuard = new SecurityToolDispatcher(inner, freshEval, audit);
        var model = new ScriptedModel([firstCall]);
        using var chat = new NativeCSharpChatSession(new PureCSharpAgentEngine(freshGuard, model));
        await chat.SetExecutionModeAsync("auto");
        JsonElement? capturedPayload = null;
        chat.ExtensionUiRequestReceived += req =>
        {
            capturedPayload = req.Payload.Clone();
            _ = chat.RespondToExtensionUiAsync(req, PiExtensionUiResponse.WithValue(CommandDirectoryApproval.SessionResponse));
        };
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); };
        await chat.SendAsync("pull");
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        checks.Check(capturedPayload is { ValueKind: JsonValueKind.Object } p &&
                     p.GetProperty("description").GetString() == "拉取远端最新代码" &&
                     p.GetProperty("prefixRule").GetString() == "git pull" &&
                     p.GetProperty("allowSession").GetBoolean() &&
                     p.GetProperty("message").GetString()!.Contains("拉取远端最新代码", StringComparison.Ordinal) &&
                     freshPrefixes.Covers("git pull origin dev"),
            "NativeCSharpChatSession approval payload surfaces description/justification/prefixRule and persists session grant");
    }

    private static async Task TestOtherToolsAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "other-ws")).FullName;
        var data = Directory.CreateDirectory(Path.Combine(root, "other-data")).FullName;
        var d = new ProductionToolDispatcher(ws);

        // read_file 图片: shared read while held open with FileShare.ReadWrite + non-string path + oversized normalizer
        var pngPath = Path.Combine(ws, "px.png");
        // Minimal valid 1x1 PNG header + IHDR
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R', 0, 0, 0, 1, 0, 0, 0, 1, 8, 2, 0, 0, 0];
        await File.WriteAllBytesAsync(pngPath, png);
        using (var writerLock = new FileStream(pngPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            var sharedRead = await Call(d, "read_file", new { path = "px.png" });
            checks.Check(sharedRead.Success && sharedRead.Images?.Count == 1, "read_file reads an image held open by another writer");
        }
        checks.Check(!(await Call(d, "read_file", new { path = 123 })).Success, "read_file rejects non-string path");
        d.ImageNormalizer = (_, mime) => (new byte[ProductionToolDispatcher.MaxReadImageBytes + 1], mime, 1, 1, 1, 1);
        var tooBigNorm = await Call(d, "read_file", new { path = "px.png" });
        checks.Check(!tooBigNorm.Success && tooBigNorm.Content.Contains("仍超过"), "read_file rejects oversized normalized images");
        d.ImageNormalizer = null;

        // update_plan: null notes, whitespace title, non-object step, overly long notes
        var nullNotes = await d.DispatchAsync(new("up1", "update_plan",
            """{"steps":[{"title":"  step 1  ","status":"in_progress"}],"notes":null}"""));
        checks.Check(nullNotes.Success && d.CurrentPlan?.Steps[0].Title == "step 1", "update_plan accepts explicit null notes and trims title");
        checks.Check(!(await Call(d, "update_plan", new { steps = new object[] { "bad" } })).Success, "update_plan rejects non-object step");
        checks.Check(!(await Call(d, "update_plan", new { steps = new[] { new { title = "   ", status = "pending" } } })).Success,
            "update_plan rejects whitespace title");
        checks.Check(!(await Call(d, "update_plan", new { steps = new[] { new { title = "ok", status = "pending" } }, notes = new string('n', 16_001) })).Success,
            "update_plan rejects notes > 16000 chars");

        // recall + workspace clean errors & surrogate safety
        var log = new KernelEventLog();
        var timeline = new WorkspaceTimeline(new(ws, data), log);
        var recall = timeline.Tools().Single(t => t.Descriptor.Name == "recall");
        var emptyRecall = await recall.Execute(new("r0", "recall", """{"from":1,"to":1}"""), default);
        checks.Check(!emptyRecall.Success && emptyRecall.Content.Contains("尚无事件"), "recall reports empty log cleanly without throwing");

        log.Append(new("result", Result: new("x", true, string.Concat(Enumerable.Repeat("😀", 10)))));
        var badRange = await recall.Execute(new("r1", "recall", """{"from":1,"to":9}"""), default);
        checks.Check(!badRange.Success && badRange.Content.Contains("1..1"), "recall reports valid event range on out-of-range query");
        var page1 = await recall.Execute(new("r2", "recall", """{"from":1,"to":1,"offset":0,"limit":12}"""), default);
        checks.Check(page1.Success && !HasUnpairedSurrogate(page1.Content), "recall does not split surrogate pair at limit boundary");

        var wsTool = timeline.Tools().Single(t => t.Descriptor.Name == "workspace");
        checks.Check(wsTool.Descriptor.PlanSafeFor(new("wd0", "workspace", """{"action":"diff","from":"a","to":"b"}""")) &&
                     !wsTool.Descriptor.PlanSafeFor(new("wr0", "workspace", """{"action":"restore","id":"a"}""")),
            "workspace PlanSafeFor allows diff and blocks restore");
        var badDiff = await wsTool.Execute(new("wd1", "workspace", """{"action":"diff","from":"not-a-sha","to":"abc"}"""), default);
        checks.Check(!badDiff.Success, "workspace(diff) returns clean failure on invalid checkpoint id");

        // kernel(context / inspect / tighten_approval / configure) & script
        var ctxLog = new KernelEventLog();
        ctxLog.Append(new("model-request")
        {
            Request = new("resp-1", "pref", 100_000, [new("system", "系统", 1000)])
        });
        ctxLog.Append(new("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "", Usage: new(20_000, 500, CacheReadTokens: 15_000)) { EntryId = "resp-1" }));
        await using var catalog = new ScriptCatalog(ws, data, new(() => ModelGrant.All, ModelGrant.All), ctxLog, () => new());
        var perms = new KernelPermissions(ApprovalLevel.Automatic);
        var authority = new ModelAuthority(() => ModelGrant.All, ModelGrant.All);
        var kernelTool = KernelCapability.For(ctxLog, perms, authority, () => new PureCSharpAgentEngine(), catalog, () => 0.85);
        checks.Check(kernelTool.Descriptor.PlanSafe && kernelTool.Descriptor.MaxResultChars == 32 * 1024 &&
                     KernelCapability.IsReadOnlyCall(new("ki0", "kernel", """{"action":"inspect"}""")) &&
                     KernelCapability.IsReadOnlyCall(new("kc0", "kernel", """{"action":"context"}""")) &&
                     !KernelCapability.IsReadOnlyCall(new("ka0", "kernel", """{"action":"tighten_approval","level":"Human"}""")),
            "kernel descriptor has 32K cap and marks inspect/context as read-only");
        var ctxRes = await kernelTool.Execute(new("cr1", "kernel", """{"action":"context"}"""), default);
        using (var doc = JsonDocument.Parse(ctxRes.Content))
        {
            var r = doc.RootElement;
            checks.Equal(100_000L, r.GetProperty("capacityTokens").GetInt64(), "kernel(context) capacityTokens");
            checks.Equal(80_000L, r.GetProperty("remainingTokens").GetInt64(), "kernel(context) remainingTokens");
            checks.Equal(85_000L, r.GetProperty("compactionTargetTokens").GetInt64(), "kernel(context) compactionTargetTokens");
            checks.Equal(65_000L, r.GetProperty("tokensUntilCompaction").GetInt64(), "kernel(context) tokensUntilCompaction");
            checks.Equal(0.75, r.GetProperty("cacheHitRate").GetDouble(), "kernel(context) cacheHitRate");
        }

        var inspectRes = await kernelTool.Execute(new("ki", "kernel", """{"action":"inspect"}"""), default);
        using (var doc = JsonDocument.Parse(inspectRes.Content))
        {
            checks.Equal(80_000L, doc.RootElement.GetProperty("context").GetProperty("remainingTokens").GetInt64(),
                "kernel(inspect) includes context.remainingTokens");
        }
        // kernel is reserved in ScriptCatalog
        var scriptTool = catalog.Tool();
        await checks.ThrowsAsync<InvalidDataException>(() => scriptTool.Execute(new("pm", "script",
            """{"action":"mount","tool":{"name":"kernel","description":"x","parameters":{"type":"object"},"language":"json","source":"{\"constant\":true}"}}"""), default),
            "kernel cannot be shadowed by dynamic script tool");

        // ScriptCatalog returns clean tool error results (not unhandled exceptions) for unknown action/missing script name
        var listScripts = await scriptTool.Execute(new("sa_list", "script", """{"action":"list"}"""), default);
        var badScriptAction = await scriptTool.Execute(new("sa0", "script", """{"action":"unknown_action"}"""), default);
        var missingScriptCall = await scriptTool.Execute(new("sa1", "script", """{"action":"call","name":"nope"}"""), default);
        var missingNameCall = await scriptTool.Execute(new("sa2", "script", """{"action":"call"}"""), default);
        checks.Check(listScripts.Success &&
                     scriptTool.Descriptor.PlanSafeFor(new("sa_list0", "script", "{}")) &&
                     !badScriptAction.Success && badScriptAction.Content.Contains("未知 action") &&
                     !missingScriptCall.Success && missingScriptCall.Content.Contains("未找到") &&
                     !missingNameCall.Success && missingNameCall.Content.Contains("'name'"),
            "ScriptCatalog supports read-only list and returns clean PureToolResult errors on bad action or missing script");

        // kernel(tighten_approval) & kernel(configure) clean error handling
        checks.Check(!(await kernelTool.Execute(new("at1", "kernel", """{"action":"tighten_approval","level":"Bogus"}"""), default)).Success,
            "kernel(tighten_approval) rejects invalid level cleanly");
        checks.Check(!(await kernelTool.Execute(new("kc1", "kernel", """{"action":"configure","setting":"timeout","value":"abc"}"""), default)).Success,
            "kernel(configure) rejects wrong value type cleanly without throwing");

        // McpGateway hard limit preserves 80K for recall, caps > 512K safely, rejects non-object arguments
        var capHard = typeof(McpGatewayDispatcher).GetMethod("CapHardLimit", BindingFlags.Static | BindingFlags.NonPublic)!;
        var hardLimit = (int)typeof(McpGatewayDispatcher).GetField("HardResultLimitChars", BindingFlags.Static | BindingFlags.NonPublic)!.GetRawConstantValue()!;
        var payload80k = new string('m', 80 * 1024);
        checks.Equal(payload80k.Length, ((string)capHard.Invoke(null, [payload80k])!).Length,
            "McpGateway preserves 80K output for event log / recall instead of chopping at 64K");
        var overHard = string.Concat(Enumerable.Repeat("😀", hardLimit / 2 + 100));
        var cappedHard = (string)capHard.Invoke(null, [overHard])!;
        checks.Check(cappedHard.Contains("硬上限") && !HasUnpairedSurrogate(cappedHard),
            "McpGateway CapHardLimit truncates >512K without splitting surrogate pairs");
        await using var emptyMcp = McpManager.Create([]);
        var mcpGw = new McpGatewayDispatcher(d, emptyMcp);
        var badArgs = await mcpGw.DispatchAsync(new("m1", "mcp", """{"action":"call","server":"s","tool":"t","arguments":[1,2]}"""));
        checks.Check(!badArgs.Success && badArgs.Content.Contains("JSON 对象"), "mcp call rejects array arguments");

        // SkillRegistry trims name & avoids dangling colon when no skills exist
        var discoveredSkills = SkillRegistry.Discover(ws, Path.Combine(root, "empty-home"));
        var missingSkill = await discoveredSkills.DispatchAsync(new("sk1", "skill", """{"name":"  nope  "}"""));
        checks.Check(!missingSkill.Success && missingSkill.Content.Contains("'nope'", StringComparison.Ordinal),
            "SkillRegistry trims requested skill name: " + missingSkill.Content);
        var trulyEmptySkills = SkillRegistry.Empty();
        var emptyMissing = await trulyEmptySkills.DispatchAsync(new("sk2", "skill", """{"name":"nope"}"""));
        checks.Check(!emptyMissing.Success && emptyMissing.Content.Contains("当前没有可加载的技能", StringComparison.Ordinal) &&
                     !emptyMissing.Content.Contains("可用：。", StringComparison.Ordinal),
            "SkillRegistry reports missing skill without dangling colon when zero skills exist: " + emptyMissing.Content);
    }

    private static async Task TestBatchReadListAndParallelCapabilitiesAsync(Checks checks, string root)
    {
        var ws = Path.Combine(root, "batch-parallel");
        Directory.CreateDirectory(Path.Combine(ws, "dirA"));
        Directory.CreateDirectory(Path.Combine(ws, "dirB"));
        await File.WriteAllTextAsync(Path.Combine(ws, "a.txt"), "alpha-1\nalpha-2\nalpha-3", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(ws, "b.txt"), "beta-1\nbeta-2\nbeta-3\nbeta-4", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(ws, "c.txt"), "gamma-1\ngamma-2\ngamma-3", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(ws, "secret.env"), "API_KEY=topsecret", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(ws, "dirA", "one.cs"), "// 1", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(ws, "dirB", "two.cs"), "// 2", Encoding.UTF8);

        var d = new ProductionToolDispatcher(ws);

        // 1. read_file batch files[] (mixed string + selector + object) preserves order and supports partial failure.
        var batchRead = await Call(d, "read_file", new
        {
            files = new object[]
            {
                "a.txt",
                "b.txt:2-3",
                new { path = "c.txt", offset = 2, limit = 1 },
                "missing.txt"
            }
        });
        checks.Check(batchRead.Success &&
                     batchRead.Content.Contains("[批量读取 4 个文件（成功 3，失败 1）]", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("=== a.txt ===", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("alpha-1", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("=== b.txt:2-3 ===", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("2\tbeta-2", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("3\tbeta-3", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("2\tgamma-2", StringComparison.Ordinal) &&
                     batchRead.Content.Contains("=== missing.txt [失败] ===", StringComparison.Ordinal),
            "read_file batch files[] reads mixed selectors/objects in order with partial error reporting: " + batchRead.Content);

        var orderA = batchRead.Content.IndexOf("=== a.txt ===", StringComparison.Ordinal);
        var orderB = batchRead.Content.IndexOf("=== b.txt:2-3 ===", StringComparison.Ordinal);
        var orderC = batchRead.Content.IndexOf("=== c.txt ===", StringComparison.Ordinal);
        checks.Check(orderA >= 0 && orderB > orderA && orderC > orderB, "batch read_file preserves exact input order");

        var aliasRead = await Call(d, "read_file", new { paths = new[] { "a.txt", "c.txt" } });
        checks.Check(aliasRead.Success && aliasRead.Content.Contains("alpha-1") && aliasRead.Content.Contains("gamma-1"),
            "read_file accepts paths[] alias");

        var allFailRead = await Call(d, "read_file", new { files = new[] { "no1.txt", "no2.txt" } });
        checks.Check(!allFailRead.Success, "read_file batch returns Success=false when all items fail");

        var conflictArgs = await Call(d, "read_file", new { path = "a.txt", files = new[] { "b.txt" } });
        checks.Check(!conflictArgs.Success, "read_file rejects simultaneous path and files[]");

        // 2. read_file & list_dir CustomClaims produce per-path Read claims (and security evaluator checks every element).
        var readDesc = ProductionToolDispatcher.Describe("read_file");
        var readClaims = readDesc.Claims(new PureToolCall("rc1", "read_file", """{"files":["a.txt:1-2","b.txt"]}"""), ws);
        checks.Equal(2, readClaims.Count, "read_file CustomClaims produces one Read claim per file");
        checks.Check(readClaims.All(c => c.Access == ResourceAccess.Read), "read_file claims are all ResourceAccess.Read");

        var secDir = Directory.CreateDirectory(Path.Combine(root, "batch-sec")).FullName;
        var secStore = new SecurityPolicyStore(secDir);
        secStore.Update(s => s with
        {
            Enabled = true,
            FileRules = [new FileSecurityRule("**/*.env", Read: SecurityAction.Deny, Write: SecurityAction.Deny)]
        });
        var evaluator = new SecurityPolicyEvaluator(secStore, ws) { Describe = ProductionToolDispatcher.Describe };
        var blockedBatchRead = evaluator.Evaluate(new PureToolCall("sr1", "read_file", """{"files":["a.txt","secret.env"]}"""));
        checks.Equal(SecurityAction.Deny, blockedBatchRead.Action, "SecurityPolicyEvaluator denies batch read_file containing denied .env file");

        // 3. list_dir batch paths[] lists multiple directories concurrently and preserves order.
        var batchList = await Call(d, "list_dir", new { paths = new[] { "dirA", "dirB" } });
        checks.Check(batchList.Success &&
                     batchList.Content.Contains("=== dirA ===", StringComparison.Ordinal) &&
                     batchList.Content.Contains("[FILE] one.cs", StringComparison.Ordinal) &&
                     batchList.Content.Contains("=== dirB ===", StringComparison.Ordinal) &&
                     batchList.Content.Contains("[FILE] two.cs", StringComparison.Ordinal),
            "list_dir batch paths[] returns ordered directory sections: " + batchList.Content);
        var listClaims = ProductionToolDispatcher.Describe("list_dir").Claims(
            new PureToolCall("lc1", "list_dir", """{"paths":["dirA","dirB"]}"""), ws);
        checks.Equal(2, listClaims.Count, "list_dir CustomClaims produces one Read claim per directory");

        // 4. Parallel capability claims: workspace(list/diff), kernel(read-only), skill, mcp, script, update_plan.
        var scheduler = new ResourceScheduler();
        bool Conflicts(CapabilityDescriptor leftDesc, PureToolCall leftCall, CapabilityDescriptor rightDesc, PureToolCall rightCall) =>
            leftDesc.Claims(leftCall, ws).Any(x => rightDesc.Claims(rightCall, ws).Any(y => scheduler.Conflicts(x, y)));

        var readCallA = new PureToolCall("rA", "read_file", """{"path":"a.txt"}""");
        var wsTimeline = WorkspaceTimeline.Unavailable(new KernelEventLog(), "test");
        var wsDesc = wsTimeline.Tools().First(t => t.Descriptor.Name == "workspace").Descriptor;
        checks.Check(!Conflicts(wsDesc, new("w1", "workspace", """{"action":"list"}"""), readDesc, readCallA),
            "workspace(list) runs in parallel with read_file");
        checks.Check(!Conflicts(wsDesc, new("w2", "workspace", """{"action":"diff"}"""), wsDesc, new("w3", "workspace", """{"action":"list"}""")),
            "workspace(diff) runs in parallel with workspace(list)");
        checks.Check(Conflicts(wsDesc, new("w4", "workspace", """{"action":"restore","id":"abc"}"""), readDesc, readCallA),
            "workspace(restore) remains a barrier against read_file");

        var kernelDesc = KernelCapability.For(new KernelEventLog()).Descriptor;
        checks.Check(!Conflicts(kernelDesc, new("k1", "kernel", """{"action":"inspect"}"""), kernelDesc, new("k2", "kernel", """{"action":"models"}""")),
            "kernel read-only actions run in parallel");
        checks.Check(Conflicts(kernelDesc, new("k3", "kernel", """{"action":"inspect"}"""), kernelDesc, new("k4", "kernel", """{"action":"configure"}""")),
            "kernel mutating action conflicts with kernel read-only action");

        var planDesc = ProductionToolDispatcher.Describe("update_plan");
        checks.Check(!Conflicts(planDesc, new("p1", "update_plan", """{"steps":[]}"""), kernelDesc, new("k5", "kernel", """{"action":"inspect"}""")),
            "update_plan runs in parallel with kernel(inspect)");

        var skillDesc = CapabilityDescriptor.External(SkillRegistry.Definition, ToolSource.Meta, "gateway:skill") with
        {
            IsReadOnlyCall = SkillRegistry.IsReadOnlyCall,
            CustomClaim = SkillRegistry.BuildClaim,
        };
        checks.Check(!Conflicts(skillDesc, new("s1", "skill", """{"action":"get","name":"foo"}"""), readDesc, readCallA),
            "skill(get) runs in parallel with read_file");
        checks.Check(!Conflicts(skillDesc, new("s2", "skill", """{"action":"upsert","name":"foo"}"""), readDesc, readCallA),
            "skill(upsert) only locks skill resource, not unrelated file reads");
        checks.Check(Conflicts(skillDesc, new("s3", "skill", """{"action":"get","name":"foo"}"""), skillDesc, new("s4", "skill", """{"action":"upsert","name":"foo"}""")),
            "skill(upsert) serializes against concurrent skill(get)");

        await using var mcpMgr = McpManager.Create([]);
        var mcpGw = new McpGatewayDispatcher(d, mcpMgr);
        var mcpDesc = mcpGw.DescribeTool("mcp")!;
        checks.Check(!Conflicts(mcpDesc, new("m1", "mcp", """{"action":"call","server":"s","tool":"t"}"""),
                                mcpDesc, new("m2", "mcp", """{"action":"call","server":"s","tool":"t2"}""")),
            "mcp(call) calls can run in parallel (governed by mcp capacity pool)");
        checks.Check(!Conflicts(mcpDesc, new("m1", "mcp", """{"action":"call","server":"s","tool":"t"}"""), readDesc, readCallA),
            "mcp(call) runs in parallel with read_file");
        checks.Check(Conflicts(mcpDesc, new("m1", "mcp", """{"action":"call","server":"s","tool":"t"}"""),
                               mcpDesc, new("m3", "mcp", """{"action":"reload"}""")),
            "mcp(reload) serializes against concurrent mcp(call)");

        var scriptData = Directory.CreateDirectory(Path.Combine(root, "par-scripts")).FullName;
        await using var scripts = new ScriptCatalog(ws, scriptData, new(() => ModelGrant.All, ModelGrant.All), new KernelEventLog(), () => new());
        var scriptDesc = scripts.Tool().Descriptor;
        checks.Check(!Conflicts(scriptDesc, new("sc1", "script", """{"action":"list"}"""), readDesc, readCallA),
            "script(list) runs in parallel with read_file");
        checks.Check(Conflicts(scriptDesc, new("sc2", "script", """{"action":"call","name":"x"}"""), readDesc, readCallA),
            "script(call) remains a barrier against read_file");

        var extDesc = CapabilityDescriptor.External(new("ext_tool", "ext", "{}"), ToolSource.Extension, "ext:test") with
        {
            CustomClaim = static (_, _) => new("spoofed", ResourceAccess.Read),
        };
        checks.Check(Conflicts(extDesc, new("e1", "ext_tool", "{}"), readDesc, readCallA),
            "untrusted extension CustomClaim is ignored and stays a barrier");

        // 5. KernelScheduler OnToolSettled fires immediately for fast parallel tool before slow sibling completes.
        var slowGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastSettled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ks = new KernelScheduler();
        var parCalls = new PureToolCall[]
        {
            new("slow", "read_file", """{"path":"a.txt"}"""),
            new("fast", "read_file", """{"path":"b.txt"}"""),
        };
        var runTask = ks.RunAsync(parCalls, _ => readDesc, ws, async (c, ct) =>
        {
            if (c.Id == "slow") await slowGate.Task.WaitAsync(ct);
            return new PureToolResult(c.Id, true, c.Id);
        }, new LoopOptions
        {
            OnToolSettled = (c, _) => { if (c.Id == "fast") fastSettled.TrySetResult(c.Id); }
        }, CancellationToken.None);

        var settledId = await fastSettled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        checks.Equal("fast", settledId, "OnToolSettled notifies fast parallel tool immediately while slow sibling is still running");
        checks.Check(!runTask.IsCompleted, "slow sibling is still running after fast tool settled");
        slowGate.SetResult();
        var settledResults = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        checks.Check(settledResults.Select(r => r.Id).SequenceEqual(["slow", "fast"]),
            "KernelScheduler preserves call order in returned results array");
    }

    private static async Task TestToolEngineeringAuditFixesAsync(Checks checks, string root)
    {
        var ws = Directory.CreateDirectory(Path.Combine(root, "audit-fixes-ws")).FullName;
        var d = new ProductionToolDispatcher(ws);

        // 1. P0 #1: glob_files slash-less basename pruning, stringified JSON array, literal [ab], filePath alias & pagination order
        Directory.CreateDirectory(Path.Combine(ws, "src", "deep"));
        Directory.CreateDirectory(Path.Combine(ws, "docs"));
        Directory.CreateDirectory(Path.Combine(ws, "sub"));
        await File.WriteAllTextAsync(Path.Combine(ws, "src", "deep", "Program.cs"), "class Program {}\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "src", "deep", "EditFileHelper.cs"), "class EditFileHelper {}\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "docs", "guide.md"), "# Guide\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "sub", "a1.txt"), "a1\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "sub", "b2.txt"), "b2\n");
        await File.WriteAllTextAsync(Path.Combine(ws, "sub", "c3.txt"), "c3\n");

        var basenameGlob = await Call(d, "glob_files", new { pattern = "Program.cs" });
        checks.Check(basenameGlob.Success && basenameGlob.Content.Contains("src/deep/Program.cs", StringComparison.Ordinal),
            "glob_files slash-less basename pattern finds nested files without false pruning: " + basenameGlob.Content);

        var prefixGlob = await Call(d, "glob_files", new { pattern = "EditFile*.cs" });
        checks.Check(prefixGlob.Success && prefixGlob.Content.Contains("src/deep/EditFileHelper.cs", StringComparison.Ordinal),
            "glob_files slash-less prefix pattern finds nested files: " + prefixGlob.Content);

        var stringifiedArrayGlob = await Call(d, "glob_files", new { pattern = """["**/*.cs","**/*.md"]""" });
        checks.Check(stringifiedArrayGlob.Success &&
                     stringifiedArrayGlob.Content.Contains("Program.cs", StringComparison.Ordinal) &&
                     stringifiedArrayGlob.Content.Contains("guide.md", StringComparison.Ordinal),
            "glob_files unpacks stringified JSON array pattern: " + stringifiedArrayGlob.Content);

        var charClassGlob = await Call(d, "glob_files", new { pattern = "[ab]*.txt" });
        checks.Check(charClassGlob.Success &&
                     charClassGlob.Content.Contains("sub/a1.txt", StringComparison.Ordinal) &&
                     charClassGlob.Content.Contains("sub/b2.txt", StringComparison.Ordinal) &&
                     !charClassGlob.Content.Contains("sub/c3.txt", StringComparison.Ordinal),
            "glob_files preserves literal bracket character-class glob: " + charClassGlob.Content);

        var aliasGlob = await Call(d, "glob_files", new { filePath = "src", pattern = "*.cs" });
        checks.Check(aliasGlob.Success && aliasGlob.Content.Contains("deep/Program.cs", StringComparison.Ordinal),
            "glob_files accepts filePath alias: " + aliasGlob.Content);

        var page1 = await Call(d, "glob_files", new { pattern = "**/*", limit = 3, offset = 0 });
        var page2 = await Call(d, "glob_files", new { pattern = "**/*", limit = 3, offset = 3 });
        static string[] ExtractGlobPaths(string output) => output
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => !l.StartsWith("[", StringComparison.Ordinal) && !l.StartsWith("找到", StringComparison.Ordinal) &&
                        !l.StartsWith("已截断", StringComparison.Ordinal) && !l.StartsWith("提示", StringComparison.Ordinal) &&
                        l.Contains('.', StringComparison.Ordinal))
            .ToArray();
        var p1Items = ExtractGlobPaths(page1.Content);
        var p2Items = ExtractGlobPaths(page2.Content);
        checks.Check(page1.Success && page2.Success && p1Items.Length == 3 && p2Items.Length == 3 &&
                     p1Items.Intersect(p2Items, StringComparer.Ordinal).Count() == 0 &&
                     p1Items.Concat(p2Items).Distinct(StringComparer.Ordinal).Count() == 6,
            "glob_files pagination preserves traversal order with zero overlap or skip across pages");

        // 2. P0 #2 & P2 #10: workspace(restore) routes through RestoreToAsync (undo checkpoint + restored event) & recall accepts from:0/to:0
        var restoreWs = Directory.CreateDirectory(Path.Combine(root, "restore-ws")).FullName;
        var restoreData = Directory.CreateDirectory(Path.Combine(root, "restore-data")).FullName;
        var restoreFile = Path.Combine(restoreWs, "state.txt");
        await File.WriteAllTextAsync(restoreFile, "v1");
        var restoreLog = new KernelEventLog();
        var sourceHistory = new RefsCheckpointHistory(restoreWs, restoreData);
        await using var restoreView = await sourceHistory.ForkAsync(new(restoreWs, restoreWs), await sourceHistory.CheckpointAsync(default), default);
        var restoreHistory = new RefsCheckpointHistory(restoreView.Root, restoreData);
        var timeline = new WorkspaceTimeline(restoreHistory, restoreLog);
        var logical = new ProductionToolDispatcher(restoreView.Root) { LogicalLeaseFactory = restoreHistory.LogicalLeaseFactory };
        async Task<string> ReadStateAsync()
        {
            var state = await restoreHistory.CheckpointAsync(default);
            using var stream = restoreHistory.Project.Store.OpenRead(new(state), "state.txt");
            using var reader = new StreamReader(stream);
            return await reader.ReadToEndAsync();
        }
        await timeline.RunTrackedAsync(new("seed-1", "write_file", "{}"),
            _ => Call(logical, "write_file", new { path = "state.txt", content = "v2" }));
        var cp1 = restoreLog.Read().First(e => e.Kind == "before").Checkpoint!;
        var edit = await Call(logical, "write_file", new { path = "state.txt", content = "v3-uncommitted" });
        checks.Check(edit.Success && await ReadStateAsync() == "v3-uncommitted", "logical edit creates a recoverable pre-restore state");
        var wsTool = timeline.Track(timeline.Tools().Single(t => t.Descriptor.Name == WorkspaceTimeline.ToolName));
        checks.Check(wsTool.Descriptor.TracksOwnCheckpoints, "workspace descriptor declares TracksOwnCheckpoints");
        var restored = await wsTool.Execute(new("w-res", "workspace", JsonSerializer.Serialize(new { action = "restore", id = cp1 })), default);
        checks.Check(restored.Success &&
                     await ReadStateAsync() == "v1" &&
                     restored.Content.Contains("撤销点：", StringComparison.Ordinal),
            "workspace(restore) restores target state and reports undo checkpoint: " + restored.Content);
        var timelineEvents = restoreLog.Read();
        var undoCheckpoint = timelineEvents.LastOrDefault(e => e.Kind == "restore-point")?.Checkpoint;
        checks.Check(undoCheckpoint is { Length: > 0 } &&
                     timelineEvents.Any(e => e.Kind == "restored" && e.Checkpoint == cp1) &&
                     timelineEvents.Count(e => e.Kind == "before") == 1,
            "workspace(restore) records restore-point + restored via RestoreToAsync without duplicate Track before-checkpoint");
        var undoResult = await wsTool.Execute(new("w-undo", "workspace", JsonSerializer.Serialize(new { action = "restore", id = undoCheckpoint })), default);
        checks.Check(undoResult.Success && await ReadStateAsync() == "v3-uncommitted" &&
                     await File.ReadAllTextAsync(restoreFile) == "v1" && !Directory.Exists(restoreView.Root),
            "workspace(restore) undo checkpoint recovers pre-restore uncommitted content");

        var recallTool = timeline.Tools().Single(t => t.Descriptor.Name == WorkspaceTimeline.RecallToolName);
        var recallZero = await recallTool.Execute(new("rc0", "recall", """{"from":0,"to":0,"last":5}"""), default);
        checks.Check(recallZero.Success && recallZero.Content.Contains("restored", StringComparison.Ordinal),
            "recall treats from:0 and to:0 as omitted instead of erroring: " + recallZero.Content);

        // 3. P0 #4: non-UTF-8 / corrupt-byte decoding never throws DecoderFallbackException in grep_search or TextFileEncoding
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        var gbkBytes = gbk.GetBytes("中文配置数据\nNEEDLE_GBK_OK\n更多中文内容\n");
        var corruptGbk = new byte[gbkBytes.Length + 4];
        Buffer.BlockCopy(gbkBytes, 0, corruptGbk, 0, gbkBytes.Length);
        corruptGbk[gbkBytes.Length] = 0x81; // invalid lone GBK lead byte before LF
        corruptGbk[gbkBytes.Length + 1] = 0x0A;
        corruptGbk[gbkBytes.Length + 2] = 0xFF;
        corruptGbk[gbkBytes.Length + 3] = 0x0A;
        var gbkPath = Path.Combine(ws, "mixed-gbk.txt");
        await File.WriteAllBytesAsync(gbkPath, corruptGbk);
        var gbkGrep = await Call(d, "grep_search", new { path = "mixed-gbk.txt", pattern = "NEEDLE_GBK_OK" });
        checks.Check(gbkGrep.Success && gbkGrep.Content.Contains("NEEDLE_GBK_OK", StringComparison.Ordinal),
            "grep_search scans non-UTF-8 file with stray invalid bytes without DecoderFallbackException: " + gbkGrep.Content);
        var gbkRead = await Call(d, "read_file", new { path = "mixed-gbk.txt" });
        checks.Check(gbkRead.Success && gbkRead.Content.Contains("NEEDLE_GBK_OK", StringComparison.Ordinal),
            "read_file reads non-UTF-8 file with stray invalid bytes without DecoderFallbackException: " + gbkRead.Content);

        // 4. P1 #5: grep_search negated char class [^\n], aliases, expanded type: "h", single-file anchored glob
        await File.WriteAllTextAsync(Path.Combine(ws, "src", "export.h"), "__declspec(dllexport) void foo();\nint bar = 1;\n");
        var negClassGrep = await Call(d, "grep_search", new { path = "src", pattern = @"dllexport[^\n]*foo" });
        checks.Check(negClassGrep.Success &&
                     negClassGrep.Content.Contains("export.h", StringComparison.Ordinal) &&
                     negClassGrep.Content.Contains("1: __declspec(dllexport)", StringComparison.Ordinal),
            @"grep_search allows negated char class [^\n] in single-line mode: " + negClassGrep.Content);
        var realNewlineGrep = await Call(d, "grep_search", new { path = "src", pattern = @"foo\(\);\nint" });
        checks.Check(!realNewlineGrep.Success && realNewlineGrep.Content.Contains("multiline: true", StringComparison.Ordinal),
            "grep_search still rejects literal \\n outside negated char class without multiline: true");
        var aliasGrep = await Call(d, "grep_search", new { filePath = "src", pattern = "dllexport", type = "h", max_results = 5, context = 1 });
        checks.Check(aliasGrep.Success &&
                     aliasGrep.Content.Contains("export.h", StringComparison.Ordinal) &&
                     aliasGrep.Content.Contains("int bar = 1;", StringComparison.Ordinal),
            "grep_search accepts filePath, type:h, max_results and context aliases: " + aliasGrep.Content);
        var singleAnchoredGlob = await Call(d, "grep_search", new { path = "src/export.h", pattern = "dllexport", glob = "src/*.h" });
        checks.Check(singleAnchoredGlob.Success && singleAnchoredGlob.Content.Contains("dllexport", StringComparison.Ordinal),
            "grep_search single-file target matches workspace-anchored glob: " + singleAnchoredGlob.Content);

        // 5. P1 #6: write_file filePath alias, strict-schema echo & multi-file atomic preflight
        var aliasWrite = await Call(d, "write_file", new { filePath = "alias-written.txt", content = "alias-ok\n" });
        checks.Check(aliasWrite.Success && await File.ReadAllTextAsync(Path.Combine(ws, "alias-written.txt")) == "alias-ok\n",
            "write_file accepts filePath alias");
        var echoWrite = await Call(d, "write_file", new
        {
            path = "echo.txt",
            content = "echo-body",
            files = new[] { new { path = "echo.txt", content = "echo-body" } }
        });
        checks.Check(echoWrite.Success && await File.ReadAllTextAsync(Path.Combine(ws, "echo.txt")) == "echo-body",
            "write_file accepts strict-schema top-level echo of files[0]");
        var conflictWrite = await Call(d, "write_file", new
        {
            path = "other.txt",
            content = "echo-body",
            files = new[] { new { path = "echo.txt", content = "echo-body" } }
        });
        checks.Check(!conflictWrite.Success, "write_file still rejects conflicting top-level path alongside files[]");
        await File.WriteAllTextAsync(Path.Combine(ws, "blocker-file"), "not-a-dir");
        var atomicFail = await Call(d, "write_file", new
        {
            files = new[]
            {
                new { path = "should-not-be-created.txt", content = "nope" },
                new { path = "blocker-file/child.txt", content = "impossible" },
            }
        });
        checks.Check(!atomicFail.Success && !File.Exists(Path.Combine(ws, "should-not-be-created.txt")),
            "write_file multi-file preflight aborts before writing earlier sibling files on parent-file conflict");

        // 6. P1 #7: read_file selector preservation with default limit, aliases & water-filling batch budget
        await File.WriteAllTextAsync(Path.Combine(ws, "sel.cs"), "L1\nL2\nL3\nL4\nL5\n");
        var selWithLimit = await Call(d, "read_file", new { path = "sel.cs:2-3", limit = 200 });
        checks.Check(selWithLimit.Success &&
                     selWithLimit.Content.Contains("2\tL2", StringComparison.Ordinal) &&
                     selWithLimit.Content.Contains("3\tL3", StringComparison.Ordinal) &&
                     !selWithLimit.Content.Contains("1\tL1", StringComparison.Ordinal) &&
                     !selWithLimit.Content.Contains("4\tL4", StringComparison.Ordinal),
            "read_file preserves explicit path:A-B line selector even when default limit is also passed: " + selWithLimit.Content);
        var aliasReadFile = await Call(d, "read_file", new { filePath = "sel.cs", startLine = 3, endLine = 4 });
        checks.Check(aliasReadFile.Success &&
                     aliasReadFile.Content.Contains("3\tL3", StringComparison.Ordinal) &&
                     aliasReadFile.Content.Contains("4\tL4", StringComparison.Ordinal) &&
                     !aliasReadFile.Content.Contains("2\tL2", StringComparison.Ordinal),
            "read_file accepts filePath + startLine + endLine aliases");

        var wfDir = Directory.CreateDirectory(Path.Combine(ws, "wf")).FullName;
        var batchPaths = new List<string>();
        for (var i = 0; i < 15; i++)
        {
            var rel = $"wf/tiny{i:D2}.txt";
            await File.WriteAllTextAsync(Path.Combine(ws, rel), $"tiny-{i:D2}\n");
            batchPaths.Add(rel);
        }
        var bigBody = string.Join('\n', Enumerable.Range(1, 300).Select(i => $"row-{i:D3}-" + new string('a', 60))) + "\nBIG_TAIL_MARKER\n";
        await File.WriteAllTextAsync(Path.Combine(wfDir, "big.txt"), bigBody);
        batchPaths.Add("wf/big.txt");
        var wfRead = await Call(d, "read_file", new { files = batchPaths });
        checks.Check(wfRead.Success && wfRead.Content.Contains("BIG_TAIL_MARKER", StringComparison.Ordinal) &&
                     wfRead.Content.Contains("tiny00", StringComparison.Ordinal),
            "read_file batch water-filling donates unused short-file budget to large sibling file");

        // 7. P1 #8: run_command Command/cmd aliases & ANSI stripping before truncation
        var capCmd = await Call(d, "run_command", new { Command = "echo ALIAS_CAP_OK" });
        var shortCmd = await Call(d, "run_command", new { cmd = "echo ALIAS_CMD_OK" });
        checks.Check(capCmd.Success && capCmd.Content.Contains("ALIAS_CAP_OK", StringComparison.Ordinal) &&
                     shortCmd.Success && shortCmd.Content.Contains("ALIAS_CMD_OK", StringComparison.Ordinal),
            "run_command accepts Command and cmd aliases");
        var ansiScript = "[Console]::Write(([string]::Join('', (1..1200 | ForEach-Object { \"`e[38;5;196m`e[1m`e[4mx`e[0m\" })) + \"`nANSI_TAIL_SURVIVED`n\"))";
        var ansiRes = await Call(d, "run_command", new { command = ansiScript, shell = "pwsh" });
        checks.Check(ansiRes.Success &&
                     !ansiRes.Content.Contains('\u001b') &&
                     ansiRes.Content.Contains("ANSI_TAIL_SURVIVED", StringComparison.Ordinal) &&
                     !ansiRes.Content.Contains("已省略", StringComparison.Ordinal),
            "run_command strips ANSI escapes before budget truncation so real payload survives untruncated");

        // 8. P2 #11 & #12: list_dir filePath alias & mcp upsert_server config.name fallback
        var aliasList = await Call(d, "list_dir", new { filePath = "src" });
        checks.Check(aliasList.Success && aliasList.Content.Contains("export.h", StringComparison.Ordinal),
            "list_dir accepts filePath alias");
        var mcpHome = Directory.CreateDirectory(Path.Combine(root, "mcp-home")).FullName;
        await using var mcpMgr = McpManager.LoadLive(ws, mcpHome, ws);
        var mcpGw = new McpGatewayDispatcher(d, mcpMgr) { Authority = new ModelAuthority(() => ModelGrant.Defaults, ModelGrant.All) };
        var mcpAdd = await mcpGw.DispatchAsync(new("mcp-auto", "mcp", """
            {"action":"upsert_server","scope":"session","config":{"name":"auto-named","transport":"http","url":"https://auto.example/mcp"}}
            """));
        var mcpList = await mcpGw.DispatchAsync(new("mcp-ls", "mcp", """{"action":"list_servers"}"""));
        checks.Check(mcpAdd.Success && mcpList.Success && mcpList.Content.Contains("auto-named", StringComparison.Ordinal),
            "mcp upsert_server falls back to config.name when top-level server is omitted: " + mcpAdd.Content);
    }

    private static Task<PureToolResult> Call(ProductionToolDispatcher dispatcher, string tool, object args) =>
        dispatcher.DispatchAsync(new PureToolCall(Guid.NewGuid().ToString("N"), tool, JsonSerializer.Serialize(args)));

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }
        return false;
    }

    private sealed class ScriptedModel(IReadOnlyList<PureToolCall> calls) : IPureModelClient
    {
        private int _step;
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(++_step == 1 ? PureModelResponse.FromToolCalls(calls) : PureModelResponse.FromText("done"));
    }

    private sealed class InlineDispatcher(Func<PureToolCall, CancellationToken, Task<PureToolResult>> fn) : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) => fn(call, cancellationToken);
    }
}
