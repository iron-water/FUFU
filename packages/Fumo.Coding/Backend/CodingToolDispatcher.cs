using Fumo.Kernel;
using System.Text.Json;

namespace Fumo.Coding;

/// <summary>
/// Seven coding tools for a host that mounts one physical directory at /workspace.
/// The host owns approval and sandbox lifecycle. Only the supplied callback can run commands.
/// </summary>
public sealed class CodingToolDispatcher : CodingToolSet, IPureToolDispatcher, ICapabilityProvider
{
    private readonly Func<CodingCommand, CancellationToken, Task<PureToolResult>>? _runCommand;
    private readonly CodingWorkspace _workspace;

    public CodingToolDispatcher(string workspaceRoot,
        Func<CodingCommand, CancellationToken, Task<PureToolResult>>? runCommand = null)
        : base(CodingWorkspace.ValidateRoot(workspaceRoot))
    {
        _workspace = new CodingWorkspace(WorkspaceRoot);
        _runCommand = runCommand;
    }

    /// <summary>
    /// Optional additional check on each existing file, including search candidates and ignore files.
    /// A platform host can inspect the physical path with lstat and require a regular file with one link.
    /// This cannot grant access outside the workspace or allow symbolic links.
    /// </summary>
    public Func<string, bool>? AllowRegularFile
    {
        get => _workspace.AllowRegularFile;
        init => _workspace.AllowRegularFile = value;
    }

    public static IReadOnlyList<PureToolDefinition> GetBuiltinToolDefinitions() =>
        CodingPrimitives.Values.Select(p => p.Descriptor.Definition).ToArray();

    public CapabilityDescriptor? DescribeTool(string name)
    {
        if (!CodingPrimitives.TryGetValue(name, out var item)) return null;
        var descriptor = item.Descriptor;
        if (descriptor.PathArgument is null && descriptor.CustomClaims is null) return descriptor;
        // Never let the scheduler interpret a model's virtual path as an absolute host path.
        // Read batches can share this key. A write takes it exclusively, including all aliases.
        var claim = new ResourceClaim(CodingWorkspace.Mount,
            descriptor.ChangesWorkspace ? ResourceAccess.Write : ResourceAccess.Read);
        return descriptor with { CustomClaims = null, CustomClaim = (_, _) => claim };
    }

    public IEnumerable<Capability> Capabilities => CodingPrimitives.Keys.Select(name =>
        new Capability(DescribeTool(name)!, DispatchAsync));

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();
        if (!CodingPrimitives.TryGetValue(call.Name, out var item))
            return new(call.Id, false, $"未知工具：'{call.Name}'。");
        if (Mode == PermissionMode.Plan && !item.Descriptor.PlanSafe)
            return new(call.Id, false, $"Plan 模式禁止执行 '{call.Name}'。");
        try
        {
            var result = await item.Execute(this, call, cancellationToken).ConfigureAwait(false);
            // File system errors can include a physical path even when the request used a virtual one.
            return result.Success ? result : result with { Content = _workspace.DisplayError(result.Content) };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new(call.Id, false, $"工具执行异常：{_workspace.DisplayError(error.Message)}");
        }
    }

    internal override Func<string, bool> WorkspaceGuard => _workspace.Allows;
    internal override bool SecurityReadable(string path) => _workspace.Allows(path);
    internal override bool DeniesWrite(string target, string writeTarget, bool committing = false) =>
        !string.Equals(target, writeTarget, PathComparison) || !_workspace.Allows(target);
    internal override string? ResolveWritablePath(string path, out string error) => _workspace.Resolve(path, out error);
    internal override string? ResolveReadablePath(string path, string root, out bool transformed, out string error)
    {
        transformed = false;
        return _workspace.Resolve(path, out error);
    }

    internal override FumoSettings CommandSettings => DefaultCommandSettings;
    internal override PureToolResult? ResolveCommandDirectory(PureToolCall call, string? relativeCwd, out string workingDirectory)
    {
        workingDirectory = CodingWorkspace.Mount;
        var directory = _workspace.Resolve(relativeCwd ?? ".", out var error);
        if (directory is null) return new(call.Id, false, error);
        if (!Directory.Exists(directory)) return new(call.Id, false, "cwd 必须是工作区内已存在的目录。");
        var relative = Relative(directory);
        if (relative != ".") workingDirectory += "/" + relative;
        return null;
    }

    internal override async Task<PureToolResult> RunValidatedCommandAsync(PureToolCall call, CodingCommand request,
        string? relativeCwd, FumoSettings settings, JsonElement arguments, CancellationToken ct)
    {
        if (_runCommand is null) return new(call.Id, false, "受管沙箱命令执行器未绑定，命令未执行。");
        if (arguments.TryGetProperty("escalate", out var escalate) && escalate.ValueKind == JsonValueKind.True)
            return new(call.Id, false, "受管沙箱不允许提升执行权限。");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (InvocationDeadline.Active is null) deadline.CancelAfter(TimeSpan.FromSeconds(request.TimeoutSeconds));
        try
        {
            var result = await _runCommand(request, deadline.Token).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result with { Id = call.Id };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return new(call.Id, false, $"沙箱命令超时（{request.TimeoutSeconds} 秒）。") { Cancelled = true };
        }
    }
}
