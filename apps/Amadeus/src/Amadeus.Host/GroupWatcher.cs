using System.Globalization;
using System.Text;
using Amadeus.Mind;

namespace Amadeus.Host;

/// <summary>一次准备送给 Amadeus 看的群聊批次。</summary>
public sealed record GroupBatch(
    ChatPlace Place,
    IReadOnlyList<ChatLine> AllUnread,
    IReadOnlyList<ChatLine> ShownLines,
    int OmittedOlderCount,
    bool WasDirectCall,
    string FormattedBody);

/// <summary>
/// 群聊观察与调度器（全部阈值由 MindTuning 驱动，上限设为 null / <= 0 表示不设限）：
/// - 有人叫她（@、回复、提到名字）：按 GroupDirectMergeDebounce 合并后看；
/// - 没人叫她：满足安静时长、未读门槛与冷却间隔后看一眼；
/// - 支持自主拉黑发送者与静音群聊（被拉黑者不触发唤醒，被静音场合只归档不唤醒）。
/// </summary>
public sealed class GroupWatcher
{
    private readonly MindTuning _tuning;
    private readonly Func<string, bool>? _isSenderBlocked;
    private readonly Func<string, bool>? _isPlaceMuted;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, GroupState> _groups = new(StringComparer.Ordinal);

    public GroupWatcher(
        MindTuning? tuning = null,
        Func<string, bool>? isSenderBlocked = null,
        Func<string, bool>? isPlaceMuted = null)
    {
        _tuning = tuning ?? MindTuning.Default;
        _isSenderBlocked = isSenderBlocked;
        _isPlaceMuted = isPlaceMuted;
    }

    public bool HasPendingUnread
    {
        get
        {
            lock (_gate) return _groups.Values.Any(g => g.Unread.Count > 0);
        }
    }

    public void AddLine(ChatLine line, DateTimeOffset receivedAt)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Place.Kind != PlaceKind.Group) return;
        // 被她自主拉黑的发送者不进待唤醒队列（原文仍由 archive.db 保留）
        if (_isSenderBlocked?.Invoke(line.SenderId) == true) return;

        lock (_gate)
        {
            if (!_groups.TryGetValue(line.Place.Id, out var state))
                _groups[line.Place.Id] = state = new GroupState(line.Place);

            state.Place = line.Place;
            // 按消息 ID 去重（重启对账和实时推送并发时安全）
            if (state.UnreadIds.Add(line.Id))
                state.Unread.Add(line);

            state.LastMessageAt = receivedAt;
            if (line.ToHer)
            {
                state.HasDirectCall = true;
                state.FirstDirectAt ??= receivedAt;
                state.LastDirectAt = receivedAt;
            }
        }
    }

    /// <summary>记录一次非点名情况下的主动群聊发言（用于 10 分钟内最多 3 条门控）。</summary>
    public void RecordProactiveSpeak(string placeId, DateTimeOffset at, int messageCount = 1)
    {
        if (messageCount <= 0) return;
        lock (_gate)
        {
            if (!_groups.TryGetValue(placeId, out var state))
                _groups[placeId] = state = new GroupState(new ChatPlace(placeId, PlaceKind.Group, placeId));
            for (var i = 0; i < messageCount; i++)
                state.ProactiveSpeaks.Enqueue(at);
            PruneProactiveLocked(state, at);
        }
    }

    public int GetProactiveSpeakCount(string placeId, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (!_groups.TryGetValue(placeId, out var state)) return 0;
            PruneProactiveLocked(state, now);
            return state.ProactiveSpeaks.Count;
        }
    }

    /// <summary>返回下一个需要醒来检查群聊的时间点（无待处理群消息时返回 null）。</summary>
    public DateTimeOffset? GetNextWakeTime(DateTimeOffset now, bool suppressAmbient = false)
    {
        lock (_gate)
        {
            DateTimeOffset? earliest = null;
            var proactiveCap = MindTuning.NormalizeOptionalLimit(_tuning.GroupMaxProactiveSpeaks);
            var minUnread = Math.Max(0, _tuning.GroupMinUnreadMessages);
            var quietDuration = _tuning.GroupQuietDuration > TimeSpan.Zero ? _tuning.GroupQuietDuration : TimeSpan.Zero;
            var minLookInterval = _tuning.GroupMinLookInterval > TimeSpan.Zero ? _tuning.GroupMinLookInterval : TimeSpan.Zero;
            var directDebounce = _tuning.GroupDirectMergeDebounce > TimeSpan.Zero ? _tuning.GroupDirectMergeDebounce : TimeSpan.Zero;
            var directMaxWait = _tuning.PrivateMergeMaxWait > TimeSpan.Zero ? _tuning.PrivateMergeMaxWait : TimeSpan.Zero;

            foreach (var state in _groups.Values)
            {
                if (state.Unread.Count == 0) continue;
                if (_isPlaceMuted?.Invoke(state.Place.Id) == true) continue;

                DateTimeOffset? candidate = null;
                if (state.HasDirectCall && state.LastDirectAt is { } lastDirect && state.FirstDirectAt is { } firstDirect)
                {
                    var byDebounce = lastDirect + directDebounce;
                    var byMaxWait = firstDirect + directMaxWait;
                    candidate = byDebounce < byMaxWait ? byDebounce : byMaxWait;
                }
                else if (!suppressAmbient && state.Unread.Count >= minUnread)
                {
                    PruneProactiveLocked(state, now);
                    if (proactiveCap is { } cap && state.ProactiveSpeaks.Count >= cap)
                    {
                        candidate = state.ProactiveSpeaks.Peek() + _tuning.GroupProactiveWindow;
                    }
                    else
                    {
                        var quietReady = state.LastMessageAt + quietDuration;
                        var intervalReady = state.LastLookAt is { } lastLook && minLookInterval > TimeSpan.Zero
                            ? lastLook + minLookInterval
                            : DateTimeOffset.MinValue;
                        candidate = quietReady > intervalReady ? quietReady : intervalReady;
                    }
                }

                if (candidate is { } c && (earliest is null || c < earliest.Value))
                    earliest = c;
            }
            return earliest;
        }
    }

    /// <summary>
    /// 取出当前已满足触发条件的一批群消息（优先返回有人叫她的群）。没有就绪的返回 null。
    /// </summary>
    public GroupBatch? TryTakeReadyBatch(DateTimeOffset now, bool suppressAmbient = false)
    {
        lock (_gate)
        {
            GroupState? chosen = null;
            var chosenIsDirect = false;

            var proactiveCap = MindTuning.NormalizeOptionalLimit(_tuning.GroupMaxProactiveSpeaks);
            var minUnread = Math.Max(0, _tuning.GroupMinUnreadMessages);
            var quietDuration = _tuning.GroupQuietDuration > TimeSpan.Zero ? _tuning.GroupQuietDuration : TimeSpan.Zero;
            var minLookInterval = _tuning.GroupMinLookInterval > TimeSpan.Zero ? _tuning.GroupMinLookInterval : TimeSpan.Zero;
            var directDebounce = _tuning.GroupDirectMergeDebounce > TimeSpan.Zero ? _tuning.GroupDirectMergeDebounce : TimeSpan.Zero;
            var directMaxWait = _tuning.PrivateMergeMaxWait > TimeSpan.Zero ? _tuning.PrivateMergeMaxWait : TimeSpan.Zero;

            foreach (var state in _groups.Values)
            {
                if (state.Unread.Count == 0) continue;
                if (_isPlaceMuted?.Invoke(state.Place.Id) == true) continue;

                if (state.HasDirectCall && state.LastDirectAt is { } lastDirect && state.FirstDirectAt is { } firstDirect)
                {
                    var byDebounce = lastDirect + directDebounce;
                    var byMaxWait = firstDirect + directMaxWait;
                    var readyAt = byDebounce < byMaxWait ? byDebounce : byMaxWait;
                    if (now >= readyAt)
                    {
                        if (chosen is null || !chosenIsDirect || state.FirstDirectAt < chosen.FirstDirectAt)
                        {
                            chosen = state;
                            chosenIsDirect = true;
                        }
                    }
                    continue;
                }

                if (suppressAmbient || chosenIsDirect) continue;
                if (state.Unread.Count < minUnread) continue;

                PruneProactiveLocked(state, now);
                if (proactiveCap is { } cap && state.ProactiveSpeaks.Count >= cap) continue;

                var quietElapsed = now - state.LastMessageAt;
                if (quietElapsed < quietDuration) continue;

                if (minLookInterval > TimeSpan.Zero && state.LastLookAt is { } lastLook && now - lastLook < minLookInterval)
                    continue;

                if (chosen is null || state.LastMessageAt < chosen.LastMessageAt)
                {
                    chosen = state;
                    chosenIsDirect = false;
                }
            }

            if (chosen is null) return null;

            var all = chosen.Unread.ToArray();
            var wasDirect = chosen.HasDirectCall;
            chosen.Unread.Clear();
            chosen.UnreadIds.Clear();
            chosen.HasDirectCall = false;
            chosen.FirstDirectAt = null;
            chosen.LastDirectAt = null;
            chosen.LastLookAt = now;

            return BuildBatch(chosen.Place, all, wasDirect, _tuning.GroupMaxBatchMessages);
        }
    }

    /// <summary>睡醒/积压合批：直接把某个群当前全部未读打包成一轮（不一句一句补）。</summary>
    public IReadOnlyList<GroupBatch> DrainAllAsBatches(DateTimeOffset now)
    {
        lock (_gate)
        {
            var batches = new List<GroupBatch>();
            foreach (var state in _groups.Values)
            {
                if (state.Unread.Count == 0) continue;
                if (_isPlaceMuted?.Invoke(state.Place.Id) == true) continue;
                var all = state.Unread.ToArray();
                var wasDirect = state.HasDirectCall;
                state.Unread.Clear();
                state.UnreadIds.Clear();
                state.HasDirectCall = false;
                state.FirstDirectAt = null;
                state.LastDirectAt = null;
                state.LastLookAt = now;
                batches.Add(BuildBatch(state.Place, all, wasDirect, _tuning.GroupMaxBatchMessages));
            }
            return batches;
        }
    }

    public static GroupBatch BuildBatch(ChatPlace place, IReadOnlyList<ChatLine> allUnread, bool wasDirectCall, int? maxMessages)
    {
        var cap = MindTuning.NormalizeOptionalLimit(maxMessages);
        var omitted = cap is { } limit ? Math.Max(0, allUnread.Count - limit) : 0;
        var shown = omitted > 0 ? allUnread.Skip(omitted).ToArray() : allUnread.ToArray();

        var sb = new StringBuilder();
        if (omitted > 0)
            sb.Append("前面还有 ").Append(omitted).AppendLine(" 句没看（需要时可用 read_archive 翻看）");

        for (var i = 0; i < shown.Length; i++)
        {
            var line = shown[i];
            var time = line.At.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
            sb.Append(time).Append(' ').Append(line.SenderName).Append('：').Append(line.Text);
            if (i + 1 < shown.Length) sb.AppendLine();
        }

        return new GroupBatch(place, allUnread, shown, omitted, wasDirectCall, sb.ToString());
    }

    private void PruneProactiveLocked(GroupState state, DateTimeOffset now)
    {
        var cutoff = now - _tuning.GroupProactiveWindow;
        while (state.ProactiveSpeaks.TryPeek(out var ts) && ts <= cutoff)
            state.ProactiveSpeaks.Dequeue();
    }

    private sealed class GroupState(ChatPlace place)
    {
        public ChatPlace Place { get; set; } = place;
        public List<ChatLine> Unread { get; } = [];
        public HashSet<string> UnreadIds { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset LastMessageAt { get; set; }
        public DateTimeOffset? LastLookAt { get; set; }
        public bool HasDirectCall { get; set; }
        public DateTimeOffset? FirstDirectAt { get; set; }
        public DateTimeOffset? LastDirectAt { get; set; }
        public Queue<DateTimeOffset> ProactiveSpeaks { get; } = new();
    }
}
