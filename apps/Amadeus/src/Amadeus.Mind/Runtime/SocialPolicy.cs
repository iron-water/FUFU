using System.Text;
using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>单条拉黑或静音记录。</summary>
public sealed record SocialEntry(string Id, string? Name, string? Reason, DateTimeOffset At);

/// <summary>
/// 自主社交策略状态（以事件日志 social-policy 为唯一事实源，重启重放重建）：
/// 她可以自己拉黑骚扰者、解除拉黑、静音不想理的群或场合、解除静音；
/// 被拉黑的发送者与被静音的场合由宿主层直接跳过唤醒，省去无谓模型调用。
/// </summary>
public sealed class SocialPolicy
{
    public const string ToolName = "social_control";
    public const string EventKind = "social-policy";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, SocialEntry> _blockedUsers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SocialEntry> _mutedPlaces = new(StringComparer.Ordinal);

    public IReadOnlyList<SocialEntry> BlockedUsers
    {
        get { lock (_gate) return _blockedUsers.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray(); }
    }

    public IReadOnlyList<SocialEntry> MutedPlaces
    {
        get { lock (_gate) return _mutedPlaces.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray(); }
    }

    public bool IsSenderBlocked(string? senderId)
    {
        if (string.IsNullOrWhiteSpace(senderId)) return false;
        lock (_gate) return _blockedUsers.ContainsKey(senderId.Trim());
    }

    public bool IsPlaceMuted(string? placeId)
    {
        if (string.IsNullOrWhiteSpace(placeId)) return false;
        lock (_gate) return _mutedPlaces.ContainsKey(placeId.Trim());
    }

    public void Restore(IEnumerable<SocialEntry>? blockedUsers, IEnumerable<SocialEntry>? mutedPlaces)
    {
        lock (_gate)
        {
            _blockedUsers.Clear();
            _mutedPlaces.Clear();
            if (blockedUsers is not null)
            {
                foreach (var entry in blockedUsers)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Id))
                        _blockedUsers[entry.Id.Trim()] = entry;
                }
            }
            if (mutedPlaces is not null)
            {
                foreach (var entry in mutedPlaces)
                {
                    if (!string.IsNullOrWhiteSpace(entry.Id))
                        _mutedPlaces[entry.Id.Trim()] = entry;
                }
            }
        }
    }

    internal void Replay(KernelEvent e)
    {
        if (e.Kind != EventKind || e.Payload is not { ValueKind: JsonValueKind.Object } obj) return;
        if (!obj.TryGetProperty("action", out var actionEl) || actionEl.ValueKind != JsonValueKind.String) return;
        var action = actionEl.GetString()?.Trim().ToLowerInvariant();
        if (!obj.TryGetProperty("targetId", out var idEl) || idEl.ValueKind != JsonValueKind.String) return;
        var targetId = idEl.GetString()?.Trim();
        if (string.IsNullOrEmpty(targetId)) return;
        var name = obj.TryGetProperty("targetName", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() : null;
        var reason = obj.TryGetProperty("reason", out var rEl) && rEl.ValueKind == JsonValueKind.String ? rEl.GetString() : null;
        var at = e.Timestamp ?? DateTimeOffset.UtcNow;

        lock (_gate)
        {
            switch (action)
            {
                case "block_user":
                    _blockedUsers[targetId] = new SocialEntry(targetId, name, reason, at);
                    break;
                case "unblock_user":
                    _blockedUsers.Remove(targetId);
                    break;
                case "mute_place":
                    _mutedPlaces[targetId] = new SocialEntry(targetId, name, reason, at);
                    break;
                case "unmute_place":
                    _mutedPlaces.Remove(targetId);
                    break;
            }
        }
    }

    public string Apply(
        string action,
        string? targetId,
        string? targetName,
        string? reason,
        KernelEventLog log,
        DateTimeOffset now,
        out bool success)
    {
        ArgumentNullException.ThrowIfNull(log);
        var norm = (action ?? string.Empty).Trim().ToLowerInvariant();
        if (norm == "list")
        {
            success = true;
            return FormatSummary();
        }

        if (norm is not ("block_user" or "unblock_user" or "mute_place" or "unmute_place"))
        {
            success = false;
            return $"不支持的操作 '{action}'；支持 list / block_user / unblock_user / mute_place / unmute_place。";
        }

        if (string.IsNullOrWhiteSpace(targetId))
        {
            success = false;
            return "必须提供 target_id。";
        }

        var id = targetId.Trim();
        var cleanName = string.IsNullOrWhiteSpace(targetName) ? null : targetName.Trim();
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();

        var ev = log.Append(new KernelEvent(EventKind, Detail: $"{norm}:{id}{(cleanName is null ? string.Empty : $" ({cleanName})")}")
        {
            Timestamp = now,
            Payload = JsonSerializer.SerializeToElement(new
            {
                action = norm,
                targetId = id,
                targetName = cleanName,
                reason = cleanReason,
            }),
        });
        Replay(ev);
        success = true;
        return norm switch
        {
            "block_user" => $"已拉黑 {cleanName ?? id}（{id}），之后TA发的消息不会再叫醒你。",
            "unblock_user" => $"已解除拉黑 {id}。",
            "mute_place" => $"已静音场合 {cleanName ?? id}（{id}），之后那里的消息只归档不叫醒你。",
            "unmute_place" => $"已解除静音场合 {id}。",
            _ => FormatSummary(),
        };
    }

    public string FormatSummary()
    {
        SocialEntry[] blocked;
        SocialEntry[] muted;
        lock (_gate)
        {
            blocked = _blockedUsers.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
            muted = _mutedPlaces.Values.OrderBy(x => x.Id, StringComparer.Ordinal).ToArray();
        }

        if (blocked.Length == 0 && muted.Length == 0)
            return "当前没有拉黑的人，也没有静音的场合。";

        var sb = new StringBuilder();
        if (blocked.Length > 0)
        {
            sb.AppendLine("已拉黑的人：");
            foreach (var b in blocked)
                sb.Append("- ").Append(b.Name ?? b.Id).Append("（").Append(b.Id).Append('）')
                    .AppendLine(string.IsNullOrWhiteSpace(b.Reason) ? string.Empty : $"：{b.Reason}");
        }
        if (muted.Length > 0)
        {
            sb.AppendLine("已静音的场合：");
            foreach (var m in muted)
                sb.Append("- ").Append(m.Name ?? m.Id).Append("（").Append(m.Id).Append('）')
                    .AppendLine(string.IsNullOrWhiteSpace(m.Reason) ? string.Empty : $"：{m.Reason}");
        }
        return sb.ToString().TrimEnd();
    }

    public static PureToolDefinition ToolDefinition { get; } = new(
        ToolName,
        "自主管理你想不想理某个人或某个群：拉黑骚扰者（block_user）、解除拉黑（unblock_user）、静音场合（mute_place）、解除静音（unmute_place）或查看名单（list）。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["list","block_user","unblock_user","mute_place","unmute_place"]},"target_id":{"type":"string","description":"发送者 ID 或场合 ID"},"target_name":{"type":"string","description":"可选：显示名称"},"reason":{"type":"string","description":"可选：原因"}},"required":["action"]}""");

    public Capability CreateCapability(KernelEventLog log, IMindClock clock) =>
        new(
            new CapabilityDescriptor(ToolDefinition, ToolEffect.Session),
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数必须是 JSON 对象。"));

                var action = args.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() ?? string.Empty : string.Empty;
                var targetId = args.TryGetProperty("target_id", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var targetName = args.TryGetProperty("target_name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                var reason = args.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;

                var message = Apply(action, targetId, targetName, reason, log, clock.Now, out var ok);
                return Task.FromResult(new PureToolResult(call.Id, ok, message));
            });
}
