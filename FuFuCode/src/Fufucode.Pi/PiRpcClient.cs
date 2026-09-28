using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Fufucode.Pi;

public sealed record PiRpcResponse(string Id, string Command, bool Success, JsonElement? Data, string? Error);
public sealed record PiRpcEvent(Guid Generation, string Type, JsonElement Record);

public sealed class PiRpcException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>One RPC connection owns exactly one Pi process and one project directory.</summary>
public sealed class PiRpcClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly PiRpcOptions _options;
    private readonly ConcurrentDictionary<string, (string Command, TaskCompletionSource<PiRpcResponse> Waiter)> _pending = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Channel<JsonElement> _records;
    private readonly Channel<PiRpcEvent> _events;
    private readonly StringBuilder _stderr = new();
    private readonly object _diagnosticLock = new();
    private readonly Task _stdoutTask;
    private readonly Task _stderrTask;
    private readonly Task _dispatchTask;
    private readonly Task _exitTask;
    private Exception? _failure;
    private int _stopping;

    public Guid Generation { get; } = Guid.NewGuid();
    public ChannelReader<PiRpcEvent> Events => _events.Reader;
    public string StderrTail { get { lock (_diagnosticLock) return _stderr.ToString(); } }
    public int? ExitCode => _process.HasExited ? _process.ExitCode : null;

    private PiRpcClient(Process process, PiRpcOptions options)
    {
        _process = process;
        _options = options;
        _records = Channel.CreateBounded<JsonElement>(new BoundedChannelOptions(options.EventCapacity)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        _events = Channel.CreateBounded<PiRpcEvent>(new BoundedChannelOptions(options.EventCapacity)
        { SingleReader = false, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        _stdoutTask = ReadStdoutAsync();
        _stderrTask = ReadStderrAsync();
        _dispatchTask = DispatchAsync();
        _exitTask = WatchExitAsync();
    }

    public static async Task<PiRpcClient> StartAsync(PiRpcOptions options, CancellationToken cancellationToken = default)
    {
        if (options.MaxRecordBytes < 1024 || options.EventCapacity < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "Invalid RPC limits.");
        if (!File.Exists(options.ExecutablePath))
            throw new FileNotFoundException("Pi runtime executable is missing.", options.ExecutablePath);
        if (!Directory.Exists(options.WorkingDirectory))
            throw new DirectoryNotFoundException(options.WorkingDirectory);
        var start = new ProcessStartInfo(options.ExecutablePath)
        {
            WorkingDirectory = options.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        foreach (var argument in options.Arguments) start.ArgumentList.Add(argument);
        var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        try { process.Start(); }
        catch (Exception error) { process.Dispose(); throw new PiRpcException("Unable to start Pi process.", error); }
        var client = new PiRpcClient(process, options);
        try
        {
            var response = await client.RequestAsync("get_state", null, options.StartupTimeout ?? TimeSpan.FromSeconds(15), cancellationToken);
            if (!response.Success) throw new PiRpcException($"Pi startup query failed: {response.Error}");
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public async Task<PiRpcResponse> RequestAsync(string command, object? fields = null,
        TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        if (_failure is { } existing) throw new PiRpcException("Pi RPC connection has failed.", existing);
        var id = Guid.NewGuid().ToString("N");
        var waiter = new TaskCompletionSource<PiRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, (command, waiter))) throw new PiRpcException("Duplicate request ID.");
        try
        {
            using var payload = JsonDocument.Parse(JsonSerializer.Serialize(fields ?? new { }));
            using var buffer = new MemoryStream();
            using (var json = new Utf8JsonWriter(buffer))
            {
                json.WriteStartObject();
                json.WriteString("id", id);
                json.WriteString("type", command);
                foreach (var property in payload.RootElement.EnumerateObject())
                {
                    if (property.Name is "id" or "type") throw new ArgumentException("Reserved RPC field.", nameof(fields));
                    property.WriteTo(json);
                }
                json.WriteEndObject();
            }
            buffer.WriteByte((byte)'\n');
            await _writer.WaitAsync(cancellationToken);
            try
            {
                if (_failure is { } failure) throw new PiRpcException("Pi RPC connection has failed.", failure);
                await _process.StandardInput.BaseStream.WriteAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), cancellationToken);
                await _process.StandardInput.BaseStream.FlushAsync(cancellationToken);
            }
            finally { _writer.Release(); }
            return await waiter.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(10), cancellationToken);
        }
        catch (TimeoutException error)
        {
            throw new PiRpcException($"RPC {command} timed out; execution status is unknown. Do not automatically retry commands with side effects.", error);
        }
        finally { _pending.TryRemove(id, out _); }
    }

    private async Task ReadStdoutAsync()
    {
        var chunk = new byte[32 * 1024];
        using var record = new MemoryStream();
        try
        {
            int count;
            while ((count = await _process.StandardOutput.BaseStream.ReadAsync(chunk)) != 0)
            {
                for (var i = 0; i < count; i++)
                {
                    if (chunk[i] == (byte)'\n')
                    {
                        var length = (int)record.Length;
                        if (length > 0 && record.GetBuffer()[length - 1] == (byte)'\r') length--;
                        if (length == 0) throw new PiRpcException("Empty RPC record.");
                        var json = new UTF8Encoding(false, true).GetString(record.GetBuffer(), 0, length);
                        using var parsed = JsonDocument.Parse(json);
                        if (parsed.RootElement.ValueKind != JsonValueKind.Object) throw new PiRpcException("RPC record is not an object.");
                        if (!_records.Writer.TryWrite(parsed.RootElement.Clone())) throw new PiRpcException("RPC dispatch queue exceeded its capacity.");
                        record.SetLength(0);
                    }
                    else
                    {
                        if (record.Length >= _options.MaxRecordBytes) throw new PiRpcException("RPC record exceeds the configured size limit.");
                        record.WriteByte(chunk[i]);
                    }
                }
            }
            if (record.Length != 0) throw new PiRpcException("RPC stdout ended with an incomplete record.");
        }
        catch (Exception error) { Fail(error); }
        finally { _records.Writer.TryComplete(); }
    }

    private async Task DispatchAsync()
    {
        try
        {
            await foreach (var record in _records.Reader.ReadAllAsync())
            {
                if (!record.TryGetProperty("type", out var typeValue) || typeValue.ValueKind != JsonValueKind.String)
                    throw new PiRpcException("RPC record lacks a type.");
                var type = typeValue.GetString()!;
                if (type == "response")
                {
                    if (!record.TryGetProperty("id", out var idValue) || idValue.ValueKind != JsonValueKind.String)
                        throw new PiRpcException("RPC response lacks an ID (parse or protocol error).");
                    var id = idValue.GetString()!;
                    if (!record.TryGetProperty("command", out var commandValue) || commandValue.ValueKind != JsonValueKind.String ||
                        !record.TryGetProperty("success", out var successValue) || successValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new PiRpcException("RPC response lacks required fields.");
                    var command = commandValue.GetString()!;
                    if (!_pending.TryGetValue(id, out var pending)) continue; // Late response after deadline.
                    if (pending.Command != command) throw new PiRpcException($"RPC response command mismatch for {id}.");
                    var data = record.TryGetProperty("data", out var d) ? d.Clone() : (JsonElement?)null;
                    var error = record.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
                    if (_pending.TryRemove(id, out var completed))
                        completed.Waiter.TrySetResult(new PiRpcResponse(id, command, successValue.GetBoolean(), data, error));
                }
                else if (!_events.Writer.TryWrite(new PiRpcEvent(Generation, type, record)))
                    throw new PiRpcException("RPC event queue exceeded its capacity; consumer is too slow.");
            }
        }
        catch (Exception error) { Fail(error); }
    }

    private async Task ReadStderrAsync()
    {
        var chars = new char[4096];
        try
        {
            int count;
            while ((count = await _process.StandardError.ReadAsync(chars)) > 0)
                lock (_diagnosticLock)
                {
                    _stderr.Append(chars, 0, count);
                    if (_stderr.Length > 65536) _stderr.Remove(0, _stderr.Length - 65536);
                }
        }
        catch (Exception error) { Fail(error); }
    }

    private async Task WatchExitAsync()
    {
        try
        {
            await _process.WaitForExitAsync();
            Fail(new PiRpcException($"Pi process exited with code {_process.ExitCode}. stderr: {StderrTail}"));
        }
        catch (Exception error) { Fail(error); }
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref _failure, error, null) is not null) return;
        foreach (var item in _pending)
            if (_pending.TryRemove(item.Key, out var pending)) pending.Waiter.TrySetException(new PiRpcException("Pi RPC request ended before a response.", error));
        _records.Writer.TryComplete(error);
        _events.Writer.TryComplete(error);
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopping, 1) != 0) return;
        try { _process.StandardInput.Close(); } catch (IOException) { }
        var shutdown = _options.ShutdownTimeout ?? TimeSpan.FromSeconds(5);
        using var deadline = new CancellationTokenSource(shutdown);
        try { await _process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
        Fail(new PiRpcException("Pi RPC connection closed."));
        await Task.WhenAll(_stdoutTask, _stderrTask, _dispatchTask, _exitTask);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _process.Dispose();
        _writer.Dispose();
    }
}
