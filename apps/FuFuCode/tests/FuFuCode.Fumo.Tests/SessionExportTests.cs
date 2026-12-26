using global::Fumo.Kernel;
using System.Net.Sockets;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class SessionExportTests
{
    public static Task RunAsync(Checks checks)
    {
        var dir = TestTemp.Create("session-export");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(dir, "sessions")).FullName;
            var volume = Path.GetPathRoot(root)!;
            checks.Check(PlatformFs.TrimEndSeparators(volume) == volume && PlatformFs.IsSubPathOf(root, volume),
                "绝对卷根不能退化为进程的当前工作目录");
            var deep = Directory.CreateDirectory(Path.Combine(root, new string('a', 126), new string('b', 126))).FullName;
            var longFile = Path.Combine(deep, "deep.jsonl");
            File.WriteAllText(longFile, "");
            var empty = Parse(SessionExport.EventsJson(root, longFile, null, 0, 1, default));
            checks.Equal(0, empty.GetProperty("events").GetArrayLength(), "超过 260 字符的会话可安全打开");
            Disk(checks, root);
            Memory(checks, root);
            Boundaries(checks, root, dir);
        }
        finally { TestTemp.Delete(dir); }
        return Task.CompletedTask;
    }

    private static JsonElement Parse(string json) => JsonSerializer.Deserialize<JsonElement>(json);

    private static void Disk(Checks checks, string root)
    {
        var file = Path.Combine(root, "p", "fumo", "journal.jsonl");
        var log = new KernelEventLog();
        log.Bind(file);
        byte[] bytes = [0, 2, 4, 6, 8];
        var inline = new PureImageAttachment(Convert.ToBase64String(bytes), "image/png");
        log.Append(new("message", new(PureAgentRole.User, "first", Images: [inline, inline])));
        log.Append(new("result", Result: new("call", true, "original") { ExitCode = 3 }));
        var original = File.ReadAllBytes(file);
        string Page(long after, KernelEventLog? live) => SessionExport.EventsJson(root, file, live, after, 1, default);
        JsonElement Chunk(string name, long offset, int count) => Parse(SessionExport.AssetJson(root, file, log, name, offset, count, default));
        var first = Page(0, log);
        checks.Equal(Page(0, null), first, "落盘会话在线和离线的附件引用一致");
        var page = Parse(first);
        var leaf = page.GetProperty("assets").EnumerateArray().Single().GetString()!;
        var entry = page.GetProperty("events")[0];
        var image = entry.GetProperty("Message").GetProperty("Images")[0];
        checks.Check(page.GetProperty("after").GetInt64() == 0 && page.GetProperty("next").GetInt64() == 1 &&
            page.GetProperty("hasMore").GetBoolean() && entry.GetProperty("Sequence").GetInt64() == 1 &&
            image.GetProperty("FilePath").GetString() == leaf && image.GetProperty("Base64Data").GetString() == "" &&
            !first.Contains(Path.GetFileName(Path.GetDirectoryName(root)!), StringComparison.Ordinal),
            "事件属性保留大小写，内联图使用去重后的落盘叶名");
        var last = Parse(Page(1, log));
        checks.Check(!last.GetProperty("hasMore").GetBoolean() && last.GetProperty("assets").GetArrayLength() == 0 &&
            last.GetProperty("events")[0].GetProperty("Result").GetProperty("Content").GetString() == "original",
            "按序号翻页读取完整落盘结果，不重复上页图片");
        var caught = Parse(Page(long.MaxValue, null));
        checks.Check(caught.GetProperty("events").GetArrayLength() == 0 && caught.GetProperty("next").GetInt64() == long.MaxValue,
            "追平及超长游标返回原游标");
        var part = Chunk(leaf, 1, 3);
        checks.Check(part.GetProperty("name").GetString() == leaf && part.GetProperty("offset").GetInt64() == 1 &&
            part.GetProperty("total").GetInt64() == bytes.Length && part.GetProperty("next").GetInt64() == 4 &&
            part.GetProperty("data").GetBytesFromBase64().SequenceEqual(bytes[1..4]), "资产偏移以原字节计");
        checks.Equal("", Chunk(leaf, bytes.Length, 2).GetProperty("data").GetString(), "文件末尾可读取空分片");
        checks.Throws<ArgumentOutOfRangeException>(() => Chunk(leaf, 6, 1), "拒绝越过文件末尾");
        checks.Throws<ArgumentOutOfRangeException>(() => Chunk(leaf, 0, 0), "拒绝空分片请求");
        checks.Throws<ArgumentOutOfRangeException>(() => Page(-1, log), "拒绝负游标");
        checks.Throws<OperationCanceledException>(() => SessionExport.AssetJson(root, file, log, leaf, 0, 1, new(true)), "附件导出响应取消");
        File.WriteAllText(Path.Combine(file + ".assets", "private.txt"), "unlisted");
        checks.Throws<UnauthorizedAccessException>(() => Chunk("private.txt", 0, 1), "拒绝未被引用的同目录文件");
        checks.Throws<UnauthorizedAccessException>(() => SessionExport.AssetJson(root, Path.Combine(root, "other.jsonl"), null,
            leaf, 0, 1, default), "其他会话没有同一资产的读取权");
        checks.Check(File.ReadAllBytes(file).SequenceEqual(original), "导出不修改原日志");
        File.AppendAllText(file, "{\"Kind\":");
        var damaged = File.ReadAllBytes(file);
        checks.Throws<JsonException>(() => Page(0, log), "损坏尾行不回退内存");
        checks.Throws<JsonException>(() => Chunk(leaf, 0, 1), "资产授权也校验完整日志");
        checks.Check(File.ReadAllBytes(file).SequenceEqual(damaged) &&
            !Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.bak").Any(), "读取坏日志不修复也不创建备份");
    }

    private static void Memory(Checks checks, string root)
    {
        var file = Path.Combine(root, "memory.jsonl");
        var assets = Directory.CreateDirectory(file + ".assets").FullName;
        var log = new KernelEventLog();
        PureImageAttachment Image(string leaf) => new("", "image/png", Path.Combine(assets, leaf));
        foreach (var name in new[] { "a.png", "b.png", "c.png", "d.png" }) File.WriteAllBytes(Path.Combine(assets, name), [42]);
        var external = Path.Combine(root, "outside.png");
        log.Append(new("message", new(PureAgentRole.User, "text", Images: [Image("a.png"), new("", "image/png", external)]),
            Result: new("1", true, "result") { Images = [Image("b.png")] })
        {
            Inbound = new("in", "peer", "hello") { Images = [Image("c.png")] },
            View = [new(PureAgentRole.Assistant, "view", Images: [Image("d.png"), Image("a.png")])],
        });
        for (var n = 0; n < 200; n++) log.Append(new("tick"));
        var json = SessionExport.EventsJson(root, file, log, 0, int.MaxValue, default);
        var page = Parse(json);
        checks.Check(page.GetProperty("events").GetArrayLength() == 200 && page.GetProperty("hasMore").GetBoolean() &&
            page.GetProperty("assets").EnumerateArray().Select(a => a.GetString()).SequenceEqual(["a.png", "b.png", "c.png", "d.png"]) &&
            !json.Contains("outside.png", StringComparison.Ordinal) && !File.Exists(file), "纯内存最多 200 条，四类图片去重并剥离外部路径");
        checks.Equal(external, log.ReadFull()[0].Message!.Images![1].FilePath, "脱敏不修改内存事件");
        foreach (var name in new[] { "a.png", "b.png", "c.png", "d.png" })
            checks.Equal(42, (int)Parse(SessionExport.AssetJson(root, file, log, name, 0, 1, default)).GetProperty("data").GetBytesFromBase64()[0],
                "按四种图片位置核对读取权 " + name);
        using (var stream = File.OpenWrite(Path.Combine(assets, "a.png"))) stream.SetLength(4 * 1024 * 1024 + 1);
        var large = Parse(SessionExport.AssetJson(root, file, log, "a.png", 0, int.MaxValue, default));
        checks.Equal(4 * 1024 * 1024L, large.GetProperty("next").GetInt64(), "资产每片最多 4 MiB");
        var big = new KernelEventLog();
        big.Append(new("large", Detail: new string('x', 7 * 1024 * 1024)));
        checks.Throws<InvalidOperationException>(() => SessionExport.EventsJson(root, file, big, 0, 1, default), "拒绝超过 7 MiB 的单条事件");
    }

    private static void Boundaries(Checks checks, string root, string dir)
    {
        var file = Path.Combine(root, "bounds.jsonl");
        var log = new KernelEventLog();
        log.Append(new("message", new(PureAgentRole.User, "test", Images: [new("", "image/png", "note.png")])));
        string Page(string path) => SessionExport.EventsJson(root, path, log, 0, 1, default);
        string Chunk(string name) => SessionExport.AssetJson(root, file, log, name, 0, 10, default);
        checks.Throws<ArgumentException>(() => Page("relative.jsonl"), "拒绝相对日志路径");
        checks.Throws<ArgumentException>(() => Page(Path.Combine(root, "config.json")), "拒绝非日志文件");
        checks.Throws<UnauthorizedAccessException>(() => Page(Path.Combine(dir, "sessions-other", "escape.jsonl")), "拒绝相似前缀目录");
        checks.Throws<OperationCanceledException>(() => SessionExport.EventsJson(root, file, log, 0, 1, new(true)), "事件导出响应取消");
        foreach (var leaf in new[] { "", ".", "..", "../x", "x/y", "x\\y", "x:stream", "CON", "LPT4.txt", "aux .txt", "end.", "end ", "x\0" })
            checks.Throws<ArgumentException>(() => Chunk(leaf), "拒绝非法资产叶名");
        var assets = Directory.CreateDirectory(file + ".assets").FullName;
        var note = Path.Combine(assets, "note.png");
        Directory.CreateDirectory(note);
        checks.Throws<UnauthorizedAccessException>(() => Chunk("note.png"), "目录不能作为附件");
        Directory.Delete(note);
        if (OperatingSystem.IsLinux())
        {
            // The absolute test directory plus .jsonl.assets can exceed sockaddr_un.sun_path.
            // Bind a short name first, then rename the socket inode into place on the same volume.
            var shortName = Path.Combine(Path.GetTempPath(), "sx-" + Guid.NewGuid().ToString("N"));
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(shortName));
            File.Move(shortName, note);
            try
            {
                checks.Throws<UnauthorizedAccessException>(() => Chunk("note.png"), "拒绝 Unix 套接字附件");
                checks.Equal(0, Parse(Page(file)).GetProperty("assets").GetArrayLength(), "特殊文件不列入可用附件");
            }
            finally { File.Delete(note); }
        }
        var outside = Path.Combine(dir, "elsewhere.jsonl");
        File.WriteAllText(outside, "external");
        File.CreateHardLink(note, outside);
        checks.Throws<UnauthorizedAccessException>(() => Chunk("note.png"), "拒绝与其他文件共享内容的硬链接附件");
        checks.Equal(0, Parse(Page(file)).GetProperty("assets").GetArrayLength(), "硬链接不出现在下载清单中");
        File.Delete(note);
        File.CreateHardLink(file, outside);
        checks.Throws<UnauthorizedAccessException>(() => Page(file), "拒绝硬链接形式的会话日志");
        File.Delete(file);
        try { File.CreateSymbolicLink(note, outside); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Console.WriteLine("SKIP session-export symbolic links unavailable on this host");
            return;
        }
        checks.Throws<UnauthorizedAccessException>(() => Chunk("note.png"), "拒绝附件链接");
        checks.Equal(0, Parse(Page(file)).GetProperty("assets").GetArrayLength(), "链接附件不出现在下载清单中");
        File.Delete(note);
        Directory.Delete(assets);
        Directory.CreateSymbolicLink(assets, dir);
        checks.Throws<UnauthorizedAccessException>(() => Chunk("note.png"), "拒绝资产祖先目录链接");
        Directory.Delete(assets);
        File.CreateSymbolicLink(file, Path.Combine(dir, "missing.jsonl"));
        checks.Throws<UnauthorizedAccessException>(() => Page(file), "悬空日志链接不能回退内存");
        File.Delete(file);
        var linked = Path.Combine(root, "linked");
        Directory.CreateSymbolicLink(linked, dir);
        checks.Throws<UnauthorizedAccessException>(() => Page(Path.Combine(linked, "elsewhere.jsonl")), "拒绝日志祖先目录链接");
        checks.Throws<UnauthorizedAccessException>(() => SessionExport.EventsJson(linked, Path.Combine(linked, "elsewhere.jsonl"),
            null, 0, 1, default), "拒绝链接形式的会话根");
        Directory.Delete(linked);
    }
}
