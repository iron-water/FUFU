using Fumo.Kernel;
using System.Text.Json;
using Fumo.Kernel.Services;

namespace Fumo;

public sealed partial class WorkspaceService
{
    private static readonly Lock ExecutionGate = new();
    private static readonly Dictionary<string, ViewCalls> ViewLeases = new(WorkspaceFiles.Comparer);

    internal static string ExecutionLeaseFile(string root) => root + ".exec-lease";
    private static string Snapshot(WorkspaceRecord? record) => JsonSerializer.Serialize(record, WorkspaceFiles.Json);
    private static bool HasExecutionIntent(WorkspaceRecord? record) => record is not null &&
        (record.RequiresSessionExecution || record.ExecutionIntentProviderId is not null || record.ExecutionProviderId is not null || record.ExecutionBinding is not null);
    private static bool IsLocalRecord(WorkspaceRecord record) => IsBuiltinProviderName(record.Provider) ||
        (record.Provider == "snapshot" && record.HistoryStoreKey is not null);

    private WorkspacePool? DirectViewPool(string path)
    {
        if (!WorkspaceFiles.ShortId(Path.GetFileName(path))) return null;
        var parent = Path.GetDirectoryName(path);
        if (WorkspaceFiles.Comparer.Equals(parent, Pool.Views)) return Pool;
        var projected = WorkspacePool.GetProjection(Pool.DataRoot);
        return WorkspaceFiles.Comparer.Equals(parent, projected?.Views) ? projected : null;
    }

    private WorkspaceRecord ReadRouteRecord(string path, WorkspacePool? pool = null)
    {
        pool ??= DirectViewPool(path) ?? throw new SessionExecutionException("bindingInvalid", "Not a managed workspace root.");
        // The record is a host-owned sibling of the projected workspace.
        pool.VerifyProjectionOwner();
        WorkspaceFiles.NoLinks(pool.Views);
        var record = WorkspaceFiles.Read<WorkspaceRecord>(Metadata(path));
        ThrowIfRemovedProvider(record.Provider);
        if (record.Identity is null || record.Materialization is null || record.Materialization.ExecutionBinding is not null || record.Dependencies is null ||
            !WorkspaceFiles.Comparer.Equals(path, record.Identity.ViewRoot) ||
            !SessionExecutionProviderIds.IsValid(record.Provider) || !Path.IsPathFullyQualified(record.Identity.ProjectPath) ||
            (pool.IsProjection && (!record.RequiresSessionExecution || !SessionExecutionProviderIds.IsValid(record.ExecutionIntentProviderId) ||
                IsLocalRecord(record) || record.HistoryStoreKey is not null)))
            throw new SessionExecutionException("bindingInvalid", "Managed workspace identity is invalid.");
        return record;
    }

    private string? OwningRoot(string path)
    {
        if (WorkspaceFiles.Within(path, Pool.Views)) return ManagedRoot(path, Pool.Views);
        var projected = WorkspacePool.GetProjection(Pool.DataRoot);
        if (projected is not null && WorkspaceFiles.Within(path, projected.Views)) return ManagedRoot(path, projected.Views);
        var real = PlatformFs.ResolveRealPath(path);
        if (WorkspaceFiles.Within(real, PlatformFs.ResolveRealPath(Pool.Views)) ||
            (projected is not null && (WorkspaceFiles.Within(path, projected.Root) ||
                WorkspaceFiles.Within(real, PlatformFs.ResolveRealPath(projected.Root)))))
            throw new SessionExecutionException("bindingInvalid", "A managed workspace must be opened at its registered path.");
        return null;
    }

    private static string ManagedRoot(string path, string views)
    {
        var relative = Path.GetRelativePath(views, path);
        var first = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
        if (!WorkspaceFiles.ShortId(first))
            throw new SessionExecutionException("bindingInvalid", "A managed view has no valid root identity.");
        return Path.Combine(views, first);
    }

    private WorkspaceRecord? FindOwningRecord(string directory) => OwningRoot(WorkspaceFiles.Full(directory)) is { } root
        ? ReadRouteRecord(root) : null;

    private static string RequireBinding(WorkspaceRecord r)
    {
        if (!SessionExecutionProviderIds.IsValid(r.ExecutionProviderId) || r.ExecutionBinding is not { ValueKind: JsonValueKind.Object } ||
            r.ExecutionIntentProviderId is { } intent && intent != r.ExecutionProviderId)
            throw new SessionExecutionException("bindingInvalid", "The bound workspace has no complete execution identity.");
        return r.ExecutionProviderId!;
    }

    private bool HasExecutionProvider(string id) => services?.HasSingle<ISessionSandboxExecutionService>(p => p.ProviderId == id) == true;

    public WorkspaceExecutionRoute PinExecution(string sessionRoot, WorkspaceIdentity? identity = null) => new(this,
        WorkspaceFiles.Full(sessionRoot), identity);

    /// <summary>For host project-trust lookup only. Issuing a trust key never makes a view ready
    /// and is not an execution/permission target receipt.</summary>
    public WorkspaceIdentity? ReadOwningIdentity(string sessionRoot) => FindOwningRecord(sessionRoot)?.Identity;

    private static ViewLease EnterWorkspaceCall(string path)
    {
        var marker = ExecutionLeaseFile(path);
        WorkspaceFiles.NoLinks(marker);
        lock (ExecutionGate)
        {
            var calls = ViewLeases.GetValueOrDefault(path);
            if (calls?.Retiring == true)
                throw new SessionExecutionException("bindingInvalid", "The workspace is retiring.");
            var file = new FileStream(marker, FileMode.Open, FileAccess.Read, FileShare.Read);
            calls ??= ViewLeases[path] = new ViewCalls();
            calls.Count++;
            return new ViewLease(path, calls, file);
        }
    }

    private static async Task StopWorkspaceCallsAsync(string path)
    {
        ViewCalls? calls;
        lock (ExecutionGate)
        {
            if (!ViewLeases.TryGetValue(path, out calls)) return;
            calls.Retiring = true;
        }
        try { await calls.Stopping.CancelAsync().ConfigureAwait(false); }
        finally
        {
            await calls.Drained.Task.ConfigureAwait(false);
            lock (ExecutionGate)
            {
                ViewLeases.Remove(path);
                calls.Stopping.Dispose();
            }
        }
    }

    private sealed class ViewCalls
    {
        internal readonly CancellationTokenSource Stopping = new();
        internal readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count;
        internal bool Retiring;
    }

    private sealed class ViewLease(string path, ViewCalls calls, FileStream file) : IDisposable
    {
        internal CancellationToken Token => calls.Stopping.Token;
        public void Dispose()
        {
            file.Dispose();
            lock (ExecutionGate)
            {
                if (--calls.Count != 0) return;
                if (calls.Retiring) calls.Drained.TrySetResult();
                else { ViewLeases.Remove(path); calls.Stopping.Dispose(); }
            }
        }
    }

    /// <summary>Issued once by the host at session attachment. Pin record/identity, not a provider instance.
    /// A bound record may never become local; tool cwd cannot choose or change the route.</summary>
    public sealed class WorkspaceExecutionRoute
    {
        private readonly WorkspaceService _owner;
        private readonly string _sessionRoot;
        private readonly string? _viewRoot;
        private readonly Lock _state = new();
        private WorkspaceRecord? _pinned;
        private WorkspaceDirectoryStamp? _attachment;
        private SessionExecutionException? _invalid;
        public WorkspaceIdentity? Identity { get; }
        public bool RequiresProvider { get; }

        internal WorkspaceExecutionRoute(WorkspaceService owner, string sessionRoot, WorkspaceIdentity? supplied)
        {
            _owner = owner;
            _sessionRoot = sessionRoot;
            try
            {
                _viewRoot = owner.OwningRoot(sessionRoot);
                _pinned = _viewRoot is null ? null : owner.ReadRouteRecord(_viewRoot);
                if (_pinned is null && supplied is not null && owner.OwningRoot(WorkspaceFiles.Full(supplied.ViewRoot)) is not null)
                    throw new SessionExecutionException("bindingInvalid", "The supplied view does not own the session directory.");
                if (_pinned is { } p && supplied is not null &&
                    (HasExecutionIntent(p) ? !SameIdentity(p.Identity, supplied) :
                        !WorkspaceFiles.Comparer.Equals(p.Identity.ViewRoot, supplied.ViewRoot)))
                    throw new SessionExecutionException("bindingInvalid", "The supplied workspace identity does not match the managed view.");
                if (_pinned is { } known && !HasExecutionIntent(known))
                {
                    if (!IsLocalRecord(known)) throw new SessionExecutionException("bindingInvalid", "No verified route for this materializer.");
                    WorkspaceFiles.Direct(_viewRoot!, owner.Pool.Views);
                    WorkspaceFiles.NoLinksBelow(_viewRoot!, sessionRoot);
                }
                else if (_pinned is { Ready: true, Retired: false } ready)
                {
                    _ = RequireBinding(ready);
                    _attachment = WorkspaceDirectoryStamp.Capture(_viewRoot!);
                }
            }
            catch (Exception error) when (IsBoundaryError(error)) { _invalid = RouteError(error); }
            Identity = HasExecutionIntent(_pinned) ? _pinned?.Identity : supplied ?? _pinned?.Identity;
            RequiresProvider = _invalid is not null || HasExecutionIntent(_pinned);
        }

        public void VerifyLocal()
        {
            if (_invalid is not null) throw _invalid;
            if (RequiresProvider) throw new SessionExecutionException("bindingInvalid", "A bound workspace cannot start a host process.");
            try
            {
                if (!WorkspaceFiles.Comparer.Equals(_owner.OwningRoot(_sessionRoot), _viewRoot))
                    throw new SessionExecutionException("bindingInvalid", "The session directory changed workspace ownership.");
                if (_viewRoot is { } root)
                {
                    var current = _owner.Lookup(root);
                    if (current is null || HasExecutionIntent(current) ||
                        Snapshot(current with { Ready = _pinned!.Ready }) != Snapshot(_pinned))
                        throw new SessionExecutionException("bindingInvalid", "Managed workspace changed; reopen the session.");
                    WorkspaceFiles.NoLinksBelow(root, _sessionRoot);
                }
            }
            catch (Exception error) when (IsBoundaryError(error)) { throw RouteError(error); }
        }

        public WorkspaceRecord VerifyOwnedTarget(out WorkspacePermissionBinding? target)
        {
            var current = ReadyRecord();
            var result = _owner.WithDriver(current.Provider, (p, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                VerifyProjection(p, current);
                var id = RequireBinding(current);
                if (!_owner.HasExecutionProvider(id))
                    throw new SessionExecutionException("providerUnavailable", "No unique execution provider for the bound workspace.");
                var value = p.GetExecutionPermissionBinding(current);
                VerifyProjection(p, current);
                return ValueTask.FromResult(value);
            }, default).AsTask().GetAwaiter().GetResult();
            target = result;
            return current;
        }

        /// <summary>A materializer can attest an additional settings-only scope without claiming
        /// that commands or guest filesystem access are available. Still require the same pinned
        /// root, record, materializer, execution provider and owned setting instance.</summary>
        public WorkspaceRecord VerifyOwnedSettingsTarget(string scope, out WorkspacePermissionBinding? target)
        {
            if (string.IsNullOrWhiteSpace(scope) || scope == "newMachine")
                throw new SessionExecutionException("bindingInvalid", "No settings scope for the current managed workspace.");
            var current = ReadyRecord();
            target = _owner.WithDriver<WorkspacePermissionBinding?>(current.Provider, (p, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                VerifyAttachment(p, current);
                if (!_owner.HasExecutionProvider(RequireBinding(current)))
                    throw new SessionExecutionException("providerUnavailable", "No unique execution provider for the bound workspace.");
                var owner = p.GetExecutionPermissionBinding(current);
                if (owner?.Scope == scope)
                {
                    VerifyProjection(p, current);
                    return ValueTask.FromResult<WorkspacePermissionBinding?>(owner);
                }
                if (!WorkspaceFiles.Comparer.Equals(current.Identity.ViewRoot, _sessionRoot))
                    throw new SessionExecutionException("bindingInvalid", "A settings-only target requires the exact attached view root.");
                var scoped = p.VerifySettingsPermissionBinding(current, scope);
                VerifyAttachment(p, current);
                if (scoped is not null && (owner is null || scoped.ExtensionId != owner.ExtensionId ||
                    scoped.TargetId != owner.TargetId || scoped.Scope != scope))
                    throw new SessionExecutionException("bindingInvalid", "The settings scope changed the bound owner.");
                return ValueTask.FromResult(scoped);
            }, default).AsTask().GetAwaiter().GetResult();
            return current;
        }

        /// <summary>Keep the same workspace retirement lease for a host-owned permission operation,
        /// including provider cleanup. The issued target is still rechecked by the lock service.</summary>
        public async ValueTask<T> WithAttachedLeaseAsync<T>(Func<CancellationToken, ValueTask<T>> call, CancellationToken ct)
        {
            var record = ReadyRecord();
            using var lease = EnterWorkspaceCall(record.Identity.ViewRoot);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Token);
            linked.Token.ThrowIfCancellationRequested();
            _ = ReadyRecord();
            return await call(linked.Token).ConfigureAwait(false);
        }

        public async ValueTask<SessionCommandResult> ExecuteAsync(string sessionId, SessionCommandRequest request,
            ISessionCommandOutput output, Action verifyPolicyAndCwd, Action<SessionExecutionAudit> audit, CancellationToken ct)
        {
            WorkspaceRecord record;
            ViewLease view;
            try { record = ReadyRecord(); view = EnterWorkspaceCall(record.Identity.ViewRoot); }
            catch (Exception error) when (IsBoundaryError(error)) { throw RouteError(error); }
            using (view)
            using (var activeView = CancellationTokenSource.CreateLinkedTokenSource(ct, view.Token))
            {
                var id = RequireBinding(record);
                var registry = _owner.services ?? throw new SessionExecutionException("providerUnavailable", "Execution provider is not registered.");
                try
                {
                    return await _owner.WithDriver<SessionCommandResult>(record.Provider, (materializer, materializerToken) =>
                        registry.CallSelectedAsync<ISessionSandboxExecutionService, SessionCommandResult>(p => p.ProviderId == id,
                            async (p, leaseToken) =>
                            {
                                VerifyProjection(materializer, record);
                                var cwd = CheckDirectory(materializer, record, request.WorkingDirectory);
                                var target = materializer.GetExecutionPermissionBinding(record)?.TargetId;
                                var open = 1;
                                bool providerChecked = false;
                                void Check(bool checkCancellation)
                                {
                                    if (Volatile.Read(ref open) == 0)
                                        throw new SessionExecutionException("bindingInvalid", "The invocation already ended.");
                                    if (checkCancellation) leaseToken.ThrowIfCancellationRequested();
                                    registry.RequireSelected<ISessionSandboxExecutionService>(candidate => candidate.ProviderId == id, p);
                                    VerifyProjection(materializer, record);
                                    if (!p.Availability.Available)
                                        throw new SessionExecutionException("providerUnavailable", "The selected execution provider is unavailable.");
                                    if (CheckDirectory(materializer, record, request.WorkingDirectory) != cwd)
                                        throw new SessionExecutionException("cwdOutsideMapping", "The working directory was replaced.");
                                    verifyPolicyAndCwd();
                                }
                                try
                                {
                                    Check(checkCancellation: true);
                                    audit(new("execution-provider-entered", id, target));
                                    var context = new SessionExecutionContext(sessionId, record.Identity, record.ExecutionBinding!.Value.Clone())
                                    {
                                        Verify = () =>
                                        {
                                            try { Check(checkCancellation: true); }
                                            catch (Exception ex) when (IsBoundaryError(ex)) { throw RouteError(ex); }
                                            providerChecked = true;
                                        }
                                    };
                                    SessionCommandResult result;
                                    try { result = await p.ExecuteAsync(context, request, output, leaseToken).ConfigureAwait(false); }
                                    catch (OperationCanceledException) when (leaseToken.IsCancellationRequested) { throw; }
                                    catch (SessionExecutionException) { throw; }
                                    catch (Exception) { throw new SessionExecutionException("executionUnknown", "A provider failed without a verified execution outcome; do not retry."); }
                                    if (result is null || !providerChecked || result.ExitCode is < 0 or > 255 || string.IsNullOrWhiteSpace(result.ExecutionId) ||
                                        result.ExecutionId.Length > 128 || result.ExecutionId.Any(char.IsControl))
                                        throw new SessionExecutionException("executionUnknown", "Missing provider precondition or valid execution receipt; do not retry.");
                                    try { Check(checkCancellation: false); }
                                    catch (Exception error) when (IsBoundaryError(error))
                                    {
                                        audit(new("execution-result-rejected", id, target, result.ExecutionId));
                                        throw RouteError(error);
                                    }
                                    audit(new(result.TimedOut ? "execution-timeout-confirmed" : "execution-exited", id, target, result.ExecutionId));
                                    return result;
                                }
                                catch (SessionExecutionException e) when (e.Reason == "executionUnknown")
                                {
                                    audit(new("execution-unknown", id, target));
                                    throw;
                                }
                                catch (OperationCanceledException)
                                {
                                    audit(new("execution-cancelled", id, target));
                                    if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
                                    throw new SessionExecutionException(view.Token.IsCancellationRequested ? "bindingInvalid" : "providerUnavailable",
                                        "The bound workspace or provider was withdrawn.");
                                }
                                finally { Volatile.Write(ref open, 0); }
                            }, materializerToken), activeView.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new SessionExecutionException(view.Token.IsCancellationRequested ? "bindingInvalid" : "providerUnavailable",
                        "The bound workspace or provider was withdrawn.");
                }
                catch (Exception error) when (IsBoundaryError(error)) { throw RouteError(error); }
            }
        }

        private WorkspaceRecord ReadyRecord()
        {
            if (_invalid is not null) throw _invalid;
            if (_viewRoot is null || _pinned is null || !RequiresProvider)
                throw new SessionExecutionException("bindingInvalid", "No bound workspace.");
            lock (_state)
            {
                var current = _owner.ReadRouteRecord(_viewRoot);
                if (current.Retired || !current.Ready)
                    throw new SessionExecutionException(current.Retired ? "bindingInvalid" : "workspaceNotReady", "The workspace is not ready for execution.");
                _ = RequireBinding(current);
                if (!_pinned.Ready && HasExecutionIntent(_pinned))
                {
                    // Only the host's existing materialization barrier can turn this reserved root
                    // into a ready view. The pending record pins intent, source and owner in advance.
                    if ((_pinned.ExecutionIntentProviderId ?? _pinned.ExecutionProviderId ?? _pinned.Provider) != current.ExecutionProviderId ||
                        _pinned.ExecutionIntentProviderId != current.ExecutionIntentProviderId ||
                        !SameIdentity(_pinned.Identity, current.Identity) || _pinned.Provider != current.Provider ||
                        _pinned.Repository != current.Repository || _pinned.SourceGit != current.SourceGit ||
                        _pinned.Host != current.Host || _pinned.RequiresSessionExecution != current.RequiresSessionExecution)
                        throw new SessionExecutionException("bindingInvalid", "Materialization changed the pinned provider intent.");
                    _attachment = WorkspaceDirectoryStamp.Capture(_viewRoot);
                    _pinned = current;
                }
                if (Snapshot(_pinned) != Snapshot(current))
                    throw new SessionExecutionException("bindingInvalid", "The workspace record was replaced.");
                return current;
            }
        }

        private void VerifyProjection(IWorkspaceForkProvider p, WorkspaceRecord expected)
        {
            VerifyAttachment(p, expected);
            p.VerifyExecutionWorkspace(expected);
            _ = CheckDirectory(p, expected, _sessionRoot);
        }

        private void VerifyAttachment(IWorkspaceForkProvider p, WorkspaceRecord expected)
        {
            if (!p.Availability.Available)
                throw new SessionExecutionException("providerUnavailable", "The workspace materializer is unavailable.");
            if (Snapshot(ReadyRecord()) != Snapshot(expected) || p.Name != expected.Provider ||
                PlatformFs.TryReadLinkTarget(expected.Identity.ViewRoot) is not null ||
                WorkspaceDirectoryStamp.Capture(expected.Identity.ViewRoot) != _attachment)
                throw new SessionExecutionException("bindingInvalid", "The workspace attachment was replaced or is unavailable.");
            _owner.DriverRegistry(p.Name).RequireSelected<IWorkspaceForkProvider>(x => x.Name == p.Name, p);
        }

        private static WorkspaceDirectoryStamp CheckDirectory(IWorkspaceForkProvider p, WorkspaceRecord record, string path)
        {
            var root = record.Identity.ViewRoot;
            try
            {
                if (!Path.IsPathFullyQualified(path) || !WorkspaceFiles.Comparer.Equals(path, WorkspaceFiles.Full(path)) ||
                    !WorkspaceFiles.Within(path, root) || !Directory.Exists(path))
                    throw new IOException("No canonical directory in the bound view.");
                var walk = root;
                var relative = Path.GetRelativePath(root, path);
                if (relative != ".")
                    foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
                    {
                        walk = Path.Combine(walk, part);
                        if (PlatformFs.TryReadLinkTarget(walk) is not null) throw new IOException("A mapped path contains a link.");
                    }
                p.VerifyExecutionDirectory(record, path);
                return WorkspaceDirectoryStamp.Capture(path);
            }
            catch (Exception error) when (IsBoundaryError(error))
            {
                throw new SessionExecutionException("cwdOutsideMapping", "Working directory is not a verified part of the bound view.");
            }
        }

        private static bool SameIdentity(WorkspaceIdentity x, WorkspaceIdentity y) =>
            WorkspaceFiles.Comparer.Equals(x.ProjectPath, y.ProjectPath) && WorkspaceFiles.Comparer.Equals(x.ViewRoot, y.ViewRoot) &&
            x.ProjectId == y.ProjectId && x.TaskId == y.TaskId && x.BaseCommit == y.BaseCommit;
    }

    private static bool IsBoundaryError(Exception ex) => ex is IOException or InvalidDataException or UnauthorizedAccessException
        or InvalidOperationException or ArgumentException or NotSupportedException or JsonException or TimeoutException;

    private static SessionExecutionException RouteError(Exception ex) => ex switch
    {
        SessionExecutionException known => known,
        ServiceSelectionException selection => new(selection.Ambiguous ? "providerConflict" : "providerUnavailable", selection.Message),
        ObjectDisposedException => new("providerUnavailable", "The selected provider was withdrawn."),
        _ => new("bindingInvalid", "The host could not verify the workspace or attachment.")
    };
}
