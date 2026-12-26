// SPDX-License-Identifier: GPL-2.0-or-later
using Fumo;
using Fumo.Kernel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Chrix.Sdk;

namespace FuFuCode.Extensions.Chrix;

internal sealed class ChrixCommandProvider(WorkspaceJournal journal) : ISessionSandboxExecutionService
{
    public string ProviderId => ChrixApi.Id;
    public SessionExecutionAvailability Availability => ChrixApi.Availability;

    public async ValueTask<SessionCommandResult> ExecuteAsync(SessionExecutionContext context, SessionCommandRequest request,
        ISessionCommandOutput output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        context.VerifyCurrent();
        var binding = ChrixBinding.Read(context.Binding);
        var owned = journal.Require(context.Workspace.ViewRoot, binding);
        var parts = CloudProjection.RelativeParts(owned.View, request.WorkingDirectory);
        string cwd = parts.Length == 0 ? binding.GuestRoot : binding.GuestRoot + "/" + string.Join('/', parts);
        var argv = GuestCommand.Argv(request.RequestedShell, request.Command);
        GuestCommand.ValidateLaunch(argv, cwd, request.TimeoutMs);

        long began = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource(request.TimeoutMs);
        using var setup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        var ct = setup.Token;
        try
        {
            // Do not pin a global process/SDK client. Endpoint and identity are checked per call.
            await using var client = await ChrixApi.ConnectAsync(ct).ConfigureAwait(false);
            ChrixApi.Capabilities(client, ChrixApi.ProjectionRequirements);
            ChrixApi.Require(client.PipeName == owned.Pipe && (await binding.Machine.ReadAsync(client, ct).ConfigureAwait(false)).State == "running",
                "bindingInvalid", "The bound guest is unavailable.");
            if (request.RequestedShell == "bash")
            {
                try
                {
                    var shell = await client.CallAsync("fs.stat", binding.Machine.Args(("path", argv[0])), ct).ConfigureAwait(false);
                    ChrixApi.Require(ChrixApi.Text(shell, "path") == argv[0] && ChrixApi.Text(shell, "kind") is "file" or "symlink",
                        "unsupportedShell", "Guest bash is not installed.");
                }
                catch (ChrixRpcException ex) when (ex.Code == -32004)
                { throw ChrixApi.Error("unsupportedShell", "Guest bash is not installed."); }
            }
            await ChrixWorkspaceProvider.RequireNoHostAttachments(client, binding.Machine, ct).ConfigureAwait(false);
            // Hold component handles against host replacement until the guarded request finishes.
            using var pins = new CloudProjection.Pins();
            _ = CloudProjection.Verify(pins, owned.View, owned.Witness, owned.Projection, parts);
            void BeforeDispatch()
            {
                ChrixApi.Require(journal.Require(owned.View, binding) == owned, "bindingInvalid", "The verified Chrix projection changed.");
                using var current = new CloudProjection.Pins();
                _ = CloudProjection.Verify(current, owned.View, owned.Witness, owned.Projection, parts);
                context.VerifyCurrent();
                ct.ThrowIfCancellationRequested();
            }
            return await GuestCommand.RunAsync(client, binding.Machine, argv, cwd, request.TimeoutMs, began,
                BeforeDispatch, output, cancellationToken, deadline.Token, ct, context.Workspace.TaskId,
                token => GuestCommand.VerifyDirectoryAsync(client, binding.Machine, cwd, token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        { throw ChrixApi.Error("timedOut", "The Chrix deadline expired before a command was submitted."); }
        catch (ChrixRpcException ex) when (ex.Code == -32003)
        { throw ChrixApi.Error("capabilityUnavailable", "The bound guest cannot perform the Chrix operation."); }
        catch (ChrixRpcException)
        { throw ChrixApi.Error("bindingInvalid", "The daemon rejected a guarded Chrix operation; no fallback was attempted."); }
        catch (Exception ex) when (ex is IOException or ChrixProtocolException or JsonException)
        { throw ChrixApi.Error("bindingInvalid", "The verified Chrix projection or daemon connection could not be read."); }
    }
}

internal static class GuestCommand
{
    internal static async Task VerifyDirectoryAsync(MachineClient client, MachineKey key, string path, CancellationToken ct)
    {
        ChrixApi.Require(ChrixApi.GuestPath(path), "cwdOutsideMapping", "Mapped guest directory is not canonical.");
        var parts = path[1..].Split('/');
        ChrixApi.Require(parts.Length <= 48, "cwdOutsideMapping", "Mapped guest directory is too deep.");
        string prefix = "";
        foreach (var part in parts)
        {
            prefix += "/" + part;
            try
            {
                var entry = await client.CallAsync("fs.stat", key.Args(("path", prefix)), ct).ConfigureAwait(false);
                ChrixApi.Require(ChrixApi.Text(entry, "kind") == "directory" && ChrixApi.Text(entry, "path") == prefix,
                    "cwdOutsideMapping", "The mapped guest directory has changed or contains a link.");
            }
            catch (ChrixRpcException ex) when (ex.Code == -32004)
            { throw ChrixApi.Error("cwdOutsideMapping", "The mapped guest directory is no longer available."); }
        }
    }

    internal static string[] Argv(string? requested, string command)
    {
        string shell = requested switch
        {
            null or "sh" => "/bin/sh",
            "bash" => "/bin/bash",
            _ => throw ChrixApi.Error("unsupportedShell", "Chrix supports only the guest sh and bash shells.")
        };
        return [shell, "-c", command];
    }

    internal static void ValidateLaunch(string[] argv, string cwd, int timeoutMs)
    {
        ChrixApi.Require(argv.Length > 0 && argv[0].Length > 0 && !(argv is [_, "-c", ""]) &&
            argv.All(s => !s.Contains('\0') && s.Length <= 24 * 1024) &&
            (cwd == "/" || ChrixApi.GuestPath(cwd)) && timeoutMs is >= 1 and <= 3_600_000,
            "invalidValue", "Invalid Chrix command or deadline.");
        try { foreach (var s in argv) _ = ChrixApi.Utf8.GetByteCount(s); }
        catch (EncoderFallbackException) { throw ChrixApi.Error("invalidValue", "Invalid UTF-8 command text."); }
        // The daemon also enforces a 24 KiB relay launch limit, tighter than the RPC frame.
        var spec = new { argv, cwd, cols = 0, rows = 0, stdin = false, stdout = true, stderr = true };
        ChrixApi.Require(JsonSerializer.SerializeToUtf8Bytes(spec).Length <= 24 * 1024, "invalidValue", "The Chrix command exceeds the guest launch limit.");
    }

    internal static async Task<SessionCommandResult> RunAsync(MachineClient client, MachineKey key, string[] argv, string cwd,
        int timeoutMs, long began, Action beforeDispatch, ISessionCommandOutput output, CancellationToken caller,
        CancellationToken deadline, CancellationToken setup, string? taskId = null, Func<CancellationToken, Task>? prepare = null)
    {
        ValidateLaunch(argv, cwd, timeoutMs);
        ChrixApi.Require(taskId is null || ChrixApi.CorrelationId(taskId), "invalidValue", "The host task cannot be attributed on the Chrix wire.");
        using var rpcStop = new CancellationTokenSource();
        using var pumpStop = new CancellationTokenSource();
        string executionId = Guid.NewGuid().ToString("N");
        (string Id, Stream Pipe)? stdout = null, stderr = null;
        Task<JsonElement>? run = null;
        Task? readers = null;
        bool finalReceipt = false;
        try
        {
            stdout = await client.OpenStreamAsync("download", setup).ConfigureAwait(false);
            stderr = await client.OpenStreamAsync("download", setup).ConfigureAwait(false);
            ChrixApi.Require(stdout.Value.Id != stderr.Value.Id, "bindingInvalid", "The daemon returned overlapping output reservations.");
            var args = key.Args(("argv", argv), ("cwd", cwd), ("executionId", executionId),
                ("stdout", stdout.Value.Id), ("stderr", stderr.Value.Id), ("timeoutMs", timeoutMs));
            if (taskId is not null) args.Add("taskId", taskId);
            ChrixApi.Require(JsonSerializer.SerializeToUtf8Bytes(args).Length <= 262144 - 256, "invalidValue", "The Chrix request exceeds the frame limit.");
            var readerFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            readers = Task.WhenAll(Pump(stdout.Value.Pipe, SessionCommandChannel.Stdout), Pump(stderr.Value.Pipe, SessionCommandChannel.Stderr));
            if (prepare is not null) await prepare(setup).ConfigureAwait(false);
            if (readerFailed.Task.IsCompleted) throw ChrixApi.Error("outputUnavailable", "Chrix output was unavailable before submission.");
            beforeDispatch();
            long elapsed = (long)Math.Ceiling(Stopwatch.GetElapsedTime(began).TotalMilliseconds);
            if (elapsed >= timeoutMs) throw ChrixApi.Error("timedOut", "The Chrix deadline expired before a command was submitted.");
            args["timeoutMs"] = checked(timeoutMs - (int)elapsed);
            setup.ThrowIfCancellationRequested();
            run = client.CallAsync("exec.run", args, rpcStop.Token);

            try
            {
                if (await Task.WhenAny(run, readerFailed.Task).WaitAsync(setup).ConfigureAwait(false) != run)
                    throw new IOException("Chrix output stream closed unexpectedly.");
                var receipt = Parse(executionId, await run.ConfigureAwait(false));
                finalReceipt = true;
                await readers.WaitAsync(setup).ConfigureAwait(false);
                caller.ThrowIfCancellationRequested();
                return receipt;
            }
            catch (ChrixRpcException ex) when (ex.Code is -32001 or -32002 or -32003 or -32004 or -32601 or -32602)
            {
                // Contract-level rejection. A generic conflict or internal error can follow submission.
                finalReceipt = true;
                throw;
            }
            catch (Exception)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                SessionCommandResult receipt;
                try
                {
                    if (!finalReceipt) await RequestCancellation(client, key, executionId, run, cleanup.Token).ConfigureAwait(false);
                    receipt = Parse(executionId, await run.WaitAsync(cleanup.Token).ConfigureAwait(false));
                    finalReceipt = true;
                    await readers.WaitAsync(cleanup.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    if (!finalReceipt) throw ChrixApi.Error("executionUnknown", $"Chrix did not confirm termination of {executionId}. Inspect that execution; do not retry it.");
                    if (caller.IsCancellationRequested) caller.ThrowIfCancellationRequested();
                    throw ChrixApi.Error("outputUnavailable", "Guest exit was confirmed, but Chrix output did not drain.");
                }
                caller.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested) return receipt with { TimedOut = true };
                throw ChrixApi.Error("outputUnavailable", "Chrix finished the invocation, but output delivery failed.");
            }

            async Task Pump(Stream input, SessionCommandChannel channel)
            {
                try
                {
                    var buffer = new byte[16 * 1024];
                    int count;
                    while ((count = await input.ReadAsync(buffer, pumpStop.Token).ConfigureAwait(false)) != 0)
                        await output.WriteAsync(channel, buffer.AsMemory(0, count), pumpStop.Token).ConfigureAwait(false);
                }
                catch { readerFailed.TrySetResult(); throw; }
            }
        }
        finally
        {
            rpcStop.Cancel(); pumpStop.Cancel();
            stdout?.Pipe.Dispose(); stderr?.Pipe.Dispose();
            if (readers is not null)
            {
                try { await readers.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); }
                catch (Exception) { ObserveFault(readers); }
            }
            if (run is not null) ObserveFault(run);
            if (run is null || !finalReceipt || run.IsFaulted)
            {
                using var close = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                if (stdout is { } so) await CloseAsync(client, so.Id, close.Token).ConfigureAwait(false);
                if (stderr is { } se) await CloseAsync(client, se.Id, close.Token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task CloseAsync(MachineClient client, string id, CancellationToken token)
    {
        try { _ = await client.CallAsync("stream.close", new { streamId = id }, token).ConfigureAwait(false); }
        catch (Exception e) when (e is ChrixRpcException or ChrixProtocolException or IOException or OperationCanceledException) { }
    }

    internal static SessionCommandResult Parse(string executionId, JsonElement receipt)
    {
        int exit = ChrixApi.Number(receipt, "exit");
        ChrixApi.Require(exit is >= 0 and <= 255, "executionUnknown", "No valid Chrix exit receipt.");
        bool timedOut = receipt.TryGetProperty("timedOut", out _) && ChrixApi.Bool(receipt, "timedOut");
        return new(executionId, exit, timedOut);
    }

    internal static void ObserveFault(Task task) => _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static async Task RequestCancellation(MachineClient client, MachineKey key, string id, Task run, CancellationToken ct)
    {
        while (!run.IsCompleted)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromMilliseconds(500));
            try
            {
                var reply = await client.CallAsync("exec.cancel", key.Args(("executionId", id)), attempt.Token).ConfigureAwait(false);
                if (ChrixApi.Bool(reply, "cancelled")) return;
            }
            catch (ChrixRpcException e) when (e.Code == -32004) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception e) when (e is ChrixRpcException or ChrixProtocolException or IOException) { return; }
            await Task.WhenAny(run, Task.Delay(70, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
    }
}
