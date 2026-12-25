using System.Collections.Concurrent;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private readonly record struct CachedTeamView(DateTimeOffset Updated, int Members, int Inbox, int Board, TeamSnapshot Snapshot);
    private readonly ConcurrentDictionary<string, CachedTeamView> _idleViewCache = new(StringComparer.Ordinal);

    // A phase change is transient. It invalidates a client projection, not a durable wait,
    // the activity bill, or the order of recently updated teams. No journal lock on event delivery.
    private TaskCompletionSource? _watchChanged;
    private TaskCompletionSource? _journalWatchChanged;
    private long _journalWatchVersion;

    internal long JournalWatchVersion => Volatile.Read(ref _journalWatchVersion);

    internal void NotifyTeamWatch() => Interlocked.Exchange(ref _watchChanged, null)?.TrySetResult();

    internal void NotifyJournalWatch()
    {
        Interlocked.Increment(ref _journalWatchVersion);
        Interlocked.Exchange(ref _journalWatchChanged, null)?.TrySetResult();
        NotifyTeamWatch();
    }

    internal Task WaitJournalWatchChange(long seenVersion)
    {
        if (Volatile.Read(ref _journalWatchVersion) != seenVersion) return Task.CompletedTask;
        var current = Volatile.Read(ref _journalWatchChanged);
        if (current == null)
        {
            var created = Signal();
            current = Interlocked.CompareExchange(ref _journalWatchChanged, created, null) ?? created;
        }
        return Volatile.Read(ref _journalWatchVersion) != seenVersion ? Task.CompletedTask : current.Task;
    }

    internal TeamResult WithActivity(TeamResult result, bool watch = false)
    {
        // Only direct control clients get this projection. Never acquire/load a session for display.
        foreach (var team in result.Teams)
        {
            for (var i = 0; i < team.Members.Length; ++i)
            {
                var member = team.Members[i];
                if (member.State == "running" && _hub.FindLive(member.Id)?.TeamActivity(watch) is { } activity)
                    team.Members[i] = member with { Activity = activity };
            }
        }
        return result;
    }

    private TeamSnapshot CompactWatchView(TeamSnapshot team)
    {
        var active = team.Members.Any(m => m.State is "running" or "suspended");
        if (!active && _idleViewCache.TryGetValue(team.Id, out var cached) &&
            cached.Updated == team.Updated && cached.Members == team.Members.Length &&
            cached.Inbox == team.Inbox.Length && cached.Board == team.Board.Length)
        {
            return cached.Snapshot;
        }
        var projected = View(team, null, compact: true);
        if (!active)
            _idleViewCache[team.Id] = new(team.Updated, team.Members.Length, team.Inbox.Length, team.Board.Length, projected);
        else
            _idleViewCache.TryRemove(team.Id, out _);
        return projected;
    }

    internal (TeamResult Snapshot, Task Changed) CaptureTeamWatch()
    {
        var (snapshot, changed, _) = CaptureTeamWatchWithVersion();
        return (snapshot, changed);
    }

    internal (TeamResult Snapshot, Task Changed, long JournalVersion) CaptureTeamWatchWithVersion()
    {
        TeamSnapshot[] teams;
        Task changed;
        long journalVersion;
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            // Register before reading either source. A phase change during capture schedules
            // another snapshot; it cannot slip between the read and subscription.
            var watch = Volatile.Read(ref _watchChanged);
            if (watch == null) Volatile.Write(ref _watchChanged, watch = Signal());
            changed = watch.Task;
            journalVersion = Volatile.Read(ref _journalWatchVersion);
            teams = List();
        }
        if (_idleViewCache.Count > teams.Length + 8)
        {
            var liveIds = teams.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var key in _idleViewCache.Keys)
                if (!liveIds.Contains(key)) _idleViewCache.TryRemove(key, out _);
        }
        return (WithActivity(new(teams.Select(CompactWatchView).ToArray()), watch: true), changed, journalVersion);
    }
}
