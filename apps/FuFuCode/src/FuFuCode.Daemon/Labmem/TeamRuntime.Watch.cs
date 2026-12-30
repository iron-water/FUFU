using System.Collections.Concurrent;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private readonly record struct CachedTeamView(DateTimeOffset Updated, int MemberCount, int AlertCount, TeamSnapshot Snapshot);
    private readonly ConcurrentDictionary<string, CachedTeamView> _idleViewCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _teamVersions = new(StringComparer.Ordinal);

    // A phase change is transient. It invalidates a full client projection, not a durable wait,
    // alerts-only subscribers, the activity bill, or the order of recently updated teams.
    private TaskCompletionSource? _watchChanged;
    private TaskCompletionSource? _journalWatchChanged;
    private long _journalWatchVersion;
    private int _activeFullWatchers;

    internal long JournalWatchVersion => Volatile.Read(ref _journalWatchVersion);
    internal bool HasActivityWatchers => Volatile.Read(ref _activeFullWatchers) > 0;

    internal IDisposable EnterFullWatch()
    {
        Interlocked.Increment(ref _activeFullWatchers);
        return new WatchRegistration(this);
    }

    private sealed class WatchRegistration(TeamRuntime owner) : IDisposable
    {
        private TeamRuntime? _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } rt)
                Interlocked.Decrement(ref rt._activeFullWatchers);
        }
    }

    internal void NotifyTeamWatch() => Interlocked.Exchange(ref _watchChanged, null)?.TrySetResult();

    internal void NotifyJournalWatch(string? teamId = null, bool removed = false)
    {
        var version = Interlocked.Increment(ref _journalWatchVersion);
        if (!string.IsNullOrEmpty(teamId))
        {
            if (removed)
            {
                _teamVersions.TryRemove(teamId, out _);
                _idleViewCache.TryRemove(teamId, out _);
            }
            else
            {
                _teamVersions[teamId] = version;
                _idleViewCache.TryRemove(teamId, out _);
            }
        }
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

    private Task RegisterWatchSignalLocked()
    {
        var watch = Volatile.Read(ref _watchChanged);
        if (watch == null) Volatile.Write(ref _watchChanged, watch = Signal());
        return watch.Task;
    }

    /// <summary>不可变叠加运行中成员的瞬态阶段，绝不原地改写 TeamSnapshot.Members 数组。</summary>
    internal TeamResult WithActivity(TeamResult result, bool watch = false)
    {
        TeamSnapshot[]? updatedTeams = null;
        for (var t = 0; t < result.Teams.Length; t++)
        {
            var team = result.Teams[t];
            TeamMember[]? updatedMembers = null;
            for (var i = 0; i < team.Members.Length; ++i)
            {
                var member = team.Members[i];
                if (member.State == "running" && _hub.FindLive(member.Id)?.TeamActivity(watch) is { } activity &&
                    !string.Equals(member.Activity, activity, StringComparison.Ordinal))
                {
                    updatedMembers ??= team.Members.ToArray();
                    updatedMembers[i] = member with { Activity = activity };
                }
            }
            if (updatedMembers != null)
            {
                updatedTeams ??= result.Teams.ToArray();
                updatedTeams[t] = team with { Members = updatedMembers };
            }
        }
        return updatedTeams == null ? result : result with { Teams = updatedTeams };
    }

    private TeamSnapshot CompactWatchViewForCatalog(TeamCatalogEntry catalog)
    {
        // 先查空闲视图缓存，命中时直接返回，绝不触发冷团队回放或无谓克隆（L3 根治）。
        if (catalog.ActiveCount == 0 && _idleViewCache.TryGetValue(catalog.Id, out var cached) &&
            cached.Updated == catalog.Updated &&
            cached.MemberCount == catalog.MemberCount &&
            cached.AlertCount == catalog.AlertCount)
        {
            return cached.Snapshot;
        }
        var team = _store.Get(catalog.Id);
        if (team == null) return AlertStubFromCatalog(catalog);
        var projected = View(team, null, compact: true);
        if (catalog.ActiveCount == 0)
            _idleViewCache[catalog.Id] = new(catalog.Updated, catalog.MemberCount, catalog.AlertCount, projected);
        else
            _idleViewCache.TryRemove(catalog.Id, out _);
        return projected;
    }

    private TeamSnapshot AlertsViewForCatalog(TeamCatalogEntry catalog)
    {
        // 冷态且无告警的历史团队不回放 team.jsonl，直接返回极薄归属壳（保留成员 ID 供 SessionModelOnly 判定）。
        if (!catalog.IsHot)
            return AlertStubFromCatalog(catalog);
        var team = _store.Get(catalog.Id);
        return team == null ? AlertStubFromCatalog(catalog) : AlertCompactView(team);
    }

    private long VersionOf(string teamId, long fallback) =>
        _teamVersions.TryGetValue(teamId, out var ver) ? ver : fallback;

    /// <summary>订阅首帧：初始化每团队版本号与瞬态活动基线，用于后续单团队增量与微帧推送。</summary>
    internal (TeamResult Snapshot, Task Changed, long JournalVersion) CaptureTeamWatchInitial(
        bool alertsOnly,
        Dictionary<string, long> seenTeamVersions,
        Dictionary<string, (string? Activity, long Tokens)> seenActivities,
        Dictionary<string, string>? seenAlertFingerprints)
    {
        TeamCatalogEntry[] catalogs;
        Task changed;
        long journalVersion;
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            journalVersion = Volatile.Read(ref _journalWatchVersion);
            changed = alertsOnly ? WaitJournalWatchChange(journalVersion) : RegisterWatchSignalLocked();
            catalogs = _store.ListCatalog();
        }
        seenTeamVersions.Clear();
        seenActivities.Clear();
        seenAlertFingerprints?.Clear();

        var projected = new TeamSnapshot[catalogs.Length];
        for (var i = 0; i < catalogs.Length; i++)
        {
            var cat = catalogs[i];
            seenTeamVersions[cat.Id] = VersionOf(cat.Id, journalVersion);
            if (alertsOnly)
            {
                var snap = AlertsViewForCatalog(cat);
                projected[i] = snap;
                if (seenAlertFingerprints != null)
                    seenAlertFingerprints[cat.Id] = AlertFingerprint(snap);
            }
            else
            {
                var snap = CompactWatchViewForCatalog(cat);
                projected[i] = snap;
            }
        }
        var result = alertsOnly ? new TeamResult(projected) : WithActivity(new TeamResult(projected), watch: true);
        if (!alertsOnly) RecordActivities(result.Teams, seenActivities);
        PruneIdleCache(catalogs);
        return (result, changed, journalVersion);
    }

    /// <summary>
    /// 增量推送捕获（L1 根治）：
    /// - 有持久日志变化时，仅打包版本推进的那 1 个或少数团队发 TeamDeltaPayload；
    /// - 无持久变化且处于 Full 模式时，仅打包发生变化的活跃成员活动阶段/实时 token 发几十字节的 TeamActivityPayload；
    /// - Alerts 模式仅在人工待办/告警或成员归属实际变化时推 TeamDeltaPayload，无变化则零发送零唤醒。
    /// </summary>
    internal (TeamDeltaPayload? Delta, TeamActivityPayload? Activity, Task Changed, long JournalVersion) CaptureTeamWatchDelta(
        bool alertsOnly,
        long lastJournalVersion,
        Dictionary<string, long> seenTeamVersions,
        Dictionary<string, (string? Activity, long Tokens)> seenActivities,
        Dictionary<string, string>? seenAlertFingerprints)
    {
        TeamCatalogEntry[] catalogs;
        Task changed;
        long journalVersion;
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            journalVersion = Volatile.Read(ref _journalWatchVersion);
            changed = alertsOnly ? WaitJournalWatchChange(journalVersion) : RegisterWatchSignalLocked();
            catalogs = _store.ListCatalog();
        }

        if (journalVersion != lastJournalVersion)
        {
            var currentIds = new HashSet<string>(catalogs.Length, StringComparer.Ordinal);
            var upserted = new List<TeamSnapshot>();
            foreach (var cat in catalogs)
            {
                currentIds.Add(cat.Id);
                var ver = VersionOf(cat.Id, journalVersion);
                if (seenTeamVersions.TryGetValue(cat.Id, out var prevVer) && prevVer == ver)
                    continue;
                seenTeamVersions[cat.Id] = ver;
                if (alertsOnly)
                {
                    var snap = AlertsViewForCatalog(cat);
                    var fp = AlertFingerprint(snap);
                    if (seenAlertFingerprints != null &&
                        seenAlertFingerprints.TryGetValue(cat.Id, out var oldFp) &&
                        string.Equals(oldFp, fp, StringComparison.Ordinal))
                        continue;
                    if (seenAlertFingerprints != null) seenAlertFingerprints[cat.Id] = fp;
                    upserted.Add(snap);
                }
                else
                {
                    var snap = WithActivity(new TeamResult([CompactWatchViewForCatalog(cat)]), watch: true).Teams[0];
                    upserted.Add(snap);
                    RecordTeamActivities(snap, seenActivities);
                }
            }

            var removed = new List<string>();
            foreach (var oldId in seenTeamVersions.Keys.ToArray())
            {
                if (currentIds.Contains(oldId)) continue;
                seenTeamVersions.Remove(oldId);
                seenAlertFingerprints?.Remove(oldId);
                removed.Add(oldId);
            }
            if (removed.Count > 0 && !alertsOnly)
            {
                foreach (var k in seenActivities.Keys.Where(k => removed.Any(rid => k.StartsWith(rid + "|", StringComparison.Ordinal))).ToArray())
                    seenActivities.Remove(k);
            }

            PruneIdleCache(catalogs);
            var delta = upserted.Count > 0 || removed.Count > 0
                ? new TeamDeltaPayload(upserted.ToArray(), removed.ToArray(), alertsOnly)
                : null;
            return (delta, null, changed, journalVersion);
        }

        if (alertsOnly)
            return (null, null, changed, journalVersion);

        // 纯瞬态活动更新：只扫活跃团队（ActiveCount > 0）的运行中成员，零全量快照拷贝与序列化。
        var ticks = new List<TeamActivityTick>();
        foreach (var cat in catalogs)
        {
            if (cat.ActiveCount == 0) continue;
            var team = _store.Get(cat.Id);
            if (team == null) continue;
            long liveDeltaTotal = 0;
            var memberDeltas = new List<(TeamMember Member, string? Activity, long LiveTokens)>();
            foreach (var m in team.Members)
            {
                if (m.State != "running") continue;
                var activity = _hub.FindLive(m.Id)?.TeamActivity(observe: true);
                var (extraTokens, _) = InFlightUsage(m);
                var liveTokens = m.Tokens + extraTokens;
                liveDeltaTotal += extraTokens;
                memberDeltas.Add((m, activity, liveTokens));
            }
            var liveTeamTokens = team.Bill.Tokens + liveDeltaTotal;
            foreach (var (m, activity, liveTokens) in memberDeltas)
            {
                var key = $"{cat.Id}|{m.Id}";
                if (seenActivities.TryGetValue(key, out var prev) &&
                    string.Equals(prev.Activity, activity, StringComparison.Ordinal) &&
                    prev.Tokens == liveTokens)
                    continue;
                seenActivities[key] = (activity, liveTokens);
                ticks.Add(new TeamActivityTick(cat.Id, m.Id, activity, liveTokens, liveTeamTokens));
            }
        }
        return (null, ticks.Count > 0 ? new TeamActivityPayload(ticks.ToArray()) : null, changed, journalVersion);
    }

    private static void RecordActivities(TeamSnapshot[] teams, Dictionary<string, (string? Activity, long Tokens)> seen)
    {
        foreach (var t in teams) RecordTeamActivities(t, seen);
    }

    private static void RecordTeamActivities(TeamSnapshot team, Dictionary<string, (string? Activity, long Tokens)> seen)
    {
        foreach (var m in team.Members)
        {
            var key = $"{team.Id}|{m.Id}";
            if (m.State == "running") seen[key] = (m.Activity, m.Tokens);
            else seen.Remove(key);
        }
    }

    private static string AlertFingerprint(TeamSnapshot snap)
    {
        var sb = new System.Text.StringBuilder(128);
        sb.Append(snap.Id).Append('|').Append(snap.Goal).Append('|').Append(snap.KeepAlive).Append('|').Append(snap.Headless);
        foreach (var m in snap.Members)
            sb.Append(';').Append(m.Id).Append(':').Append(m.State).Append(':').Append(m.WaitingFor).Append(':').Append(m.WaitCall);
        sb.Append('#');
        foreach (var n in snap.Inbox)
            sb.Append(n.DeliveryId).Append(':').Append(n.Delivery).Append(':').Append(n.To).Append(':').Append(n.Body.Length).Append(',');
        return sb.ToString();
    }

    private void PruneIdleCache(TeamCatalogEntry[] catalogs)
    {
        if (_idleViewCache.Count <= catalogs.Length + 8) return;
        var liveIds = catalogs.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _idleViewCache.Keys)
            if (!liveIds.Contains(key)) _idleViewCache.TryRemove(key, out _);
    }

    internal (TeamResult Snapshot, Task Changed) CaptureTeamWatch()
    {
        var (snapshot, changed, _) = CaptureTeamWatchWithVersion();
        return (snapshot, changed);
    }

    internal (TeamResult Snapshot, Task Changed, long JournalVersion) CaptureTeamWatchWithVersion()
    {
        TeamCatalogEntry[] catalogs;
        Task changed;
        long journalVersion;
        lock (_gate)
        {
            _shutdown.Token.ThrowIfCancellationRequested();
            changed = RegisterWatchSignalLocked();
            journalVersion = Volatile.Read(ref _journalWatchVersion);
            catalogs = _store.ListCatalog();
        }
        PruneIdleCache(catalogs);
        return (WithActivity(new(catalogs.Select(CompactWatchViewForCatalog).ToArray()), watch: true), changed, journalVersion);
    }
}
