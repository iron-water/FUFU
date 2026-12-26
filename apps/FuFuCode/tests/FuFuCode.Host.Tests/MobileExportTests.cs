using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;

namespace FuFuCode.Host.Tests;

internal static class MobileExportTests
{
    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("mobile-export-");
        static void Check(bool ok, string label)
        {
            if (!ok) throw new InvalidOperationException(label);
            Console.WriteLine("PASS export " + label);
        }
        static async Task Reject<T>(Task<string> operation, string label) where T : Exception
        {
            try { await operation; }
            catch (T) { Check(true, label); return; }
            throw new InvalidOperationException("Expected rejection: " + label);
        }
        try
        {
            var layout = new AppDataLayout(Path.Combine(root.FullName, "isolated"));
            await using var service = new BrowserRelaySessionService(layout);
            var project = service.Metadata.GetOrCreateProject(root.CreateSubdirectory("project").FullName);
            var id = service.Metadata.CreateSession(project, "journal").Id;
            var other = service.Metadata.CreateSession(project, "empty").Id;
            var file = NativeSessionFactory.SessionFilePath(layout, project.Id, id);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            service.Metadata.UpdateSessionFile(id, file);
            var dir = Directory.CreateDirectory(file + ".assets");
            var path = Path.Combine(dir.FullName, "note.png");
            byte[] content = [0, 1, 2, 3, 4, 5, 6];
            File.WriteAllBytes(path, content);
            File.WriteAllText(Path.Combine(dir.FullName, "unlisted.txt"), "not an attachment");
            var journal = new KernelEventLog();
            journal.Bind(file);
            journal.Append(new("message", new(PureAgentRole.User, "first", Images: [new("", "image/png", path)])));
            journal.Append(new("message", new(PureAgentRole.Assistant, "second")));
            var original = File.ReadAllBytes(file);
            Task<string> Page(long after) => service.ExportEventsJsonAsync(id, after, 1, default);
            Task<string> Chunk(string name, long offset = 0, int count = 3) => service.ExportAssetJsonAsync(id, name, offset, count, default);
            var page = JsonSerializer.Deserialize<JsonElement>(await Page(0));
            Check(page.GetProperty("hasMore").GetBoolean() && page.GetProperty("next").GetInt64() == 1 &&
                page.GetProperty("events")[0].GetProperty("Sequence").GetInt64() == 1, "cursor is exclusive, limited and contiguous");
            Check(page.GetProperty("assets")[0].GetString() == "note.png" && !page.ToString().Contains(root.Name), "only relative referenced image names");
            var last = JsonSerializer.Deserialize<JsonElement>(await Page(1));
            Check(last.GetProperty("next").GetInt64() == 2 && !last.GetProperty("hasMore").GetBoolean() &&
                last.GetProperty("assets").GetArrayLength() == 0, "last page does not repeat older images");
            Check(JsonSerializer.Deserialize<JsonElement>(await Page(2)).GetProperty("events").GetArrayLength() == 0, "caught up");
            var chunk = JsonSerializer.Deserialize<JsonElement>(await Chunk("note.png", 2));
            Check(chunk.GetProperty("data").GetBytesFromBase64().SequenceEqual(content[2..5]) &&
                chunk.GetProperty("next").GetInt64() == 5 && chunk.GetProperty("total").GetInt64() == content.Length, "asset offset and cursor");
            await Reject<UnauthorizedAccessException>(Chunk("unlisted.txt"), "unreferenced file");
            await Reject<UnauthorizedAccessException>(service.ExportAssetJsonAsync(other, "note.png", 0, 3, default), "cross-session reference");
            foreach (var name in new[] { "..", "../note.png", "d\\note.png", "note.png:stream", "file.", "CON" })
                await Reject<ArgumentException>(Chunk(name), "invalid leaf " + name);
            await Reject<ArgumentOutOfRangeException>(Chunk("note.png", 99), "past EOF");
            await Reject<ArgumentOutOfRangeException>(Page(-1), "negative journal cursor");
            await Reject<OperationCanceledException>(service.ExportEventsJsonAsync(id, 0, 1, new CancellationToken(true)), "cancelled");
            Check(File.ReadAllBytes(file).SequenceEqual(original), "successful export is read only");
            var external = Path.Combine(root.FullName, "separate.bin");
            File.WriteAllBytes(external, [99]);
            File.Delete(path);
            try
            {
                File.CreateSymbolicLink(path, external);
                await Reject<UnauthorizedAccessException>(Chunk("note.png"), "symlink target");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
            { Console.WriteLine("SKIP symbolic link creation unsupported on this host"); }
            File.AppendAllText(file, "{\"Kind\":");
            var broken = File.ReadAllBytes(file);
            await Reject<JsonException>(Page(0), "damaged journal rejected without binding");
            Check(File.ReadAllBytes(file).SequenceEqual(broken) && !Directory.EnumerateFiles(Path.GetDirectoryName(file)!, "*.bak").Any(),
                "no repair, backup or writes on export");
        }
        finally { root.Delete(true); }

        await using var fixture = await Fixture.CreateAsync();
        await using var desktop = await fixture.ConnectAsync("desktop");
        var liveId = (await fixture.CreateSessionAsync(desktop)).Id;
        var hub = fixture.Runtime.Hub;
        var active = hub.FindLive(liveId)!.Session;
        var log = (KernelEventLog)((NativeCSharpChatSession)active.Chat).KernelEvents!;
        await using var relay = new BrowserRelaySessionService(fixture.Layout, hub.Manager,
            hostSessionResolver: id => hub.FindLive(id)?.Session);
        byte[] body = [12, 26, 81, 33];
        var pending = log.Append(new("message", new(PureAgentRole.User, "with image",
            Images: [new(Convert.ToBase64String(body), "image/png")])));
        var livePage = await relay.ExportEventsJsonAsync(liveId, pending.Sequence - 1, 1, default);
        var asset = JsonSerializer.Deserialize<JsonElement>(livePage).GetProperty("assets")[0].GetString()!;
        var liveChunk = JsonSerializer.Deserialize<JsonElement>(await relay.ExportAssetJsonAsync(liveId, asset, 0, 20, default));
        Check(liveChunk.GetProperty("data").GetBytesFromBase64().SequenceEqual(body), "live inline image exported as stored asset");
        relay.HostSessionResolver = null;
        Check(await relay.ExportEventsJsonAsync(liveId, pending.Sequence - 1, 1, default) == livePage,
            "metadata and live lookup return identical persisted image references");
    }
}
