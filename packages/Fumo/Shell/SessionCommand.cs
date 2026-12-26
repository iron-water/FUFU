using Fumo.Kernel;
using System.Diagnostics;
using System.Text.Json;

namespace Fumo;

public sealed record WorkspaceExecutionBinding(string ProviderId, JsonElement Binding);

public sealed record SessionExecutionContext(string SessionId, WorkspaceIdentity Workspace, JsonElement Binding)
{
    internal Action? Verify { get; init; }

    /// <summary>After the last await, call immediately before submitting the command, using the
    /// same immutable target, cwd and policy. This host precondition is not a remote instance guard.</summary>
    public void VerifyCurrent() => (Verify ?? throw new SessionExecutionException(
        "bindingInvalid", "No verified host execution scope."))();
}

public sealed record SessionCommandRequest(string CallId, string Command, string WorkingDirectory,
    string? RequestedShell, int TimeoutMs);
public sealed record SessionCommandResult(string ExecutionId, int ExitCode, bool TimedOut);
public sealed record SessionExecutionAvailability(bool Available, string? Reason = null);
public enum SessionCommandChannel { Stdout, Stderr }

public interface ISessionCommandOutput
{
    ValueTask WriteAsync(SessionCommandChannel channel, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);
}

/// <summary>A session provider receives neither a host process launch nor host environment. It must
/// await output and bounded cancellation/termination cleanup before returning. If termination after
/// submission is uncertain, throw executionUnknown, not a successful receipt or plain cancellation.</summary>
public interface ISessionSandboxExecutionService : ISandboxExecutionService
{
    ValueTask<SessionCommandResult> ExecuteAsync(SessionExecutionContext context, SessionCommandRequest request,
        ISessionCommandOutput output, CancellationToken cancellationToken);
    SessionExecutionAvailability Availability { get; }

    ValueTask<ICommandProcess> ISandboxExecutionService.StartAsync(ProcessStartInfo _, CancellationToken ct) =>
        ValueTask.FromException<ICommandProcess>(new NotSupportedException("Session context is required."));
}

public sealed class SessionExecutionException(string reason, string message) : InvalidOperationException(message)
{
    public string Reason { get; } = reason;
}

/// <summary>Optional setting owner and instance identity declared by the verified materializer,
/// never inferred from fields in an arbitrary execution provider's binding.</summary>
public sealed record WorkspacePermissionBinding(string ExtensionId, string TargetId, string Scope = "machine");

public sealed record SessionExecutionAudit(string State, string ProviderId, string? TargetId = null, string? ExecutionId = null);

public static class SessionExecutionProviderIds
{
    public static bool IsValid(string? id) => id is { Length: >= 1 and <= 40 } && id[0] is >= 'a' and <= 'z' &&
        id.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-');
}
