using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamToolsTests
{
    public static void Run()
    {
        var checks = new Checks();
        // Catalog and parsing must work before a team exists, without executing any command.
        var root = new TeamTools(null!, "root", false).Capabilities.Single();
        checks.Equal("team", root.Descriptor.Name, "ordinary sessions expose team alone");
        var capabilities = new TeamTools(null!, "child", true).Capabilities.ToArray();
        checks.Check(capabilities.Select(c => c.Descriptor.Name).SequenceEqual(["team", "msg", "board"]),
            "member collaboration tools");
        foreach (var capability in capabilities)
        {
            var d = capability.Descriptor;
            using var schema = JsonDocument.Parse(d.Definition.ParametersJsonSchema);
            var properties = schema.RootElement.GetProperty("properties");
            if (d.Name == "team")
                checks.Check(!properties.GetProperty("policy").GetProperty("properties").TryGetProperty("transferable", out _),
                    "model schema does not advertise the human-only transfer mask");
            checks.Check(d.Source == ToolSource.Meta && d.Trust == TrustTier.Kernel &&
                d.Suspendable == (d.Name != "board") && !schema.RootElement.GetProperty("additionalProperties").GetBoolean() &&
                !properties.TryGetProperty("from", out _) && !properties.TryGetProperty("authority", out _),
                $"{d.Name} trusted descriptor and closed schema");
            var lintIssues = ToolContractValidator.Validate(d);
            checks.Equal(0, lintIssues.Count,
                $"{d.Name} passes structured ToolContractValidator with zero bare fields: " +
                string.Join(" | ", lintIssues.Select(i => $"{i.RuleId}: {i.Message}")));
        }

        static TeamCommand Parse(string tool, string args) => TeamTools.Parse(new("call-1", tool, args), tool);
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"post"}"""), "reject action outside tool");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"summon","memberId":"other"}"""), "reject operator override");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"transferable":"None"}}"""),
            "even narrowing the transfer mask is human-only");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"transferable":null,"allowAttach":false}}"""),
            "reject a null transfer mask alongside an otherwise valid patch");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"restore":"Tools, Transferable"}}"""),
            "restore cannot bypass the human-only transfer mask");
        checks.Throws<ArgumentException>(() => Parse("msg", """{"action":"ask","id":"spoof"}"""), "reject forged call id");
        checks.Throws<ArgumentException>(() => Parse("board", """{"action":"post","from":"human"}"""), "reject forged sender");
        checks.Throws<JsonException>(() => Parse("team", """{"action":"list","action":"summon"}"""), "reject duplicate action");
        checks.Throws<JsonException>(() => Parse("team", """{"action":"summon","tasks":[{"prompt":"x","authority":"human"}]}"""),
            "reject forged task authority");
        checks.Throws<UnauthorizedAccessException>(() => TeamTools.Parse(new("id", "board", "{}"), "msg"), "reject route mismatch");
        var batch = Parse("team", """{"action":"summon","tasks":[{"prompt":"review","workspace":"ro"}]}""");
        checks.Equal("ro", batch.Tasks!.Single().Workspace, "map team tasks");
        var selected = Parse("team", """{"action":"summon","tasks":[{"prompt":"docs","model":"local","effort":"max"}]}""");
        checks.Check(selected.Tasks is [{ Model: "local", Effort: "max" }], "task selection round trips through the model tool");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"policy","memberId":"child","policy":{"nonTransferable":{"fields":"Tools"}}}"""),
            "only a human can edit per-field transfer rules");
        var ask = Parse("msg", """{"action":"ask","memberId":"parent","body":"help","blocking":false}""");
        checks.Equal("call-1", ask.Id, "ask uses kernel call id");
        var pending = new TeamResult([], "suspended");
        checks.Check(TeamTools.Render("call-1", ask, pending).Suspension is { Blocking: false }, "nonblocking ask");
        var wait = Parse("team", """{"action":"wait","memberId":"child"}""");
        checks.Check(TeamTools.Render("call-1", wait, pending).Suspension is { Blocking: true }, "blocking wait");
        checks.Check(TeamTools.Render("call-1", wait, new([])).Suspension is null, "finished member requires no suspension");
        var list = Parse("board", """{"action":"list"}""");
        checks.Equal("board_list", list.Action, "board list distinct from team list");
        var now = DateTimeOffset.UtcNow;
        TeamMember child = new("child", "reviewer", "review", "idle", "parent", "ro", "done", Project: "private-root");
        var result = new TeamResult([new("team", "goal", now, [child], [], [], [new("id", "actor", now, "summary", "secret")],
            new(0, 0, 0, 0, 0, 0, 0, 0, 0))]);
        var report = TeamTools.Render("call-1", wait, result).Content;
        checks.Check(report.Contains("done") && !report.Contains("private-root"), "wait omits internal session metadata");
        var text = TeamTools.Render("call-1", list, result).Content;
        checks.Check(text.Contains("summary") && !text.Contains("secret"), "title list does not include entry bodies");

        var teamDesc = capabilities.Single(c => c.Descriptor.Name == "team").Descriptor;
        var msgDesc = capabilities.Single(c => c.Descriptor.Name == "msg").Descriptor;
        var boardDesc = capabilities.Single(c => c.Descriptor.Name == "board").Descriptor;
        checks.Check(
            teamDesc.PlanSafeFor(new("t1", "team", """{"action":"status"}""")) &&
            teamDesc.PlanSafeFor(new("t2", "team", """{"action":"list"}""")) &&
            teamDesc.PlanSafeFor(new("t3", "team", """{"action":"read_result"}""")) &&
            boardDesc.PlanSafeFor(new("b1", "board", """{"action":"list"}""")) &&
            boardDesc.PlanSafeFor(new("b2", "board", """{"action":"read","id":"1"}""")) &&
            !teamDesc.PlanSafeFor(new("t4", "team", """{"action":"summon","goal":"x"}""")) &&
            !teamDesc.PlanSafeFor(new("t5", "team", """{"action":"propose","memberId":"child"}""")) &&
            !teamDesc.PlanSafeFor(new("t6", "team", """{"action":"reply","inReplyTo":"q1","body":"y"}""")) &&
            !msgDesc.PlanSafeFor(new("m1", "msg", """{"action":"ask","memberId":"root","body":"q"}""")) &&
            !boardDesc.PlanSafeFor(new("b3", "board", """{"action":"post","title":"t","body":"b"}""")),
            "PlanSafeFor distinguishes read-only queries from mutating team/msg/board calls");
        checks.Equal("q1", Parse("team", """{"action":"reply","inReplyTo":"q1","body":"ok"}""").InReplyTo, "team allows root reply");
        checks.Check(Parse("team", """{"action":"propose","summary":"ready","ref":"scope"}""") is { Summary: "ready", Ref: "scope" }, "declarative proposal");
        foreach (var action in new[] { "publish", "sync" })
            checks.Throws<ArgumentException>(() => Parse("team", JsonSerializer.Serialize(new { action })), "obsolete actions rejected");

        // Strict-schema placeholder normalization: empty optional strings / empty arrays / timeoutSeconds=0 are treated as omitted.
        var sendWithPlaceholders = Parse("msg", """{"action":"send","memberId":"child","body":"hi","inReplyTo":"","teamId":"","refs":[]}""");
        checks.Check(sendWithPlaceholders is { Action: "send", MemberId: "child", Body: "hi", InReplyTo: null, TeamId: null, Refs: null },
            "msg(send) ignores strict-schema empty placeholders for omitted fields");
        checks.Equal("real-id", Parse("msg", """{"action":"send","memberId":"child","body":"hi","inReplyTo":"real-id"}""").InReplyTo,
            "msg(send) preserves non-empty inReplyTo for runtime rejection");
        var postWithEmptyArrays = Parse("board", """{"action":"post","title":"t","body":"b","tags":[],"refs":[],"supersedes":[],"id":""}""");
        checks.Check(postWithEmptyArrays is { Action: "post", Title: "t", Body: "b", Tags: null, Refs: null, Supersedes: null, Id: null },
            "board(post) normalizes empty arrays and empty id placeholder");
        var listWithPlaceholders = Parse("team", """{"action":"list","teamId":"","memberId":"","tasks":[],"timeoutSeconds":0}""");
        checks.Check(listWithPlaceholders is { Action: "list", TeamId: null, MemberId: null, Tasks: null, TimeoutSeconds: null },
            "team(list) normalizes empty placeholders including timeoutSeconds=0");
        var summonEmptyMember = Parse("team", """{"action":"summon","memberId":"","goal":"g","tasks":[{"prompt":"p"}]}""");
        checks.Check(summonEmptyMember is { Action: "summon", MemberId: null }, "team(summon) tolerates empty memberId placeholder");

        // Snake-case aliases map onto canonical fields while preserving closed-schema and duplicate-key checks.
        var snakeAsk = Parse("msg", """{"action":"ask","member_id":"parent","body":"help","team_id":"t1"}""");
        checks.Check(snakeAsk is { Action: "ask", MemberId: "parent", Body: "help", TeamId: "t1" },
            "msg(ask) accepts snake_case aliases");
        var snakeWait = Parse("team", """{"action":"wait","member_id":"child","timeout_seconds":30,"team_id":"t1"}""");
        checks.Check(snakeWait is { Action: "wait", MemberId: "child", TimeoutSeconds: 30, TeamId: "t1" },
            "team(wait) accepts member_id, timeout_seconds and team_id aliases");
        var snakeReply = Parse("msg", """{"action":"reply","in_reply_to":"q9","body":"done"}""");
        checks.Check(snakeReply is { Action: "reply", InReplyTo: "q9", Body: "done" },
            "msg(reply) accepts in_reply_to alias");
        var snakeConnect = Parse("team", """{"action":"connect","member_id":"a","other_id":"b"}""");
        checks.Check(snakeConnect is { Action: "connect", MemberId: "a", OtherId: "b" },
            "team(connect) accepts member_id and other_id aliases");
        checks.Throws<JsonException>(() => Parse("msg", """{"action":"ask","memberId":"a","member_id":"b","body":"x"}"""),
            "reject duplicate canonical and snake_case alias");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"summon","member_id":"other"}"""),
            "snake_case alias still enforces disallowed field guard");

        // Multi-level topology, peer relation, tier profiles & per-member report policy parsing.
        var peerSummon = Parse("team", """{"action":"summon","relation":"peer","tier":"strong","tasks":[{"prompt":"arch","relation":"peer","tier":"strong","reportDelivery":"passive","idleWake":false}]}""");
        checks.Check(peerSummon is { Action: "summon", Relation: "peer", Tier: "strong", Tasks: [{ Relation: "peer", Tier: "strong", ReportDelivery: "passive", IdleWake: false }] },
            "team(summon) parses relation, tier, reportDelivery and idleWake");
        var subtreeWait = Parse("team", """{"action":"wait","scope":"subtree"}""");
        checks.Check(subtreeWait is { Action: "wait", Scope: "subtree" }, "team(wait) parses scope=subtree");
        var tierModel = Parse("team", """{"action":"model","memberId":"child","tier":"fast"}""");
        checks.Check(tierModel is { Action: "model", MemberId: "child", Tier: "fast" }, "team(model) accepts tier alias");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"status","scope":"subtree"}"""), "scope rejected outside wait");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"status","relation":"peer"}"""), "relation rejected outside summon");
        checks.Throws<ArgumentException>(() => Parse("team", """{"action":"status","tier":"strong"}"""), "tier rejected outside summon/model");
    }
}
