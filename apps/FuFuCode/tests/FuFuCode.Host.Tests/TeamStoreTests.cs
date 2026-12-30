using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Host.Tests;

internal static class TeamStoreTests
{
    public static void Run()
    {
        var root = Directory.CreateTempSubdirectory("labmem-store-").FullName;
        try
        {
            var check = new Checks();
            var start = DateTimeOffset.UnixEpoch;
            var initial = new TeamSnapshot("t", "review", start,
                [new("a", "A", "read", "running", null, "shared_ro", Identity: new AgentIdentity("a")), new("b", "B", "read", "running", "a", "shared_ro",
                    Identity: new AgentIdentity("a", "t").Delegate("b", "t", "reviewer", new AgentPermissions { Grants = AgentGrants.None }), Tools: ["read_file"])],
                [new("a", "b", "summon")], [], [new("p", "a", start, "facts", "original body", ["foo.cs"])],
                new(0, 0, 0, 999, 0, 0, 0, 0, 0), "finish");
            var question = new TeamNotice("q", "a", "b", "done?", "ask", start.AddSeconds(3), Refs: ["p"]);
            using (var store = new TeamStore(root))
            {
                store.Append("t", "created", initial);
                var current = store.Get("t")!;
                var next = current with { Members = [current.Members[0] with { State = "suspended", WaitingFor = "b" }, current.Members[1]] };
                check.Equal("running", store.Get("t")!.Members[0].State, "Labmem snapshots stay immutable across derived copies");
                store.Append("t", "intent", next with { Updated = question.Time, Inbox = [question], DoneWhen = null }, question);
                store.Append("t", "completed", store.Get("t")! with
                {
                    Updated = start.AddSeconds(5), Members = [next.Members[0], next.Members[1] with { State = "idle", Tokens = 7 }]
                });
                var bill = store.Get("t")!.Bill;
                check.Equal(new TeamBill(5, 8, 1.6, 7, 0, 0, 0, 0, 2, CriticalSeconds: 5, InboxItems: 1), bill, "Labmem bills active intervals and wait without trusting supplied totals");
                check.Throws<InvalidOperationException>(() => store.Append("t", "intent", next, question with { Body = "changed" }),
                    "Labmem rejects reassigning pending message IDs");
            }
            var log = Directory.GetFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
            var index = Path.Combine(root, "teams", "index.sqlite");
            check.Equal(1, File.ReadLines(log).Count(l => l.Contains("original body")), "Labmem writes unchanged board bodies once");
            File.AppendAllText(log, "{\"Version\":1,");
            File.WriteAllText(index, "corrupt");
            TeamBill final;
            using (var store = new TeamStore(root))
            {
                check.Equal("q", store.Pending("t").Single().Id, "Labmem replays intent after torn tail and corrupt index");
                var snapshot = store.Get("t")!;
                check.Equal("t", snapshot.Members[0].Identity?.TeamId, "Labmem replay backfills missing TeamId on legacy root member identities");
                check.Check(snapshot.Members[1].Identity is { OperatorChain: ["a"], Template: "reviewer", Permissions.Grants: AgentGrants.None } &&
                    snapshot.Members[1].Tools is ["read_file"], "Labmem replays delegated identity and tool scope");
                check.Check(snapshot.DoneWhen == null && snapshot.Board.Single().Refs!.Single() == "foo.cs", "Labmem preserves null resets and references");
                var completed = snapshot with
                {
                    Updated = start.AddSeconds(6), Members = [snapshot.Members[0] with { State = "failed", WaitingFor = null },
                        snapshot.Members[1] with { State = "canceled" }], Inbox = [], Edges = []
                };
                store.Append("t", "delivered", completed, question);
                store.Append("t", "delivered", completed, question);
                final = store.Get("t")!.Bill;
                check.Equal(new TeamBill(6, 8, 8d / 6, 7, 1, 1, 1, 1, 2, CriticalSeconds: 5, InboxItems: 1), final, "Labmem deduplicates receipts and terminal states");
                using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = index, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT member_count FROM teams WHERE id='t'";
                check.Equal(2L, (long)cmd.ExecuteScalar()!, "Labmem lean v2 index tracks team summary");
                cmd.CommandText = "SELECT count(*) FROM member_teams WHERE team_id='t'";
                check.Equal(2L, (long)cmd.ExecuteScalar()!, "Labmem lean v2 index tracks member-to-team bindings");
                cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='items'";
                check.Equal(0L, (long)cmd.ExecuteScalar()!, "Labmem lean v2 index omits redundant items JSON mirror table");
            }
            File.Delete(index);
            using (var store = new TeamStore(root))
            {
                check.Check(store.Pending("t").Length == 0 && store.List().Single().Bill == final, "Labmem replay stable after deleting index");
                check.Equal("t", store.ForMember("b")?.Id, "Labmem restores membership after index rebuild");
                check.Throws<InvalidOperationException>(() => store.Append("duplicate", "created", initial with { Id = "duplicate" }),
                    "Labmem rejects an existing session bound to a second team");
                Parallel.For(0, 10, i =>
                {
                    var id = $"team{i}";
                    var rootIdentity = new AgentIdentity($"a{i}", id);
                    var childIdentity = rootIdentity.Delegate($"b{i}", id, "reviewer", new AgentPermissions());
                    store.Append(id, "created", initial with
                    {
                        Id = id, Updated = start.AddSeconds(10 + i), Board = [],
                        Members = [initial.Members[0] with { Id = $"a{i}", Identity = rootIdentity },
                            initial.Members[1] with { Id = $"b{i}", OperatorId = $"a{i}", Identity = childIdentity }],
                        Edges = [new($"a{i}", $"b{i}", "operator")]
                    });
                });
                check.Equal("team9", store.List()[0].Id, "Labmem concurrent team writes list newest first");
            }
            using (var store = new TeamStore(root))
            {
                var teamLog = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories)
                    .Single(path => File.ReadLines(path).First().Contains("\"TeamId\":\"team9\""));
                var tools = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(teamLog)!, "tools")).FullName;
                var manifest = Path.Combine(tools, "shared.json");
                var other = Path.Combine(tools, "keep.txt");
                File.WriteAllText(manifest, "{}");
                File.WriteAllText(other, "unrelated");
                store.Delete("team9");
                check.Check(!File.Exists(manifest) && File.Exists(other), "only team tool manifests retire with their journal");
                check.Check(store.ForMember("b9") == null && store.Get("team9") == null, "Labmem delete unbinds members and removes index row");
            }
            using (var store = new TeamStore(root))
                check.Check(store.List().All(t => t.Id != "team9"), "Labmem deleted team stays deleted after restart");
            CheckDelegation(check, Path.Combine(root, "delegation"), initial);
            CheckRootStoppedPurgesPendingIntents(check, Path.Combine(root, "root-stopped"), initial);
            CheckIndex(check, Path.Combine(root, "projection"), initial);
            File.AppendAllText(log, "broken\n");
            check.Throws<InvalidDataException>(() => new TeamStore(root).Dispose(), "Labmem refuses to skip malformed committed events");
        }
        finally { Directory.Delete(root, true); }
    }

    private static void CheckDelegation(Checks check, string root, TeamSnapshot initial)
    {
        var start = initial.Updated;
        var owner = initial.Members[0];
        var child = initial.Members[1];
        var idle = child with { State = "idle" };
        var request = new TeamNotice("delegate", owner.Id, child.Id, "part two", "send", start.AddSeconds(4));
        var question = new TeamNotice("provider-id", owner.Id, child.Id, "question", "ask", start.AddSeconds(7), ReceiptId: "ask-id");
        using (var store = new TeamStore(root))
        {
            store.Append("t", "created", initial with { Members = [owner, idle] });
            var active = store.Append("t", "intent", initial with { Updated = request.Time,
                Members = [owner with { State = "idle" }, child with { Activity = "display only" }] }, request);
            check.Check(active.Members.All(m => m.Activity == null), "activity is never a durable member attribute");
            store.Append("t", "delivered", active, request);
            var done = store.Append("t", "settled", active with { Updated = question.Time, Members = [active.Members[0], idle] });
            check.Check(done.Bill is { CriticalSeconds: 7, WallSeconds: 7, ActiveSeconds: 7, LossSeconds: 0 },
                "an existing idle worker inherits four seconds of operator work before its own three seconds");
            var waiting = store.Append("t", "intent", done with { Inbox = [question] }, question);
            var reply = new TeamNotice("response", "host", owner.Id, "reply path gone", "reply", question.Time, question.Id);
            store.Append("t", "intent", waiting with { Inbox = [] }, reply);
        }
        using var reopened = new TeamStore(root);
        check.Check(reopened.Pending("t") is [{ Id: "response" }] && reopened.Get("t")!.Bill is
            { CriticalSeconds: 7, Messages: 1, Questions: 0 }, "closed undelivered ask stays closed on replay, without a false receipt");
    }

    private static void CheckRootStoppedPurgesPendingIntents(Checks check, string root, TeamSnapshot initial)
    {
        var start = initial.Updated;
        var idleTeam = initial with
        {
            Members = [initial.Members[0] with { State = "idle" }, initial.Members[1] with { State = "canceled" }],
            Inbox = [],
            Edges = [new("a", "b", "operator")]
        };
        var toRoot = new TeamNotice("to-root", "b", "a", "late followup", "followup", start.AddSeconds(1));
        var fromRoot = new TeamNotice("from-root", "a", "human", "pending ask", "ask", start.AddSeconds(2));
        using (var store = new TeamStore(root))
        {
            var created = store.Append("t", "created", idleTeam);
            created = store.Append("t", "intent", created with { Updated = toRoot.Time }, toRoot);
            created = store.Append("t", "intent", created with { Updated = fromRoot.Time, Inbox = [fromRoot] }, fromRoot);
            check.Equal(2, store.Pending("t").Length, "pending intents to and from idle root exist before root-stopped");
            // Root is already idle and child is already canceled: Members diff is null, yet root-stopped must still purge root intents.
            store.Append("t", "root-stopped", created with { Updated = start.AddSeconds(3), Inbox = [] });
            check.Equal(0, store.Pending("t").Length, "root-stopped immediately purges pending intents for root even when Members did not change");
        }
        using (var replay = new TeamStore(root))
            check.Equal(0, replay.Pending("t").Length, "replaying root-stopped keeps root intents purged across restart");
    }

    private static void CheckIndex(Checks check, string root, TeamSnapshot initial)
    {
        var path = Path.Combine(root, "teams", "index.sqlite");
        object? Sql(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = sql;
            return cmd.ExecuteScalar();
        }
        string Dump() => (string)Sql("""
            SELECT json_array(
                (SELECT json_group_array(json_array(id,updated,goal,bill,member_count,active_count,alert_count,has_pending)) FROM (SELECT * FROM teams ORDER BY id)),
                (SELECT json_group_array(json_array(team_id,position,member_id)) FROM (SELECT * FROM member_teams ORDER BY team_id,position)))
            """)!;

        string expected, indexed;
        using (var store = new TeamStore(root))
        {
            var start = initial.Updated;
            var prior = store.Append("t", "created", initial with
            {
                Members = [.. initial.Members, .. Enumerable.Range(0, 64).Select(i => new TeamMember($"m{i}", "M", "read", "idle", "a", "shared_ro"))],
                Board = Enumerable.Range(0, 128).Select(i => new BoardEntry($"p{i}", "a", start, $"title{i}", $"body{i}")).ToArray(),
                Inbox = Enumerable.Range(0, 64).Select(i => new TeamNotice($"n{i}", "a", "b", "msg", "passive", start)).ToArray()
            });
            var last = prior.Members[^1] with { State = "waiting", WaitingFor = "a", Tools = ["read_file"], Excluded = ["write_file"] };
            var nextMembers = prior.Members.ToArray();
            nextMembers[^1] = last;
            var note = new TeamNotice("x", "b", "a", "see", "passive", start, Refs: ["link"]);
            var entry = new BoardEntry("p", "b", start, "new title", "not indexed", ["link"], ["tag"], ["p0"]);
            var saved = store.Append("t", "board", prior with
            {
                Updated = start.AddSeconds(1), Members = nextMembers, Inbox = [.. prior.Inbox, note], Board = [.. prior.Board, entry]
            });
            // Input arrays passed to Append and Binding() outputs are detached from internal store state.
            last.Tools![0] = "changed";
            store.Binding("m63")!.Tools![0] = "changed";
            note.Refs![0] = entry.Refs![0] = "changed";
            var next = store.Get("t")!;
            check.Check(next.Members[^1] is { Tools: ["read_file"], Excluded: ["write_file"] } && next.Inbox[^1].Refs is ["link"] &&
                next.Board[^1] is { Refs: ["link"], Tags: ["tag"], Supersedes: ["p0"] }, "Labmem detaches incoming arrays and Binding() outputs");
            check.Throws<ArgumentException>(() => store.Append("t", "attach", next with { Members = [.. next.Members, next.Members[0]] }),
                "Labmem incremental member validation rejects a duplicate of a retained slot");
            check.Throws<ArgumentException>(() => store.Append("t", "attach", next with { Members = [next.Members[^1], next.Members[^1]] }),
                "Labmem incremental member validation rejects duplicate replacements");
            var compact = store.Append("t", "policy", next with
            {
                Updated = start.AddSeconds(2), Goal = "changed goal",
                Members = [next.Members[1] with { State = "idle" }, next.Members[0] with { State = "idle" }, next.Members[^1] with { State = "idle", WaitingFor = null }],
                Inbox = [next.Inbox[^1]], Board = [next.Board[1], next.Board[^1]], Edges = []
            });
            check.Check(store.Binding("a")?.Name == "A" && store.Binding("b")?.Name == "B" && store.Binding("m63")?.State == "idle" &&
                store.ForMember("m62") == null, "Labmem swaps, moves and trims member bindings atomically");
            check.Equal(0L, (long)Sql("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='items'")!,
                "Labmem lean v2 index never writes board bodies or member JSON blobs");
            expected = JsonSerializer.Serialize(compact);
            indexed = Dump();
        }

        // Cold startup skip & lazy hydration: idle team stays cold (HotTeamCount == 0) until explicitly accessed via Get().
        using (var cold = new TeamStore(root))
        {
            check.Equal(1, cold.TeamCount, "cold startup registers team in catalog");
            check.Equal(0, cold.HotTeamCount, "cold idle team skips team.jsonl replay at startup when lean index matches");
            check.Equal("t", cold.TeamIdForMember("m63"), "member->team lookup stays O(1) without hydrating cold team");
            var hydrated = cold.Get("t")!;
            check.Equal(1, cold.HotTeamCount, "Get() hydrates cold team on demand");
            check.Equal(expected, JsonSerializer.Serialize(hydrated), "lazy hydration reproduces exact snapshot");
            check.Equal(1, cold.EvictColdIdle(TimeSpan.Zero, keepHot: 0), "EvictColdIdle evicts idle team back to cold catalog");
            check.Equal(0, cold.HotTeamCount, "evicted idle team drops full projection from memory");
        }

        foreach (var fault in new[] { "missing", "old", "corrupt", "stale" })
        {
            switch (fault)
            {
                case "missing": File.Delete(path); break;
                case "old": Sql("PRAGMA user_version=1; DROP TABLE teams; DROP TABLE member_teams; CREATE TABLE items(legacy TEXT);"); break;
                case "corrupt": File.WriteAllText(path, "not SQLite"); break;
                case "stale": Sql("UPDATE teams SET goal='stale', log_bytes=0;"); break;
            }
            using var store = new TeamStore(root);
            check.Equal((long)TeamIndex.SchemaVersion, (long)Sql("PRAGMA user_version")!, $"Labmem restores the {fault} index schema");
            check.Equal(indexed, Dump(), $"Labmem rebuilt {fault} index equals incremental catalog projection");
            check.Equal(expected, JsonSerializer.Serialize(store.List().Single()), $"Labmem replays the same team with a {fault} index");
        }

        using (var store = new TeamStore(root))
        {
            Sql("UPDATE teams SET id='orphan'");
            check.Equal("t", store.List().Single().Id, "Labmem ignores live index corruption and stays anchored on team.jsonl");
            var log = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
            File.AppendAllText(log, "incomplete");
            check.Throws<IOException>(() => store.Append("t", "lifetime", store.Get("t")! with { KeepAlive = "cancel" }),
                "Labmem refuses an external journal length change even without an index");
        }
        using (var store = new TeamStore(root))
        {
            check.Equal(expected, JsonSerializer.Serialize(store.Get("t")), "Labmem removes only the uncommitted suffix on restart");
            Sql("DELETE FROM teams");
            var saved = store.Append("t", "lifetime", store.Get("t")! with { KeepAlive = "finish" });
            check.Equal("finish", store.List().Single().KeepAlive, "Labmem index failure after log commit cannot hide the team or reject the command");
            expected = JsonSerializer.Serialize(saved);
        }
        using (var replay = new TeamStore(root))
            check.Equal(expected, JsonSerializer.Serialize(replay.ForMember("m63")), "Labmem replays a committed transition after index failure");

        // Atomic log compaction + auto-compaction round-trip (preserving exact projection, bill, pending intents, summoned set & TokenBudget).
        CompactionRoundTrip(check);
    }

    private static void CompactionRoundTrip(Checks check)
    {
        var root = Path.Combine(Path.GetTempPath(), "labmem-compact-" + Guid.NewGuid().ToString("N"));
        try
        {
            var t0 = DateTimeOffset.UtcNow;
            var rootId = new AgentIdentity("root", "t-compact");
            var childId = new AgentIdentity("child", "t-compact") { OperatorChain = ["root"] };
            var startSnap = new TeamSnapshot("t-compact", "long run", t0,
                [new("root", "Root", "long run", "idle", null, "shared_rw", Identity: rootId),
                 new("child", "Child", "work", "running", "root", "fork", Identity: childId)],
                [new("root", "child", "operator")],
                [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0))
            { TokenBudget = 50_000 };

            string beforeJson;
            long compactedSize;
            long rawSize;
            using (var store = new TeamStore(root))
            {
                var pendingIntent = new TeamNotice("wake-1", "root", "child", "go", "wake", t0);
                var current = store.Append("t-compact", "summon", startSnap, intents: [pendingIntent]);
                current = store.Append("t-compact", "delivered", current with { Updated = t0.AddSeconds(2) }, pendingIntent);
                // Emit enough events to make team.jsonl grow substantially.
                for (var i = 0; i < 40; i++)
                {
                    var m = current.Members[1] with { Tokens = (i + 1) * 100, Result = new string('R', 200) + i };
                    current = store.Append("t-compact", "settled", current with
                    {
                        Updated = t0.AddSeconds(3 + i),
                        Members = [current.Members[0], m],
                    });
                }
                var pending2 = new TeamNotice("send-2", "root", "child", "next", "send", t0.AddSeconds(50));
                current = store.Append("t-compact", "intent", current with
                {
                    Updated = t0.AddSeconds(50),
                    Members = [current.Members[0], current.Members[1] with { State = "running" }],
                }, pending2);

                var logFile = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
                rawSize = new FileInfo(logFile).Length;
                beforeJson = JsonSerializer.Serialize(current);

                check.Check(store.Compact("t-compact"), "manual TeamStore.Compact succeeds");
                compactedSize = new FileInfo(logFile).Length;
                check.Check(compactedSize < rawSize / 2, $"compacted log shrinks significantly ({compactedSize} < {rawSize}/2)");
                check.Equal(1, File.ReadAllLines(logFile).Length, "compacted log is a single atomic checkpoint line");
                check.Check(store.WasSummoned("t-compact", "child"), "compaction preserves summoned set in memory");
                check.Check(store.IsPending("t-compact", "send-2"), "compaction preserves pending intents in memory");
            }

            // Reopen from compacted disk file and verify lossless replay + subsequent append + auto-compaction.
            using (var reopened = new TeamStore(root))
            {
                reopened.AutoCompactBytes = 1024;
                reopened.AutoCompactEvents = 3;
                var restored = reopened.Get("t-compact")!;
                check.Equal(beforeJson, JsonSerializer.Serialize(restored), "replaying compacted checkpoint reproduces exact TeamSnapshot and Bill");
                check.Equal(50_000L, restored.TokenBudget, "compaction preserves TeamSnapshot.TokenBudget");
                check.Check(reopened.WasSummoned("t-compact", "child"), "replaying compacted checkpoint preserves summoned member ownership");
                check.Check(reopened.IsPending("t-compact", "send-2"), "replaying compacted checkpoint preserves pending intents");

                // Append 3 more events to trigger automatic compaction.
                var cur = restored;
                for (var j = 0; j < 3; j++)
                {
                    cur = reopened.Append("t-compact", "policy", cur with
                    {
                        Updated = t0.AddSeconds(60 + j),
                        TokenBudget = 60_000 + j,
                    });
                }
                var logFile = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
                check.Equal(1, File.ReadAllLines(logFile).Length, "auto-compaction triggers once byte and event thresholds are reached");
                beforeJson = JsonSerializer.Serialize(cur);
            }

            using (var finalCheck = new TeamStore(root))
            {
                check.Equal(beforeJson, JsonSerializer.Serialize(finalCheck.Get("t-compact")),
                    "post-auto-compaction restart replays the latest state identically");
                // Append 5 uncompacted events without hitting runtime threshold, then reopen with low threshold to verify startup auto-compaction.
                var cur = finalCheck.Get("t-compact")!;
                for (var k = 0; k < 5; k++)
                {
                    cur = finalCheck.Append("t-compact", "policy", cur with
                    {
                        Updated = t0.AddSeconds(80 + k),
                        TokenBudget = 70_000 + k,
                    });
                }
                beforeJson = JsonSerializer.Serialize(cur);
            }

            var logPath = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
            check.Equal(6, File.ReadAllLines(logPath).Length, "uncompacted log holds 1 checkpoint + 5 appended events before startup compaction");
            using (var startupCompacted = new TeamStore(root, autoCompactBytes: 512, autoCompactEvents: 5))
            {
                check.Equal(1, File.ReadAllLines(logPath).Length, "startup auto-compaction shrinks oversized historical logs on load");
                check.Equal(beforeJson, JsonSerializer.Serialize(startupCompacted.Get("t-compact")),
                    "startup auto-compaction preserves exact TeamSnapshot and Bill");
            }

            InboxFrontEvictionDiffStaysTiny(check);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void InboxFrontEvictionDiffStaysTiny(Checks check)
    {
        var root = Path.Combine(Path.GetTempPath(), "labmem-evict-diff-" + Guid.NewGuid().ToString("N"));
        try
        {
            var t0 = DateTimeOffset.UtcNow;
            var rootId = new AgentIdentity("root", "t-evict");
            var initialInbox = Enumerable.Range(0, 200)
                .Select(i => new TeamNotice($"r-{i}", $"m-{i}", "root", $"成员 {i} 已完成中文验收报告：" + new string('测', 160), "result", t0.AddSeconds(i)))
                .ToArray();
            var snap = new TeamSnapshot("t-evict", "200 条收件箱滚动淘汰测试", t0,
                [new("root", "Root", "goal", "running", null, "shared_rw", Identity: rootId)],
                [], initialInbox, [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));

            string expectedJson;
            string deltaLine;
            using (var store = new TeamStore(root, autoCompactBytes: 0, autoCompactEvents: 0))
            {
                var cur = store.Append("t-evict", "created", snap);
                // 淘汰最旧 1 条（index 0），在末尾追加第 201 条：TeamChanges 应生成 Removed=[0] + 1 条新项而非整表重序列化。
                var nextNotice = new TeamNotice("r-200", "m-200", "root", "成员 200 新回执中文内容", "result", t0.AddSeconds(200));
                var nextInbox = cur.Inbox.Skip(1).Append(nextNotice).ToArray();
                var saved = store.Append("t-evict", "settled", cur with { Inbox = nextInbox, Updated = t0.AddSeconds(201) });
                expectedJson = JsonSerializer.Serialize(saved);
                var logFile = Directory.EnumerateFiles(root, "team.jsonl", SearchOption.AllDirectories).Single();
                var lines = File.ReadAllLines(logFile);
                deltaLine = lines[^1];
            }

            check.Check(deltaLine.Contains("\"Removed\":[0]", StringComparison.Ordinal),
                "200 条 Inbox 头部淘汰应输出 Removed:[0] 而非 200 条全量下标重排");
            check.Check(deltaLine.Length < 2048,
                $"头部淘汰增量日志应保持极薄（实测 {deltaLine.Length} 字节，避免 ~238 KB 写放大）");
            check.Check(deltaLine.Contains("成员 200 新回执中文内容", StringComparison.Ordinal),
                "team.jsonl 使用直出 UTF-8 中文编码，避免 \\uXXXX 体积翻倍");

            using var reopened = new TeamStore(root, autoCompactBytes: 0, autoCompactEvents: 0);
            check.Equal(expectedJson, JsonSerializer.Serialize(reopened.Get("t-evict")),
                "含 Removed 下标的 team.jsonl 重放后与内存快照逐字节一致");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
