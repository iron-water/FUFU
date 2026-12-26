using Fumo.Kernel;
using Fumo.Protocols;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Local daemon operation only. No arbitrary RPC or tool name crosses this boundary.</summary>
internal static class HostMobilePeers
{
    // Bound the lock table even if clients continually supply new device IDs.
    private static readonly SemaphoreSlim[] MirrorGates = Enumerable.Range(0, 32).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static Task<JsonElement> DispatchAsync(HostRuntime runtime, MobilePeerRequest request, CancellationToken ct)
    {
        var server = runtime.BrowserRelay?.Server;
        return DispatchAsync(runtime.Options.Layout, request, () => server?.GetMobilePeers() ?? [],
            (device, host, method, args, token) => (server ?? throw new InvalidOperationException("手机中继未启用。"))
                .CallMobilePeerAsync(device, host, method, args, token), ct);
    }

    internal static async Task<JsonElement> DispatchAsync(AppDataLayout layout, MobilePeerRequest request,
        Func<MobilePeerInfo[]> online, Func<string, string, string, object, CancellationToken, Task<JsonElement>> call,
        CancellationToken ct)
    {
        request.Validate();
        ct.ThrowIfCancellationRequested();
        if (request.Action == "list") return JsonSerializer.SerializeToElement(new
        {
            peers = online().Select(p => new { deviceId = p.DeviceId, phoneHostId = p.PhoneHostId, capabilities = p.Capabilities })
        });

        var device = request.DeviceId!;
        var host = request.PhoneHostId!;
        var sessionId = request.SessionId!;
        Task<JsonElement> Send(string method, object parameters, CancellationToken token) =>
            call(device, host, method, parameters, token);

        if (request.Action is "pull" or "read" or "fork")
        {
            // The paired identity is assigned locally. A second phone can claim the same remote host ID.
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(device));
            var directory = Path.Combine(layout.Root, "mobile-mirrors", Convert.ToHexString(hash));
            var gate = MirrorGates[hash[0] % MirrorGates.Length];
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var store = new SessionMirrorStore(directory);
                if (request.Action == "pull")
                {
                    var pulled = await store.PullAsync(host, sessionId, Send, ct).ConfigureAwait(false);
                    return JsonSerializer.SerializeToElement(new { deviceId = device, phoneHostId = host, sessionId,
                        cursor = pulled.Cursor, events = pulled.Events.Count });
                }
                // A local read or fork never initiates a pull, even when the phone is online.
                var mirror = store.Read(host, sessionId) ?? throw new FileNotFoundException("本机没有该镜像，请先执行 pull。");
                if (mirror.HostId != host || mirror.SessionId != sessionId) throw new InvalidDataException("镜像来源不匹配。");
                ct.ThrowIfCancellationRequested();
                return request.Action == "read" ? ReadPage(mirror, request) : Fork(layout, mirror, request, ct);
            }
            finally { gate.Release(); }
        }

        var response = await (request.Action switch
        {
            "overview" => Send(MobilePeerWire.Methods.HostOverview, new { }, ct),
            "sessions" => Send(MobilePeerWire.Methods.WorkspaceList, new { }, ct),
            "snapshot" => Send(MobilePeerWire.Methods.SessionSnapshot, new { sessionId }, ct),
            "send" => Send(MobilePeerWire.Methods.SessionSend, new { sessionId, text = request.Text }, ct),
            "stop" => Send(MobilePeerWire.Methods.SessionStop, new { sessionId }, ct),
            "status" => Send(MobilePeerWire.Methods.ToolInvoke, new { sessionId, name = "device.status" }, ct),
            _ => throw new ArgumentException("不支持的手机操作。")
        }).ConfigureAwait(false);
        if (response.ValueKind != JsonValueKind.Object ||
            (response.TryGetProperty("hostId", out var origin) && origin.GetString() != host) ||
            (request.Action == "snapshot" && (response.GetProperty("hostId").GetString() != host ||
                response.GetProperty("sessionId").GetString() != sessionId)))
            throw new InvalidDataException("手机响应来源与请求不匹配。");
        if (request.Action is "send" or "stop" && response.GetProperty("ok").ValueKind != JsonValueKind.True)
            throw new InvalidOperationException("手机未确认该操作。");
        return response;
    }

    private static JsonElement ReadPage(SessionMirror mirror, MobilePeerRequest request)
    {
        if (request.After > mirror.Cursor) throw new ArgumentException("读取位置超过镜像游标。");
        // Project text only. Never expose stored asset paths, tool arguments or a phone's executable frame.
        var events = mirror.Events.Where(e => e.Sequence > request.After).Take(50).Select(e => new
        {
            sequence = e.Sequence, kind = e.Kind, role = e.Message?.Role.ToString(), text = e.Message?.Content
        }).ToArray();
        var next = events.Length == 0 ? request.After : events[^1].sequence;
        return JsonSerializer.SerializeToElement(new { deviceId = request.DeviceId, phoneHostId = mirror.HostId,
            sessionId = mirror.SessionId, cursor = mirror.Cursor, after = request.After, next, hasMore = next < mirror.Cursor, events });
    }

    private static JsonElement Fork(AppDataLayout layout, SessionMirror mirror, MobilePeerRequest request, CancellationToken ct)
    {
        if (mirror.Cursor != request.ConfirmForkCursor) throw new InvalidOperationException("镜像已更新，请重新 read 后确认游标。");
        var metadata = new DesktopMetadataStore(layout);
        var project = ProjectTrustState.Resolve(metadata, layout.Root, request.ProjectPath!);
        void RequireTrustedProject()
        {
            var trust = ProjectTrustState.Inspect(metadata, layout.Root, request.ProjectPath!);
            if (trust.Decision != ProjectTrustDecision.Trust || !PlatformFs.PathComparer.Equals(trust.ProjectPath, project.Path))
                throw new UnauthorizedAccessException("目标项目未明确受信。请先在本机审查项目并单独作出信任决定。");
        }
        RequireTrustedProject();
        var messages = SessionHandoff.Prepare(mirror.Events, mirror.AssetsDirectory, mirror.HostId, mirror.SessionId);
        if (messages.Count == 0) throw new InvalidDataException("镜像中没有可导入的消息。");
        ct.ThrowIfCancellationRequested();
        RequireTrustedProject();
        // Reserve a fresh local ID without publishing a session row until all files are ready.
        var id = Guid.NewGuid().ToString("N");
        var path = NativeSessionFactory.SessionFilePath(layout, project.Id, id);
        var directory = Path.GetDirectoryName(path)!;
        PlatformFs.EnsureNoSymlinkBelowAnchor(layout.Root, Path.Combine(directory, ".locks"));
        using var lease = SessionLease.Acquire(directory, id);
        if (id == mirror.SessionId || Path.Exists(path) || Path.Exists(path + ".assets"))
            throw new InvalidOperationException("Fork 只能写入新建的独立本机会话。");

        // Publish only a fully restored journal. RestoreHistory creates a local generation with no source frame.
        var staging = path + ".import-" + Guid.NewGuid().ToString("N");
        var movedAssets = false;
        var movedLog = false;
        try
        {
            var engine = new PureCSharpAgentEngine();
            engine.Events.Bind(staging);
            engine.RestoreHistory(messages);
            engine.Events.Append(new("selection") { Selection = new(null, "off", "manual", ApprovalLevel.Human) });
            ct.ThrowIfCancellationRequested();
            RequireTrustedProject();
            if (Directory.Exists(staging + ".assets"))
            {
                Directory.Move(staging + ".assets", path + ".assets");
                movedAssets = true;
            }
            File.Move(staging, path);
            movedLog = true;
            SessionAdoption.WriteMarker(layout, project.Id, project.Path, required: true);
            if (!metadata.AdoptSession(id, project.Id, path))
            {
                // A concurrent index refresh may have already adopted exactly this completed journal.
                var row = metadata.GetSession(id);
                if (row.ProjectId != project.Id || row.FilePath != path || row.IsFork || row.Backend != BackendId.NativeCSharp)
                    throw new InvalidOperationException("无法登记新的本机镜像分叉。");
            }
        }
        catch
        {
            if (movedLog) File.Delete(path);
            if (movedAssets) Directory.Delete(path + ".assets", recursive: true);
            File.Delete(staging);
            if (Directory.Exists(staging + ".assets")) Directory.Delete(staging + ".assets", recursive: true);
            throw;
        }
        return JsonSerializer.SerializeToElement(new { sessionId = id, projectPath = project.Path,
            messages = messages.Count, cursor = mirror.Cursor });
    }
}
