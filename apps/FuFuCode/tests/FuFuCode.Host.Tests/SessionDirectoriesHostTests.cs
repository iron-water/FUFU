using Fumo.Kernel;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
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
            Assert(Directory.GetFiles(Path.GetDirectoryName(layout.DatabasePath)!, "*.before-v6-*.bak").Length == 1,
                "v5->v6 migration wrote pre-migration backup");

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
    }
}
