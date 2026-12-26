using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class MobilePeerHostTests
{
    private const string Device = "paired-A", Host = "phone", Session = "shared";
    private const string UnsafeText = "手机\u001b]52;c;AA\a\u009b2J\u202e\r\n--project /untrusted";

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
        Console.WriteLine("PASS mobile peer " + label);
    }

    private static async Task Reject<T>(Func<Task> operation, string label) where T : Exception
    {
        try { await operation(); }
        catch (T) { Check(true, label); return; }
        throw new InvalidOperationException("Expected rejection " + label);
    }

    public static async Task RunAsync(string root)
    {
        _ = root;
        var temp = Directory.CreateTempSubdirectory("fumo-mobile-peer-");
        try
        {
            var layout = new AppDataLayout(temp.CreateSubdirectory("local").FullName);
            var project = temp.CreateSubdirectory("desktop").FullName;
            var metadata = new DesktopMetadataStore(layout);
            var remote = new FakePeer();
            Task<JsonElement> Run(MobilePeerRequest request) => HostMobilePeers.DispatchAsync(layout,
                HostProtocol.Read<MobilePeerRequest>(HostProtocol.ToElement(request)), remote.List, remote.Call, default);
            var selected = new MobilePeerRequest("snapshot", Device, Host, Session);
            var listed = await Run(new("list"));
            Check(listed.GetProperty("peers")[0].GetProperty("phoneHostId").GetString() == Host, "online peer identity");
            await Run(new("overview", Device, Host));
            await Run(new("sessions", Device, Host));
            var snapshot = await Run(selected);
            foreach (var json in new[] { false, true })
            {
                var rendered = CliMobilePeerCommands.Format(snapshot, json);
                Check(rendered.IndexOfAny(['\u001b', '\a', '\u009b', '\u202e']) < 0 &&
                    JsonSerializer.Deserialize<JsonElement>(rendered).GetProperty("messages")[0].GetProperty("text").GetString() == UnsafeText,
                    "untrusted terminal output escaped and lossless, json=" + json);
            }
            var parsed = CliMobilePeerCommands.Parse(CliOptions.Parse(
                ["browser-relay", "mobile", "send", Device, Host, Session, "--", UnsafeText]));
            await Run(parsed);
            await Run(selected with { Action = "stop" });
            await Run(selected with { Action = "status" });
            Check(remote.Methods.SequenceEqual(["host.overview", "workspace.list", "session.snapshot", "session.send",
                "session.stop", "tool.invoke"]), "reverse RPC allowlist and explicit routing");
            await Reject<ArgumentException>(() => Run(selected with { DeviceId = null }), "missing device");
            await Reject<ArgumentException>(() => Run(selected with { PhoneHostId = null }), "missing host");
            await Reject<ArgumentException>(() => Run(selected with { Action = "tool.invoke" }), "no arbitrary invocation");
            await Reject<ArgumentException>(() => Run(selected with { Action = "status", Text = "run_command" }), "fixed read-only tool");
            remote.WrongSession = true;
            await Reject<InvalidDataException>(() => Run(selected), "snapshot identity mismatch");
            remote.WrongSession = false;

            var pull = selected with { Action = "pull" };
            Check((await Run(pull)).GetProperty("cursor").GetInt64() == 2, "first mirror and attachment");
            remote.Length = 4;
            Check((await Run(pull)).GetProperty("cursor").GetInt64() == 4 && remote.After.Contains(2) && remote.Assets == 1,
                "incremental cursor without asset redownload");
            remote.Offline = true;
            var read = selected with { Action = "read" };
            await Reject<FileNotFoundException>(() => Run(read with { DeviceId = "paired-B" }), "same host on different device isolated");
            await Reject<FileNotFoundException>(() => Run(read with { PhoneHostId = "other" }), "same device on different host isolated");
            var page = await Run(read with { After = 2 });
            Check(page.GetProperty("events").GetArrayLength() == 2 && page.GetProperty("next").GetInt64() == 4 &&
                  !page.GetRawText().Contains(layout.Root, StringComparison.Ordinal), "local page without source paths");
            var fork = CliMobilePeerCommands.Parse(CliOptions.Parse(["browser-relay", "mobile", "fork", Device, Host,
                Session, "--project", project, "--confirm-fork", "4"]));
            await Reject<ArgumentException>(() => Run(fork with { ConfirmForkCursor = null }), "no implicit fork confirmation");
            await Reject<InvalidOperationException>(() => Run(fork with { ConfirmForkCursor = 2 }), "stale confirmation");
            await Reject<UnauthorizedAccessException>(() => Run(fork), "project trust undecided");
            ProjectTrustState.Decide(metadata, layout.Root, project, ProjectTrustDecision.DoNotTrust);
            await Reject<UnauthorizedAccessException>(() => Run(fork), "project trust denied");
            Check(metadata.ListAllSessions().Count == 0, "read, mirror and rejected forks never create sessions");

            // Run a real local v3 client against the test daemon with its phone relay disabled.
            ProjectTrustState.Decide(metadata, layout.Root, project, ProjectTrustDecision.Trust);
            await using var runtime = await HostRuntime.StartAsync(new HostRuntimeOptions(layout)
                { ExtensionRoots = [], BrowserRelayEnabled = false, SchedulePollInterval = TimeSpan.Zero });
            async Task<JsonElement> Cli(params string[] tail)
            {
                var options = CliOptions.Parse(["browser-relay", "mobile", "--app-data", layout.Root, "--json", .. tail]);
                using var output = new StringWriter();
                var code = await CliBrowserRelayCommands.RunAsync(options, output, default);
                if (code != 0) throw new InvalidOperationException("Mobile CLI failed");
                return JsonSerializer.Deserialize<JsonElement>(output.ToString());
            }
            Check((await Cli("list")).GetProperty("peers").GetArrayLength() == 0, "no relay listener required");
            Check((await Cli("read", Device, Host, Session)).GetProperty("cursor").GetInt64() == 4, "v3 offline read");
            await Reject<ArgumentException>(() => Cli("fork", Device, Host, Session, "--confirm-fork", "4"), "no default desktop project");
            var sessionDir = Path.Combine(layout.ProjectSessionsDirectory(metadata.TryGetProject(project)!.Id), "fumo");
            Directory.CreateDirectory(sessionDir);
            var lockPath = Path.Combine(sessionDir, ".locks");
            File.WriteAllText(lockPath, "block lease creation");
            try
            {
                await Reject<IOException>(() => Run(fork), "cannot acquire local session lease");
                Check(metadata.ListAllSessions().Count == 0 && File.ReadAllText(lockPath) == "block lease creation",
                    "lease failure leaves no phantom session or overwritten file");
            }
            finally { File.Delete(lockPath); }
            var result = await Cli("fork", Device, Host, Session, "--project", project, "--confirm-fork", "4");
            var id = result.GetProperty("sessionId").GetString()!;
            var local = metadata.GetSession(id);
            Check(local.Id != Session && !local.IsFork && local.ForkEntryId == null && local.BackendSessionId != Session &&
                  local.ProjectId == metadata.TryGetProject(project)!.Id && File.Exists(local.FilePath), "independent local identity");
            var log = new KernelEventLog();
            log.Bind(local.FilePath);
            var events = log.ReadFull();
            Check(events.All(e => e.Frame == null && e.Checkpoint == null && e.Inbound == null && e.Message?.ProviderState == null) &&
                  events.All(e => e.Message?.Role != PureAgentRole.System) && log.LastSelection?.Approval == ApprovalLevel.Human,
                  "fresh generation without phone authority or checkpoint");
            Check(events.Any(e => e.Message?.Content == UnsafeText) && Directory.Exists(local.FilePath + ".assets"),
                "history and attachment copied into local journal");
            var second = await Run(fork);
            Check(second.GetProperty("sessionId").GetString() != id && metadata.ListAllSessions().Count == 2,
                "new ID on each explicit fork");
            ProjectTrustState.Decide(metadata, layout.Root, project, ProjectTrustDecision.DoNotTrust);
            await Reject<UnauthorizedAccessException>(() => Run(fork), "trust rechecked on every import");
        }
        finally { temp.Delete(recursive: true); }
    }

    private sealed class FakePeer
    {
        public bool WrongSession, Offline;
        public int Length = 2, Assets;
        public readonly List<string> Methods = [];
        public readonly List<long> After = [];
        private readonly KernelEvent[] _events =
        [
            new("message", new(PureAgentRole.User, UnsafeText, Images: [new("", "image/png", "note.png")]))
                { Sequence = 1, Generation = 1, Checkpoint = "foreign-checkpoint" },
            new("message", new(PureAgentRole.Assistant, "response") { ProviderState = "foreign-provider" }) { Sequence = 2, Generation = 1 },
            new("message", new(PureAgentRole.System, "foreign-system")) { Sequence = 3, Generation = 1 },
            new("selection") { Sequence = 4, Generation = 1, Selection = new(null, "high", "auto", ApprovalLevel.Full) }
        ];

        public MobilePeerInfo[] List() => Offline ? throw new InvalidOperationException("Unexpected online lookup") :
            [new(Device, Host, ["session.snapshot"])];

        public Task<JsonElement> Call(string device, string host, string method, object args, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Offline || device != Device || host != Host) throw new InvalidOperationException("Unexpected online call");
            Methods.Add(method);
            var p = JsonSerializer.SerializeToElement(args);
            if (method is not ("host.overview" or "workspace.list") && p.GetProperty("sessionId").GetString() != Session)
                throw new InvalidOperationException("Unexpected session target");
            object result = method switch
            {
                "host.overview" => new { hostId = Host },
                "workspace.list" => new { projects = Array.Empty<object>() },
                "session.snapshot" => new { hostId = host, sessionId = WrongSession ? "other" : Session, running = false,
                    messages = new[] { new { role = "user", text = UnsafeText } } },
                "session.send" when p.GetProperty("text").GetString() == UnsafeText => new { ok = true },
                "session.stop" => new { ok = true },
                "tool.invoke" when p.GetProperty("name").GetString() == "device.status" => new { success = true, output = UnsafeText },
                "session.events" => Page(p),
                "session.asset" when ++Assets == 1 => new { name = "note.png", offset = 0, total = 3, next = 3, data = "AQID" },
                _ => throw new InvalidOperationException("Disallowed phone call")
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(result));
        }

        private object Page(JsonElement args)
        {
            var after = args.GetProperty("after").GetInt32();
            After.Add(after);
            var events = _events.Take(Length).Skip(after).Take(args.GetProperty("limit").GetInt32()).ToArray();
            var next = after + events.Length;
            return new { after, next, hasMore = next < Length, events, assets = after == 0 ? new[] { "note.png" } : [] };
        }
    }
}
