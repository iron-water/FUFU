using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Fufu.Assistant;

public enum AssistantRunState { Queued, Running, AwaitingApproval, Completed, Failed, Cancelled, Unknown }

/// <summary>One locally owned conversation turn. Completed means the turn settled, not that a larger goal was verified.</summary>
public sealed record AssistantRun(string Id, string SessionId, string Source, string Owner, string Request,
    AssistantRunState State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? Result = null);

/// <summary>Durable local turn receipts, independent of FuFuCode's project and task records.</summary>
public sealed class AssistantRunStore
{
    private const int Version = 1;
    private const int RetainedTerminalRuns = 200;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };
    private readonly object _gate = new();
    private readonly string _path;
    private List<AssistantRun> _runs = [];
    private string? _storageDiagnostic;
    private bool _writable = true;

    public AssistantRunStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        _path = System.IO.Path.Combine(System.IO.Path.GetFullPath(dataRoot), "assistant", "runs.json");
        Load();
    }

    public event Action? Changed;
    public string Path => _path;
    public string? StorageDiagnostic { get { lock (_gate) return _storageDiagnostic; } }
    public IReadOnlyList<AssistantRun> Runs { get { lock (_gate) return _runs.ToArray(); } }

    internal AssistantRun Add(string sessionId, string source, string request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(request);
        var now = DateTimeOffset.UtcNow;
        var run = new AssistantRun(Guid.NewGuid().ToString("N"), sessionId, source, "fufu", request,
            AssistantRunState.Queued, now, now);
        lock (_gate) { _runs.Add(run); Persist(); }
        NotifyChanged();
        return run;
    }

    internal AssistantRun? Update(string id, Func<AssistantRun, AssistantRun> change)
    {
        AssistantRun? result;
        lock (_gate)
        {
            var index = _runs.FindIndex(r => r.Id == id);
            if (index < 0) return null;
            result = change(_runs[index]);
            if (result == _runs[index]) return result;
            result = result with { UpdatedAt = DateTimeOffset.UtcNow };
            _runs[index] = result;
            Trim();
            Persist();
        }
        NotifyChanged();
        return result;
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_path)) return;
                var data = JsonSerializer.Deserialize<StoredRuns>(File.ReadAllText(_path), JsonOptions)
                    ?? throw new InvalidDataException("empty run data");
                if (data.Version != Version || data.Runs is null || data.Runs.Any(r => r is null ||
                    string.IsNullOrWhiteSpace(r.Id) || string.IsNullOrWhiteSpace(r.SessionId) ||
                    string.IsNullOrWhiteSpace(r.Source) || r.Owner != "fufu" || r.Request is null ||
                    !Enum.IsDefined(r.State)) || data.Runs.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != data.Runs.Count)
                    throw new InvalidDataException("unsupported or invalid run data");
                _runs = data.Runs;
                var recovered = false;
                for (var i = 0; i < _runs.Count; i++)
                {
                    if (!IsActive(_runs[i].State)) continue;
                    _runs[i] = _runs[i] with { State = AssistantRunState.Unknown, UpdatedAt = DateTimeOffset.UtcNow,
                        Result = "应用重新启动前回合尚未结束；不会自动重放，请核对实际结果。" };
                    recovered = true;
                }
                if (recovered) { Trim(); Persist(); }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or NotSupportedException)
            {
                // Preserve the original file; never replace an unreadable or newer schema with an empty store.
                _writable = false;
                _storageDiagnostic = $"任务记录无法读取，已停止写入并保留原文件：{ex.GetType().Name}";
            }
        }
    }

    private void Persist()
    {
        if (!_writable) return;
        string? temp = null;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_path)!);
            temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, JsonSerializer.Serialize(new StoredRuns(Version, _runs), JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _writable = false;
            _storageDiagnostic = $"任务记录无法保存，本次及后续状态只保存在内存中：{ex.GetType().Name}";
        }
        finally
        {
            if (temp is not null)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }
    }

    private void Trim()
    {
        var remove = _runs.Count(r => !IsActive(r.State)) - RetainedTerminalRuns;
        if (remove <= 0) return;
        _runs.RemoveAll(r => !IsActive(r.State) && remove-- > 0);
    }

    private static bool IsActive(AssistantRunState state) => state is AssistantRunState.Queued or AssistantRunState.Running or AssistantRunState.AwaitingApproval;
    private void NotifyChanged()
    {
        foreach (Action handler in Changed?.GetInvocationList() ?? [])
            try { handler(); } catch { /* A view must not disrupt the running agent. */ }
    }

    private sealed record StoredRuns(int Version, List<AssistantRun> Runs);
}
