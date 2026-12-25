using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.BrowserRelay;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

/// <summary>
/// 3a 手机网关（POST /api/mobile/pair 与 WebSocket /api/mobile）真实回环系统测试：
/// 只经由 loopback HTTP/WS 验证 6 位一次性配对、仅 Bearer 头鉴权、令牌隔离、hello 协商、
/// 权限裁剪、workspace.list / host.overview 与撤销后断开，不依赖真实用户会话与外部网络。
/// </summary>
internal static class MobileRelayTests
{
    private const string MobileProtocol = "fufucode.mobile.v1";

    public static async Task RunAsync()
    {
        var passed = 0;
        var failed = 0;

        async Task RunCaseAsync(string name, Func<Task> body)
        {
            try
            {
                await body();
                passed++;
                Console.WriteLine($"[PASS] {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.Error.WriteLine($"[FAIL] {name}: {ex.Message}\n{ex}");
            }
        }

        void Assert(bool cond, string msg)
        {
            if (!cond) throw new InvalidOperationException("Assertion failed: " + msg);
        }

        await RunCaseAsync("1. POST /api/mobile/pair 仅 6 位一次性码（GeneratePairingCode 默认手机权限、旧 PIN 拒绝）且移动令牌不能走旧 REST/WS", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                devices.ConfigureLegacyCredentials("4821", "legacy-static-token");
                await using var sessions = new BrowserRelaySessionService(layout);
                await using var server = new BrowserRelayServer(layout, devices, sessions);
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");
                Assert(server.HostId == devices.HostId && server.HostId.Length > 0, "server exposes the store hostId");

                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;

                var wrongMethod = await http.GetAsync("/api/mobile/pair", ct);
                Assert(wrongMethod.StatusCode == HttpStatusCode.MethodNotAllowed,
                    $"GET /api/mobile/pair should be 405 (got {(int)wrongMethod.StatusCode})");

                // 旧版 4 位 PIN（pin 字段、4 位 code、非 6 位数字）在手机配对入口一律无效。
                foreach (var body in new object[]
                         {
                             new { pin = "4821", label = "Legacy PIN" },
                             new { code = "4821", label = "Legacy Code" },
                             new { code = "1234567", label = "Too Long" },
                         })
                {
                    var rejected = await http.PostAsync("/api/mobile/pair", JsonContent(body), ct);
                    Assert(rejected.StatusCode == HttpStatusCode.Unauthorized,
                        $"non-6-digit/legacy mobile pairing must be 401 (got {(int)rejected.StatusCode})");
                    Assert((await ReadErrorAsync(rejected, ct)).Length > 0, "mobile pairing rejection carries an error body");
                }

                var (code, _) = devices.GeneratePairingCode();
                Assert(code.Length == 6 && code.All(char.IsAsciiDigit), "GeneratePairingCode yields 6 ASCII digits");

                // 移动入口必须 Origin 缺省：带 Origin 头在触碰配对码之前就应被拒绝。
                using (var originRequest = new HttpRequestMessage(HttpMethod.Post, "/api/mobile/pair")
                       {
                           Content = JsonContent(new { code, label = "Origin Test" }),
                       })
                {
                    originRequest.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
                    var originResponse = await http.SendAsync(originRequest, ct);
                    Assert(originResponse.StatusCode == HttpStatusCode.Forbidden,
                        $"Origin-bearing mobile pair request must be forbidden (got {(int)originResponse.StatusCode})");
                    Assert((await ReadErrorAsync(originResponse, ct)).Length > 0, "origin rejection carries an error body");
                }

                var paired = await PairMobileAsync(http, code, "Phone", ct);
                Assert(paired.Ok, "mobile pair succeeds with GeneratePairingCode 6-digit code");
                Assert(paired.HostId == server.HostId, "mobile pair response carries server hostId");
                Assert(paired.DeviceId.Length > 0 && paired.Token.Length > 0, "mobile pair returns deviceId and token");
                Assert(paired.Scopes.SetEquals(["read", "control", "approve", "teams"]),
                    $"default phone scopes from GeneratePairingCode (got {string.Join(',', paired.Scopes)})");
                Assert(!paired.Scopes.Contains("export"), "default phone scopes never include export");

                // 一次性：同一 6 位码立即失效。
                var replay = await http.PostAsync("/api/mobile/pair", JsonContent(new { code, label = "Replay" }), ct);
                Assert(replay.StatusCode == HttpStatusCode.Unauthorized, "6-digit code is single-use on mobile pair");
                Assert((await ReadErrorAsync(replay, ct)).Length > 0, "replayed code rejection carries an error body");

                // 浏览器扩展专用配对码不能签发手机凭据。
                var browserOnlyCode = devices.GenerateBrowserPairingCode().Code;
                var rejectedBrowserOnly = await http.PostAsync("/api/mobile/pair",
                    JsonContent(new { code = browserOnlyCode, label = "Browser Code" }), ct);
                Assert(rejectedBrowserOnly.StatusCode == HttpStatusCode.Unauthorized,
                    "browser-only pairing code must not pair a phone");

                // 移动令牌不能访问旧 REST（Bearer 与 query 均拒绝）。
                using (var request = new HttpRequestMessage(HttpMethod.Get, "/api/workspace/tree"))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", paired.Token);
                    var response = await http.SendAsync(request, ct);
                    Assert(response.StatusCode == HttpStatusCode.Unauthorized,
                        $"mobile token must not access old REST (got {(int)response.StatusCode})");
                }
                using (var request = new HttpRequestMessage(HttpMethod.Post, "/api/extension/collect") { Content = JsonContent(new { title = "x" }) })
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", paired.Token);
                    var response = await http.SendAsync(request, ct);
                    Assert(response.StatusCode == HttpStatusCode.Unauthorized,
                        $"mobile token must not access old extension API (got {(int)response.StatusCode})");
                }
                var queryRest = await http.GetAsync($"/api/workspace/tree?token={Uri.EscapeDataString(paired.Token)}", ct);
                Assert(queryRest.StatusCode == HttpStatusCode.Unauthorized,
                    "mobile token in old query-token fallback must be rejected");

                // 移动令牌不能走旧反向浏览器 WS（旧入口接受子协议令牌）。
                await ExpectConnectRejectedAsync($"{WsBase(server.Port)}/api/reverse-browser", ws =>
                {
                    ws.Options.AddSubProtocol("fufucode");
                    ws.Options.AddSubProtocol(paired.Token);
                }, "mobile token must not authenticate the old reverse-browser WebSocket");
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("2. GenerateMobilePairingCode 按权限签发：手机码不可配浏览器、只协商授权方法、无权限方法拒绝", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                await using var sessions = new BrowserRelaySessionService(layout);
                await using var server = new BrowserRelayServer(layout, devices, sessions)
                {
                    MobileTeamOverview = () => new object[] { new { id = "team-1", name = "Team One" } },
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;

                var mobileOnlyCode = devices.GenerateMobilePairingCode(["control"]);
                Assert(mobileOnlyCode.Length == 6 && mobileOnlyCode.All(char.IsAsciiDigit), "mobile-only code is 6 digits");
                var browserAttempt = await http.PostAsync("/api/pair",
                    JsonContent(new { code = mobileOnlyCode, label = "Browser" }), ct);
                Assert(browserAttempt.StatusCode == HttpStatusCode.Unauthorized,
                    $"code from GenerateMobilePairingCode must not pair a browser (got {(int)browserAttempt.StatusCode})");

                var paired = await PairMobileAsync(http, mobileOnlyCode, "Scoped Phone", ct);
                Assert(paired.Scopes.SetEquals(["read", "control"]),
                    $"scoped mobile code grants requested control plus forced read (got {string.Join(',', paired.Scopes)})");
                Assert(!paired.Scopes.Contains("export") && !paired.Scopes.Contains("approve") && !paired.Scopes.Contains("teams"),
                    "scoped mobile code grants no implicit export/approve/teams");

                using var ws = await ConnectMobileAsync(server.Port, paired.Token);
                var hello = await HelloAsync(ws, "h1", 1, 0,
                [
                    "host.overview", "workspace.list", "session.snapshot", "session.subscribe", "session.unsubscribe",
                    "session.send", "session.stop", "session.respond", "session.events", "session.asset", "mobile.bogus",
                ], ct);
                var helloResult = ExpectResult(hello, "h1", "hello");
                Assert(helloResult.GetProperty("hostId").GetString() == server.HostId, "hello echoes server hostId");
                Assert(helloResult.GetProperty("deviceId").GetString() == paired.DeviceId, "hello echoes paired deviceId");
                Assert(ReadStringSet(helloResult.GetProperty("scopes")).SetEquals(["read", "control"]), "hello echoes device scopes");
                Assert(ReadStringSet(helloResult.GetProperty("capabilities")).SetEquals(
                    [
                        "host.overview", "workspace.list", "session.snapshot", "session.subscribe", "session.unsubscribe",
                        "session.send", "session.stop",
                    ]), "negotiated capabilities are the intersection with granted scopes");

                ExpectError(await SendRequestAsync(ws, "e1", "session.respond",
                        new { sessionId = "s1", requestId = "r1", decision = "approve" }, ct),
                    "e1", "forbidden", "approve method without approve scope");
                ExpectError(await SendRequestAsync(ws, "e2", "session.events",
                        new { sessionId = "s1", after = 0, limit = 1 }, ct),
                    "e2", "forbidden", "export method without export scope");
                ExpectError(await SendRequestAsync(ws, "e3", "mobile.bogus", new { }, ct),
                    "e3", "unsupported_method", "unknown method");

                var overview = ExpectResult(await SendRequestAsync(ws, "o1", "host.overview", new { }, ct),
                    "o1", "host.overview without teams scope");
                Assert(overview.GetProperty("hostId").GetString() == server.HostId, "host.overview carries hostId");
                Assert(overview.GetProperty("teams").GetArrayLength() == 0,
                    "host.overview teams stays empty without the teams scope");

                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("3. /api/mobile 仅接受 Authorization: Bearer 头与 fufucode.mobile.v1 子协议", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                await using var sessions = new BrowserRelaySessionService(layout);
                await using var server = new BrowserRelayServer(layout, devices, sessions);
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;

                var (code, _) = devices.GeneratePairingCode();
                var paired = await PairMobileAsync(http, code, "Bearer Phone", ct);
                var mobileUrl = $"{WsBase(server.Port)}/api/mobile";

                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.AddSubProtocol(paired.Token);
                }, "token in Sec-WebSocket-Protocol must not authorize /api/mobile");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.SetRequestHeader("Authorization", paired.Token);
                }, "bare token without Bearer prefix must not authorize /api/mobile");
                await ExpectConnectRejectedAsync($"{mobileUrl}?token={Uri.EscapeDataString(paired.Token)}", ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                }, "query token must not authorize /api/mobile");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + paired.Token);
                }, "missing fufucode.mobile.v1 subprotocol must be rejected");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol("fufucode");
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + paired.Token);
                }, "legacy browser subprotocol must not be accepted on /api/mobile");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.SetRequestHeader("Authorization", "Bearer fcm1_" + new string('0', 64));
                }, "unknown mobile token must be rejected");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.SetRequestHeader("Authorization", "Bearer not-a-real-token");
                }, "malformed bearer token must be rejected");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + paired.Token);
                    ws.Options.SetRequestHeader("Origin", "https://evil.example");
                }, "Origin-bearing mobile WebSocket must be rejected");

                // 旧端点签发的浏览器令牌不能当手机令牌用。
                var (browserCode, _) = devices.GeneratePairingCode();
                var browserPair = await http.PostAsync("/api/pair",
                    JsonContent(new { code = browserCode, label = "Browser" }), ct);
                Assert(browserPair.StatusCode == HttpStatusCode.OK,
                    $"legacy browser pairing succeeded (got {(int)browserPair.StatusCode})");
                string browserToken;
                using (var doc = JsonDocument.Parse(await browserPair.Content.ReadAsStringAsync(ct)))
                    browserToken = doc.RootElement.GetProperty("token").GetString()!;
                Assert(browserToken.Length > 0 && browserToken != paired.Token, "browser pairing issues a distinct credential");
                await ExpectConnectRejectedAsync(mobileUrl, ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + browserToken);
                }, "browser credential must not authorize /api/mobile");

                // 正确 Bearer 头 + 子协议仍可连通并完成 hello（证明前面的拒绝不是服务未启动）。
                using var ws = await ConnectMobileAsync(server.Port, paired.Token);
                var hello = await HelloAsync(ws, "h1", 1, 0, ["host.overview"], ct);
                ExpectResult(hello, "h1", "hello");
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("4. hello：hostId/deviceId/scopes/minor=0 与协商能力；主版本不符、未协商与未知方法拒绝", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                await using var sessions = new BrowserRelaySessionService(layout);
                await using var server = new BrowserRelayServer(layout, devices, sessions);
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;

                var (code, _) = devices.GeneratePairingCode();
                var paired = await PairMobileAsync(http, code, "Protocol Phone", ct);

                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var hello = await HelloAsync(ws, "hello-1", 1, 0, ["host.overview", "workspace.list"], ct);
                    var result = ExpectResult(hello, "hello-1", "hello");
                    Assert(result.GetProperty("major").GetInt32() == 1, "hello major is 1");
                    Assert(result.GetProperty("minor").GetInt32() == 0, "hello reports host minor 0");
                    Assert(result.GetProperty("hostId").GetString() == server.HostId &&
                           result.GetProperty("hostId").GetString() == devices.HostId,
                        "hello hostId matches server/store hostId");
                    Assert(result.GetProperty("deviceId").GetString() == paired.DeviceId, "hello deviceId matches paired device");
                    Assert(ReadStringSet(result.GetProperty("scopes")).SetEquals(["read", "control", "approve", "teams"]),
                        "hello echoes full default device scopes without export");
                    Assert(ReadStringSet(result.GetProperty("capabilities")).SetEquals(["host.overview", "workspace.list"]),
                        "capabilities only contain requested and authorized methods");

                    ExpectError(await SendRequestAsync(ws, "n1", "session.stop", new { sessionId = "s1" }, ct),
                        "n1", "not_negotiated", "method omitted from hello capabilities");
                    ExpectError(await SendRequestAsync(ws, "n2", "session.respond",
                            new { sessionId = "s1", requestId = "r1", decision = "approve" }, ct),
                        "n2", "not_negotiated", "unnegotiated approve method");
                    ExpectError(await SendRequestAsync(ws, "n3", "not.a.method", new { }, ct),
                        "n3", "unsupported_method", "unknown method");
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }

                // 握手只要求 major=1、minor>=0：更高的小版本可接受，回应 host 自己的 minor=0。
                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var hello = await HelloAsync(ws, "minor-hi", 1, 5, ["host.overview"], ct);
                    var result = ExpectResult(hello, "minor-hi", "hello with minor 5");
                    Assert(result.GetProperty("major").GetInt32() == 1 && result.GetProperty("minor").GetInt32() == 0,
                        "higher client minor is accepted and answered with host minor 0");
                    Assert(ReadStringSet(result.GetProperty("capabilities")).SetEquals(["host.overview"]),
                        "negotiation on minor 5 still intersects capabilities");
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }

                // 主版本不符：错误码 unsupported_version 且连接关闭。
                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var rejected = await HelloAsync(ws, "bad-major", 2, 0, ["host.overview"], ct);
                    ExpectError(rejected, "bad-major", "unsupported_version", "major 2 must be rejected");
                    Assert(await WaitClosedAsync(ws, TimeSpan.FromSeconds(5)), "major mismatch closes the mobile socket");
                }

                // 负数 minor 与非法 capabilities 同样被拒绝并断开。
                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var rejected = await HelloAsync(ws, "bad-minor", 1, -1, ["host.overview"], ct);
                    ExpectError(rejected, "bad-minor", "unsupported_version", "negative minor must be rejected");
                    Assert(await WaitClosedAsync(ws, TimeSpan.FromSeconds(5)), "negative minor closes the mobile socket");
                }
                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var rejected = await SendRequestAsync(ws, "bad-caps", "hello",
                        new { major = 1, minor = 0, capabilities = "host.overview" }, ct);
                    ExpectError(rejected, "bad-caps", "invalid_request", "non-array capabilities must be rejected");
                    Assert(await WaitClosedAsync(ws, TimeSpan.FromSeconds(5)), "non-array capabilities closes the mobile socket");
                }
                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var rejected = await SendRequestAsync(ws, "bad-cap-item", "hello",
                        new { major = 1, minor = 0, capabilities = new object[] { "host.overview", 7 } }, ct);
                    ExpectError(rejected, "bad-cap-item", "invalid_request", "non-string capability entry must be rejected");
                    Assert(await WaitClosedAsync(ws, TimeSpan.FromSeconds(5)), "non-string capability entry closes the mobile socket");
                }

                // 首个请求不是 hello：拒绝并关闭，不能绕过协商直接调用方法。
                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var first = await SendRequestAsync(ws, "pre", "host.overview", new { }, ct);
                    ExpectError(first, "pre", "not_negotiated", "first request must be hello");
                    Assert(await WaitClosedAsync(ws, TimeSpan.FromSeconds(5)), "non-hello first request closes the mobile socket");
                }
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("5. host.overview 与 workspace.list 真实回环数据；撤销后旧连接断开且不能重连", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                var projectDir = Path.Combine(temp, "mobile-workspace");
                Directory.CreateDirectory(projectDir);
                await using var sessions = new BrowserRelaySessionService(layout);
                string projectPath;
                string projectName;
                using (var registered = JsonDocument.Parse(sessions.RegisterProjectJson(projectDir)))
                {
                    projectPath = registered.RootElement.GetProperty("path").GetString()!;
                    projectName = registered.RootElement.GetProperty("name").GetString()!;
                }
                await using var server = new BrowserRelayServer(layout, devices, sessions)
                {
                    MobileTeamOverview = () => new object[] { new { id = "team-1", name = "Team One" } },
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;

                var (code, _) = devices.GeneratePairingCode();
                var paired = await PairMobileAsync(http, code, "Data Phone", ct);

                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var hello = await HelloAsync(ws, "h1", 1, 0, ["host.overview", "workspace.list"], ct);
                    ExpectResult(hello, "h1", "hello");

                    var overview = ExpectResult(await SendRequestAsync(ws, "overview-1", "host.overview", new { }, ct),
                        "overview-1", "host.overview");
                    Assert(overview.GetProperty("hostId").GetString() == server.HostId, "host.overview reports hostId");
                    Assert(overview.GetProperty("name").GetString() == Environment.MachineName, "host.overview reports machine name");
                    Assert(overview.GetProperty("platform").GetString() == Environment.OSVersion.Platform.ToString(),
                        "host.overview reports platform");
                    var teams = overview.GetProperty("teams");
                    Assert(teams.ValueKind == JsonValueKind.Array && teams.GetArrayLength() == 1 &&
                           teams[0].GetProperty("id").GetString() == "team-1" &&
                           teams[0].GetProperty("name").GetString() == "Team One",
                        $"host.overview includes team overview when teams scope granted (got {teams})");

                    var workspace = ExpectResult(await SendRequestAsync(ws, "workspace-1", "workspace.list", new { }, ct),
                        "workspace-1", "workspace.list");
                    var projects = workspace.GetProperty("projects");
                    Assert(projects.ValueKind == JsonValueKind.Array, "workspace.list returns projects array");
                    JsonElement? matched = null;
                    foreach (var project in projects.EnumerateArray())
                    {
                        if (project.TryGetProperty("path", out var path) && path.GetString() == projectPath)
                        {
                            matched = project.Clone();
                            break;
                        }
                    }
                    Assert(matched is not null, $"workspace.list includes registered project {projectPath}");
                    var projectElement = matched!.Value;
                    Assert(projectElement.GetProperty("name").GetString() == projectName, "workspace.list project name matches");
                    Assert(projectElement.GetProperty("sessions").ValueKind == JsonValueKind.Array &&
                           projectElement.GetProperty("sessions").GetArrayLength() == 0,
                        "workspace.list reports the project without any real user session");

                    // 撤销：活动连接立即断开、凭据失效、重连被拒。
                    Assert(devices.RevokeDevice(paired.DeviceId), "mobile device revoked");
                    Assert(!devices.AuthorizeMobile(paired.Token, out _), "revoked mobile token no longer authorizes");
                    Assert(await WaitClosedAsync(ws, TimeSpan.FromSeconds(5)), "revocation closes the active mobile socket");
                }

                await ExpectConnectRejectedAsync($"{WsBase(server.Port)}/api/mobile", ws =>
                {
                    ws.Options.AddSubProtocol(MobileProtocol);
                    ws.Options.SetRequestHeader("Authorization", "Bearer " + paired.Token);
                }, "revoked mobile token must not reconnect");
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("6. session.subscribe 只收到变化信号 event（空 payload，不携带快照/正文/审批内容）", async () =>
        {
            var temp = CreateTempDir();
            try
            {
                var layout = new AppDataLayout(temp);
                var devices = new BrowserRelayDeviceStore(layout);
                var projectDir = Path.Combine(temp, "mobile-subscription");
                Directory.CreateDirectory(projectDir);
                await using var sessions = new BrowserRelaySessionService(layout);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var ct = timeout.Token;
                sessions.RegisterProjectJson(projectDir);
                string sessionId;
                using (var created = JsonDocument.Parse(
                           await sessions.CreateSessionJsonAsync(projectDir, "fumo", "手机订阅", ct)))
                    sessionId = created.RootElement.GetProperty("session").GetProperty("id").GetString()!;
                await using var server = new BrowserRelayServer(layout, devices, sessions);
                Assert(await server.StartAsync(0, IPAddress.Loopback), "relay started on ephemeral loopback port");
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };

                var (code, _) = devices.GeneratePairingCode();
                var paired = await PairMobileAsync(http, code, "Subscription Phone", ct);

                using (var ws = await ConnectMobileAsync(server.Port, paired.Token))
                {
                    var hello = await HelloAsync(ws, "h1", 1, 0, ["session.subscribe"], ct);
                    var helloResult = ExpectResult(hello, "h1", "hello");
                    Assert(ReadStringSet(helloResult.GetProperty("capabilities")).SetEquals(["session.subscribe"]),
                        "session.subscribe is negotiated for the read scope");

                    var subscribed = ExpectResult(await SendRequestAsync(ws, "sub-1", "session.subscribe",
                        new { sessionId }, ct), "sub-1", "session.subscribe");
                    var epoch = subscribed.GetProperty("epoch").GetString()!;
                    Assert(epoch.Length > 0, "subscribe returns the session epoch");
                    var seqBefore = subscribed.GetProperty("seq").GetInt64();
                    Assert(seqBefore >= 0, "subscribe returns a non-negative seq cursor");
                    Assert(subscribed.TryGetProperty("resync", out var resyncEl) && resyncEl.ValueKind == JsonValueKind.True,
                        "fresh subscription asks for a snapshot resync");

                    // 触发一次真实变更（改名）：手机端只能收到变化信号，正文必须靠自己重新拉快照。
                    await sessions.PatchSessionJsonAsync(sessionId, "手机改名可见", null, ct);

                    JsonElement changeEvent = default;
                    var found = false;
                    while (!found)
                    {
                        using var frame = await ReceiveJsonAsync(ws, ct);
                        var root = frame.RootElement;
                        if (!root.TryGetProperty("type", out var frameType) || frameType.GetString() != "event") continue;
                        if (root.TryGetProperty("seq", out var seqValue) && seqValue.TryGetInt64(out var seq) && seq <= seqBefore) continue;
                        changeEvent = root.Clone();
                        found = true;
                    }

                    Assert(changeEvent.GetProperty("hostId").GetString() == server.HostId, "event carries hostId");
                    Assert(changeEvent.GetProperty("sessionId").GetString() == sessionId, "event carries sessionId");
                    Assert(changeEvent.GetProperty("epoch").GetString() == epoch, "event carries subscription epoch");
                    Assert(changeEvent.GetProperty("seq").GetInt64() > seqBefore, "event advances the subscription cursor");
                    var changeMethod = changeEvent.GetProperty("method").GetString();
                    Assert(changeMethod is "uiChanged" or "history_sync",
                        $"rename should emit a change-signal event (got {changeMethod})");
                    var payload = changeEvent.GetProperty("payload");
                    Assert(payload.ValueKind == JsonValueKind.Object && !payload.EnumerateObject().Any(),
                        $"mobile event payload must be an empty change signal (got {payload})");
                    Assert(!changeEvent.GetRawText().Contains("手机改名可见", StringComparison.Ordinal),
                        "event frame must not reveal renamed session content");

                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }
            }
            finally { CleanupTempDir(temp); }
        });

        await RunCaseAsync("7. disconnect cancels queued send and starts hook grace before unrelated work finishes", async () =>
        {
            var temp = CreateTempDir();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var ct = timeout.Token;
            var overviewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var unblock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var grace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                var layout = new AppDataLayout(Path.Combine(temp, "data"));
                var project = Directory.CreateDirectory(Path.Combine(temp, "project")).FullName;
                await using var runtime = await HostRuntime.StartAsync(new(layout)
                {
                    ExtensionRoots = [], MaxConcurrentTurns = 1, SchedulePollInterval = TimeSpan.Zero
                });
                var sessionId = (await runtime.Hub.CreateAsync(new HostCreateArgs(project, Trust: true), ct)).Id;
                using var busy = await runtime.Resources.AcquireTurnSlotAsync(ct);
                await using var sessions = new BrowserRelaySessionService(layout, runtime.Hub.Manager) { Host = runtime.Hub };
                var store = new BrowserRelayDeviceStore(layout);
                await using var server = new BrowserRelayServer(layout, store, sessions)
                {
                    MobileTeamOverview = () =>
                    {
                        overviewStarted.TrySetResult();
                        unblock.Task.Wait(ct);
                        return [];
                    },
                    MobileSubscriptionChanged = (_, _, session, disconnected) =>
                    {
                        if (session is null && disconnected) grace.TrySetResult();
                        return Task.CompletedTask;
                    }
                };
                Assert(await server.StartAsync(0, IPAddress.Loopback), "isolated relay");
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
                var paired = await PairMobileAsync(http, store.GeneratePairingCode().Code, "Queued phone", ct);
                using var ws = await ConnectMobileAsync(server.Port, paired.Token);
                ExpectResult(await HelloAsync(ws, "hello", 1, 0, ["host.overview", "session.subscribe", "session.send"], ct), "hello", "hello");
                ExpectResult(await SendRequestAsync(ws, "sub", "session.subscribe", new { sessionId }, ct), "sub", "subscribe");
                try
                {
                    async Task SendOnly(string id, string method, object args) =>
                        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "request", id, method, @params = args }),
                            WebSocketMessageType.Text, true, ct);
                    await SendOnly("slow", "host.overview", new { });
                    await overviewStarted.Task.WaitAsync(ct);
                    await SendOnly("wait", "session.send", new { sessionId, text = "queued" });
                    while (runtime.Resources.Snapshot().WaitingTurns == 0) await Task.Delay(10, ct);
                    ws.Abort();
                    await grace.Task.WaitAsync(ct);
                    while (runtime.Resources.Snapshot().WaitingTurns != 0) await Task.Delay(10, ct);
                    Assert(!unblock.Task.IsCompleted && runtime.Resources.Snapshot().ActiveTurns == 1,
                        "grace and admission cancellation do not wait for slow overview or a released turn slot");
                }
                finally { unblock.TrySetResult(); }
            }
            finally { CleanupTempDir(temp); }
        });

        Console.WriteLine($"\nSummary: {passed} passed, {failed} failed.");
        if (failed > 0) throw new InvalidOperationException($"MobileRelayTests failed ({failed} case(s)).");
    }

    private sealed record MobilePairResult(bool Ok, string HostId, string DeviceId, string Token, HashSet<string> Scopes);

    private static StringContent JsonContent(object obj) =>
        new(JsonSerializer.Serialize(obj), Encoding.UTF8, "application/json");

    private static string WsBase(int port) => $"ws://127.0.0.1:{port}";

    private static async Task<MobilePairResult> PairMobileAsync(HttpClient http, string code, string label, CancellationToken ct)
    {
        var response = await http.PostAsync("/api/mobile/pair", JsonContent(new { code, label }), ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new InvalidOperationException($"mobile pair failed: HTTP {(int)response.StatusCode} {text}");
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        return new MobilePairResult(
            root.GetProperty("ok").GetBoolean(),
            root.GetProperty("hostId").GetString() ?? "",
            root.GetProperty("deviceId").GetString() ?? "",
            root.GetProperty("token").GetString() ?? "",
            ReadStringSet(root.GetProperty("scopes")));
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var text = await response.Content.ReadAsStringAsync(ct);
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return error.GetString() ?? "";
        }
        catch (JsonException) { }
        return text;
    }

    private static HashSet<string> ReadStringSet(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array) return [];
        return array.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString()!)
            .ToHashSet(StringComparer.Ordinal);
    }

    private static async Task<ClientWebSocket> ConnectMobileAsync(int port, string token)
    {
        var ws = new ClientWebSocket();
        ws.Options.AddSubProtocol(MobileProtocol);
        ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await ws.ConnectAsync(new Uri($"{WsBase(port)}/api/mobile"), timeout.Token);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    private static async Task ExpectConnectRejectedAsync(string url, Action<ClientWebSocket> configure, string message)
    {
        using var ws = new ClientWebSocket();
        configure(ws);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await ws.ConnectAsync(new Uri(url), timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or IOException)
        {
            return;
        }
        throw new InvalidOperationException("Assertion failed: " + message);
    }

    private static async Task<JsonElement> SendRequestAsync(ClientWebSocket ws, string id, string method,
        object? parameters, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "request",
            id,
            method,
            @params = parameters ?? new { },
        });
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
        using var doc = await ReceiveJsonAsync(ws, ct);
        var root = doc.RootElement.Clone();
        if (root.TryGetProperty("id", out var frameId) && frameId.GetString() == id)
            return root;
        throw new InvalidOperationException($"Unexpected frame for {method}: {root}");
    }

    private static Task<JsonElement> HelloAsync(ClientWebSocket ws, string id, int major, int minor,
        string[] capabilities, CancellationToken ct) =>
        SendRequestAsync(ws, id, "hello", new { major, minor, capabilities }, ct);

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket ws, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            var frame = await ws.ReceiveAsync(buffer, ct);
            if (frame.MessageType == WebSocketMessageType.Close)
                throw new InvalidOperationException("WebSocket closed while waiting for a JSON frame.");
            if (frame.MessageType != WebSocketMessageType.Text)
                throw new InvalidOperationException($"Unexpected WebSocket message type: {frame.MessageType}");
            ms.Write(buffer, 0, frame.Count);
            if (frame.EndOfMessage) break;
        }
        return JsonDocument.Parse(ms.ToArray());
    }

    private static JsonElement ExpectResult(JsonElement frame, string id, string context)
    {
        if (!frame.TryGetProperty("type", out var type) || type.GetString() != "result" ||
            !frame.TryGetProperty("id", out var frameId) || frameId.GetString() != id)
            throw new InvalidOperationException($"{context}: expected result frame for {id}, got {frame}");
        return frame.GetProperty("result").Clone();
    }

    private static void ExpectError(JsonElement frame, string id, string code, string context)
    {
        if (!frame.TryGetProperty("type", out var type) || type.GetString() != "error" ||
            !frame.TryGetProperty("id", out var frameId) || frameId.GetString() != id ||
            !frame.TryGetProperty("error", out var error) || error.GetString() != code)
            throw new InvalidOperationException($"{context}: expected error '{code}' for {id}, got {frame}");
    }

    private static async Task<bool> WaitClosedAsync(ClientWebSocket ws, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var frame = await ws.ReceiveAsync(buffer, cts.Token);
                if (frame.MessageType == WebSocketMessageType.Close)
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "seen", closeTimeout.Token); }
                    catch (Exception ex) when (ex is WebSocketException or IOException or ObjectDisposedException
                        or InvalidOperationException or OperationCanceledException) { }
                    return true;
                }
            }
        }
        catch (OperationCanceledException) { return false; }
        catch (WebSocketException) { return true; }
        catch (ObjectDisposedException) { return true; }
    }

    private static string CreateTempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fufu-mobile-relay-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void CleanupTempDir(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }
}
