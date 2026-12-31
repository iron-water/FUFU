using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Daemon;

/// <summary>
/// One durable append per transition. The daemon's data-root lock excludes other writers.
/// 坚守 team.jsonl 单一真源：快照零拷贝只读返回，按团队分片 I/O 锁，冷热分层按需回放与空闲驱逐。
/// </summary>
internal sealed class TeamStore : IDisposable
{
    private sealed class TeamSlot(string id, string logPath)
    {
        public string Id { get; } = id;
        public string LogPath { get; } = logPath;
        /// <summary>单团队磁盘写入/压缩/回放锁；严格排在 _gate 之前获取以避免死锁，允许多团队并发落盘。</summary>
        public Lock IoLock { get; } = new();
        public TeamCatalogEntry? Catalog { get; set; }
        public TeamProjection? Projection { get; set; }
        public long LastAccessTicks { get; set; } = Stopwatch.GetTimestamp();
        public bool Deleted { get; set; }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TeamSlot> _slots = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (TeamSlot Slot, int Position)> _membership = new(StringComparer.Ordinal);
    private readonly string _root;
    private TeamIndex? _index;
    private bool _disposed;

    /// <summary>日志自动压缩字节阈值（默认 512 KiB；测试可调低以验证压缩链路）。</summary>
    internal long AutoCompactBytes { get; set; } = 512 * 1024;
    /// <summary>距离上次压缩至少追加的事件数阈值（默认 250 条）。</summary>
    internal int AutoCompactEvents { get; set; } = 250;

    internal int TeamCount
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _slots.Count;
            }
        }
    }

    /// <summary>测试/诊断用：当前常驻内存（热态）的团队投影数量。</summary>
    internal int HotTeamCount
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                return _slots.Values.Count(s => s.Projection is not null);
            }
        }
    }

    public TeamStore(string root, long? autoCompactBytes = null, int? autoCompactEvents = null)
    {
        if (autoCompactBytes is { } bytesLimit) AutoCompactBytes = bytesLimit;
        if (autoCompactEvents is { } eventLimit) AutoCompactEvents = eventLimit;
        _root = Directory.CreateDirectory(Path.Combine(root, "teams")).FullName;

        Dictionary<string, TeamCatalogEntry> cached = new(StringComparer.Ordinal);
        try { _index = TeamIndex.OpenOrCreate(Path.Combine(_root, "index.sqlite"), out cached); }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DisableIndex(ex);
            cached.Clear();
        }

        try
        {
        // 建立目录路径 → 缓存目录项映射，O(1) 校验每个盘上 team.jsonl。
        var cachedByPath = new Dictionary<string, TeamCatalogEntry>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var entry in cached.Values)
            cachedByPath[LogPath(entry.Id)] = entry;

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in Directory.EnumerateDirectories(_root))
        {
            var path = Path.Combine(dir, "team.jsonl");
            if (!File.Exists(path)) continue;
            var info = new FileInfo(path);
            var logBytes = info.Length;
            var logMtime = info.LastWriteTimeUtc.Ticks;

            // 冷态快速路径：索引与盘上字节数/mtime 严格一致、非热态、且未达到启动压缩门槛，跳过整份 JSONL 回放。
            if (cachedByPath.TryGetValue(path, out var hit) &&
                hit.LogBytes == logBytes &&
                hit.LogMtimeUtcTicks == logMtime &&
                !hit.IsHot &&
                !(AutoCompactBytes > 0 && logBytes >= AutoCompactBytes))
            {
                var coldSlot = new TeamSlot(hit.Id, path) { Catalog = hit, Projection = null };
                if (!_slots.TryAdd(hit.Id, coldSlot))
                    throw new InvalidDataException($"Mismatched Labmem log: {path}");
                for (var i = 0; i < hit.MemberIds.Length; i++)
                    if (!_membership.TryAdd(hit.MemberIds[i], (coldSlot, i)))
                        throw new InvalidDataException("Ambiguous team member binding.");
                seenIds.Add(hit.Id);
                continue;
            }

            var team = Replay(path);
            if (team.Current is not { } s) continue;
            if (LogPath(s.Id) != path)
                throw new InvalidDataException($"Mismatched Labmem log: {path}");
            if (AutoCompactBytes > 0 && team.Bytes >= AutoCompactBytes && team.EventsSinceCompact >= AutoCompactEvents)
            {
                try { CompactIo(path, team); }
                catch (IOException ex) { Trace.TraceWarning("Labmem startup auto-compaction deferred for {0}: {1}", s.Id, ex.Message); }
            }
            var finalInfo = new FileInfo(path);
            var catalog = TeamCatalogEntry.FromProjection(team, finalInfo.Length, finalInfo.LastWriteTimeUtc.Ticks);
            var keepHot = catalog.IsHot;
            var slot = new TeamSlot(s.Id, path)
            {
                Catalog = catalog,
                Projection = keepHot ? team : null,
            };
            if (!_slots.TryAdd(s.Id, slot))
                throw new InvalidDataException($"Mismatched Labmem log: {path}");
            for (var i = 0; i < s.Members.Length; i++)
                if (!_membership.TryAdd(s.Members[i].Id, (slot, i)))
                    throw new InvalidDataException("Ambiguous team member binding.");
            seenIds.Add(s.Id);
            try { _index?.Upsert(catalog, membersChanged: true); }
            catch (Exception ex) when (ex is SqliteException or InvalidDataException) { DisableIndex(ex); }
        }

        // 清理已从磁盘删除的孤儿索引行。
        foreach (var staleId in cached.Keys)
        {
            if (seenIds.Contains(staleId)) continue;
            try { _index?.Remove(staleId); }
            catch (SqliteException ex) { DisableIndex(ex); break; }
        }
        }
        catch
        {
            _index?.Dispose();
            _index = null;
            throw;
        }
    }

    private void DisableIndex(Exception ex)
    {
        Trace.TraceWarning("Labmem index unavailable. Using team.jsonl directly until restart. {0}", ex.Message);
        _index?.Dispose();
        _index = null;
    }

    // IDs can originate in client requests. They never become path components verbatim.
    private string LogPath(string id) => Path.Combine(_root,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))), "team.jsonl");

    private TeamProjection EnsureHydrated(TeamSlot slot)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (slot.Deleted) throw new KeyNotFoundException("未知团队。");
            if (slot.Projection is { } ready)
            {
                slot.LastAccessTicks = Stopwatch.GetTimestamp();
                return ready;
            }
        }
        lock (slot.IoLock)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (slot.Deleted) throw new KeyNotFoundException("未知团队。");
                if (slot.Projection is { } ready)
                {
                    slot.LastAccessTicks = Stopwatch.GetTimestamp();
                    return ready;
                }
            }
            var replayed = Replay(slot.LogPath);
            var info = new FileInfo(slot.LogPath);
            var catalog = TeamCatalogEntry.FromProjection(replayed, info.Length, info.LastWriteTimeUtc.Ticks);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (slot.Deleted) throw new KeyNotFoundException("未知团队。");
                slot.Projection = replayed;
                slot.Catalog = catalog;
                slot.LastAccessTicks = Stopwatch.GetTimestamp();
                return replayed;
            }
        }
    }

    /// <summary>零回放列出全部团队轻量化摘要（按最近更新时间降序）。</summary>
    internal TeamCatalogEntry[] ListCatalog()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _slots.Values
                .Where(s => s.Catalog is not null)
                .Select(s => s.Catalog!)
                .OrderByDescending(c => c.Updated)
                .ThenBy(c => c.Id, StringComparer.Ordinal)
                .ToArray();
        }
    }

    internal TeamCatalogEntry? GetCatalog(string id)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _slots.TryGetValue(id, out var slot) ? slot.Catalog : null;
        }
    }

    internal string? TeamIdForMember(string memberId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _membership.TryGetValue(memberId, out var binding) ? binding.Slot.Id : null;
        }
    }

    /// <summary>将长时间未访问且无活跃成员/待办/挂起意图的空闲团队驱逐回冷目录，释放完整投影内存。</summary>
    internal int EvictColdIdle(TimeSpan maxIdle, int keepHot = 6)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_disposed) return 0;
            var candidates = _slots.Values
                .Where(s => s.Projection is not null && s.Catalog is { IsHot: false })
                .OrderByDescending(s => s.LastAccessTicks)
                .ToList();
            if (candidates.Count <= keepHot) return 0;
            var evicted = 0;
            for (var i = keepHot; i < candidates.Count; i++)
            {
                var slot = candidates[i];
                if (Stopwatch.GetElapsedTime(slot.LastAccessTicks, now) < maxIdle) continue;
                slot.Projection = null;
                evicted++;
            }
            return evicted;
        }
    }

    /// <summary>返回按更新时间降序排列的只读不可变快照（零深拷贝）。</summary>
    public TeamSnapshot[] List()
    {
        TeamSlot[] slots;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            slots = _slots.Values
                .Where(s => s.Catalog is not null)
                .OrderByDescending(s => s.Catalog!.Updated)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToArray();
        }
        var results = new List<TeamSnapshot>(slots.Length);
        foreach (var slot in slots)
        {
            try
            {
                var proj = EnsureHydrated(slot);
                if (proj.Current is { } snap) results.Add(snap);
            }
            catch (KeyNotFoundException) { }
        }
        results.Sort((a, b) =>
        {
            var cmp = b.Updated.CompareTo(a.Updated);
            return cmp != 0 ? cmp : StringComparer.Ordinal.Compare(a.Id, b.Id);
        });
        return results.ToArray();
    }

    /// <summary>零拷贝返回指定团队最新不可变快照；若团队处于冷态则按需从 team.jsonl 回放。</summary>
    public TeamSnapshot? Get(string id)
    {
        TeamSlot? slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(id, out slot)) return null;
            if (slot.Projection is { Current: { } hot })
            {
                slot.LastAccessTicks = Stopwatch.GetTimestamp();
                return hot;
            }
        }
        try { return EnsureHydrated(slot).Current; }
        catch (KeyNotFoundException) { return null; }
    }

    internal ProposalTrack Track(string teamId, string memberId, out long sequence)
    {
        TeamSlot slot;
        lock (_gate) slot = _slots[teamId];
        var projection = EnsureHydrated(slot);
        lock (_gate)
        {
            sequence = projection.Sequence;
            return projection.Track(memberId);
        }
    }

    internal ProposalTrack Track(string teamId, string memberId) => Track(teamId, memberId, out _);

    public TeamSnapshot? ForMember(string id)
    {
        TeamSlot? slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_membership.TryGetValue(id, out var binding)) return null;
            slot = binding.Slot;
            if (slot.Projection is { Current: { } hot })
            {
                slot.LastAccessTicks = Stopwatch.GetTimestamp();
                return hot;
            }
        }
        try { return EnsureHydrated(slot).Current; }
        catch (KeyNotFoundException) { return null; }
    }

    public TeamMember? Binding(string id)
    {
        TeamSlot slot;
        int position;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_membership.TryGetValue(id, out var binding)) return null;
            slot = binding.Slot;
            position = binding.Position;
            if (slot.Projection is { Current: { } hot } && (uint)position < (uint)hot.Members.Length)
            {
                slot.LastAccessTicks = Stopwatch.GetTimestamp();
                return Detach(hot.Members[position]);
            }
        }
        try
        {
            var proj = EnsureHydrated(slot);
            lock (_gate)
            {
                if (!_membership.TryGetValue(id, out var refreshed) || refreshed.Slot != slot) return null;
                return Detach(proj.Current!.Members[refreshed.Position]);
            }
        }
        catch (KeyNotFoundException) { return null; }
    }

    internal HashSet<string> AllMemberIds()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return new HashSet<string>(_membership.Keys, StringComparer.Ordinal);
        }
    }

    private static TeamMember Detach(TeamMember m) => m.Tools is { Length: > 0 } || m.Excluded is { Length: > 0 }
        ? m with { Tools = m.Tools?.ToArray(), Excluded = m.Excluded?.ToArray() } : m;

    public bool WasSummoned(string id, string member)
    {
        TeamSlot? slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(id, out slot)) return false;
            if (slot.Projection is { } hot) return hot.WasSummoned(member);
        }
        try { return EnsureHydrated(slot).WasSummoned(member); }
        catch (KeyNotFoundException) { return false; }
    }

    public void Delete(string id)
    {
        TeamSlot slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(id, out slot!)) throw new KeyNotFoundException("未知团队。");
        }
        lock (slot.IoLock)
        {
            var log = slot.LogPath;
            var folder = Path.GetDirectoryName(log)!;
            var tools = Path.Combine(folder, "tools");
            // Only team-scoped manifests belong to us. Never recurse through a redirect, touch
            // project/global tools or delete unrecognized sibling files. Keep the binding on error.
            if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("团队目录不允许重定向。");
            if (Directory.Exists(tools))
            {
                if ((File.GetAttributes(tools) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("团队脚本目录不允许重定向。");
                foreach (var file in Directory.EnumerateFiles(tools, "*.json", SearchOption.TopDirectoryOnly)) File.Delete(file);
            }
            if (File.Exists(log)) File.Delete(log);
            lock (_gate)
            {
                if (_disposed) return;
                if (!_slots.TryGetValue(id, out var existing) || existing != slot)
                    throw new KeyNotFoundException("未知团队。");
                slot.Deleted = true;
                _slots.Remove(id);
                if (existing.Catalog is { } cat)
                    foreach (var mid in cat.MemberIds) _membership.Remove(mid);
                if (existing.Projection?.Current is { } snap)
                    foreach (var member in snap.Members) _membership.Remove(member.Id);
                try { _index?.Remove(id); }
                catch (SqliteException ex) { DisableIndex(ex); }
            }
        }
    }

    public bool IsPending(string teamId, string deliveryId)
    {
        TeamSlot? slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(teamId, out slot)) return false;
            if (slot.Projection is { } hot) return hot.IsPending(deliveryId);
            if (slot.Catalog is { HasPending: false }) return false;
        }
        try { return EnsureHydrated(slot).IsPending(deliveryId); }
        catch (KeyNotFoundException) { return false; }
    }

    public TeamNotice[] Pending(string teamId)
    {
        TeamSlot? slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(teamId, out slot)) return [];
            if (slot.Projection is { } hot) return hot.Pending();
            if (slot.Catalog is { HasPending: false }) return [];
        }
        try { return EnsureHydrated(slot).Pending(); }
        catch (KeyNotFoundException) { return []; }
    }

    private bool ShouldAutoCompact(TeamProjection team)
    {
        if (AutoCompactEvents > 0 && team.EventsSinceCompact >= AutoCompactEvents)
            return true;
        if (AutoCompactBytes > 0 && team.Bytes >= AutoCompactBytes)
        {
            var minEvents = AutoCompactEvents > 0 ? Math.Min(AutoCompactEvents, 20) : 20;
            return team.EventsSinceCompact >= minEvents;
        }
        return false;
    }

    public TeamSnapshot Append(string teamId, string kind, TeamSnapshot snapshot, TeamNotice? notice = null, TeamNotice[]? intents = null,
        ProposalTrack[]? tracks = null, bool flushToDisk = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        if (teamId != snapshot.Id || snapshot.Goal is null) throw new ArgumentException("Invalid team snapshot.", nameof(snapshot));

        TeamSlot slot;
        bool isNewSlot = false;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(teamId, out slot!))
            {
                slot = new TeamSlot(teamId, LogPath(teamId)) { Projection = new TeamProjection() };
                _slots[teamId] = slot;
                isNewSlot = true;
            }
        }

        // 先持单团队 IoLock 再按需拿短 _gate，多团队写盘/fsync 100% 并发执行，且严格单向锁序零死锁。
        lock (slot.IoLock)
        {
            try
            {
                if (slot.Projection is null)
                {
                    var replayed = Replay(slot.LogPath);
                    lock (_gate)
                    {
                        ObjectDisposedException.ThrowIf(_disposed, this);
                        if (slot.Deleted) throw new KeyNotFoundException("未知团队。");
                        slot.Projection = replayed;
                    }
                }

                TeamProjection team;
                TeamSnapshot? previous;
                TeamEvent change;
                long expectedBytes;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (slot.Deleted) throw new KeyNotFoundException("未知团队。");
                    team = slot.Projection!;
                    previous = team.Current;
                    change = team.Diff(kind, snapshot, notice, intents) with { Tracks = tracks };
                    if (change.Members is { } edits)
                    {
                        var seen = new HashSet<string>(StringComparer.Ordinal);
                        foreach (var (i, member) in edits.Items)
                        {
                            bool known = _membership.TryGetValue(member.Id, out var binding);
                            if (known && binding.Slot != slot) throw new InvalidOperationException("会话已绑定其他团队。");
                            if (!seen.Add(member.Id) || known && binding.Position < edits.Length && !edits.Items.ContainsKey(binding.Position))
                                throw new ArgumentException("Duplicate member ID.", nameof(snapshot));
                            edits.Items[i] = Detach(member);
                        }
                    }
                    if (change.Inbox is { } inbox)
                        foreach (var (i, n) in inbox.Items)
                            if (n.Refs is { Length: > 0 }) inbox.Items[i] = n with { Refs = n.Refs.ToArray() };
                    if (change.Board is { } board)
                        foreach (var (i, b) in board.Items)
                            if (b.Refs is { Length: > 0 } || b.Tags is { Length: > 0 } || b.Supersedes is { Length: > 0 })
                                board.Items[i] = b with { Refs = b.Refs?.ToArray(), Tags = b.Tags?.ToArray(), Supersedes = b.Supersedes?.ToArray() };
                    expectedBytes = team.Bytes;
                }

                // 序列化、写盘与 fsync 全部在 _gate 外执行（仅持本团队 IoLock）。
                var path = slot.LogPath;
                var bytes = JsonSerializer.SerializeToUtf8Bytes(change, Json);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                long newLength;
                long mtimeTicks;
                using (var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read))
                {
                    if (stream.Length != expectedBytes) throw new IOException("Labmem log changed outside its writer.");
                    stream.Position = expectedBytes;
                    try
                    {
                        stream.Write(bytes);
                        stream.WriteByte((byte)'\n');
                        if (flushToDisk) stream.Flush(flushToDisk: true);
                        else stream.Flush();
                    }
                    catch (IOException)
                    {
                        stream.SetLength(expectedBytes);
                        throw;
                    }
                    newLength = stream.Position;
                }
                mtimeTicks = File.GetLastWriteTimeUtc(path).Ticks;

                TeamSnapshot committed;
                TeamCatalogEntry catalog;
                bool needCompact;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    team.Bytes = newLength;
                    team.Apply(change);
                    committed = team.Current!;
                    if (change.Members is { } members)
                    {
                        var prior = previous?.Members ?? [];
                        for (int i = members.Length; i < prior.Length; i++) _membership.Remove(prior[i].Id);
                        foreach (int i in members.Items.Keys)
                            if (i < prior.Length) _membership.Remove(prior[i].Id);
                        foreach (int i in members.Items.Keys) _membership[committed.Members[i].Id] = (slot, i);
                    }
                    catalog = TeamCatalogEntry.FromProjection(team, newLength, mtimeTicks);
                    slot.Catalog = catalog;
                    slot.LastAccessTicks = Stopwatch.GetTimestamp();
                    needCompact = ShouldAutoCompact(team);
                }

                if (needCompact)
                {
                    try
                    {
                        CompactIo(path, team);
                        mtimeTicks = File.GetLastWriteTimeUtc(path).Ticks;
                        lock (_gate)
                        {
                            catalog = TeamCatalogEntry.FromProjection(team, team.Bytes, mtimeTicks);
                            slot.Catalog = catalog;
                        }
                    }
                    catch (IOException ex)
                    {
                        Trace.TraceWarning("Labmem log auto-compaction deferred for {0}: {1}", teamId, ex.Message);
                    }
                }

                lock (_gate)
                {
                    if (!_disposed)
                    {
                        try { _index?.Upsert(catalog, membersChanged: previous is null || change.Members is not null); }
                        catch (Exception ex) when (ex is SqliteException or InvalidDataException) { DisableIndex(ex); }
                    }
                }
                return committed;
            }
            catch
            {
                if (isNewSlot)
                {
                    lock (_gate)
                    {
                        if (_slots.TryGetValue(teamId, out var existing) && existing == slot && slot.Catalog is null)
                            _slots.Remove(teamId);
                    }
                }
                throw;
            }
        }
    }

    /// <summary>原子将指定团队的 team.jsonl 压缩为单条无损检查点事件，释放长期运行累积的日志体积。</summary>
    public bool Compact(string teamId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        TeamSlot? slot;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(teamId, out slot)) return false;
        }
        lock (slot.IoLock)
        {
            var proj = EnsureHydrated(slot);
            if (proj.Current is null) return false;
            CompactIo(slot.LogPath, proj);
            var mtimeTicks = File.GetLastWriteTimeUtc(slot.LogPath).Ticks;
            lock (_gate)
            {
                if (_disposed || slot.Deleted) return false;
                var catalog = TeamCatalogEntry.FromProjection(proj, proj.Bytes, mtimeTicks);
                slot.Catalog = catalog;
                try { _index?.Upsert(catalog, membersChanged: false); }
                catch (Exception ex) when (ex is SqliteException or InvalidDataException) { DisableIndex(ex); }
            }
            return true;
        }
    }

    private static void CompactIo(string path, TeamProjection team)
    {
        var tempPath = path + ".compact.tmp";
        var compactEvent = team.BuildCompactionEvent();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(compactEvent, Json);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        long written;
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.WriteByte((byte)'\n');
                stream.Flush(flushToDisk: true);
                written = stream.Position;
            }
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
                try { File.Delete(tempPath); } catch { }
        }
        team.Bytes = written;
        team.EventsSinceCompact = 0;
    }

    private static TeamProjection Replay(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        // Newline is the commit marker. Drop only an incomplete suffix, never skip malformed committed events.
        Span<byte> block = stackalloc byte[4096];
        for (long end = stream.Length; end > 0;)
        {
            var size = (int)Math.Min(end, block.Length);
            end -= size;
            stream.Position = end;
            stream.ReadExactly(block[..size]);
            var newline = block[..size].LastIndexOf((byte)'\n');
            if (newline < 0 && end != 0) continue;
            var committed = end + newline + 1;
            if (stream.Length != committed) stream.SetLength(committed);
            break;
        }
        stream.Position = 0;
        var result = new TeamProjection { Bytes = stream.Length };
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        while (reader.ReadLine() is { } line)
        {
            try { result.Apply(JsonSerializer.Deserialize<TeamEvent>(line, Json) ?? throw new JsonException()); }
            catch (JsonException ex) { throw new InvalidDataException($"Corrupt Labmem log {path} at {result.Sequence + 1}.", ex); }
        }
        result.AfterRestart = true;
        return result;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _index?.Dispose();
        }
    }
}
