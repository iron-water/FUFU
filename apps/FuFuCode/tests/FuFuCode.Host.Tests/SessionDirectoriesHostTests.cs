using Fumo.Kernel;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.BrowserRelay;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Host.Tests;

/// <summary>
/// 多目录绑定宿主与客户端协议回归测试：
/// SQLite v5->v6 迁移与 CRUD、HostRuntime + 双 RemoteSession 热广播与跨目录发现、
/// BrowserRelay REST /api/sessions/{id}/directories 与 Git 路由、CLI 参数解析。
/// </summary>
internal static class SessionDirectoriesHostTests
{
    public static async Task RunAsync()
    {
        TestMetadataMigrationAndCrud();
        await TestDaemonMultiClientSyncAndDiscoveryAsync();
        await TestBrowserRelayDirectoriesAndGitAsync();
        await TestPrimaryWorkspaceHotSwitchIsolationAndCheckpointsAsync();
        await TestAiToolProactiveMidTurnWorkspaceSwitchAsync();
        await TestLabmemRootAiWorkspaceSwitchDoesNotSelfBlockAsync();
        await TestPrimarySwitchTrustGateAndBrowserRelayAsync();
        await TestConcurrentMultiSessionSubscribeAndDisposeAsync();
        TestCliOptionsParsing();
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException("SessionDirectoriesHostTests failed: " + message);
    }

    private static void TestMetadataMigrationAndCrud()
    {
        var root = Fixture.NewRoot("sdir-db");
        try
        {
            var layout = new AppDataLayout(Path.Combine(root, "data"));
            layout.EnsureCreated();
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var extraA = Directory.CreateDirectory(Path.Combine(root, "extraA")).FullName;
            var extraB = Directory.CreateDirectory(Path.Combine(root, "extraB")).FullName;

            // Seed a real v5 SQLite database with 1 project + 1 session.
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = layout.DatabasePath, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false
            }.ToString()))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE projects (id TEXT PRIMARY KEY, path TEXT NOT NULL, path_key TEXT NOT NULL UNIQUE, source_id TEXT REFERENCES projects(id));
                    CREATE TABLE sessions (
                      id TEXT PRIMARY KEY, project_id TEXT NOT NULL REFERENCES projects(id),
                      file_path TEXT UNIQUE, name TEXT, was_active INTEGER NOT NULL DEFAULT 0,
                      last_opened_utc TEXT NOT NULL DEFAULT '1970-01-01T00:00:00+00:00',
                      parent_session_id TEXT, fork_entry_id TEXT, forked_at_utc TEXT,
                      backend_id TEXT NOT NULL DEFAULT 'fumo', backend_session_id TEXT
                    );
                    CREATE TABLE drafts (session_id TEXT PRIMARY KEY REFERENCES sessions(id) ON DELETE CASCADE, text TEXT NOT NULL);
                    CREATE TABLE preferences (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    INSERT INTO projects(id, path, path_key) VALUES ('p1', $path, $key);
                    INSERT INTO sessions(id, project_id, name, was_active) VALUES ('s1', 'p1', 'demo', 1);
                    PRAGMA user_version = 5;
                    """;
                var normPrimary = AppDataLayout.NormalizeProjectPath(primary);
                cmd.Parameters.AddWithValue("$path", normPrimary);
                cmd.Parameters.AddWithValue("$key", OperatingSystem.IsWindows() ? normPrimary.ToUpperInvariant() : normPrimary);
                cmd.ExecuteNonQuery();
            }

            // Open DesktopMetadataStore -> migrates v5 to v6 with backup.
            var store = new DesktopMetadataStore(layout);
            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = layout.DatabasePath, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            {
                conn.Open();
                using var ver = conn.CreateCommand();
                ver.CommandText = "PRAGMA user_version";
                Assert(Convert.ToInt32(ver.ExecuteScalar()) == DesktopMetadataStore.SchemaVersion,
                    "database migrated to schema version 6");
            }
            Assert(Directory.GetFiles(Path.GetDirectoryName(layout.DatabasePath)!, $"*.before-v{DesktopMetadataStore.SchemaVersion}-*.bak").Length == 1,
                "pre-migration backup written during schema upgrade");

            store.AddSessionDirectory("s1", new SessionDirectoryBinding(extraA, SessionDirectoryAccess.ReadOnly, "ref"));
            store.AddSessionDirectory("s1", new SessionDirectoryBinding(extraB, SessionDirectoryAccess.ReadWrite, null));
            var list = store.ListSessionDirectories("s1");
            Assert(list.Count == 2 && list[0] is { Alias: "ref", IsReadOnly: true } && !list[1].IsReadOnly,
                "AddSessionDirectory and ListSessionDirectories preserve order, access and alias");

            var map = store.ListSessionDirectoriesMap(["s1"]);
            Assert(map.TryGetValue("s1", out var mapped) && mapped.Count == 2,
                "ListSessionDirectoriesMap batch-loads bindings");

            Assert(store.SessionContainsDirectory("s1", primary) &&
                   store.SessionContainsDirectory("s1", extraA) &&
                   !store.SessionContainsDirectory("s1", root),
                "SessionContainsDirectory checks primary and additional directories");

            var found = store.ListSessionsByAdditionalDirectory(extraA);
            Assert(found.Count == 1 && found[0].Id == "s1",
                "ListSessionsByAdditionalDirectory locates session by bound extra dir");

            Assert(store.RemoveSessionDirectory("s1", "ref") && store.ListSessionDirectories("s1").Count == 1,
                "RemoveSessionDirectory removes by alias");

            store.SetSessionDirectories("s1", [new SessionDirectoryBinding(extraA, SessionDirectoryAccess.ReadWrite, "a")]);
            Assert(store.ListSessionDirectories("s1").Count == 1 && !store.ListSessionDirectories("s1")[0].IsReadOnly,
                "SetSessionDirectories replaces bindings atomically");

            using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = layout.DatabasePath, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            {
                conn.Open();
                using var fk = conn.CreateCommand();
                fk.CommandText = "PRAGMA foreign_keys=ON; DELETE FROM sessions WHERE id = 's1';";
                fk.ExecuteNonQuery();
            }
            Assert(store.ListSessionDirectories("s1").Count == 0,
                "ON DELETE CASCADE clears session_directories when session is deleted");
        }
        finally { Fixture.TryDelete(root); }
    }

    private static async Task TestDaemonMultiClientSyncAndDiscoveryAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var extraA = Directory.CreateDirectory(Path.Combine(fixture.Root, "extraA")).FullName;
        var extraB = Directory.CreateDirectory(Path.Combine(fixture.Root, "extraB")).FullName;

        await using var c1 = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("fui-1"),
            new HostCreateArgs(
                fixture.ProjectDirectory,
                Trust: true,
                AdditionalDirectories: [new SessionDirectoryBinding(extraA, SessionDirectoryAccess.ReadOnly, "ref")]));
        Assert(c1.AdditionalDirectories.Count == 1 && c1.AdditionalDirectories[0] is { Alias: "ref", IsReadOnly: true },
            "CreateAsync seeds initial AdditionalDirectories");

        await using var c2 = await RemoteSession.OpenAsync(fixture.RemoteOptions("app-2"), c1.Id);
        Assert(c2.AdditionalDirectories.Count == 1 && c2.AdditionalDirectories[0].Alias == "ref",
            "second subscriber receives initial AdditionalDirectories in snapshot");

        // Live AddDirectory on c1 broadcasts updated HostSessionState to c2.
        var c2Updated = new TaskCompletionSource<IReadOnlyList<SessionDirectoryBinding>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pump = Task.Run(async () =>
        {
            await foreach (var upd in c2.Updates.ReadAllAsync(cts.Token))
            {
                if (upd is RemoteUpdate.State { Value.AdditionalDirectories: { Count: 2 } dirs })
                {
                    c2Updated.TrySetResult(dirs);
                    break;
                }
            }
        });

        var stateAfterAdd = await c1.AddDirectoryAsync(extraB, SessionDirectoryAccess.ReadWrite, "work", cts.Token);
        Assert(stateAfterAdd.AdditionalDirectories?.Count == 2, "c1 AddDirectoryAsync returns 2 bound dirs");

        var broadcastDirs = await c2Updated.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Assert(broadcastDirs.Count == 2 && broadcastDirs[1].Alias == "work",
            "c2 receives live State broadcast with newly added directory");

        // SessionHub.List queried from extraB discovers the session.
        var discovered = await RemoteSession.QueryAsync<HostSessionInfo[]>(
            fixture.RemoteOptions("cli-list"),
            HostProtocol.Ops.List,
            new HostListArgs(extraB),
            cts.Token);
        Assert(discovered.Any(s => s.Id == c1.Id && s.AdditionalDirectories is { Count: 2 }),
            "SessionHub.List discovers session from bound additional directory with AdditionalDirectories populated");

        var stateAfterRm = await c1.RemoveDirectoryAsync("ref", cts.Token);
        Assert(stateAfterRm.AdditionalDirectories?.Count == 1 && stateAfterRm.AdditionalDirectories[0].Alias == "work",
            "RemoveDirectoryAsync removes by alias");

        var stateAfterSet = await c1.SetDirectoriesAsync([], cts.Token);
        Assert(stateAfterSet.AdditionalDirectories is { Count: 0 },
            "SetDirectoriesAsync clears bindings");

        await cts.CancelAsync();
        try { await pump; } catch (OperationCanceledException) { }
    }

    private static async Task TestBrowserRelayDirectoriesAndGitAsync()
    {
        await using var fixture = await Fixture.CreateAsync(browserRelay: false);
        var extraRepo = Directory.CreateDirectory(Path.Combine(fixture.Root, "extra-repo")).FullName;

        // Initialize a tiny git repo inside extraRepo with one untracked file so /api/git/changes succeeds.
        using (var git = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", "init -q")
        {
            WorkingDirectory = extraRepo, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }))
        {
            Assert(git is not null, "git process launched");
            await git!.WaitForExitAsync();
            Assert(git.ExitCode == 0, "git init succeeded in extraRepo");
        }
        File.WriteAllText(Path.Combine(extraRepo, "note.txt"), "hello-extra-git\n");

        await using var created = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("relay-seed"),
            new HostCreateArgs(fixture.ProjectDirectory, Trust: true));

        var devices = new BrowserRelayDeviceStore(fixture.Layout);
        var (code, _) = devices.GeneratePairingCode();
        var paired = devices.TryPair(code, "TestClient", null);
        Assert(paired.Kind == BrowserRelayDeviceStore.PairOutcomeKind.Success && paired.Token is not null, "relay device paired");

        await using var relayService = new BrowserRelaySessionService(fixture.Layout, fixture.Runtime.Hub.Manager)
        {
            Host = fixture.Runtime.Hub,
            ActiveProjectPathAccessor = () => fixture.ProjectDirectory,
        };
        await using var server = new BrowserRelayServer(fixture.Layout, devices, relayService);
        Assert(await server.StartAsync(0, IPAddress.Loopback), "relay server started on loopback");
        var port = server.Port;

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.Token);

        // POST /api/sessions/{id}/directories
        using (var post = await http.PostAsync($"/api/sessions/{created.Id}/directories",
            new StringContent(JsonSerializer.Serialize(new { path = extraRepo, access = "ro", alias = "docs" }), Encoding.UTF8, "application/json")))
        {
            var body = await post.Content.ReadAsStringAsync();
            Assert(post.StatusCode == HttpStatusCode.OK && body.Contains("\"alias\":\"docs\"", StringComparison.Ordinal),
                $"POST directories succeeded: {post.StatusCode} {body}");
        }

        // GET /api/sessions/{id}/directories
        using (var get = await http.GetAsync($"/api/sessions/{created.Id}/directories"))
        {
            var body = await get.Content.ReadAsStringAsync();
            Assert(get.StatusCode == HttpStatusCode.OK && body.Contains("extra-repo", StringComparison.Ordinal),
                $"GET directories lists bound extra repo: {body}");
        }

        // GET /api/git/changes?project=<extraRepo> is authorized because extraRepo is bound to a session.
        using (var gitResp = await http.GetAsync($"/api/git/changes?project={Uri.EscapeDataString(extraRepo)}"))
        {
            var body = await gitResp.Content.ReadAsStringAsync();
            Assert(gitResp.StatusCode == HttpStatusCode.OK && body.Contains("note.txt", StringComparison.Ordinal),
                $"GET /api/git/changes works for bound additional dir: {gitResp.StatusCode} {body}");
        }

        // PUT /api/sessions/{id}/directories -> flip ro to rw
        using (var put = await http.PutAsync($"/api/sessions/{created.Id}/directories",
            new StringContent(JsonSerializer.Serialize(new
            {
                directories = new[] { new { path = extraRepo, access = "rw", alias = "docs" } }
            }), Encoding.UTF8, "application/json")))
        {
            var body = await put.Content.ReadAsStringAsync();
            Assert(put.StatusCode == HttpStatusCode.OK && body.Contains("\"access\":\"rw\"", StringComparison.Ordinal),
                $"PUT directories updated access: {put.StatusCode} {body}");
        }

        // DELETE /api/sessions/{id}/directories?pathOrAlias=docs
        using (var del = await http.DeleteAsync($"/api/sessions/{created.Id}/directories?pathOrAlias=docs"))
        {
            var body = await del.Content.ReadAsStringAsync();
            Assert(del.StatusCode == HttpStatusCode.OK && body.Contains("\"additionalDirectories\":[]", StringComparison.Ordinal),
                $"DELETE directories cleared binding: {del.StatusCode} {body}");
        }
    }

    private static void TestCliOptionsParsing()
    {
        var chat = CliOptions.Parse(["--add-dir", "C:\\repoB", "--add-dir=ro:ref=C:\\docs", "chat", "hi"]);
        Assert(chat.Command == "chat" &&
               chat.AddDirs is { Count: 2 } &&
               chat.AddDirs[0] == "C:\\repoB" &&
               chat.AddDirs[1] == "ro:ref=C:\\docs",
            "CliOptions.Parse collects repeatable --add-dir in both forms");

        var dirsCmd = CliOptions.Parse(["dirs", "add", "--ro", "C:\\docs"]);
        Assert(dirsCmd.Command == "dirs" && dirsCmd.Arguments.SequenceEqual(["add", "--ro", "C:\\docs"]),
            "CliOptions.Parse routes dirs subcommand and arguments");

        var switchCmd = CliOptions.Parse(["dirs", "switch", "--keep-old", "--trust", "C:\\Projects\\Fufu"]);
        Assert(switchCmd.Command == "dirs" &&
               switchCmd.Arguments.SequenceEqual(["switch", "--keep-old", "--trust", "C:\\Projects\\Fufu"]),
            "CliOptions.Parse routes dirs switch flags and target path");
    }

    private static async Task TestPrimaryWorkspaceHotSwitchIsolationAndCheckpointsAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var projA = fixture.ProjectDirectory;
        var projB = Directory.CreateDirectory(Path.Combine(fixture.Root, "project-b")).FullName;
        File.WriteAllText(Path.Combine(projA, "AGENTS.md"), "# Project A\nPROJECT_A_CONVENTION_111\n");
        File.WriteAllText(Path.Combine(projA, "a_only.txt"), "content-a-v1\n");
        File.WriteAllText(Path.Combine(projB, "AGENTS.md"), "# Project B\nPROJECT_B_CONVENTION_222\n");
        File.WriteAllText(Path.Combine(projB, "b_only.txt"), "content-b-v1\n");

        // Create sibling sessions in both projects to verify single-session isolation.
        await using var otherA = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("other-a"),
            new HostCreateArgs(projA, Name: "SiblingA", Trust: true));
        await using var otherB = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("other-b"),
            new HostCreateArgs(projB, Name: "SiblingB", Trust: true));

        // Create target session in Project A, bind Project B as alias 'projB', send a real turn so history + usage + checkpoint exist.
        await using var c1 = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("fui-1"),
            new HostCreateArgs(
                projA,
                Name: "MainConv",
                Trust: true,
                AdditionalDirectories: [new SessionDirectoryBinding(projB, SessionDirectoryAccess.ReadWrite, "projB")]));
        var originalId = c1.Id;
        fixture.Runtime.Hub.Manager.Metadata.SetDraft(originalId, "keep-my-draft");

        await using var c2 = await RemoteSession.OpenAsync(fixture.RemoteOptions("app-2"), originalId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        await SendAndWaitSettledAsync(c1, "hello in project A", cts.Token);
        var usageBefore = c1.State.Usage;
        Assert(usageBefore is { AssistantMessageCount: >= 1 }, "turn in Project A recorded assistant usage");

        // Watch c2 for live Resynced to Project B without restarting host or re-creating RemoteSession.
        var c2ResyncedToB = new TaskCompletionSource<HostSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var c2Pump = Task.Run(async () =>
        {
            await foreach (var upd in c2.Updates.ReadAllAsync(cts.Token))
            {
                if (upd is RemoteUpdate.Resynced { Snapshot: var snap } &&
                    string.Equals(snap.Session.ProjectPath, projB, PlatformFs.PathComparison))
                {
                    c2ResyncedToB.TrySetResult(snap);
                    break;
                }
            }
        });

        // Hot-switch by alias 'projB' with keepOldAsAdditional = true!
        var switched = await c1.SwitchDirectoryAsync("projB", keepOldAsAdditional: true, trust: true, cts.Token);
        Assert(switched.Changed &&
               switched.Session.Id == originalId &&
               string.Equals(switched.NewProjectPath, projB, PlatformFs.PathComparison) &&
               switched.CheckpointsAvailable,
            $"SwitchDirectoryAsync succeeded with checkpoints available: {switched.CheckpointsNote}");

        var snapB = await c2ResyncedToB.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert(snapB.Session.Id == originalId &&
               string.Equals(snapB.Session.ProjectPath, projB, PlatformFs.PathComparison) &&
               snapB.History.Native.Any(m => m.Content.Contains("hello in project A", StringComparison.Ordinal)),
            "second subscriber c2 hot-resynced to Project B with full history and same session ID");
        Assert(c1.AdditionalDirectories.Any(d => string.Equals(d.Path, projA, PlatformFs.PathComparison)) &&
               !c1.AdditionalDirectories.Any(d => string.Equals(d.Path, projB, PlatformFs.PathComparison)),
            "keepOldAsAdditional kept Project A as additional dir and pruned Project B self-binding");

        // Draft, title, and sibling sessions remain intact.
        var meta = fixture.Runtime.Hub.Manager.Metadata;
        Assert(meta.GetDraft(originalId) == "keep-my-draft", "draft preserved across primary switch");
        Assert(meta.GetSession(originalId).Name == "MainConv", "session title preserved across primary switch");
        Assert(meta.GetProject(meta.GetSession(otherA.Id).ProjectId).Path == projA, "sibling session in Project A untouched");
        Assert(meta.GetProject(meta.GetSession(otherB.Id).ProjectId).Path == projB, "sibling session in Project B untouched");

        // Send a turn in Project B: verify Project B's AGENTS.md was reloaded and usage accumulated!
        await WaitForResyncToAsync(c1, projB, cts.Token);
        await SendAndWaitSettledAsync(c1, "now in project B", cts.Token);
        var lastReqBody = fixture.Model.Requests.Last();
        Assert(lastReqBody.Contains("PROJECT_B_CONVENTION_222", StringComparison.Ordinal) &&
               lastReqBody.Contains("hello in project A", StringComparison.Ordinal),
            "next model request in Project B includes Project B AGENTS.md AND full history from Project A");
        Assert(c1.State.Usage is { AssistantMessageCount: >= 2 }, "billing/usage accumulated across primary switch");

        // Switch BACK to Project A: Project A's Starry store & checkpoints remain intact!
        var switchedBack = await c1.SwitchDirectoryAsync(projA, keepOldAsAdditional: false, trust: true, cts.Token);
        Assert(switchedBack.Changed &&
               switchedBack.Session.Id == originalId &&
               string.Equals(switchedBack.NewProjectPath, projA, PlatformFs.PathComparison) &&
               switchedBack.CheckpointsAvailable,
            "switching back to Project A rebinds Project A Starry store cleanly");
        await WaitForResyncToAsync(c1, projA, cts.Token);
        await SendAndWaitSettledAsync(c1, "back in project A", cts.Token);
        var backReqBody = fixture.Model.Requests.Last();
        Assert(backReqBody.Contains("PROJECT_A_CONVENTION_111", StringComparison.Ordinal) &&
               backReqBody.Contains("now in project B", StringComparison.Ordinal),
            "after switching back to Project A, Project A AGENTS.md is active and Project B history is preserved");

        await cts.CancelAsync();
        try { await c2Pump; } catch (OperationCanceledException) { }
    }

    private static async Task TestAiToolProactiveMidTurnWorkspaceSwitchAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var projA = fixture.ProjectDirectory;
        var projB = Directory.CreateDirectory(Path.Combine(fixture.Root, "ai-target-b")).FullName;
        File.WriteAllText(Path.Combine(projA, "AGENTS.md"), "# Proj A\nAI_ORIGIN_A_777\n");
        File.WriteAllText(Path.Combine(projB, "AGENTS.md"), "# Proj B\nAI_TARGET_B_888\n");
        File.WriteAllText(Path.Combine(projB, "b_secret.txt"), "B_ONLY_PAYLOAD_999\n");

        // Scripted AI turn:
        // Step 1 (in Project A): AI calls workspace(action="switch", path=projB)
        // Step 2 (auto-continued in Project B!): AI calls read_file("b_secret.txt")
        // Step 3 (in Project B): AI replies with final text
        fixture.Model.ToolCalls.Enqueue(("workspace", JsonSerializer.Serialize(new { action = "switch", path = projB })));
        fixture.Model.ToolCalls.Enqueue(("read_file", JsonSerializer.Serialize(new { path = "b_secret.txt" })));
        fixture.Model.Chunks = ["AI switched to B and read b_secret.txt"];

        await using var client = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("fui-ai"),
            new HostCreateArgs(projA, Trust: true, ExecutionMode: "full"));
        var sessionId = client.Id;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var switchedAndCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawResyncedToB = false;
        var pump = Task.Run(async () =>
        {
            await foreach (var upd in client.Updates.ReadAllAsync(cts.Token))
            {
                if (upd is RemoteUpdate.Resynced { Snapshot: var snap } &&
                    string.Equals(snap.Session.ProjectPath, projB, PlatformFs.PathComparison))
                {
                    sawResyncedToB = true;
                }
                else if (sawResyncedToB && upd is RemoteUpdate.Event { Value: SessionEvent.TurnSettled { Outcome: SessionOutcome.Completed } })
                {
                    switchedAndCompleted.TrySetResult(true);
                    break;
                }
            }
        });

        await client.SendAsync("switch to project B and inspect b_secret.txt", HostDelivery.Immediate, cancellationToken: cts.Token);
        Assert(await switchedAndCompleted.Task.WaitAsync(TimeSpan.FromSeconds(20)),
            "AI mid-turn workspace(action=\"switch\") hot-switched session and completed continuation turn in Project B");

        Assert(client.Id == sessionId && string.Equals(client.Info.ProjectPath, projB, PlatformFs.PathComparison),
            "client session ID preserved and primary ProjectPath updated live to Project B");

        var requests = fixture.Model.Requests.ToArray();
        Assert(requests.Length >= 3, $"expected >= 3 model requests across switch + read_file + final reply, got {requests.Length}");
        Assert(requests[1].Contains("AI_TARGET_B_888", StringComparison.Ordinal),
            "continuation request after AI workspace switch loaded Project B's AGENTS.md");
        Assert(requests[2].Contains("B_ONLY_PAYLOAD_999", StringComparison.Ordinal),
            "read_file with relative path in continued turn read Project B's file");

        await cts.CancelAsync();
        try { await pump; } catch (OperationCanceledException) { }
    }

    private static async Task TestLabmemRootAiWorkspaceSwitchDoesNotSelfBlockAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var projA = fixture.ProjectDirectory;
        var projB = Directory.CreateDirectory(Path.Combine(fixture.Root, "labmem-root-target-b")).FullName;
        File.WriteAllText(Path.Combine(projA, "a.txt"), "from-A\n");
        File.WriteAllText(Path.Combine(projB, "b_file.txt"), "LABMEM_ROOT_SWITCH_B_555\n");

        fixture.Model.Chunks = ["subordinate done"];
        await using var client = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("fui-labmem-root"),
            new HostCreateArgs(projA, Trust: true, ExecutionMode: "full"));
        var rootId = client.Id;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        // 1. Summon one subordinate in Project A, wait for it to finish, then retire it.
        var teams = fixture.Runtime.Hub.Teams;
        var summoned = await teams.ExecuteAsync(
            new TeamCommand("summon", Goal: "initial work in A", Workspace: "ro",
                Tasks: [new TeamTask("inspect projA", Name: "sub-a", Workspace: "ro")]),
            actor: rootId,
            cts.Token);
        var teamId = summoned.Teams[0].Id;
        var subId = summoned.Teams[0].Members.Single(m => m.Id != rootId).Id;

        var waitDeadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < waitDeadline)
        {
            var snap = teams.FindTeamForMember(rootId);
            var sub = snap?.Members.FirstOrDefault(m => m.Id == subId);
            if (sub is not null && sub.State != "running" && sub.State != "waiting") break;
            await Task.Delay(50, cts.Token);
        }
        await teams.ExecuteAsync(new TeamCommand("retire", teamId, MemberId: subId), actor: rootId, cts.Token);

        var beforeSwitch = teams.FindTeamForMember(rootId);
        Assert(beforeSwitch is not null && beforeSwitch.Members.Single(m => m.Id == subId).State == "ended",
            "subordinate is retired before root switches workspace");

        // 2. Now root session calls workspace(action="switch") mid-turn while root itself is State="running" in the team!
        fixture.Model.ToolCalls.Enqueue(("workspace", JsonSerializer.Serialize(new { action = "switch", path = projB })));
        fixture.Model.ToolCalls.Enqueue(("read_file", JsonSerializer.Serialize(new { path = "b_file.txt" })));
        fixture.Model.Chunks = ["root switched to B without self-blocking"];

        var switchedAndCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawResyncedToB = false;
        var pump = Task.Run(async () =>
        {
            await foreach (var upd in client.Updates.ReadAllAsync(cts.Token))
            {
                if (upd is RemoteUpdate.Resynced { Snapshot: var snap } &&
                    string.Equals(snap.Session.ProjectPath, projB, PlatformFs.PathComparison))
                {
                    sawResyncedToB = true;
                }
                else if (sawResyncedToB && upd is RemoteUpdate.Event { Value: SessionEvent.TurnSettled { Outcome: SessionOutcome.Completed } })
                {
                    switchedAndCompleted.TrySetResult(true);
                    break;
                }
            }
        });

        await client.SendAsync("switch workspace to projB and read b_file.txt", HostDelivery.Immediate, cancellationToken: cts.Token);
        Assert(await switchedAndCompleted.Task.WaitAsync(TimeSpan.FromSeconds(20)),
            "Labmem root session AI mid-turn workspace(action=\"switch\") succeeded without self-blocking");
        await WaitForResyncToAsync(client, projB, cts.Token);

        Assert(string.Equals(client.Info.ProjectPath, projB, PlatformFs.PathComparison),
            "root session ProjectPath updated to Project B");
        Assert(fixture.Model.Requests.Last().Contains("LABMEM_ROOT_SWITCH_B_555", StringComparison.Ordinal),
            "continued turn read Project B file after Labmem root switch");

        // 3. Root member's persisted Project is updated to Project B and State settled back to idle.
        var afterSwitch = teams.FindTeamForMember(rootId);
        var rootMember = afterSwitch?.Members.Single(m => m.Id == rootId);
        Assert(rootMember is not null && string.Equals(rootMember.Project, projB, PlatformFs.PathComparison),
            $"Labmem root member Project updated to Project B (actual: {rootMember?.Project})");

        // 4. Subsequent summon in Project B succeeds (no owner.Project mismatch in PrepareView).
        fixture.Model.Chunks = ["subordinate in B done"];
        var summonedB = await teams.ExecuteAsync(
            new TeamCommand("summon", TeamId: teamId, Goal: "work in B", Workspace: "ro",
                Tasks: [new TeamTask("inspect projB", Name: "sub-b", Workspace: "ro")]),
            actor: rootId,
            cts.Token);
        var subBId = summonedB.Teams[0].Members.Single(m => m.Name == "sub-b").Id;
        var subBMember = teams.FindTeamForMember(rootId)!.Members.Single(m => m.Id == subBId);
        Assert(string.Equals(subBMember.Project, projB, PlatformFs.PathComparison),
            $"new subordinate summoned after root switch binds cleanly to Project B (actual: {subBMember.Project})");

        // 5. While another subordinate is actively running, switching is still rejected.
        var blockGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fixture.Model.Chunks = ["busy-part-1", "busy-part-2"];
        fixture.Model.Hold = blockGate.Task;
        try
        {
            var summonedBusy = await teams.ExecuteAsync(
                new TeamCommand("summon", TeamId: teamId, Goal: "busy work in B", Workspace: "ro",
                    Tasks: [new TeamTask("stay busy", Name: "sub-busy", Workspace: "ro")]),
                actor: rootId,
                cts.Token);
            var blocked = await fixture.Runtime.Hub.PrepareAiWorkspaceSwitchAsync(
                rootId, new WorkspaceSwitchRequest(projA, false, false), cts.Token);
            Assert(!blocked.Success && blocked.Message.Contains("其他成员处于运行/等待状态", StringComparison.Ordinal),
                $"switching while another subordinate is active must still be blocked (got: {blocked.Message})");
        }
        finally
        {
            fixture.Model.Hold = null;
            blockGate.TrySetResult();
        }

        await cts.CancelAsync();
        try { await pump; } catch (OperationCanceledException) { }
    }

    private static async Task TestPrimarySwitchTrustGateAndBrowserRelayAsync()
    {
        await using var fixture = await Fixture.CreateAsync(browserRelay: false);
        var projA = fixture.ProjectDirectory;
        var protectedB = Directory.CreateDirectory(Path.Combine(fixture.Root, "protected-b")).FullName;
        Directory.CreateDirectory(Path.Combine(protectedB, ".fumo"));
        File.WriteAllText(Path.Combine(protectedB, ".fumo", "mcp.json"), """{"mcpServers":{}}""");

        await using var client = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("fui-trust"),
            new HostCreateArgs(projA, Trust: true));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var threwTrust = false;
        try
        {
            await client.SwitchDirectoryAsync(protectedB, keepOldAsAdditional: false, trust: false, cts.Token);
        }
        catch (HostRequestException ex) when (ex.Error == "project-trust-required")
        {
            threwTrust = true;
        }
        Assert(threwTrust, "SwitchDirectoryAsync requires trust confirmation for untrusted protected project");
        Assert(string.Equals(client.Info.ProjectPath, projA, PlatformFs.PathComparison),
            "failed trust check leaves session untouched on original Project A");

        // BrowserRelay POST /api/sessions/{id}/directories/switch with trust=true succeeds.
        var devices = new BrowserRelayDeviceStore(fixture.Layout);
        var (code, _) = devices.GeneratePairingCode();
        var paired = devices.TryPair(code, "TestClient", null);
        await using var relayService = new BrowserRelaySessionService(fixture.Layout, fixture.Runtime.Hub.Manager)
        {
            Host = fixture.Runtime.Hub,
            ActiveProjectPathAccessor = () => projA,
        };
        await using var server = new BrowserRelayServer(fixture.Layout, devices, relayService);
        Assert(await server.StartAsync(0, IPAddress.Loopback), "relay server started");
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", paired.Token);

        using var resp = await http.PostAsync($"/api/sessions/{client.Id}/directories/switch",
            new StringContent(JsonSerializer.Serialize(new { path = protectedB, keepOld = false, trust = true }), Encoding.UTF8, "application/json"));
        var body = await resp.Content.ReadAsStringAsync();
        Assert(resp.StatusCode == HttpStatusCode.OK && body.Contains("protected-b", StringComparison.Ordinal),
            $"BrowserRelay POST /directories/switch succeeded: {resp.StatusCode} {body}");
    }

    private static async Task TestConcurrentMultiSessionSubscribeAndDisposeAsync()
    {
        await using var fixture = await Fixture.CreateAsync(browserRelay: false);
        fixture.Model.Chunks = ["concurrent-ok"];
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));

        // Create 4 distinct sessions in metadata first, without keeping them subscribed.
        var sessionIds = new string[4];
        for (var i = 0; i < sessionIds.Length; i++)
        {
            var info = await RemoteSession.QueryAsync<HostSessionInfo>(
                fixture.RemoteOptions($"fui-create-{i}"),
                HostProtocol.Ops.Create,
                new HostCreateArgs(fixture.ProjectDirectory, Trust: true, ExecutionMode: "full"),
                cts.Token);
            sessionIds[i] = info.Id;
        }

        // Concurrently open & subscribe all 4 sessions (exercises SessionHub sharded _sessionGates + AsyncHubBarrier).
        var sessions = await Task.WhenAll(sessionIds.Select((id, i) =>
            RemoteSession.OpenAsync(fixture.RemoteOptions($"fui-conc-{i}"), id, cts.Token)));
        try
        {
            Assert(sessions.Length == 4 && sessions.Select(s => s.Id).Distinct(StringComparer.Ordinal).Count() == 4,
                "all 4 distinct sessions subscribed concurrently");

            // Concurrently send one turn on each session and wait for settlement.
            await Task.WhenAll(sessions.Select((s, i) => SendAndWaitSettledAsync(s, $"ping-{i}", cts.Token)));
            foreach (var s in sessions)
                Assert(s.State.Usage is { AssistantMessageCount: >= 1 },
                    $"session {s.Id} completed concurrent turn");
        }
        finally
        {
            await Task.WhenAll(sessions.Select(s => s.DisposeAsync().AsTask()));
        }
    }

    private static async Task SendAndWaitSettledAsync(RemoteSession session, string text, CancellationToken ct)
    {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var innerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sawTurnSettled = false;
        var pump = Task.Run(async () =>
        {
            await foreach (var upd in session.Updates.ReadAllAsync(innerCts.Token))
            {
                if (upd is RemoteUpdate.Event { Value: SessionEvent.TurnSettled })
                    sawTurnSettled = true;
                else if (sawTurnSettled && upd is RemoteUpdate.State { Value.Busy: false })
                {
                    settled.TrySetResult();
                    break;
                }
            }
        });
        await session.SendAsync(text, HostDelivery.Immediate, cancellationToken: ct);
        await settled.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await innerCts.CancelAsync();
        try { await pump; } catch (OperationCanceledException) { }
    }

    private static async Task WaitForResyncToAsync(RemoteSession session, string expectedProject, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            if (string.Equals(session.Info.ProjectPath, expectedProject, PlatformFs.PathComparison) && !session.State.Busy)
            {
                // Drain any pending Resynced update already queued in Updates channel.
                while (session.Updates.TryRead(out _)) { }
                return;
            }
            await Task.Delay(25, ct);
        }
    }
}
