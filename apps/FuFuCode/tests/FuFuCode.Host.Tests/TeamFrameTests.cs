using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;
using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class TeamFrameTests
{
    public static async Task WireAndMigrationAsync()
    {
        var checks = new Checks();
        var trust = new HostProjectTrustArgs("project", ProjectTrustDecision.DoNotTrust);
        checks.Equal(trust, HostProtocol.Read<HostProjectTrustArgs>(HostProtocol.ToElement(trust)),
            "project trust carries an explicit decision without a session ID");
        checks.Throws<JsonException>(() => HostProtocol.Read<HostProjectTrustArgs>(
            HostProtocol.ToElement(new Dictionary<string, string> { ["projectPath"] = "project" })),
            "a missing decision cannot silently default to Trust");
        var team = new TeamSnapshot("t", new string('a', HostProtocol.MaxWebSocketFrameBytes + 5), DateTimeOffset.UtcNow,
            [new("a", "a", "", "idle", null, "shared_rw"), new("b", "b", "", "running", "a", "shared_rw")],
            [], [], [], new(0, 0, 0, 0, 0, 0, 0, 0, 0));
        var chunks = HostProtocol.SerializeTeamFrameChunks("stream", 7, new([team]));
        checks.Check(chunks.Length > 1 && chunks.All(c => c.Length <= HostProtocol.MaxWebSocketFrameBytes),
            "large team projections stay chunked");
        var bytes = chunks.SelectMany(c => c.ToArray()).ToArray();
        var message = JsonSerializer.Deserialize<HostMessage>(bytes, HostProtocol.Json);
        checks.Check(message is { T: HostMessage.FrameKind, Frame: { Session: "", Type: HostProtocol.Frames.Team, Epoch: "stream", Seq: 7 } },
            "team frame has a distinct stream epoch and no session sequence");
        checks.Equal(team.Goal, HostProtocol.Read<TeamResult>(message!.Frame!.Payload).Teams.Single().Goal,
            "team frame carries a complete typed projection");

        // Incremental delta & tiny activity micro-frames round-trip cleanly via HostProtocol.
        var deltaChunks = HostProtocol.SerializeTeamDeltaFrameChunks("stream", 8, new TeamDeltaPayload([team], ["deleted-team"], AlertsOnly: true));
        var deltaMsg = JsonSerializer.Deserialize<HostMessage>(deltaChunks.SelectMany(c => c.ToArray()).ToArray(), HostProtocol.Json)!;
        checks.Check(deltaMsg.Frame is { Type: HostProtocol.Frames.TeamDelta, Epoch: "stream", Seq: 8 } &&
            HostProtocol.Read<TeamDeltaPayload>(deltaMsg.Frame) is { Upserted.Length: 1, Removed: ["deleted-team"], AlertsOnly: true },
            "teamDelta frame carries incremental single-team upserts, removals and alertsOnly marker");
        var actChunks = HostProtocol.SerializeTeamActivityFrameChunks("stream", 9, new TeamActivityPayload([new("t", "b", "检索代码", 123, 456)]));
        var actMsg = JsonSerializer.Deserialize<HostMessage>(actChunks.SelectMany(c => c.ToArray()).ToArray(), HostProtocol.Json)!;
        checks.Check(actMsg.Frame is { Type: HostProtocol.Frames.TeamActivity, Epoch: "stream", Seq: 9 } &&
            HostProtocol.Read<TeamActivityPayload>(actMsg.Frame).Updates is [{ TeamId: "t", MemberId: "b", Activity: "检索代码", MemberTokens: 123, TeamTokens: 456 }],
            "teamActivity micro-frame carries compact per-member activity ticks");

        var actions = new List<string>();
        var hooks = new TeamHooks(() => [team], (_, action) =>
        {
            actions.Add(action);
            return Task.CompletedTask;
        }, TimeProvider.System);
        var owner = new object();
        var replacement = new object();
        await hooks.MoveAsync(owner, "window", "a");
        await hooks.MoveAsync(owner, "window", "b");
        await hooks.SubscribeAsync(owner, "window", "a", false);
        await hooks.MoveAsync(replacement, "window", "b");
        await hooks.MoveAsync(owner, "window", null);
        await hooks.DisconnectAsync(owner, "window");
        checks.Check(!hooks.HasInteractiveSubscriber("a") && hooks.HasInteractiveSubscriber("b") && actions.Count == 0,
            "switching members, stale unsubscribe and late disconnect never close the team");
        await hooks.MoveAsync(replacement, "window", null);
        await hooks.DisconnectAsync(replacement, "window");
        checks.Check(!hooks.HasInteractiveSubscriber("b") && actions.SequenceEqual(["cancel"]),
            "leaving conversation for topology releases exactly one hook");
    }
}
