using Fumo.Acp;
using Fumo.Kernel;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class ExternalAgentFoundationTests
{
    public static async Task RunAsync(string repoRoot)
    {
        var checks = new Checks();
        TestErrorClassifier(checks);
        await TestAcpJsonRpcRoundTripAsync(checks).ConfigureAwait(false);
        await TestAcpAuthRequiredAsync(checks).ConfigureAwait(false);
        await TestMemberMcpPipeAndSecurityAsync(checks).ConfigureAwait(false);
        await TestExternalMemberLifecycleAsync(checks).ConfigureAwait(false);
        await TestUnifiedAcpPluginEndToEndAsync(checks, repoRoot).ConfigureAwait(false);
        await TestRealAgyAcpInitializeSmokeAsync(checks).ConfigureAwait(false);
        await TestRealOmpAndDshAcpInitializeSmokeAsync(checks).ConfigureAwait(false);
    }

    private static void TestErrorClassifier(Checks checks)
    {
        checks.Equal(ExternalAgentTurnStatus.AuthRequired,
            ExternalAgentErrorClassifier.ClassifyFailure("Authentication required", jsonRpcCode: -32000),
            "ACP -32000 maps to AuthRequired");
        checks.Equal(ExternalAgentTurnStatus.AuthRequired,
            ExternalAgentErrorClassifier.ClassifyFailure("error: invalid_grant while refreshing token"),
            "invalid_grant maps to AuthRequired");
        checks.Equal(ExternalAgentTurnStatus.QuotaExhausted,
            ExternalAgentErrorClassifier.ClassifyFailure("RESOURCE_EXHAUSTED: code 429 quota reached"),
            "RESOURCE_EXHAUSTED / 429 maps to QuotaExhausted");
        checks.Equal(ExternalAgentTurnStatus.Failed,
            ExternalAgentErrorClassifier.ClassifyFailure("503 UNAVAILABLE: No capacity available for model"),
            "503 No capacity is NOT misclassified as QuotaExhausted");
        checks.Equal(ExternalAgentTurnStatus.Failed,
            ExternalAgentErrorClassifier.ClassifyFailure("TLS handshake timeout reading stream EOF"),
            "TLS/EOF is NOT misclassified as QuotaExhausted");
        checks.Equal(ExternalAgentTurnStatus.SoftDenied,
            ExternalAgentErrorClassifier.ClassifyFailure("Tool 'write_file' was auto-denied in non-interactive mode"),
            "headless soft-deny maps to SoftDenied");
        var tools = ExternalAgentErrorClassifier.ExtractSoftDeniedTools(
            "warn: soft-denied: run_command\npermission denied for tool: 'write_file'");
        checks.Check(tools.Contains("run_command") && tools.Contains("write_file"),
            "extracts soft-denied tool names from stderr");
    }

    private static (string Exe, string[] Prefix) SelfLaunch()
    {
        var exe = Environment.ProcessPath!;
        var prefix = Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? new[] { typeof(ExternalAgentFoundationTests).Assembly.Location }
            : [];
        return (exe, prefix);
    }

    private static async Task TestAcpJsonRpcRoundTripAsync(Checks checks)
    {
        var work = Directory.CreateTempSubdirectory("fufu-acp-test-").FullName;
        try
        {
            var (exe, prefix) = SelfLaunch();
            var args = prefix.Concat(["--mock-acp-server", "ok"]).ToArray();
            await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(exe, args, work, ClientName: "test-host"));

            var init = await client.InitializeAsync();
            checks.Equal(1, init.ProtocolVersion, "ACP initialize protocolVersion");
            checks.Equal("Mock ACP Server", init.AgentName, "ACP initialize agentName");
            checks.Check(init.SupportsLoadSession && init.SupportsResume && init.SupportsClose, "ACP initialize capabilities");
            checks.Check(init.SupportsListSessions && init.SupportsFork && init.SupportsConfigOptions &&
                init.SupportsHttpMcp && init.SupportsSseMcp && init.SupportsAcpMcp &&
                init.SupportsSteering && init.SupportsImagePrompt && init.SupportsEmbeddedContext,
                "ACP initialize extended capability flags");
            checks.Check(init.AuthMethods.Any(m => m.Id == "oauth-personal"), "ACP initialize authMethods");

            var events = new List<ExternalAgentEvent>();
            var permSeen = new List<ExternalAgentPermissionRequest>();
            var allowNext = true;
            client.SetHandlers(
                (method, payload) =>
                {
                    if (method == "session/update" && AcpJsonRpcClient.MapSessionUpdate(payload) is { } mapped)
                        events.Add(mapped);
                },
                (req, _) =>
                {
                    permSeen.Add(req);
                    return Task.FromResult(allowNext
                        ? new ExternalAgentPermissionDecision(true, req.Options.First(o => o.Kind == "allow_once").OptionId)
                        : ExternalAgentPermissionDecision.Deny);
                });

            var mcp = new ExternalMcpServerSpec("fufucode-labmem", exe, ["team", "mcp", "--member"],
                new Dictionary<string, string> { [LabmemMemberPipe.TokenEnvVar] = "ephemeral-secret" });
            var meta = new JsonObject { ["vendor"] = new JsonObject { ["systemPrompt"] = new JsonObject { ["append"] = "role-hint" } } };
            var session = await client.NewSessionAsync(work, [mcp], [work], meta);
            checks.Equal("sess-100", session.SessionId, "ACP session/new returns sessionId");
            checks.Check(session.Raw.GetProperty("echoMcpName").GetString() == "fufucode-labmem", "ACP session/new forwards per-session mcpServers");
            checks.Check(session.Raw.GetProperty("echoMetaAppend").GetString() == "role-hint", "ACP session/new forwards _meta");

            await client.SetModelAsync(session.SessionId, "mock-model-x");
            await client.SetModeAsync(session.SessionId, "accept-edits");

            var list = await client.ListSessionsAsync(work);
            checks.Equal(1, list.Sessions.Count, "ACP session/list returns session summary");
            checks.Equal("sess-100", list.Sessions[0].SessionId, "ACP session/list sessionId");
            checks.Equal("cur-1", list.NextCursor, "ACP session/list nextCursor");

            var resumed = await client.ResumeSessionAsync(session.SessionId, work, [mcp]);
            checks.Equal("sess-100", resumed.SessionId, "ACP session/resume returns sessionId");
            checks.Equal(2, resumed.ConfigOptions.Count, "ACP session/resume parses configOptions");
            checks.Equal(2, resumed.ConfigOptions[0].Values.Count, "ACP configOptions flattens grouped choices");

            var updatedOpts = await client.SetConfigOptionAsync(session.SessionId, "model", "m-2");
            checks.Equal("m-2", updatedOpts.First(o => o.Id == "model").CurrentValue, "ACP session/set_config_option returns updated options");

            var outcome = await client.PromptAsync(session.SessionId, "hello acp");
            checks.Equal("end_turn", outcome.StopReason, "ACP prompt stopReason");
            checks.Equal(120L, outcome.Usage?.InputTokens, "ACP prompt inputTokens");
            checks.Equal(30L, outcome.Usage?.OutputTokens, "ACP prompt outputTokens");
            checks.Equal(150L, outcome.Usage?.EffectiveTotal, "ACP prompt effectiveTotal");
            checks.Check(events.OfType<ExternalAgentEvent.TextDelta>().Any(t => t.Text.Contains("allow:opt-allow")),
                "ACP bidirectional permission allow round-trip");
            checks.Check(events.OfType<ExternalAgentEvent.ThinkingDelta>().Any(t => t.Text == "thinking..."),
                "ACP maps agent_thought_chunk");
            checks.Check(events.OfType<ExternalAgentEvent.ToolCallUpdated>().Any(t => t.Title == "edit_file" && t.Status == "completed"),
                "ACP maps tool_call_update while tolerating unknown updates");
            checks.Equal(1, permSeen.Count, "ACP invoked permission callback once");

            allowNext = false;
            var denied = await client.PromptAsync(session.SessionId, "second");
            checks.Check(events.OfType<ExternalAgentEvent.TextDelta>().Any(t => t.Text.Contains("deny:cancelled")),
                "ACP bidirectional permission deny round-trip");
            checks.Equal("end_turn", denied.StopReason, "ACP second prompt completed");

            await client.CloseSessionAsync(session.SessionId);
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                var leasedOptions = new AcpClientOptions(exe, [.. prefix, "--mock-acp-server", "leased"], work)
                    { OwnProcessTree = true };
                int descendant;
                await using (var leased = AcpJsonRpcClient.Start(leasedOptions))
                {
                    checks.Equal(1, (await leased.InitializeAsync()).ProtocolVersion, "leased ACP supports duplex stdio");
                    descendant = int.Parse(await File.ReadAllTextAsync(Path.Combine(work, "child.pid")));
                }
                bool running;
                try { using var child = System.Diagnostics.Process.GetProcessById(descendant); running = !child.HasExited; }
                catch (ArgumentException) { running = false; }
                checks.Check(!running && !client.HasExited, "leased ACP reaps descendants without closing the ordinary ACP session");
            }
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task TestAcpAuthRequiredAsync(Checks checks)
    {
        var work = Directory.CreateTempSubdirectory("fufu-acp-auth-").FullName;
        try
        {
            var (exe, prefix) = SelfLaunch();
            await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(exe, prefix.Concat(["--mock-acp-server", "auth"]).ToArray(), work));
            var init = await client.InitializeAsync();
            checks.Check(init.AuthMethods.Count > 0, "auth mock returns authMethods");
            var caught = await checks.CapturesAsync<AcpProtocolException>(() => client.NewSessionAsync(work));
            checks.Equal(-32000, caught?.ErrorCode, "ACP auth error preserves -32000");
            checks.Equal(ExternalAgentTurnStatus.AuthRequired,
                ExternalAgentErrorClassifier.ClassifyFailure(caught?.Message, caught?.ErrorCode),
                "ACP auth error classifies as AuthRequired");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task TestMemberMcpPipeAndSecurityAsync(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("fufu-mcp-member-").FullName;
        var project = Directory.CreateTempSubdirectory("fufu-mcp-proj-").FullName;
        try
        {
            var layout = new AppDataLayout(root);
            var options = new HostRuntimeOptions(layout)
            {
                Port = 0,
                ExtensionRoots = [],
                SchedulePollInterval = TimeSpan.Zero,
                BrowserRelayEnabled = false,
            };
            await using var runtime = await HostRuntime.StartAsync(options);
            runtime.Hub.Manager.SetProjectTrustDecision(project, ProjectTrustDecision.Trust);

            var rootInfo = await runtime.Hub.CreateAsync(new HostCreateArgs(project, "root-op", ExecutionMode: "full"), CancellationToken.None);
            var teams = runtime.Hub.Teams;
            var rootId = rootInfo.Id;
            var rootPermissions = new AgentPermissions
            {
                Approval = ApprovalLevel.Full,
                Dispatch = DispatchPolicy.Default with { Enabled = true, AllowAttach = true, MaxDepth = 3, MaxConcurrency = 4, MaxBatchSize = 4 },
                Grants = AgentGrants.All,
                Edges = AgentEdges.All,
            };
            var rootIdentity = new AgentIdentity(rootId) { Permissions = rootPermissions };
            var teamId = await teams.HumanTeamAsync(rootInfo, new KernelHost("host", project) { Agent = rootIdentity }, 0, CancellationToken.None);

            // 创建受托成员（写入队账本）
            var childId = Guid.NewGuid().ToString("N");
            var childIdentity = new AgentIdentity(childId, teamId)
            {
                OperatorChain = [rootId],
                Template = "worker",
                Permissions = rootPermissions.Delegate(),
            };
            var child = new TeamMember(childId, "agy-worker", "implement feature", "idle", rootId, "ro", Identity: childIdentity, Project: project)
            {
                Backend = "mock-acp",
            };
            SeedMember(layout.Root, teamId, child, rootId);
            // 重启一个干净 HostRuntime 读取落盘团队，模拟真实持久状态
            await runtime.DisposeAsync();
            await using var runtime2 = await HostRuntime.StartAsync(options);
            var teams2 = runtime2.Hub.Teams;
            var (exe, prefix) = SelfLaunch();
            var issued = teams2.IssueMemberMcpBridge(teamId, childId, exe, prefix);
            using var lease = issued.Lease;
            checks.Check(issued.Spec.Env?.ContainsKey(LabmemMemberPipe.TokenEnvVar) == true, "token passed via env var, not cmdline");
            checks.Check(!string.Join(' ', issued.Spec.Args).Contains(issued.Token), "CLI args never contain bearer token");

            // 1. 伪造令牌被拒
            await checks.ThrowsAsync<InvalidOperationException>(() =>
                LabmemMemberPipe.InvokeAsync(issued.PipeName, Convert.ToHexStringLower(new byte[32]), "team", new("status", teamId)),
                "invalid bearer token rejected");

            // 2. 通过真实 LabmemMemberMcpServer stdio JSON-RPC + NamedPipe 调用
            var mcpCalls = string.Join('\n',
            [
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
                """{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}""",
                """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"board","arguments":{"action":"post","title":"Fact A","body":"Verified via MCP"}}}""",
                """{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"board","arguments":{"action":"list"}}}""",
                """{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"team","arguments":{"action":"status"}}}""",
                """{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"team","arguments":{"action":"delete"}}}""",
                """{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"team","arguments":{"action":"summon","goal":"x","memberId":"spoof"}}}""",
                """{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"team","arguments":{"action":"status","teamId":"other-team"}}}""",
            ]) + "\n";

            using var mcpIn = new StringReader(mcpCalls);
            using var mcpOut = new StringWriter();
            await LabmemMemberMcpServer.RunAsync(mcpIn, mcpOut,
                (tool, cmd, ct) => LabmemMemberPipe.InvokeAsync(issued.PipeName, issued.Token, tool, cmd, ct),
                CancellationToken.None);

            var responses = mcpOut.ToString()
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .ToDictionary(el => el.GetProperty("id").GetInt32());

            checks.Equal(3, responses[2].GetProperty("result").GetProperty("tools").GetArrayLength(),
                "member MCP exposes team, msg, board");
            var postText = responses[3].GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            var postResult = JsonSerializer.Deserialize<TeamResult>(postText, LabmemMemberPipe.Json)!;
            checks.Equal(childId, postResult.Entry?.Author, "board post author is forced to token-bound member");
            checks.Check(responses[6].TryGetProperty("error", out _), "member MCP schema rejects delete");
            checks.Check(responses[7].TryGetProperty("error", out _), "member MCP schema rejects forged summon memberId");
            checks.Check(responses[8].GetProperty("result").GetProperty("isError").GetBoolean(),
                "cross-team operation rejected server-side");

            // 3. 阻塞 ask：真实在 MCP 调用内等待对方答复
            var askTask = Task.Run(() =>
                LabmemMemberPipe.InvokeAsync(issued.PipeName, issued.Token, "msg", new("ask", teamId, rootId, Body: "need review", Blocking: true, TimeoutSeconds: 10)));
            string? receiptId = null;
            for (var i = 0; i < 320 && receiptId is null; i++)
            {
                if (askTask.IsFaulted) await askTask;
                await Task.Delay(25);
                var snap = teams2.List().Single(t => t.Id == teamId);
                receiptId = snap.Inbox.FirstOrDefault(n => n.Delivery == "ask" && n.From == childId)?.ReceiptId;
            }
            checks.Check(!string.IsNullOrWhiteSpace(receiptId), "blocking ask persisted in team inbox");
            await teams2.ExecuteAsync(new("reply", teamId, Body: "approved by root", InReplyTo: receiptId), rootId, CancellationToken.None);
            var askReply = await askTask;
            checks.Equal("approved by root", askReply.Message, "blocking MCP ask unblocks and returns exact reply text");

            // 4. 撤销后立刻失效（命名管道随即关闭，连接被拒或快速超时）
            teams2.RevokeMemberMcp(childId);
            Exception? revokedError = null;
            using (var revokeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
            {
                try
                {
                    await LabmemMemberPipe.InvokeAsync(issued.PipeName, issued.Token, "team", new("status", teamId), revokeCts.Token);
                }
                catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or OperationCanceledException)
                {
                    revokedError = ex;
                }
            }
            checks.Check(revokedError is not null, "revoked member token/pipe rejected immediately");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            try { Directory.Delete(project, recursive: true); } catch { }
        }
    }

    private static async Task TestExternalMemberLifecycleAsync(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("fufu-ext-life-").FullName;
        var project = Directory.CreateTempSubdirectory("fufu-ext-proj-").FullName;
        try
        {
            var layout = new AppDataLayout(root);
            var options = new HostRuntimeOptions(layout)
            {
                Port = 0,
                ExtensionRoots = [],
                SchedulePollInterval = TimeSpan.Zero,
                BrowserRelayEnabled = false,
            };
            await using var runtime = await HostRuntime.StartAsync(options);
            runtime.Hub.Manager.SetProjectTrustDecision(project, ProjectTrustDecision.Trust);

            var rootInfo = await runtime.Hub.CreateAsync(new HostCreateArgs(project, "root", ExecutionMode: "full"), CancellationToken.None);
            var rootId = rootInfo.Id;
            var rootPermissions = new AgentPermissions
            {
                Approval = ApprovalLevel.Full,
                Dispatch = DispatchPolicy.Default with { Enabled = true, MaxDepth = 2, MaxConcurrency = 4, MaxBatchSize = 4 },
                Grants = AgentGrants.All,
                Edges = AgentEdges.All,
            };
            var rootIdentity = new AgentIdentity(rootId) { Permissions = rootPermissions };
            var teamId = await runtime.Hub.Teams.HumanTeamAsync(rootInfo, new KernelHost("host", project) { Agent = rootIdentity }, 0, CancellationToken.None);

            var childId = Guid.NewGuid().ToString("N");
            var childIdentity = new AgentIdentity(childId, teamId)
            {
                OperatorChain = [rootId],
                Template = "ext",
                Permissions = rootPermissions.Delegate(),
            };
            var workspace = LabmemWorkspace.Open(layout.Root, project, teamId);
            using (workspace.ForkLogical(childId)) { }
            SeedMember(layout.Root, teamId, new TeamMember(childId, "ext-worker", "goal", "idle", rootId, "rw", Identity: childIdentity, ForkKey: childId, Project: project)
            { TargetRef = workspace.Branch,
                Backend = "fake-ext",
            }, rootId);
            await runtime.DisposeAsync();

            await using var runtime2 = await HostRuntime.StartAsync(options);
            var teams = runtime2.Hub.Teams;
            // 未物化逻辑工作区必须被拒绝
            checks.Throws<NotSupportedException>(() => TeamRuntime.ValidateExternalWorkspace(project, isLogical: true),
                "unmaterialized logical workspace rejected for external member");

            var fake = new ScriptedExternalAdapter();
            teams.RegisterExternalAdapterFactory("fake-ext", () => fake);
            var (exe, prefix) = SelfLaunch();
            teams.ConfigureExternalCliLocator(() => (exe, prefix));

            // 预置一条事实板条目，验证外部成员回合头部收到 [宿主通知] 摘要
            await teams.ExecuteAsync(new("post", teamId, Title: "Rule 1", Body: "Keep clean"), rootId, CancellationToken.None);

            // Round 1: 成功 + 真实 usage
            fake.Next = new(ExternalAgentTurnStatus.Completed, "ext-s1", "done-1", Usage: new(100, 50, null, 150));
            var r1 = await teams.RunExternalMemberTurnAsync(teamId, childId, "first prompt");
            checks.Equal(ExternalAgentTurnStatus.Completed, r1.Status, "round 1 completed");
            checks.Check(fake.LastRequest?.SlotEnvironment?.Count == 2 && fake.LastRequest.WorkingDirectory != project &&
                !File.Exists(Path.Combine(project, "external.txt")) && !r1.Text.Contains(".slots"), "external CLI uses private cwd, port reservation and redacted output");
            using (var reader = workspace.Resume(childId))
            {
                checks.Check(reader.IsLogical && !global::Fumo.WorkspaceExecution.ForegroundActive(reader.Root) &&
                    workspace.Project.Store.Manifest(new(reader.Current)).GetEntry("external.txt") != null,
                    "external CLI returns its lease and captures its edits before settlement");
            }
            checks.Check(fake.LastRequest?.Prompt.Contains("[宿主通知]") == true, "board digest injected into external prompt");
            checks.Equal("auto", fake.LastRequest?.Mode, "full permission in an isolated writable workspace");
            checks.Equal("plan", TeamRuntime.MapExternalExecutionMode(teams.Binding(childId)! with { Workspace = "ro" }).Mode,
                "read-only mode maps conservatively to plan mode");
            checks.Equal(true, fake.LastRequest?.Sandbox, "sandbox enabled by default");
            checks.Equal("fufucode-labmem", fake.LastRequest?.McpServers?.FirstOrDefault()?.Name, "member MCP spec injected");
            var m1 = teams.List().Single(t => t.Id == teamId).Members.Single(m => m.Id == childId);
            checks.Equal("ext-s1", m1.ExternalSessionId, "ExternalSessionId persisted");
            checks.Equal(150L, m1.Tokens, "reported tokens accumulated");
            checks.Equal(0, m1.UnknownTokenMessages, "known usage does not increment unknown counter");

            // Round 2: 成功但 usage=null -> 必须累加 UnknownTokenMessages，不伪造 0
            fake.Next = new(ExternalAgentTurnStatus.Completed, "ext-s1", "done-2", Usage: null);
            await teams.RunExternalMemberTurnAsync(teamId, childId, "second prompt");
            var m2 = teams.List().Single(t => t.Id == teamId).Members.Single(m => m.Id == childId);
            checks.Equal("ext-s1", fake.LastRequest?.ExternalSessionId, "resumes saved ExternalSessionId");
            checks.Equal(150L, m2.Tokens, "missing usage preserves prior known total");
            checks.Equal(1, m2.UnknownTokenMessages, "missing usage honestly increments UnknownTokenMessages");

            // Round 3: 模型热切保留 ExternalSessionId
            var switched = await teams.SwitchExternalMemberModelAsync(teamId, childId, "gemini-4-neon-high", "high", CancellationToken.None);
            checks.Check(switched, "external model switch succeeded");
            checks.Equal("gemini-4-neon-high", fake.SwitchedModel, "adapter SwitchModelAsync called");

            // Round 4: QuotaExhausted 诚实落入 failed 与 Result
            fake.Next = new(ExternalAgentTurnStatus.QuotaExhausted, "ext-s1", "", "配额耗尽 429");
            await teams.RunExternalMemberTurnAsync(teamId, childId, "third prompt");
            var m4 = teams.List().Single(t => t.Id == teamId).Members.Single(m => m.Id == childId);
            checks.Equal("failed", m4.State, "QuotaExhausted marks member failed");
            checks.Check(m4.Result?.Contains("429") == true, "QuotaExhausted error surfaced in member result");

            // Round 5: HostShutdown 必须保持 suspended 可恢复，不得变不可逆 canceled
            fake.Next = new(ExternalAgentTurnStatus.HostShutdown, "ext-s1", "", "host shutdown");
            await teams.RunExternalMemberTurnAsync(teamId, childId, "fourth prompt");
            var m5 = teams.List().Single(t => t.Id == teamId).Members.Single(m => m.Id == childId);
            checks.Equal("suspended", m5.State, "HostShutdown keeps member suspended for recovery");
            checks.Equal("ext-s1", m5.ExternalSessionId, "HostShutdown preserves ExternalSessionId");
        }
        finally
        {
            Starry.Trees.DeleteDirectory(root);
            Starry.Trees.DeleteDirectory(project);
        }
    }

    private static async Task TestUnifiedAcpPluginEndToEndAsync(Checks checks, string repoRoot)
    {
        var stagedDir = Path.Combine(repoRoot, "out", "ext", "backend.acp");
        if (!File.Exists(Path.Combine(stagedDir, "manifest.json")))
        {
            Console.WriteLine("skip unified backend.acp plugin e2e (out/ext/backend.acp not built)");
            return;
        }
        var root = Directory.CreateTempSubdirectory("fufu-acp-ext-").FullName;
        var extRoot = Directory.CreateTempSubdirectory("fufu-acp-extroot-").FullName;
        var work = Directory.CreateTempSubdirectory("fufu-acp-extwork-").FullName;
        try
        {
            var dest = Path.Combine(extRoot, "backend.acp");
            Directory.CreateDirectory(dest);
            foreach (var file in Directory.GetFiles(stagedDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(stagedDir, file);
                var target = Path.Combine(dest, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite: true);
            }

            var (exe, prefix) = SelfLaunch();
            var dataDir = Path.Combine(root, "extensions", "backend.acp");
            Directory.CreateDirectory(dataDir);
            var profilesJson = new JsonObject
            {
                ["profiles"] = new JsonArray
                {
                    new JsonObject { ["id"] = "codex", ["enabled"] = false },
                    new JsonObject { ["id"] = "fumo", ["executables"] = new JsonArray(exe) },
                    new JsonObject { ["id"] = "bad-ps1", ["executables"] = new JsonArray("bad.ps1") },
                    new JsonObject
                    {
                        ["id"] = "mock-strict",
                        ["displayName"] = "Strict Mock ACP",
                        ["executables"] = new JsonArray(exe),
                        ["arguments"] = new JsonArray(prefix.Concat(["--mock-acp-server", "config-strict"]).Select(s => (JsonNode)s).ToArray()),
                    },
                },
            };
            await File.WriteAllTextAsync(Path.Combine(dataDir, "profiles.json"), profilesJson.ToJsonString());

            await using var runtime = new FuFuCode.Core.Extensions.ExtensionRuntime(new FuFuCode.Core.Extensions.ExtensionRuntimeOptions
            {
                DataRoot = root,
                Roots = [extRoot],
                WatchState = false,
            });
            runtime.State.SetEnabled("backend.acp", true);
            await runtime.StartAsync(work);

            var status = runtime.Status("backend.acp")!;
            checks.Equal(FuFuCode.Core.Extensions.ExtensionPhase.Active, status.Phase, $"backend.acp activates cleanly (error={status.Error})");

            var factories = runtime.Services.All<IExternalAgentAdapterFactory>()
                .ToDictionary(f => f.BackendId, StringComparer.OrdinalIgnoreCase);
            checks.Check(factories.ContainsKey("omp") && factories.ContainsKey("dsh") &&
                factories.ContainsKey("claude") && factories.ContainsKey("mock-strict"),
                "backend.acp registers omp, dsh, claude, and custom mock-strict");
            checks.Check(!factories.ContainsKey("codex") && !factories.ContainsKey("fumo") &&
                !factories.ContainsKey("bad-ps1") && !factories.ContainsKey("pi") && !factories.ContainsKey("antigravity"),
                "backend.acp honors disabled override, rejects fumo/.ps1, omits pi/antigravity");

            var panel = runtime.Panels.Items.Single(p => p.PanelId == "backend-acp").BuildSnapshot();
            checks.Check(panel.Rows.Any(r => r.Contains("fumo")) && panel.Rows.Any(r => r.Contains(".ps1")),
                "backend.acp panel surfaces profiles.json rejection diagnostics");

            await using var adapter = factories["mock-strict"].Create();
            var r1 = await adapter.RunTurnAsync(new ExternalAgentTurnRequest(
                Prompt: "strict-turn-1",
                WorkingDirectory: work,
                Model: "m-2",
                Effort: "high",
                Mode: "accept-edits",
                AdditionalDirs: [work]));
            checks.Equal(ExternalAgentTurnStatus.Completed, r1.Status, $"strict ACP turn 1 completed (err={r1.Error})");
            checks.Equal("strict-sess-1", r1.ExternalSessionId, "strict ACP turn 1 returns sessionId");
            checks.Check(r1.Text.Contains("model=m-2") && r1.Text.Contains("effort=high") && r1.Text.Contains("resumed=false"),
                $"strict ACP turn 1 uses set_config_option without additionalDirectories/set_mode (text={r1.Text})");

            var r2 = await adapter.RunTurnAsync(new ExternalAgentTurnRequest(
                Prompt: "strict-turn-2",
                WorkingDirectory: work,
                ExternalSessionId: r1.ExternalSessionId));
            checks.Equal(ExternalAgentTurnStatus.Completed, r2.Status, $"strict ACP turn 2 completed (err={r2.Error})");
            checks.Check(r2.Text.Contains("resumed=true"), $"strict ACP turn 2 uses session/resume instead of session/load (text={r2.Text})");

            checks.Check(await adapter.SwitchModelAsync(r1.ExternalSessionId!, "m-1", "low"),
                "strict ACP SwitchModelAsync succeeds via set_config_option");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            try { Directory.Delete(extRoot, recursive: true); } catch { }
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task TestRealOmpAndDshAcpInitializeSmokeAsync(Checks checks)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var omp = Path.Combine(local, "Tern", "omp", "bin", "omp.exe");
        var dsh = Path.Combine(roaming, "npm", "dsh.cmd");
        var work = Directory.CreateTempSubdirectory("fufu-acp-live-").FullName;
        try
        {
            if (File.Exists(omp))
            {
                await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(
                    omp, ["acp"], work, ClientName: "fufucode-smoke",
                    RequestTimeout: TimeSpan.FromSeconds(20), ShutdownTimeout: TimeSpan.FromSeconds(3)));
                var init = await client.InitializeAsync();
                checks.Equal(1, init.ProtocolVersion, "real omp acp protocolVersion");
                checks.Check(init.SupportsResume && init.SupportsFork && init.SupportsListSessions && init.SupportsClose && init.SupportsSteering,
                    "real omp acp advertises list/fork/resume/close/steering");
                Console.WriteLine($"ok   real omp acp handshake: {init.AgentName} {init.AgentVersion}");
            }
            else
            {
                Console.WriteLine("skip real omp acp initialize (omp.exe not installed)");
            }

            if (File.Exists(dsh))
            {
                await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(
                    dsh, ["--profile", "acp"], work, ClientName: "fufucode-smoke",
                    RequestTimeout: TimeSpan.FromSeconds(20), ShutdownTimeout: TimeSpan.FromSeconds(3)));
                var init = await client.InitializeAsync();
                checks.Equal(1, init.ProtocolVersion, "real dsh acp protocolVersion");
                checks.Check(init.SupportsResume && init.SupportsListSessions && init.SupportsClose &&
                    !init.SupportsLoadSession && !init.SupportsAdditionalDirectories && init.SupportsHttpMcp,
                    "real dsh acp advertises minimal resume/list/close/http-mcp without load/additionalDirectories");
                Console.WriteLine($"ok   real dsh acp handshake: {init.AgentName} {init.AgentVersion}");
            }
            else
            {
                Console.WriteLine("skip real dsh acp initialize (dsh.cmd not installed)");
            }

            var claudeAcp = Path.Combine(roaming, "npm", "claude-agent-acp.cmd");
            var claudeExe = Path.Combine(roaming, "npm", "claude.exe");
            if (File.Exists(claudeAcp))
            {
                var env = File.Exists(claudeExe)
                    ? new Dictionary<string, string> { ["CLAUDE_CODE_EXECUTABLE"] = claudeExe }
                    : null;
                await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(
                    claudeAcp, [], work, EnvironmentVariables: env, ClientName: "fufucode-smoke",
                    RequestTimeout: TimeSpan.FromSeconds(20), ShutdownTimeout: TimeSpan.FromSeconds(3)));
                var init = await client.InitializeAsync();
                checks.Equal(1, init.ProtocolVersion, "real claude-agent-acp protocolVersion");
                checks.Check(init.SupportsLoadSession && init.SupportsResume && init.SupportsFork &&
                    init.SupportsDelete && init.SupportsListSessions && init.SupportsConfigOptions &&
                    init.SupportsAdditionalDirectories && init.SupportsSteering && init.SupportsAcpMcp,
                    "real claude-agent-acp advertises full session/steering/acp-mcp surface");
                Console.WriteLine($"ok   real claude-agent-acp handshake: {init.AgentName} {init.AgentVersion}");
            }
            else
            {
                Console.WriteLine("skip real claude-agent-acp initialize (claude-agent-acp.cmd not installed)");
            }
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static async Task TestRealAgyAcpInitializeSmokeAsync(Checks checks)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var agy = Path.Combine(local, "agy", "bin", "agy.exe");
        if (!File.Exists(agy))
        {
            Console.WriteLine("skip real agy acp initialize (agy.exe not installed)");
            return;
        }
        var work = Directory.CreateTempSubdirectory("fufu-agy-smoke-").FullName;
        try
        {
            await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(
                agy,
                ["acp", "--stdio"],
                work,
                EnvironmentVariables: new Dictionary<string, string> { ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true" },
                ClientName: "fufucode-smoke"));
            var init = await client.InitializeAsync();
            checks.Equal(1, init.ProtocolVersion, "real agy acp protocolVersion");
            checks.Check(!string.IsNullOrWhiteSpace(init.AgentName), "real agy acp agentName");
            checks.Check(init.SupportsLoadSession, "real agy acp supports loadSession");
            Console.WriteLine($"ok   real agy acp handshake: {init.AgentName} {init.AgentVersion}");
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); } catch { }
        }
    }

    private static void SeedMember(string dataRoot, string teamId, TeamMember child, string rootId)
    {
        using var store = new TeamStore(dataRoot);
        var team = store.Get(teamId) ?? throw new InvalidOperationException("team missing");
        store.Append(teamId, "summon", team with
        {
            Members = [.. team.Members, child],
            Edges = [.. team.Edges, new TeamEdge(rootId, child.Id, "operator")],
        });
    }

    private sealed class ScriptedExternalAdapter : IExternalAgentAdapter
    {
        public string BackendId => "fake-ext";
        public string DisplayName => "Fake External";
        public ExternalAgentCapabilities Capabilities { get; } = new(
            SupportsSessionResume: true,
            SupportsModelSwitch: true,
            SupportsMcpInjection: true,
            ReportsTokenUsage: true,
            ApprovalGranularity: ExternalAgentApprovalGranularity.CliSandbox);
        public ExternalAgentTurnRequest? LastRequest { get; private set; }
        public string? SwitchedModel { get; private set; }
        public ExternalAgentTurnResult Next { get; set; } = new(ExternalAgentTurnStatus.Completed, "s1", "ok");

        public Task<ExternalAgentProbeResult> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExternalAgentProbeResult(true, "fake", "1.0.0"));

        public Task<ExternalAgentTurnResult> RunTurnAsync(
            ExternalAgentTurnRequest request,
            Action<ExternalAgentEvent>? onEvent = null,
            Func<ExternalAgentPermissionRequest, CancellationToken, Task<ExternalAgentPermissionDecision>>? onPermission = null,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            var response = Next;
            if (request.SlotEnvironment != null && request.Prompt.Contains("first prompt"))
            {
                File.WriteAllText(Path.Combine(request.WorkingDirectory, "external.txt"), "cli");
                response = response with { Text = response.Text + " " + request.WorkingDirectory };
            }
            onEvent?.Invoke(new ExternalAgentEvent.Completed(response));
            return Task.FromResult(response);
        }

        public Task CancelAsync(string? externalSessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<bool> SwitchModelAsync(string externalSessionId, string model, string? effort = null, CancellationToken cancellationToken = default)
        {
            SwitchedModel = model;
            return Task.FromResult(true);
        }

        public Task CloseSessionAsync(string externalSessionId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>供自测使用的极简真实 ACP stdio JSON-RPC 2.0 模拟服务端。</summary>
    public static async Task RunMockAcpServerAsync(string mode)
    {
        var utf8 = new UTF8Encoding(false);
        using var reader = new StreamReader(Console.OpenStandardInput(), utf8);
        await using var writer = new StreamWriter(Console.OpenStandardOutput(), utf8) { AutoFlush = true };
        long nextPermId = 900;
        var pendingPerms = new Dictionary<long, TaskCompletionSource<string>>();
        string? strictModel = "m-1";
        string? strictEffort = "low";
        bool strictResumed = false;
        if (mode == "sleep") { await Task.Delay(TimeSpan.FromSeconds(30)); return; }
        if (mode == "leased")
        {
            var (exe, prefix) = SelfLaunch();
            var start = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in prefix) start.ArgumentList.Add(arg);
            start.ArgumentList.Add("--mock-acp-server");
            start.ArgumentList.Add("sleep");
            using var child = System.Diagnostics.Process.Start(start)!;
            await File.WriteAllTextAsync("child.pid", child.Id.ToString());
        }

        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("method", out var mProp))
            {
                if (root.TryGetProperty("id", out var rid) && rid.TryGetInt64(out var idVal) && pendingPerms.Remove(idVal, out var tcs))
                {
                    var outcome = root.GetProperty("result").GetProperty("outcome");
                    var tag = outcome.GetProperty("outcome").GetString();
                    var opt = tag == "selected" ? outcome.GetProperty("optionId").GetString() : "cancelled";
                    tcs.TrySetResult(tag == "selected" ? $"allow:{opt}" : "deny:cancelled");
                }
                continue;
            }
            var method = mProp.GetString();
            var id = root.TryGetProperty("id", out var reqId) ? reqId.GetRawText() : null;
            if (method == "initialize" && id != null)
            {
                var caps = mode == "config-strict"
                    ? """{"jsonrpc":"2.0","id":__ID__,"result":{"protocolVersion":1,"agentCapabilities":{"mcpCapabilities":{"http":true},"promptCapabilities":{"image":false,"embeddedContext":false},"sessionCapabilities":{"list":{},"resume":{},"close":{}}},"agentInfo":{"name":"Strict Mock ACP","version":"0.1.0"},"authMethods":[]}}"""
                    : """{"jsonrpc":"2.0","id":__ID__,"result":{"protocolVersion":1,"agentCapabilities":{"loadSession":true,"mcpCapabilities":{"http":true,"sse":true,"acp":true},"promptCapabilities":{"image":true,"embeddedContext":true},"sessionCapabilities":{"list":{},"fork":{},"resume":{},"close":{},"options":{},"additionalDirectories":{}}},"agentInfo":{"name":"Mock ACP Server","version":"0.1.0"},"authMethods":[{"id":"oauth-personal","name":"Google"}],"_meta":{"steering":{"supported":true}}}}""";
                await writer.WriteLineAsync(caps.Replace("__ID__", id));
            }
            else if (method == "session/new" && id != null)
            {
                if (mode == "auth")
                {
                    await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32000,"message":"Authentication required"}}""");
                    continue;
                }
                var p = root.GetProperty("params");
                if (mode == "config-strict")
                {
                    if (p.TryGetProperty("additionalDirectories", out _))
                    {
                        await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32602,"message":"additionalDirectories is not supported"}}""");
                        continue;
                    }
                    strictResumed = false;
                    await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"sessionId":"strict-sess-1","configOptions":[{"id":"model","category":"model","type":"select","currentValue":"{{{strictModel}}}","options":[{"group":"default","options":[{"value":"m-1","name":"M1"},{"value":"m-2","name":"M2"}]}]},{"id":"reasoning_effort","category":"thought_level","type":"select","currentValue":"{{{strictEffort}}}","options":[{"value":"low","name":"Low"},{"value":"high","name":"High"}]}]}}""");
                    continue;
                }
                var mcpName = p.GetProperty("mcpServers")[0].GetProperty("name").GetString();
                var metaAppend = p.GetProperty("_meta").GetProperty("vendor").GetProperty("systemPrompt").GetProperty("append").GetString();
                await writer.WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = JsonNode.Parse(id),
                    ["result"] = new JsonObject
                    {
                        ["sessionId"] = "sess-100",
                        ["echoMcpName"] = mcpName,
                        ["echoMetaAppend"] = metaAppend,
                    },
                }.ToJsonString());
            }
            else if (method == "session/load" && id != null && mode == "config-strict")
            {
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32601,"message":"session/load unsupported"}}""");
            }
            else if (method == "session/list" && id != null)
            {
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"sessions":[{"sessionId":"sess-100","cwd":"C:\\TMP"}],"nextCursor":"cur-1"}}""");
            }
            else if (method == "session/resume" && id != null)
            {
                var p = root.GetProperty("params");
                if (mode == "config-strict" && p.TryGetProperty("additionalDirectories", out _))
                {
                    await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32602,"message":"additionalDirectories is not supported"}}""");
                    continue;
                }
                strictResumed = true;
                var sid = mode == "config-strict" ? "strict-sess-1" : "sess-100";
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"sessionId":"{{{sid}}}","configOptions":[{"id":"model","category":"model","type":"select","currentValue":"{{{strictModel}}}","options":[{"group":"default","options":[{"value":"m-1","name":"M1"},{"value":"m-2","name":"M2"}]}]},{"id":"reasoning_effort","category":"thought_level","type":"select","currentValue":"{{{strictEffort}}}","options":[{"value":"low","name":"Low"},{"value":"high","name":"High"}]}]}}""");
            }
            else if (method == "session/set_config_option" && id != null)
            {
                var p = root.GetProperty("params");
                var cid = p.GetProperty("configId").GetString();
                var val = p.GetProperty("value").GetString();
                if (cid == "model") strictModel = val;
                else if (cid == "reasoning_effort") strictEffort = val;
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{"configOptions":[{"id":"model","category":"model","type":"select","currentValue":"{{{strictModel}}}","options":[{"value":"m-1","name":"M1"},{"value":"m-2","name":"M2"}]},{"id":"reasoning_effort","category":"thought_level","type":"select","currentValue":"{{{strictEffort}}}","options":[{"value":"low","name":"Low"},{"value":"high","name":"High"}]}]}}""");
            }
            else if (method is "session/set_mode" && id != null && mode == "config-strict")
            {
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32601,"message":"modes unsupported"}}""");
            }
            else if (method is "session/set_model" or "session/set_mode" or "session/close" && id != null)
            {
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{id}}},"result":{}}""");
            }
            else if (method == "session/prompt" && id != null)
            {
                if (mode == "config-strict")
                {
                    var text = $"model={strictModel};effort={strictEffort};resumed={(strictResumed ? "true" : "false")}";
                    await writer.WriteLineAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "session/update",
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = "strict-sess-1",
                            ["update"] = new JsonObject
                            {
                                ["sessionUpdate"] = "agent_message_chunk",
                                ["content"] = new JsonObject { ["text"] = text },
                            },
                        },
                    }.ToJsonString());
                    await writer.WriteLineAsync(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(id),
                        ["result"] = new JsonObject { ["stopReason"] = "end_turn" },
                    }.ToJsonString());
                    continue;
                }
                var promptId = id;
                var permId = nextPermId++;
                var waiter = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                pendingPerms[permId] = waiter;
                await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess-100","update":{"sessionUpdate":"agent_thought_chunk","content":{"text":"thinking..."}}}}""");
                await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess-100","update":{"sessionUpdate":"unknown_future_event"}}}""");
                await writer.WriteLineAsync("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess-100","update":{"sessionUpdate":"tool_call_update","toolCallId":"tc-1","title":"edit_file","status":"completed"}}}""");
                await writer.WriteLineAsync($$$"""{"jsonrpc":"2.0","id":{{{permId}}},"method":"session/request_permission","params":{"sessionId":"sess-100","toolCall":{"toolCallId":"tc-2","title":"write_file","kind":"edit"},"options":[{"optionId":"opt-allow","name":"Allow once","kind":"allow_once"},{"optionId":"opt-deny","name":"Deny","kind":"reject_once"}]}}""");

                _ = Task.Run(async () =>
                {
                    var decision = await waiter.Task.ConfigureAwait(false);
                    var chunk = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "session/update",
                        ["params"] = new JsonObject
                        {
                            ["sessionId"] = "sess-100",
                            ["update"] = new JsonObject
                            {
                                ["sessionUpdate"] = "agent_message_chunk",
                                ["content"] = new JsonObject { ["text"] = $"decision={decision}" },
                            },
                        },
                    };
                    await writer.WriteLineAsync(chunk.ToJsonString()).ConfigureAwait(false);
                    var reply = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(promptId),
                        ["result"] = new JsonObject
                        {
                            ["stopReason"] = "end_turn",
                            ["usage"] = new JsonObject { ["inputTokens"] = 120, ["outputTokens"] = 30 },
                        },
                    };
                    await writer.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
                });
            }
        }
    }
}
