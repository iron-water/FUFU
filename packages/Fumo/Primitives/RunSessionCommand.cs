using Fumo.Kernel;
using Fumo.Security;
using System.Text;
using Fumo.Shell;

namespace Fumo;

public sealed partial class ProductionToolDispatcher
{
    private static PureToolResult ProviderFailure(PureToolCall call, string reason, string text) =>
        new(call.Id, false, $"[{reason}] {Head(text, 512)}");

    private async Task<PureToolResult> RunSessionCommandAsync(WorkspaceService.WorkspaceExecutionRoute route,
        PureToolCall call, string command, string? shell, string? originalCwd, string workingDirectory,
        int timeoutSeconds, bool explicitTimeout, int configuredDefaultTimeout, CancellationToken ct)
    {
        if (WorkspacePowerShellBatch.OwnsExecution(call, _workspaceRoot))
            return ProviderFailure(call, "hostBatchUnsupported", "This batch requires a real host Windows Job.");
        if (command.Contains('\0'))
            return ProviderFailure(call, "invalidValue", "Command contains a NUL character.");
        if (CommandExecutionSessionId is not { Length: > 0 } sessionId || CaptureExecutionPolicy is null)
            return ProviderFailure(call, "bindingInvalid", "No host execution policy scope is attached to this session.");
        var deadline = InvocationDeadline.Active;
        using var timeout = deadline is null ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : new CancellationTokenSource();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        var maxSpillBytes = CommandOutputMaxSpillBytes ?? CommandOutputSpillStore.DefaultMaxSpillBytes;
        using var output = new SessionOutput(CommandOutputSpillDirectory, maxSpillBytes);
        try
        {
            VerifyIsolation();
            var policy = CaptureExecutionPolicy(call);
            void Verify()
            {
                policy();
                VerifyIsolation();
                if (!Directory.Exists(workingDirectory) || originalCwd is not null &&
                    !WorkspaceFiles.Comparer.Equals(Security.CommandDirectoryGrants.AuthorizeStart(SecurityEvaluator?.CommandDirectories,
                        call, _workspaceRoot, originalCwd, out _), workingDirectory))
                    throw new SessionExecutionException("cwdOutsideMapping", "The authorized working directory changed.");
            }
            var request = new SessionCommandRequest(call.Id, command, workingDirectory, shell, checked(timeoutSeconds * 1000));
            var result = await route.ExecuteAsync(sessionId, request, output, Verify,
                entry => SessionExecutionAudit?.Invoke(call, entry), lifetime.Token).ConfigureAwait(false);
            if (ct.IsCancellationRequested && deadline?.IsTimedOut != true) ct.ThrowIfCancellationRequested();
            if (result.TimedOut || deadline?.IsTimedOut == true || timeout.IsCancellationRequested)
                return TimeoutResult();
            var (stdout, stderr) = output.Finish(keepSpill: true);
            var formatted = BuildCapturedCommandOutput(result.ExitCode, stdout, stderr, timedOut: false,
                CommandOutputSpillDirectory, maxSpillBytes, out var spillPaths);
            RegisterAllowedSpills(spillPaths);
            var currentFumo = CommandSettings;
            var resolvedKind = CommandShells.Find(shell ?? currentFumo.Shell, currentFumo.CustomShells)
                ?? CommandShells.Resolve(null, out _, currentFumo.CustomShells)?.Kind;
            formatted = AppendShellDiagnosticIfNeeded(formatted, resolvedKind, command, stdout, stderr, result.ExitCode);
            return new PureToolResult(call.Id, true, formatted) { ExitCode = result.ExitCode };
        }
        catch (OperationCanceledException) when (deadline?.IsTimedOut == true || timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // A provider may use cancellation only before submission or after confirming termination.
            // Unknown termination instead reports executionUnknown and is never converted to timeout.
            return TimeoutResult();
        }
        catch (SessionExecutionException error) when (error.Reason == "timedOut")
        {
            if (deadline?.IsTimedOut != true) ct.ThrowIfCancellationRequested();
            return TimeoutResult();
        }
        catch (SessionExecutionException error)
        {
            return ProviderFailure(call, error.Reason, error.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return ProviderFailure(call, "lockDenied", "The host could not verify execution policy.");
        }

        void VerifyIsolation()
        {
            if (RequiresWriteIsolation?.Invoke(call) == true || RequiresWriteIsolation is null && WriteIsolation is not null)
                throw new SessionExecutionException("isolationUnsupported", "This provider cannot attest host write isolation.");
        }

        PureToolResult TimeoutResult()
        {
            var (stdout, stderr) = output.Finish(keepSpill: true);
            var formatted = BuildCapturedCommandOutput(-1, stdout, stderr, timedOut: true,
                CommandOutputSpillDirectory, maxSpillBytes, out var spillPaths);
            RegisterAllowedSpills(spillPaths);
            var shortHint = deadline?.WasOverridden == true
                ? string.Empty
                : FormatShortTimeoutHint(explicitTimeout, timeoutSeconds, configuredDefaultTimeout);
            return new(call.Id, false, "命令执行超时，已结束。" + shortHint + "\n" + formatted);
        }
    }

    // Same bounded head/tail + lazy disk spill as the process path; a split UTF-8 sequence on one pipe must
    // never consume bytes from the other pipe. The provider owns concurrency, drainage and cleanup.
    private sealed class SessionOutput(string? spillDirectory, long maxSpillBytes) : ISessionCommandOutput, IDisposable
    {
        private readonly CapturedChannel _stdout = new("stdout", spillDirectory, maxSpillBytes);
        private readonly CapturedChannel _stderr = new("stderr", spillDirectory, maxSpillBytes);

        public ValueTask WriteAsync(SessionCommandChannel channel, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = channel switch
            {
                SessionCommandChannel.Stdout => _stdout,
                SessionCommandChannel.Stderr => _stderr,
                _ => throw new ArgumentOutOfRangeException(nameof(channel))
            };
            target.Append(bytes.Span);
            return ValueTask.CompletedTask;
        }

        internal (CommandCapturedStream Stdout, CommandCapturedStream Stderr) Finish(bool keepSpill) =>
            (_stdout.Finish(keepSpill), _stderr.Finish(keepSpill));

        public void Dispose()
        {
            _stdout.Dispose();
            _stderr.Dispose();
        }

        private sealed class CapturedChannel(string label, string? spillDirectory, long maxSpillBytes) : IDisposable
        {
            private readonly Lock _gate = new();
            private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
            private readonly CommandStreamCapture _capture = new(CommandOutputHeadChars, CommandOutputTailChars, label, spillDirectory, maxSpillBytes);
            private bool _closed;

            internal void Append(ReadOnlySpan<byte> chunk)
            {
                lock (_gate)
                {
                    if (_closed) throw new ObjectDisposedException(nameof(SessionOutput));
                    Span<char> text = stackalloc char[4096];
                    while (!chunk.IsEmpty)
                    {
                        _decoder.Convert(chunk, text, false, out var bytesUsed, out var charsUsed, out _);
                        _capture.Append(text[..charsUsed]);
                        chunk = chunk[bytesUsed..];
                    }
                }
            }

            internal CommandCapturedStream Finish(bool keepSpill)
            {
                lock (_gate)
                {
                    if (!_closed)
                    {
                        Span<char> text = stackalloc char[8];
                        _decoder.Convert([], text, true, out _, out var written, out _);
                        _capture.Append(text[..written]);
                        _closed = true;
                    }
                    return _capture.Finish(keepSpill);
                }
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _closed = true;
                    _capture.Dispose();
                }
            }
        }
    }
}
