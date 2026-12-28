using System.Globalization;
using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

public static class NoteStates
{
    public const string Active = "active";
    public const string Done = "done";
    public const string Dropped = "dropped";
}

/// <summary>
/// 心里的事：
/// - When 为空：一直记得的事，每一代放进前缀；
/// - When 有值：惦记着的事，到点由闹钟触发或聊天时由浮现触发。
/// </summary>
public sealed record MindNote(
    string Id,
    string What,
    string? When,
    string State,
    long[] Refs,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long EventSequence)
{
    public bool IsActive => string.Equals(State, NoteStates.Active, StringComparison.OrdinalIgnoreCase);
    public bool IsAlwaysRemember => IsActive && string.IsNullOrWhiteSpace(When);
    public bool IsReminder => IsActive && !string.IsNullOrWhiteSpace(When);

    public bool TryGetDueTime(out DateTimeOffset dueAt) => TryParseWhen(When, out dueAt);

    public static bool TryParseWhen(string? when, out DateTimeOffset dueAt)
    {
        dueAt = default;
        if (string.IsNullOrWhiteSpace(when)) return false;
        var trimmed = when.Trim();
        if (DateTimeOffset.TryParse(trimmed, CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeLocal, out dueAt))
        {
            return true;
        }
        return false;
    }
}

/// <summary>
/// 基于 FUMO 事件日志的「心里的事」投影与工具（只追加 note 事件，逐条改，不整体覆盖）。
/// </summary>
public sealed class NoteStore
{
    public const string ToolName = "note";
    public const string EventKind = "note";
    public const string TriggeredEventKind = "note-triggered";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, MindNote> _notes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _triggeredAtSequence = new(StringComparer.Ordinal);
    private long _lastProcessedSequence;
    private int _nextGeneratedId = 1;

    public void SyncFromLog(KernelEventLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        var events = log.Read(_lastProcessedSequence);
        if (events.Count == 0) return;
        lock (_gate)
        {
            foreach (var entry in events)
            {
                if (entry.Sequence <= _lastProcessedSequence) continue;
                ApplyEventLocked(entry);
                _lastProcessedSequence = entry.Sequence;
            }
        }
    }

    internal (IReadOnlyList<MindNote> Notes, IReadOnlyDictionary<string, long> Triggered, int NextId) Snapshot()
    {
        lock (_gate) return (_notes.Values.ToArray(), new Dictionary<string, long>(_triggeredAtSequence), _nextGeneratedId);
    }

    /// <summary>从换代快照恢复，之后用 <see cref="SyncFromLog"/> 追上快照之后的事件。</summary>
    internal void Restore(IReadOnlyList<MindNote> notes, IReadOnlyDictionary<string, long> triggered, int nextId, long snapshotSequence)
    {
        lock (_gate)
        {
            _notes.Clear();
            foreach (var note in notes) _notes[note.Id] = note;
            _triggeredAtSequence.Clear();
            foreach (var (id, sequence) in triggered) _triggeredAtSequence[id] = sequence;
            _nextGeneratedId = Math.Max(1, nextId);
            _lastProcessedSequence = snapshotSequence;
        }
    }

    public IReadOnlyList<MindNote> All
    {
        get { lock (_gate) return _notes.Values.OrderBy(n => n.CreatedAt).ThenBy(n => n.Id, StringComparer.Ordinal).ToArray(); }
    }

    public IReadOnlyList<MindNote> AlwaysRemember
    {
        get { lock (_gate) return _notes.Values.Where(n => n.IsAlwaysRemember).OrderBy(n => n.CreatedAt).ThenBy(n => n.Id, StringComparer.Ordinal).ToArray(); }
    }

    public IReadOnlyList<MindNote> PendingReminders
    {
        get { lock (_gate) return _notes.Values.Where(n => n.IsReminder).OrderBy(n => n.CreatedAt).ThenBy(n => n.Id, StringComparer.Ordinal).ToArray(); }
    }

    public MindNote? Find(string id)
    {
        lock (_gate) return _notes.TryGetValue(id, out var note) ? note : null;
    }

    public IReadOnlyList<MindNote> GetDueReminders(DateTimeOffset now)
    {
        lock (_gate)
        {
            var due = new List<MindNote>();
            foreach (var note in _notes.Values)
            {
                if (!note.IsReminder || !note.TryGetDueTime(out var dueAt) || dueAt > now) continue;
                if (_triggeredAtSequence.TryGetValue(note.Id, out var lastTriggeredSeq) && lastTriggeredSeq >= note.EventSequence)
                    continue;
                due.Add(note);
            }
            return due.OrderBy(n => n.TryGetDueTime(out var t) ? t : DateTimeOffset.MaxValue).ToArray();
        }
    }

    public DateTimeOffset? GetNextScheduledDueTime()
    {
        lock (_gate)
        {
            DateTimeOffset? earliest = null;
            foreach (var note in _notes.Values)
            {
                if (!note.IsReminder || !note.TryGetDueTime(out var dueAt)) continue;
                if (_triggeredAtSequence.TryGetValue(note.Id, out var lastTriggeredSeq) && lastTriggeredSeq >= note.EventSequence)
                    continue;
                if (earliest is null || dueAt < earliest.Value) earliest = dueAt;
            }
            return earliest;
        }
    }

    public void MarkReminderTriggered(KernelEventLog log, MindNote note)
    {
        ArgumentNullException.ThrowIfNull(log);
        ArgumentNullException.ThrowIfNull(note);
        var payload = JsonSerializer.SerializeToElement(new { id = note.Id, noteSeq = note.EventSequence });
        var entry = log.Append(new(TriggeredEventKind, Detail: note.What) { Refs = [note.EventSequence], Payload = payload });
        lock (_gate)
        {
            _triggeredAtSequence[note.Id] = note.EventSequence;
            if (entry.Sequence > _lastProcessedSequence) _lastProcessedSequence = entry.Sequence;
        }
    }

    public MindNote Add(KernelEventLog log, string what, string? when = null, long[]? refs = null, string? id = null, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (string.IsNullOrWhiteSpace(what))
            throw new ArgumentException("note 内容不能为空。", nameof(what));

        SyncFromLog(log);
        string assignedId;
        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                assignedId = id.Trim();
                if (_notes.ContainsKey(assignedId))
                    throw new InvalidOperationException($"已存在 ID 为 '{assignedId}' 的 note。");
            }
            else
            {
                do { assignedId = $"n{_nextGeneratedId++}"; } while (_notes.ContainsKey(assignedId));
            }
        }

        var normalizedWhen = string.IsNullOrWhiteSpace(when) ? null : when.Trim();
        var cleanRefs = NormalizeRefs(refs);
        var payload = JsonSerializer.SerializeToElement(new
        {
            op = "add",
            id = assignedId,
            what = what.Trim(),
            when = normalizedWhen,
            state = NoteStates.Active,
        });
        var entry = log.Append(new(EventKind, Detail: what.Trim())
        {
            Refs = cleanRefs.Length > 0 ? cleanRefs : null,
            Payload = payload,
            Timestamp = now,
        });
        SyncFromLog(log);
        return Find(assignedId)!;
    }

    public MindNote Done(KernelEventLog log, string id, long[]? refs = null, DateTimeOffset? now = null) =>
        UpdateState(log, id, "done", NoteStates.Done, null, null, refs, now);

    public MindNote Drop(KernelEventLog log, string id, long[]? refs = null, DateTimeOffset? now = null) =>
        UpdateState(log, id, "drop", NoteStates.Dropped, null, null, refs, now);

    public MindNote Later(KernelEventLog log, string id, string? when, string? what = null, long[]? refs = null, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(when))
            throw new ArgumentException("later 操作需要提供新的 when。", nameof(when));
        return UpdateState(log, id, "later", NoteStates.Active, what, when.Trim(), refs, now);
    }

    private MindNote UpdateState(
        KernelEventLog log,
        string id,
        string op,
        string nextState,
        string? nextWhat,
        string? nextWhen,
        long[]? refs,
        DateTimeOffset? now)
    {
        ArgumentNullException.ThrowIfNull(log);
        if (string.IsNullOrWhiteSpace(id))
            throw new ArgumentException("note 的 id 不能为空。", nameof(id));
        SyncFromLog(log);

        var targetId = id.Trim();
        var existing = Find(targetId) ?? throw new KeyNotFoundException($"找不到 ID 为 '{targetId}' 的 note。");
        var mergedWhat = string.IsNullOrWhiteSpace(nextWhat) ? existing.What : nextWhat.Trim();
        var mergedWhen = op == "later" ? nextWhen : existing.When;
        var mergedRefs = refs is { Length: > 0 } ? NormalizeRefs(existing.Refs.Concat(refs)) : existing.Refs;
        var payload = JsonSerializer.SerializeToElement(new
        {
            op,
            id = targetId,
            what = mergedWhat,
            when = mergedWhen,
            state = nextState,
        });
        log.Append(new(EventKind, Detail: $"{op}:{targetId} {mergedWhat}")
        {
            Refs = mergedRefs.Length > 0 ? mergedRefs : null,
            Payload = payload,
            Timestamp = now,
        });
        SyncFromLog(log);
        return Find(targetId)!;
    }

    private void ApplyEventLocked(KernelEvent entry)
    {
        if (entry.Kind == TriggeredEventKind && entry.Payload is { ValueKind: JsonValueKind.Object } trig)
        {
            var id = TryString(trig, "id");
            var seq = trig.TryGetProperty("noteSeq", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var parsed)
                ? parsed : entry.Sequence;
            if (!string.IsNullOrWhiteSpace(id))
                _triggeredAtSequence[id] = seq;
            return;
        }

        if (entry.Kind != EventKind || entry.Payload is not { ValueKind: JsonValueKind.Object } payload) return;

        var noteId = TryString(payload, "id");
        if (string.IsNullOrWhiteSpace(noteId)) return;

        if (noteId.Length > 1 && noteId[0] == 'n' && int.TryParse(noteId.AsSpan(1), out var numeric) && numeric >= _nextGeneratedId)
            _nextGeneratedId = numeric + 1;

        var op = TryString(payload, "op") ?? "add";
        var what = TryString(payload, "what") ?? entry.Detail ?? string.Empty;
        var hasWhenProp = payload.TryGetProperty("when", out var whenElem);
        var when = hasWhenProp && whenElem.ValueKind == JsonValueKind.String ? whenElem.GetString() : null;
        var state = TryString(payload, "state") ?? (op switch
        {
            "done" => NoteStates.Done,
            "drop" => NoteStates.Dropped,
            _ => NoteStates.Active,
        });
        var ts = entry.Timestamp ?? DateTimeOffset.UtcNow;
        var refs = entry.Refs?.ToArray() ?? [];

        if (_notes.TryGetValue(noteId, out var existing))
        {
            _notes[noteId] = existing with
            {
                What = string.IsNullOrWhiteSpace(what) ? existing.What : what,
                When = op == "later" || hasWhenProp ? (string.IsNullOrWhiteSpace(when) ? null : when) : existing.When,
                State = state,
                Refs = refs.Length > 0 ? refs : existing.Refs,
                UpdatedAt = ts,
                EventSequence = entry.Sequence,
            };
        }
        else
        {
            _notes[noteId] = new MindNote(
                noteId,
                what,
                string.IsNullOrWhiteSpace(when) ? null : when,
                state,
                refs,
                ts,
                ts,
                entry.Sequence);
        }
    }

    public static PureToolDefinition ToolDefinition { get; } = new(
        ToolName,
        "记录或更新心里的事（逐条增改，不整体覆盖）：add（新增，when 留空为一直记得，填值为惦记着）、done（完成）、drop（放下）、later（改期）、list（查看当前清单）。",
        """{"type":"object","properties":{"action":{"type":"string","enum":["add","done","drop","later","list"],"description":"操作类型"},"id":{"type":"string","description":"目标 note ID（done / drop / later 必填，add 可选）"},"what":{"type":"string","description":"记住或惦记的内容（add 必填，later 可选更新）"},"when":{"type":["string","null"],"description":"触发时机：留空表示一直记得；填 ISO 时间（如 2026-12-29T08:00:00+08:00）可触发闹钟，或填自然语言条件（如 他再提到面试时）"},"refs":{"type":"array","items":{"type":"integer"},"description":"可选：关联的原始事件序号"}},"required":["action"]}""");

    public Capability CreateCapability(KernelEventLog log, IMindClock clock) =>
        new(
            new CapabilityDescriptor(ToolDefinition, ToolEffect.Session)
            {
                IsReadOnlyCall = call =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                        return doc.RootElement.TryGetProperty("action", out var a) &&
                               a.ValueKind == JsonValueKind.String &&
                               string.Equals(a.GetString()?.Trim(), "list", StringComparison.OrdinalIgnoreCase);
                    }
                    catch { return false; }
                }
            },
            (call, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                var args = doc.RootElement;
                if (args.ValueKind != JsonValueKind.Object)
                    return Task.FromResult(new PureToolResult(call.Id, false, "参数必须是 JSON 对象。"));

                var action = TryString(args, "action")?.Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(action))
                    return Task.FromResult(new PureToolResult(call.Id, false, "缺少必需参数 'action'（add / done / drop / later / list）。"));

                try
                {
                    var id = TryString(args, "id");
                    var what = TryString(args, "what");
                    var when = TryString(args, "when");
                    var refs = TryLongArray(args, "refs");

                    switch (action)
                    {
                        case "list":
                            SyncFromLog(log);
                            return Task.FromResult(new PureToolResult(call.Id, true, JsonSerializer.Serialize(new
                            {
                                alwaysRemember = AlwaysRemember,
                                pendingReminders = PendingReminders,
                            })));
                        case "add":
                            var added = Add(log, what ?? "", when, refs, id, clock.Now);
                            return Task.FromResult(new PureToolResult(call.Id, true,
                                $"已记下 [{added.Id}]：{(added.When is null ? "一直记得" : $"惦记（{added.When}）")} — {added.What}"));
                        case "done":
                            var done = Done(log, id ?? "", refs, clock.Now);
                            return Task.FromResult(new PureToolResult(call.Id, true, $"已标记完成 [{done.Id}]：{done.What}"));
                        case "drop":
                            var dropped = Drop(log, id ?? "", refs, clock.Now);
                            return Task.FromResult(new PureToolResult(call.Id, true, $"已放下 [{dropped.Id}]：{dropped.What}"));
                        case "later":
                            var later = Later(log, id ?? "", when, what, refs, clock.Now);
                            return Task.FromResult(new PureToolResult(call.Id, true, $"已改期 [{later.Id}]（{later.When}）：{later.What}"));
                        default:
                            return Task.FromResult(new PureToolResult(call.Id, false, $"未知 action '{action}'；支持 add / done / drop / later / list。"));
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
                {
                    return Task.FromResult(new PureToolResult(call.Id, false, ex.Message));
                }
            });

    private static long[] NormalizeRefs(IEnumerable<long>? refs) =>
        refs is null ? [] : refs.Where(r => r > 0).Distinct().Order().ToArray();

    private static string? TryString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var elem) && elem.ValueKind == JsonValueKind.String ? elem.GetString() : null;

    private static long[]? TryLongArray(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var elem) || elem.ValueKind != JsonValueKind.Array) return null;
        var list = new List<long>();
        foreach (var item in elem.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Number && item.TryGetInt64(out var val) && val > 0)
                list.Add(val);
        }
        return list.Count > 0 ? list.ToArray() : null;
    }
}
