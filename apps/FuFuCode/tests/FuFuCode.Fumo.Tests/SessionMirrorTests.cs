using global::Fumo.Kernel;
using System.Security.Cryptography;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class SessionMirrorTests
{
    private const string Host = "host-A", Session = "alpha";
    private static readonly byte[] Body = [1, 3, 5, 7, 9];
    private static KernelEvent Entry(long sequence, string text = "message", string? asset = null) =>
        new KernelEvent("message", new(PureAgentRole.User, text, Images: asset is null ? null : [Image(asset)]))
            { Sequence = sequence, Generation = 1 };
    private static PureImageAttachment Image(string name) => new("", "image/png", name)
        { AttachmentId = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Body)) };
    private static JsonElement Page(long after, KernelEvent[] events, bool more = false, params string[] assets) =>
        JsonSerializer.SerializeToElement(new { after, next = after + events.Length, hasMore = more, events, assets });
    private static JsonElement Chunk(string name, int offset, int total, byte[] bytes) =>
        JsonSerializer.SerializeToElement(new { name, offset, total, next = offset + bytes.Length, data = bytes });

    private sealed class Relay(params KernelEvent[] entries)
    {
        internal KernelEvent[] Journal = entries;
        internal int Downloads;
        internal readonly List<(long After, int Limit)> Pages = [];
        internal bool Disconnect;
        internal Task<JsonElement> Request(string method, object args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var p = JsonSerializer.SerializeToElement(args);
            if (p.GetProperty("sessionId").GetString() != Session) throw new InvalidOperationException("wrong session id");
            if (method == "session.events")
            {
                var after = p.GetProperty("after").GetInt64();
                var limit = p.GetProperty("limit").GetInt32();
                if (limit is <= 0 or > 200) throw new InvalidOperationException("invalid limit");
                Pages.Add((after, limit));
                if (after >= Journal.Length) return Task.FromResult(Page(after, []));
                var e = Journal[(int)after];
                var leaf = e.Message?.Images?[0].FilePath ?? e.Result?.Images?[0].FilePath ??
                           e.Inbound?.Images?[0].FilePath ?? e.View?[0].Images?[0].FilePath;
                return Task.FromResult(Page(after, [e], after + 1 < Journal.Length, leaf is null ? [] : [leaf]));
            }
            if (method != "session.asset") throw new InvalidOperationException("unexpected RPC");
            var name = p.GetProperty("name").GetString()!;
            var offset = p.GetProperty("offset").GetInt32();
            var count = p.GetProperty("count").GetInt32();
            if (count is <= 0 or > 4 * 1024 * 1024) throw new InvalidOperationException("invalid count");
            Downloads++;
            if (Disconnect && offset != 0) throw new IOException("offline");
            return Task.FromResult(Chunk(name, offset, Body.Length, Body.Skip(offset).Take(Math.Min(2, count)).ToArray()));
        }
    }

    public static async Task RunAsync(Checks checks)
    {
        var root = TestTemp.Create("session-mirror");
        try
        {
            var store = new SessionMirrorStore(root);
            checks.Check(store.ListSessions(Host).Count == 0 && store.Read(Host, Session) is null && !Directory.EnumerateFileSystemEntries(root).Any(),
                "只读枚举和查询缺失镜像不建目录");
            await ListSessionsAsync(checks, root, store);
            checks.Throws<ArgumentException>(() => store.Read(Host, "../other"), "非法会话标识在请求之前拒绝");
            var first = Entry(1, "first");
            var second = Entry(2, "with image", "preview.png");
            var relay = new Relay(first, second) { Disconnect = true };
            await checks.ThrowsAsync<IOException>(() => store.PullAsync(Host, Session, relay.Request, default), "附件断线向调用端报告");
            var offline = new SessionMirrorStore(root).Read(Host, Session)!;
            checks.Check(offline.Cursor == 1 && offline.Events.Single().Message!.Content == "first" &&
                         !Directory.EnumerateFiles(offline.AssetsDirectory).Any(), "断线只保留完整页，附件未泄漏半成品");
            relay.Disconnect = false;
            relay.Pages.Clear();
            var mirror = await store.PullAsync(Host, Session, relay.Request, default);
            checks.Check(mirror.Cursor == 2 && relay.Pages.Any(p => p.After == 1 && p.Limit > 1) &&
                         mirror.Events[1].Message!.Images![0].FilePath == "preview.png" &&
                         File.ReadAllBytes(Path.Combine(mirror.AssetsDirectory, "preview.png")).SequenceEqual(Body), "断点续拉并拼合分片，事件仍使用叶名");
            var downloads = relay.Downloads;
            var result = Entry(3) with { Result = new PureToolResult("tool", true, "ok") { Images = [Image("preview.png")] } };
            var inbound = Entry(4) with { Inbound = new KernelInbound("id", "peer", "hi") { Images = [Image("preview.png")] } };
            var view = Entry(5) with { View = [second.Message!] };
            relay.Journal = [first, second, result, inbound, view];
            await store.PullAsync(Host, Session, relay.Request, default);
            var repeated = await store.PullAsync(Host, Session, relay.Request, default);
            checks.Check(repeated.Cursor == 5 && repeated.Events.Count == 5 && relay.Downloads == downloads &&
                         repeated.Events[4].View![0].Images![0].FilePath == "preview.png", "结果、入站、视图和消息复用已校验附件，追平幂等");
            checks.Check(!Directory.EnumerateFiles(root, "*.jsonl", SearchOption.AllDirectories).Any(), "镜像没有可运行会话日志");
            var other = await store.PullAsync("host-B", Session, new Relay(Entry(1, "other")).Request, default);
            checks.Check(other.AssetsDirectory != repeated.AssetsDirectory && store.Read(Host, "beta") is null &&
                         store.Read("host-B", Session)!.Events.Single().Message!.Content == "other", "宿主与会话目录分区隔离");
            relay.Journal = [Entry(1, "changed", "replacement.png"), Entry(2, "new")];
            relay.Disconnect = true;
            await checks.ThrowsAsync<IOException>(() => store.PullAsync(Host, Session, relay.Request, default), "更换日志后新首页附件断线");
            checks.Equal(5L, store.Read(Host, Session)!.Cursor, "新日志首个完整页发布前保留旧镜像");
            relay.Disconnect = false;
            var reset = await store.PullAsync(Host, Session, relay.Request, default);
            checks.Check(reset.Cursor == 2 && reset.AssetsDirectory != repeated.AssetsDirectory &&
                         reset.Events[0].Message!.Content == "changed", "识别日志被替换，放弃旧游标");
            relay.Journal = [relay.Journal[0], Entry(2, "new-tail"), Entry(3, "extended")];
            var fork = await store.PullAsync(Host, Session, relay.Request, default);
            checks.Check(fork.Cursor == 3 && fork.Events[1].Message!.Content == "new-tail", "同首事件不同尾事件不会拼接旧日志");
            var key = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(Body))))[..24] + ".png";
            var converted = Image(key) with { AttachmentId = "sha256:" + new string('0', 64) };
            var imageEvent = Entry(1) with { Message = new PureAgentMessage(PureAgentRole.User, "transcoded", Images: [converted]) };
            await store.PullAsync("transcode", Session, new Relay(imageEvent).Request, default);
            checks.Check(store.Read("transcode", Session)!.Events[0].Message!.Images![0].FilePath == key,
                "转码图片按持久化内容键校验，保留原始附件标识");
            await InvalidResponsesAsync(checks, store);
            await ForgetAsync(checks, root, store);
            await LocalIntegrityAsync(checks, root, store);
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task ListSessionsAsync(Checks checks, string root, SessionMirrorStore store)
    {
        const string host = "listed";
        static Task<JsonElement> Fetch(string method, object args, CancellationToken token) => Task.FromResult(Page(0, []));
        var max = new string('z', 128);
        var lower = await store.PullAsync(host, "alpha", Fetch, default);
        var upper = await store.PullAsync(host, "Alpha", Fetch, default);
        await store.PullAsync(host, max, Fetch, default);
        await store.PullAsync("Listed", "private", Fetch, default);
        var restored = new SessionMirrorStore(root);
        checks.Check(restored.ListSessions(host).SequenceEqual(["Alpha", "alpha", max]) &&
                     restored.ListSessions("Listed").SequenceEqual(["private"]), "离线枚举按宿主分区，原样保留大小写和序数排序");
        checks.Throws<ArgumentException>(() => restored.ListSessions(new string('x', 513)), "宿主标识超长");
        checks.Throws<ArgumentException>(() => restored.Read(host, max + "z"), "会话标识超长");
        checks.Throws<ArgumentException>(() => restored.Read(host, "id with space"), "会话标识不能含空白字符");
        static string Index(SessionMirror state) => Path.Combine(Directory.GetParent(state.AssetsDirectory)!.Parent!.FullName, "mirror.index");
        File.Copy(Index(upper), Index(lower), overwrite: true);
        checks.Check(store.ListSessions(host).SequenceEqual(["Alpha", max]), "错置索引不会伪造重复会话");
        File.WriteAllText(Index(upper), "{");
        checks.Check(store.ListSessions(host).SequenceEqual([max]), "损坏的索引不影响其他镜像枚举");
        store.ForgetHost(host);
        checks.Check(restored.ListSessions(host).Count == 0 && restored.ListSessions("Listed").SequenceEqual(["private"]),
            "清除宿主后旧实例列表同步更新");
    }

    private static async Task InvalidResponsesAsync(Checks checks, SessionMirrorStore store)
    {
        const string bad = "bad-peer";
        var entry = Entry(1, asset: "x.png");
        var valid = Page(0, [entry], false, "x.png");
        async Task Reject(JsonElement page, string label, params JsonElement[] chunks)
        {
            var index = 0;
            await checks.ThrowsAsync<InvalidDataException>(() => store.PullAsync(bad, Session, (method, _, _) =>
                Task.FromResult(method == "session.events" ? page : chunks[index++]), default), label);
            checks.Check(store.Read(bad, Session) is null, $"{label} 不发布游标");
        }
        await Reject(Page(0, [Entry(2)]), "非连续序号");
        await Reject(Page(1, [Entry(2)]), "错误起点");
        await Reject(JsonSerializer.SerializeToElement(new { after = 0, next = 9, hasMore = false, events = new[] { Entry(1) }, assets = Array.Empty<string>() }), "错误终点");
        await Reject(Page(0, [], true), "游标停滞");
        await Reject(Page(0, Enumerable.Range(1, 201).Select(i => Entry(i)).ToArray()), "事件数量超限");
        await Reject(Page(0, [entry]), "遗漏附件清单");
        await Reject(Page(0, [Entry(1) with { Inbound = new KernelInbound("user", "peer", "text")
            { Images = [new PureImageAttachment("!!", "image/png")] } }]), "内联附件编码损坏");
        await Reject(Page(0, [Entry(1)], false, "x.png"), "事件未引用附件");
        await Reject(Page(0, [entry], false, "x.png", "x.png"), "重复附件");
        foreach (var leaf in new[] { "..", "../x", "/abs", "C:\\x", "nested\\x", "name:stream", "NUL.png", "trailing.", "a\0b" })
            await Reject(Page(0, [Entry(1, asset: leaf)], false, leaf), $"拒绝危险叶名 {leaf.Replace("\0", "NUL")}");
        await Reject(Page(0, [Entry(1) with { View = [Entry(1, asset: "../view.png").Message!] }]), "视图嵌套路径越界");
        await Reject(valid, "分片冒名", Chunk("other", 0, 1, [1]));
        await Reject(valid, "分片越序", Chunk("x.png", 1, 2, [1]));
        await Reject(valid, "分片无进展", Chunk("x.png", 0, 1, []));
        await Reject(valid, "总长度前后不一", Chunk("x.png", 0, 5, [1]), Chunk("x.png", 1, 2, [3]));
        await Reject(valid, "超大声明拒绝分配", Chunk("x.png", 0, int.MaxValue, [1]));
        await Reject(valid, "分片解码长度错误", JsonSerializer.SerializeToElement(new { name = "x.png", offset = 0, total = 5, next = 5, data = "AA==" }));
        await Reject(valid, "分片编码错误", JsonSerializer.SerializeToElement(new { name = "x.png", offset = 0, total = 5, next = 5, data = "-!" }));
        await Reject(valid, "附件摘要冲突", Chunk("x.png", 0, 5, [0, 3, 5, 7, 9]));
        const string wrongKey = "AAAAAAAAAAAAAAAAAAAAAAAA.png";
        await Reject(Page(0, [Entry(1, asset: wrongKey)], false, wrongKey), "持久图片内容键不匹配", Chunk(wrongKey, 0, 5, Body));
        var replaced = new Relay(Entry(1, "before"), Entry(2));
        await checks.ThrowsAsync<InvalidDataException>(() => store.PullAsync("swapped", Session, (method, args, token) =>
        {
            var response = replaced.Request(method, args, token);
            if (replaced.Pages.Count == 1) replaced.Journal = [Entry(1, "after"), Entry(2, "foreign")];
            return response;
        }, default), "分页请求中日志被替换");
        checks.Equal(1L, store.Read("swapped", Session)!.Cursor, "新日志后续页未拼进旧断点");
        var first = Page(0, [Entry(1)], true);
        var calls = 0;
        await checks.ThrowsAsync<InvalidDataException>(() => store.PullAsync(bad, Session, (_, _, _) =>
            Task.FromResult(calls++ == 0 ? first : Page(1, [])), default), "声明续页后返回空页");
        checks.Equal(1L, store.Read(bad, Session)!.Cursor, "拒绝错误后页仍可离线读取首个断点");
    }

    private static async Task ForgetAsync(Checks checks, string root, SessionMirrorStore store)
    {
        var suspended = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delayed = store.PullAsync(Host, "other-session", (_, _, _) => { started.SetResult(); return suspended.Task; }, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = new SessionMirrorStore(root).PullAsync(Host, Session, new Relay(Entry(1)).Request, default);
        new SessionMirrorStore(root).ForgetHost(Host);
        suspended.SetResult(Page(0, [Entry(1)]));
        await checks.ThrowsAsync<OperationCanceledException>(() => delayed, "清除宿主阻止网络响应晚到回写");
        await checks.ThrowsAsync<OperationCanceledException>(() => queued, "清除宿主阻止排队拉取回写");
        checks.Check(store.Read(Host, Session) is null && store.Read(Host, "other-session") is null &&
                     store.Read("host-B", Session)!.Cursor == 1, "清除仅影响目标宿主");
        using var cancellation = new CancellationTokenSource();
        await checks.ThrowsAsync<OperationCanceledException>(() => store.PullAsync(Host, Session, (_, _, _) =>
        {
            cancellation.Cancel();
            return Task.FromResult(Page(0, [Entry(1)]));
        }, cancellation.Token), "外部取消后不得发布返回页");
        checks.Check(store.Read(Host, Session) is null, "取消后没有已提交镜像");
        var empty = await store.PullAsync(Host, Session, new Relay().Request, default);
        checks.Check(empty.Cursor == 0 && empty.Events.Count == 0 && store.Read(Host, Session) is not null, "重新关联后可镜像空日志");
    }

    private static async Task LocalIntegrityAsync(Checks checks, string root, SessionMirrorStore store)
    {
        var snapshot = await store.PullAsync(Host, Session, new Relay(Entry(1, asset: "x.png")).Request, default);
        var page = Directory.EnumerateFiles(Directory.GetParent(snapshot.AssetsDirectory)!.FullName, "*.page").Last();
        var original = File.ReadAllBytes(page);
        File.WriteAllBytes(page, [1, 2, 3]);
        checks.Check(store.ListSessions(Host).SequenceEqual([Session]), "列表仅读取索引，无须加载历史页");
        checks.Throws<InvalidDataException>(() => store.Read(Host, Session), "本地事件页篡改被拒绝");
        File.WriteAllBytes(page, original);
        var asset = Path.Combine(snapshot.AssetsDirectory, "x.png");
        File.WriteAllBytes(asset, [0, 3, 5, 7, 9]);
        checks.Throws<InvalidDataException>(() => store.Read(Host, Session), "本地附件同长度篡改被拒绝");
        File.Delete(asset);
        checks.Throws<InvalidDataException>(() => store.Read(Host, Session), "本地附件缺失被拒绝");
        var outside = Path.Combine(root, "outside");
        File.WriteAllBytes(outside, Body);
        try { File.CreateSymbolicLink(asset, outside); }
        catch (Exception error) when (error is UnauthorizedAccessException or PlatformNotSupportedException || OperatingSystem.IsWindows() && error is IOException)
        {
            Console.WriteLine("SKIP session-mirror symbolic links unavailable on this host");
            return;
        }
        checks.Throws<InvalidDataException>(() => store.Read(Host, Session), "同摘要链接附件仍不可读取");
        store.ForgetHost(Host);
        checks.Check(File.ReadAllBytes(outside).SequenceEqual(Body), "清除镜像不跟随链接删除目标");
        var link = Path.Combine(root, "linked-root");
        var target = Directory.CreateDirectory(Path.Combine(root, "external")).FullName;
        Directory.CreateSymbolicLink(link, target);
        await checks.ThrowsAsync<InvalidDataException>(() => new SessionMirrorStore(link).PullAsync(Host, Session,
            new Relay(Entry(1)).Request, default), "拒绝经链接根发布");
        checks.Check(!Directory.EnumerateFileSystemEntries(target).Any(), "外部目录保持空白");
    }
}
