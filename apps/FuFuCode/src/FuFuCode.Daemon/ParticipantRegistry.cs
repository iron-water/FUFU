using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>
/// Daemon 级跨项目游牧主体注册表（Participant ≠ Channel，落盘于 <c>&lt;dataRoot&gt;/participants/</c>）：
/// - 独立于单项目 TeamStore，持久维护主体身份、驻留房间（null=parked）、父子链与思维快照文件；
/// - Park / Move 采用两阶段原子写盘（先原子写入思维快照，再原子提交 registry.json）；
/// - 跨项目 Move 严格按目标项目 locks.json 与宿主边界重算权限，严禁携带源项目权限锁或提权；
/// - @parent 寻址自动跳过已停泊祖先并向上冒泡至最近活跃祖先或人类收件箱。
/// </summary>
internal sealed class ParticipantRegistry
{
    private const string ReservedParentHandle = "parent";

    private sealed record RegistryFile(int Version, ParticipantRecord[] Participants);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly string _root;
    private readonly string _mindsDir;
    private readonly string _indexPath;
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _transitionGate = new(1, 1);
    private readonly Dictionary<string, ParticipantRecord> _byId = new(StringComparer.Ordinal);

    public ParticipantRegistry(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _root = Directory.CreateDirectory(Path.Combine(dataRoot, "participants")).FullName;
        _mindsDir = Directory.CreateDirectory(Path.Combine(_root, "minds")).FullName;
        _indexPath = Path.Combine(_root, "registry.json");
        LoadFromDisk();
    }

    public IReadOnlyList<ParticipantRecord> List()
    {
        lock (_gate) return _byId.Values.OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray();
    }

    public ParticipantRecord? Get(string participantId)
    {
        if (string.IsNullOrWhiteSpace(participantId)) return null;
        lock (_gate) return _byId.TryGetValue(participantId, out var p) ? p : null;
    }

    public ParticipantRecord? FindByHandle(string handle)
    {
        if (string.IsNullOrWhiteSpace(handle)) return null;
        var trimmed = handle.Trim();
        lock (_gate) return _byId.Values.FirstOrDefault(p => string.Equals(p.Handle, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public ParticipantRecord? FindBySession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return null;
        lock (_gate)
            return _byId.Values.FirstOrDefault(p =>
                p.Residence is { } res && string.Equals(res.SessionId, sessionId, StringComparison.Ordinal));
    }

    public ParticipantRecord Register(
        string participantId,
        string handle,
        ParticipantResidence residence,
        string? parentId = null,
        string? goal = null,
        string[]? subscriptions = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(handle);
        ArgumentNullException.ThrowIfNull(residence);
        ArgumentException.ThrowIfNullOrWhiteSpace(residence.ProjectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(residence.SessionId);

        var cleanId = participantId.Trim();
        var cleanHandle = handle.Trim();
        if (string.Equals(cleanHandle, ReservedParentHandle, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("handle 'parent' 为保留称呼，禁止占用。", nameof(handle));

        var normalizedProject = AppDataLayout.NormalizeProjectPath(residence.ProjectPath);
        var cleanResidence = residence with { ProjectPath = normalizedProject };

        lock (_gate)
        {
            if (_byId.Values.Any(p => p.Id != cleanId && string.Equals(p.Handle, cleanHandle, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"主体 handle '{cleanHandle}' 已被占用。");
            if (_byId.Values.Any(p => p.Id != cleanId && p.Residence is { } r && string.Equals(r.SessionId, cleanResidence.SessionId, StringComparison.Ordinal)))
                throw new InvalidOperationException($"目标房间 '{cleanResidence.SessionId}' 已有其他驻留主体。");

            var now = DateTimeOffset.UtcNow;
            var existing = _byId.TryGetValue(cleanId, out var prev) ? prev : null;
            var next = existing is null
                ? new ParticipantRecord(cleanId, cleanHandle, parentId, cleanResidence, null, subscriptions, null, null, goal, now, now)
                : existing with
                {
                    Handle = cleanHandle,
                    ParentId = parentId ?? existing.ParentId,
                    Residence = cleanResidence,
                    Goal = goal ?? existing.Goal,
                    Subscriptions = subscriptions ?? existing.Subscriptions,
                    UpdatedAtUtc = now,
                };
            _byId[cleanId] = next;
            SaveIndexLocked();
            return next;
        }
    }

    /// <summary>
    /// 解析 @mention 目标：对 "@parent" 沿 ParentId 向上寻找最近未停泊（非 parked）的活跃祖先；
    /// 若全部祖先均已停泊或无父级，则返回 null（由调用方路由到人类收件箱）。
    /// </summary>
    public ParticipantRecord? ResolveMentionTarget(string targetHandle, string? senderParticipantId = null)
    {
        if (string.IsNullOrWhiteSpace(targetHandle)) return null;
        var clean = targetHandle.Trim().TrimStart('@');
        lock (_gate)
        {
            if (string.Equals(clean, ReservedParentHandle, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(senderParticipantId) || !_byId.TryGetValue(senderParticipantId, out var cur))
                    return null;
                var visited = new HashSet<string>(StringComparer.Ordinal) { cur.Id };
                var nextId = cur.ParentId;
                while (!string.IsNullOrWhiteSpace(nextId) && visited.Add(nextId))
                {
                    if (!_byId.TryGetValue(nextId, out var ancestor)) return null;
                    if (!ancestor.IsParked) return ancestor;
                    nextId = ancestor.ParentId;
                }
                return null;
            }
            return _byId.Values.FirstOrDefault(p => string.Equals(p.Handle, clean, StringComparison.OrdinalIgnoreCase));
        }
    }

    public ParticipantMindSnapshot? LoadParkedMind(string participantId)
    {
        var path = MindPath(participantId);
        if (!File.Exists(path)) return null;
        var json = File.ReadAllText(path, Encoding.UTF8);
        return JsonSerializer.Deserialize<ParticipantMindSnapshot>(json, Json);
    }

    /// <summary>
    /// 停泊主体（Park）：安全点剥离其思维快照原子落盘，随后清空 Residence 置为 parked；
    /// 原房间历史与工作区检查点完好保留，且绝不终止该主体的任何子代成员。
    /// </summary>
    public async Task<ParticipantRecord> ParkAsync(
        string participantId,
        SessionHub hub,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentNullException.ThrowIfNull(hub);

        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Get(participantId) ?? throw new KeyNotFoundException($"未知主体 '{participantId}'。");
            if (current.Residence is not { } residence)
                return current; // 幂等：已处于 parked

            ParticipantMindSnapshot snapshot;
            var (session, pin) = await hub.AcquireAsync(residence.SessionId, cancellationToken).ConfigureAwait(false);
            using (pin)
            {
                if (session.State.Busy)
                    throw new InvalidOperationException("主体所在会话正在运行回合，请在安全点停机后再停泊。");
                if (session.Session.Chat is not NativeCSharpChatSession native)
                    throw new NotSupportedException("仅 FUMO 原生会话支持停泊游牧主体。");
                snapshot = native.DetachParticipantMind(current.Id, current.Handle, current.Goal);
            }

            // 两阶段落盘：先原子落盘思维快照，再原子提交注册表 Residence=null。
            var mindFile = SaveMindAtomic(current.Id, snapshot);
            lock (_gate)
            {
                var updated = current with
                {
                    Residence = null,
                    MindSnapshotFile = mindFile,
                    ModelId = snapshot.ModelId ?? current.ModelId,
                    ReasoningEffort = snapshot.ReasoningEffort ?? current.ReasoningEffort,
                    Goal = snapshot.Goal ?? current.Goal,
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
                _byId[current.Id] = updated;
                SaveIndexLocked();
                return updated;
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    /// <summary>
    /// 跨房间/跨项目活体迁徙（Move）：
    /// 1) 若主体仍在源房间，先执行安全点剥离并两阶段持久化思维快照；
    /// 2) 校验目标房间未被其他主体占用，必要时在目标项目新建独立原生会话；
    /// 3) 目标会话接纳主体思维（不硬灌目标旧历史），并按目标项目 locks.json 重算生效权限（绝不携带源项目权限）。
    /// </summary>
    public async Task<ParticipantMoveResult> MoveAsync(
        string participantId,
        string targetProjectPath,
        SessionHub hub,
        string? targetSessionId = null,
        bool trustTargetProject = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(participantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetProjectPath);
        ArgumentNullException.ThrowIfNull(hub);

        var normalizedTargetProject = AppDataLayout.NormalizeProjectPath(targetProjectPath);
        if (!Directory.Exists(normalizedTargetProject))
            throw new DirectoryNotFoundException($"目标项目目录不存在：{normalizedTargetProject}");

        await _transitionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = Get(participantId) ?? throw new KeyNotFoundException($"未知主体 '{participantId}'。");
            var previousSessionId = current.Residence?.SessionId;

            if (!string.IsNullOrWhiteSpace(targetSessionId))
            {
                var occupant = FindBySession(targetSessionId);
                if (occupant is not null && !string.Equals(occupant.Id, current.Id, StringComparison.Ordinal))
                    throw new InvalidOperationException($"目标房间 '{targetSessionId}' 已有其他驻留主体 '{occupant.Handle}'，拒绝迁入。");

                // 预检目标会话：必须在 Phase 1 剥离源房间之前验证项目归属、会话类型与空闲状态，避免误传目标会话把源主体白白停泊。
                var (preflightSession, preflightPin) = await hub.AcquireAsync(targetSessionId, cancellationToken).ConfigureAwait(false);
                using (preflightPin)
                {
                    if (preflightSession.State.Busy)
                        throw new InvalidOperationException("目标房间正在运行回合，无法迁入主体。");
                    if (preflightSession.Session.Chat is not NativeCSharpChatSession)
                        throw new NotSupportedException("仅 FUMO 原生会话支持游牧主体迁入。");
                    var dstProject = AppDataLayout.NormalizeProjectPath(preflightSession.Info.ProjectPath);
                    if (!PlatformFs.PathComparer.Equals(dstProject, normalizedTargetProject))
                        throw new InvalidOperationException($"目标会话 '{targetSessionId}' 属于项目 '{dstProject}'，与目标项目 '{normalizedTargetProject}' 不一致。");
                }
            }

            // Phase 1：确保拥有落盘后的思维快照（在途驻留则先从源房间安全剥离）
            ParticipantMindSnapshot snapshot;
            if (current.Residence is { } sourceRes)
            {
                if (!string.IsNullOrWhiteSpace(targetSessionId) &&
                    string.Equals(sourceRes.SessionId, targetSessionId, StringComparison.Ordinal))
                {
                    var (sameSession, samePin) = await hub.AcquireAsync(sourceRes.SessionId, cancellationToken).ConfigureAwait(false);
                    using (samePin)
                    {
                        var sameNative = sameSession.Session.Chat as NativeCSharpChatSession;
                        var sameLock = sameNative?.Governance?.FindEntry(CapabilityRegistry.SessionApproval)?.Locked == true;
                        return new ParticipantMoveResult(current, previousSessionId, sourceRes.SessionId, sourceRes.ProjectPath,
                            sameNative?.CurrentApprovalLevel ?? ApprovalLevel.Full, sameLock);
                    }
                }

                var (srcSession, srcPin) = await hub.AcquireAsync(sourceRes.SessionId, cancellationToken).ConfigureAwait(false);
                using (srcPin)
                {
                    if (srcSession.State.Busy)
                        throw new InvalidOperationException("主体所在源会话正在运行回合，请在安全点停机后再迁徙。");
                    if (srcSession.Session.Chat is not NativeCSharpChatSession srcNative)
                        throw new NotSupportedException("仅 FUMO 原生会话支持游牧主体迁出。");
                    snapshot = srcNative.DetachParticipantMind(current.Id, current.Handle, current.Goal);
                }

                var mindFile = SaveMindAtomic(current.Id, snapshot);
                lock (_gate)
                {
                    current = current with
                    {
                        Residence = null,
                        MindSnapshotFile = mindFile,
                        ModelId = snapshot.ModelId ?? current.ModelId,
                        ReasoningEffort = snapshot.ReasoningEffort ?? current.ReasoningEffort,
                        UpdatedAtUtc = DateTimeOffset.UtcNow,
                    };
                    _byId[current.Id] = current;
                    SaveIndexLocked();
                }
            }
            else
            {
                snapshot = LoadParkedMind(current.Id)
                    ?? new ParticipantMindSnapshot(current.Id, current.Handle, [], current.Goal, null, current.ModelId, current.ReasoningEffort, null, DateTimeOffset.UtcNow);
            }

            // Phase 2：打开或创建目标项目会话（由目标项目 NativeSessionFactory 按目标 locks.json 全量重算权限！）
            string resolvedTargetSessionId;
            if (string.IsNullOrWhiteSpace(targetSessionId))
            {
                var created = await hub.CreateAsync(new HostCreateArgs(
                    ProjectPath: normalizedTargetProject,
                    Name: $"@{current.Handle}",
                    Trust: trustTargetProject), cancellationToken, focus: false).ConfigureAwait(false);
                resolvedTargetSessionId = created.Id;
            }
            else
            {
                resolvedTargetSessionId = targetSessionId;
            }

            ApprovalLevel effectiveApproval;
            bool approvalLocked;
            var (dstSession, dstPin) = await hub.AcquireAsync(resolvedTargetSessionId, cancellationToken).ConfigureAwait(false);
            using (dstPin)
            {
                if (dstSession.State.Busy)
                    throw new InvalidOperationException("目标房间正在运行回合，无法迁入主体。");
                if (dstSession.Session.Chat is not NativeCSharpChatSession dstNative)
                    throw new NotSupportedException("仅 FUMO 原生会话支持游牧主体迁入。");

                // 强制校验目标会话确实归属目标项目（防把项目 B 路径与项目 A 会话 ID 混传绕过权限边界）。
                var dstProject = AppDataLayout.NormalizeProjectPath(dstSession.Info.ProjectPath);
                if (!PlatformFs.PathComparer.Equals(dstProject, normalizedTargetProject))
                    throw new InvalidOperationException($"目标会话 '{resolvedTargetSessionId}' 属于项目 '{dstProject}'，与目标项目 '{normalizedTargetProject}' 不一致。");

                dstNative.AdoptParticipantMind(snapshot);
                effectiveApproval = dstNative.CurrentApprovalLevel;
                approvalLocked = dstNative.Governance?.FindEntry(CapabilityRegistry.SessionApproval)?.Locked == true
                    || dstNative.Host?.Permissions.Locked == true;
            }

            // Phase 3：提交新驻留关系
            lock (_gate)
            {
                var moved = current with
                {
                    Residence = new ParticipantResidence(normalizedTargetProject, resolvedTargetSessionId),
                    UpdatedAtUtc = DateTimeOffset.UtcNow,
                };
                _byId[current.Id] = moved;
                SaveIndexLocked();
                return new ParticipantMoveResult(
                    moved, previousSessionId, resolvedTargetSessionId, normalizedTargetProject,
                    effectiveApproval, approvalLocked);
            }
        }
        finally
        {
            _transitionGate.Release();
        }
    }

    private string MindPath(string participantId) => Path.Combine(
        _mindsDir,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(participantId))) + ".json");

    private string SaveMindAtomic(string participantId, ParticipantMindSnapshot snapshot)
    {
        var path = MindPath(participantId);
        var tmp = path + ".tmp";
        var json = JsonSerializer.Serialize(snapshot, Json);
        File.WriteAllText(tmp, json, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
        return Path.GetFileName(path);
    }

    private void SaveIndexLocked()
    {
        var file = new RegistryFile(1, _byId.Values.OrderBy(p => p.CreatedAtUtc).ThenBy(p => p.Id, StringComparer.Ordinal).ToArray());
        var tmp = _indexPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(file, Json), Encoding.UTF8);
        File.Move(tmp, _indexPath, overwrite: true);
    }

    private void LoadFromDisk()
    {
        if (!File.Exists(_indexPath)) return;
        try
        {
            var raw = File.ReadAllText(_indexPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<RegistryFile>(raw, Json);
            if (parsed?.Participants is null) return;
            lock (_gate)
            {
                _byId.Clear();
                foreach (var p in parsed.Participants)
                {
                    if (!string.IsNullOrWhiteSpace(p.Id))
                        _byId[p.Id] = p;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // 损坏索引容错不阻断宿主启动（fail-closed：不伪造驻留关系）
        }
    }
}
