using Fumo.Coding;
using Fumo.Kernel;
using Fumo.Security;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Fumo.Kernel.Diagnostics;
using Fumo.Shell;
namespace Fumo;

/// <summary>
/// 纯 C# 生产级工具调度器：执行文件读写/编辑、代码正则检索、通配发现、目录浏览与受控命令，
/// 具有工作区路径边界守卫与进程树超时清理，零 Python/Node.js 运行时依赖。
/// </summary>
public sealed partial class ProductionToolDispatcher : CodingToolSet, IPureToolDispatcher, ICapabilityProvider, IPrimitivesDispatcher
{
    public ProductionToolDispatcher(string? workspaceRoot = null)
        : base(workspaceRoot ?? Environment.CurrentDirectory) { }

    // 并发冷批读信号量：限制同时在飞的重叠 IOCP 批次，既可饱和 NVMe/ReFS 队列深度又避免多核争用或句柄飙升。
    private static readonly SemaphoreSlim ColdBatchGate = new(2, 2);
    internal override bool SupportsColdBatchRead => OperatingSystem.IsWindows();
    internal override void ReadFilesBatch(IReadOnlyList<string> paths, Action<int, ReadOnlySpan<byte>> onFile, CancellationToken ct)
    {
        ColdBatchGate.Wait(ct);
        try
        {
            Starry.Trees.ReadFilesBatch(paths, onFile, new Starry.BatchReadOptions
            {
                QueueDepth = RefsColdBatch.DefaultQueueDepth,
                MaxBufferBytes = 1 << 20
            }, ct);
        }
        finally { ColdBatchGate.Release(); }
    }

    /// <summary>Only a managed host can supply the short lease for an unmaterialized team member.</summary>
    public Func<WorkspaceBranch.Lease>? LogicalLeaseFactory { get; init; }
    private readonly SemaphoreSlim _logicalGate = new(1, 1);
    private volatile bool _ordinaryFiles;
    /// <summary>记录实际进程的启动与退出，不参与放行决策。</summary>
    public Action<PureToolCall, string, int?>? HostExecutionAudit { get; set; }
    public Security.SecurityPolicyEvaluator? SecurityEvaluator { get; set; }
    /// <summary>当前会话绑定的多目录集合；用于只读保护与逻辑工作区分流。</summary>
    public SessionDirectorySet? SessionDirectories { get; init; }
    /// <summary>覆盖进程级 FUMO 高级设置（测试或独立宿主使用）；null 时读 <see cref="FumoRuntimeSettings"/>。</summary>
    public Func<FumoSettings?>? FumoSettingsProvider { get; set; }
    /// <summary>命令进程使用的环境；null 继承当前进程。见 <see cref="KernelHost.ProcessEnvironment"/>。</summary>
    public IReadOnlyDictionary<string, string>? ProcessEnvironment { get; init; }
    internal override bool SecurityReadable(string path)
    {
        if (SecurityEvaluator is null) return true;
        var action = SecurityEvaluator.FileAction(path);
        if (action == Security.SecurityAction.Allow) return true;
        if (action == Security.SecurityAction.Ask)
            return Security.SecurityToolDispatcher.IsAskReadApproved()
                || SecurityEvaluator.ApprovalLevelProvider?.Invoke() == ApprovalLevel.Full;
        return false;
    }

    internal override Func<string, bool> CreateTraversalReadFilter() =>
        SecurityEvaluator is { } evaluator ? evaluator.ReadablePathsForListing() : static _ => true;

    internal override bool DeniesWrite(string target, string writeTarget, bool committing = false)
    {
        if (SessionDirectories is { } boundDirs &&
            (boundDirs.IsExplicitlyReadOnly(target) || boundDirs.IsExplicitlyReadOnly(writeTarget)))
            return true;
        var literal = SecurityEvaluator?.FileAction(target, "write");
        var resolved = !string.Equals(writeTarget, target, PathComparison)
            ? SecurityEvaluator?.FileAction(writeTarget, "write")
            : literal;
        return literal == Security.SecurityAction.Deny || resolved == Security.SecurityAction.Deny ||
            (committing && literal == Security.SecurityAction.Allow && resolved == Security.SecurityAction.Ask);
    }

    public sealed record PlanStep(string Title, string Status);
    public sealed record AgentPlan(IReadOnlyList<PlanStep> Steps, string? Notes);

    private volatile AgentPlan? _currentPlan;

    /// <summary>模型当前维护的结构化计划快照。</summary>
    public AgentPlan? CurrentPlan
    {
        get => _currentPlan;
        private set => _currentPlan = value;
    }

    public string? FormatPlanSnippet()
    {
        var plan = CurrentPlan;
        if (plan is not { Steps.Count: > 0 }) return null;

        var sb = new StringBuilder();
        sb.AppendLine("# 当前执行计划（Task Plan）");
        for (var i = 0; i < plan.Steps.Count; i++)
        {
            var mark = plan.Steps[i].Status switch
            {
                "completed" => "[x]",
                "in_progress" => "[>]",
                _ => "[ ]"
            };
            sb.AppendLine($"{mark} 步骤 {i + 1}: {plan.Steps[i].Title} ({plan.Steps[i].Status})");
        }
        if (!string.IsNullOrEmpty(plan.Notes))
            sb.AppendLine($"备注: {plan.Notes}");
        return sb.ToString().TrimEnd();
    }

    public CapabilityDescriptor? DescribeTool(string name) =>
        Registry.Value.TryGetValue(name, out var item) ? BindDescriptor(item.Descriptor) : null;

    private CapabilityDescriptor BindDescriptor(CapabilityDescriptor descriptor)
    {
        if (descriptor.Name != "run_command") return descriptor;
        var provider = FumoSettingsProvider;
        var current = provider is not null ? provider() : Shell.FumoRuntimeSettings.Current;
        var definition = current?.AllowCommandTimeoutOverride == false
            ? RunCommandDefinitionWithoutTimeout
            : BuildRunCommandDefinition(allowTimeoutOverride: true, defaultTimeoutSeconds: current?.CommandTimeoutSeconds);
        return descriptor with
        {
            Definition = definition,
            DefaultTimeout = call => ResolveDefaultCommandTimeout(call, provider?.Invoke()),
            Prompt = (descriptor.Prompt ?? new CapabilityPromptMetadata(Group: "shell", GroupTitle: "命令执行", Snippet: "运行 Shell 命令", GuideKey: "shell", GuideTitle: "命令执行与 Shell 语法（run_command）")) with
            {
                BuildGuide = ctx =>
                {
                    var liveSettings = provider is not null ? provider() : Shell.FumoRuntimeSettings.Current;
                    var shell = CommandShells.Resolve(liveSettings?.Shell, out _);
                    return CommandShellPrompt.BuildGuidance(shell).TrimEnd() +
                           "\n- 写入隔离阻断时可传 escalate=true 与 justification 请求放开；超长输出折叠时会给出完整暂存日志路径，可直接用 grep_search / read_file 检索，无需重跑命令；文件读写检索优先用内置文件工具。";
                }
            }
        };
    }

    private sealed record Primitive(CapabilityDescriptor Descriptor,
        Func<ProductionToolDispatcher, PureToolCall, CancellationToken, Task<PureToolResult>> Execute);
    // 描述符和执行函数由每个原语一起声明；管线没有第二张工具名白名单。
    private static readonly Lazy<IReadOnlyDictionary<string, Primitive>> Registry = new(BuildRegistry);
    private static IReadOnlyDictionary<string, Primitive> BuildRegistry() =>
        CodingPrimitives.Values.Select(item => new Primitive(item.Descriptor.Name == "run_command"
                ? item.Descriptor with { DefaultTimeout = static call => ResolveDefaultCommandTimeout(call, null) }
                : item.Descriptor, item.Execute))
            .Append(UpdatePlan).Append(AskUser)
            .Select(item => item with { Descriptor = item.Descriptor with { Source = ToolSource.Primitive, Origin = "kernel" } })
            .ToDictionary(item => item.Descriptor.Name, StringComparer.Ordinal);
    public static CapabilityDescriptor Describe(string name) => Registry.Value.TryGetValue(name, out var item)
        ? item.Descriptor : CapabilityDescriptor.External(new(name, "", "{}"));
    public static IReadOnlyList<PureToolDefinition> GetBuiltinToolDefinitions() =>
        Registry.Value.Values.Select(p => p.Descriptor.Definition).ToArray();
    public IEnumerable<Capability> Capabilities => Registry.Value.Values.Select(p => new Capability(BindDescriptor(p.Descriptor), DispatchAsync));

    /// <summary>是否为内核元工具、保留入口或原生原语名（插件不得同名覆盖）。</summary>
    public static bool IsBuiltinToolName(string toolName) =>
        CapabilityNames.IsMeta(toolName) ||
        Registry.Value.ContainsKey(toolName);

    public async Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        cancellationToken.ThrowIfCancellationRequested();

        // Plan 模式权限守卫：只允许明确只读的原生工具与 update_plan / ask_user。
        // 第三方插件/MCP/团队成员无法证明只读，统一按变更性拦截。
        if (Mode == PermissionMode.Plan && !Describe(call.Name).PlanSafe)
        {
            return new PureToolResult(call.Id, false,
                $"【Plan 规划模式拦截】：当前会话处于只读 Plan 模式，禁止执行变更工具 '{call.Name}'。你可继续只读探索并用 update_plan 整理方案，或自主决定调用 ask_user(elevations=[{{key:\"session.plan\", action:\"grant\", value:false, scope:\"session\", reason:\"...\"}}]) 申请退出 Plan 模式。");
        }

        HostExecutionAudit?.Invoke(call, "dispatching", null);
        try
        {
            if (LogicalLeaseFactory != null && !_ordinaryFiles && call.Name is
                "read_file" or "list_dir" or "glob_files" or "grep_search" or "write_file" or "edit_file" or "run_command")
            {
                var logical = await DispatchLogicalAsync(call, cancellationToken).ConfigureAwait(false);
                if (logical != null)
                {
                    HostExecutionAudit?.Invoke(call, logical.Success ? "completed" : "failed", null);
                    return logical;
                }
            }
            if (DeferredRefsFork.IsLocal(_workspaceRoot))
            {
                if (call.Name is "write_file" or "edit_file")
                {
                    var claims = BuildMultiOrSingleWriteClaims(call, _workspaceRoot, allowFilesArray: true);
                    await DeferredRefsFork.BeforeWrite(_workspaceRoot, claims, cancellationToken).ConfigureAwait(false);
                }
                else if (call.Name == "run_command")
                    await DeferredRefsFork.BeforeExecution(_workspaceRoot, cancellationToken).ConfigureAwait(false);
                else if (call.Name is "read_file" or "list_dir" or "glob_files" or "grep_search")
                {
                    var accessTargets = new List<string>();
                    using (var args = JsonDocument.Parse(call.ArgumentsJson))
                    {
                        void AddTarget(string raw)
                        {
                            var normalized = call.Name == "read_file" &&
                                             !File.Exists(Path.IsPathRooted(raw) ? raw : Path.Combine(_workspaceRoot, raw))
                                ? SplitReadSelector(raw).Item1
                                : raw;
                            accessTargets.Add(normalized);
                        }

                        if (ToolJsonArgs.ReadOptionalString(args.RootElement, "path", "file_path", "filePath")?.Trim() is { Length: > 0 } raw)
                            AddTarget(raw);

                        if (call.Name is "read_file" or "list_dir" && args.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var arrProp in (ReadOnlySpan<string>)["files", "paths"])
                            {
                                if (!args.RootElement.TryGetProperty(arrProp, out var arr) || arr.ValueKind != JsonValueKind.Array)
                                    continue;
                                foreach (var item in arr.EnumerateArray())
                                {
                                    if (item.ValueKind == JsonValueKind.String && item.GetString()?.Trim() is { Length: > 0 } s)
                                        AddTarget(s);
                                    else if (item.ValueKind == JsonValueKind.Object &&
                                             ToolJsonArgs.ReadOptionalString(item, "path", "file_path", "filePath")?.Trim() is { Length: > 0 } o)
                                        AddTarget(o);
                                }
                            }
                        }
                    }

                    if (accessTargets.Count == 0)
                        await DeferredRefsFork.BeforeAccess(_workspaceRoot, null, cancellationToken).ConfigureAwait(false);
                    else
                    {
                        foreach (var accessTarget in accessTargets)
                            await DeferredRefsFork.BeforeAccess(_workspaceRoot, accessTarget, cancellationToken).ConfigureAwait(false);
                    }
                }
            }
            var result = Registry.Value.TryGetValue(call.Name, out var primitive)
                ? await primitive.Execute(this, call, cancellationToken).ConfigureAwait(false)
                : new PureToolResult(call.Id, false, $"未知工具：'{call.Name}'。");
            HostExecutionAudit?.Invoke(call, result.Success ? "completed" : "failed", null);
            return result;
        }
        catch (OperationCanceledException)
        {
            HostExecutionAudit?.Invoke(call, Describe(call.Name).ChangesWorkspace ? "effects-unknown" : "cancelled", null);
            throw;
        }
        catch (Exception ex)
        {
            HostExecutionAudit?.Invoke(call, Describe(call.Name).ChangesWorkspace ? "effects-unknown" : "failed", null);
            using var errorSpan = PerfTracer.Step("tool.error", "tool", call.Name);
            errorSpan.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"工具执行异常：{ex.Message}");
        }
    }

    /// <summary>For host capabilities that require a real workspace, cross the very same barrier
    /// as run_command. Idempotent on ordinary and already materialized views.</summary>
    public async Task EnsureExecutionRootAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (LogicalLeaseFactory != null && !_ordinaryFiles)
            await DispatchLogicalAsync(null, ct).ConfigureAwait(false);
        if (!Directory.Exists(_workspaceRoot)) throw new DirectoryNotFoundException("成员工作目录不可用。");
    }

    private async Task<PureToolResult?> DispatchLogicalAsync(PureToolCall? call, CancellationToken ct)
    {
        // A trusted batch already holds the exclusive lease for its entire lifetime, including ACKs.
        // Binding is to this exact invocation, never to a model-controlled argument or a path alone.
        if (call != null && WorkspacePowerShellBatch.OwnsExecution(call, _workspaceRoot)) return null;
        await _logicalGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_ordinaryFiles) return null;
            using var lease = LogicalLeaseFactory!();
            if (!WorkspaceFiles.Comparer.Equals(lease.Root, _workspaceRoot))
                throw new IOException("成员租约与当前受管工作区不匹配。");
            if (lease.IsLogical && call != null && call.Name != "run_command" &&
                await TryLogicalAsync(lease, call, ct).ConfigureAwait(false) is { } result) return result;
            // 仅访问主工作区之外路径（例如会话附加目录）的只读/检索工具不应误触发主工作区逻辑分叉永久物化。
            if (call != null && IsReadOnlyCallOutsideWorkspace(call))
                return null;
            // No alternative tree or empty placeholder. Unsupported input (media, encoding, etc.) and
            // external commands cross the same irreversible materialization barrier before dispatch.
            string ready = await lease.GetExecutionRootAsync(ct).ConfigureAwait(false);
            if (!WorkspaceFiles.Comparer.Equals(ready, _workspaceRoot) || !Directory.Exists(ready))
                throw new IOException("执行目录未就绪或已更换。");
            _ordinaryFiles = true;
            return null;
        }
        finally { _logicalGate.Release(); }
    }

    private bool IsReadOnlyCallOutsideWorkspace(PureToolCall call)
    {
        if (call.Name is not ("read_file" or "list_dir" or "glob_files" or "grep_search"))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            var paths = new List<string>();
            void AddPath(string? raw, bool splitSelector)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                var candidate = splitSelector ? SplitReadSelector(raw.Trim()).Path : raw.Trim();
                if (!string.IsNullOrWhiteSpace(candidate)) paths.Add(candidate);
            }
            if (call.Name is "read_file" or "list_dir")
            {
                if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in files.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            AddPath(item.GetString(), call.Name == "read_file");
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var key in (ReadOnlySpan<string>)["path", "file_path", "filePath"])
                            {
                                if (item.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String)
                                {
                                    AddPath(p.GetString(), call.Name == "read_file");
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            foreach (var key in (ReadOnlySpan<string>)["path", "file_path", "filePath"])
            {
                if (root.TryGetProperty(key, out var p) && p.ValueKind == JsonValueKind.String)
                {
                    AddPath(p.GetString(), call.Name == "read_file");
                    break;
                }
            }
            if (paths.Count == 0) return false;
            foreach (var raw in paths)
            {
                var resolved = ResolveReadablePath(raw, _workspaceRoot, out _);
                if (resolved is null || IsWithinWorkspace(resolved))
                    return false;
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// 可写工具路径解析：极客模式下普通会话允许写入/编辑工作区外的显式路径（与 <see cref="RunCommand"/> 对齐），
    /// 但仍受安全策略（受管工作树边界、内核私有数据目录底线、文件规则、附加目录 ro 与写入隔离）约束。
    /// </summary>
    internal override string? ResolveWritablePath(string relativeOrAbsolute, out string error)
    {
        var resolved = ResolveReadablePath(relativeOrAbsolute, _workspaceRoot, out error);
        if (resolved is null) return null;

        // 若绑定了受管工作树边界，即使未外包 SecurityToolDispatcher 也维持工作树内约束。
        if (SecurityEvaluator?.ManagedWorkspaceRoot is not null &&
            (!IsWithinWorkspace(resolved) || !IsWithinWorkspace(ResolveRealPath(resolved))))
        {
            error = $"访问被拒绝：路径 '{relativeOrAbsolute}' 超出受管工作区范围。";
            return null;
        }

        if (SessionDirectories is { } boundDirs &&
            (boundDirs.IsExplicitlyReadOnly(resolved) || boundDirs.IsExplicitlyReadOnly(ResolveRealPath(resolved))))
        {
            error = $"访问被拒绝：路径 '{relativeOrAbsolute}' 位于以只读 (ro) 模式绑定的附加目录中。";
            return null;
        }

        if (SecurityEvaluator?.FileAction(resolved, "write") == Security.SecurityAction.Deny)
        {
            error = $"访问被拒绝：{SecurityEvaluator.DescribeFileDenial(resolved, "write")}";
            return null;
        }

        return resolved;
    }

    /// <summary>
    /// 只读工具的解析：允许工作区外的绝对路径。
    ///
    /// 工作区限制读取不是有效安全边界——run_command 里的 shell 从来不受它约束，
    /// 硬拒只会白烧一轮并把模型教成"被拒就换工具绕"（Codex 同样允许读工作区外，
    /// 锁的是写；Claude Code 明确不把自己当安全边界）；敏感路径与受管边界由安全策略统一裁决。
    /// </summary>
    internal override string? ResolveReadablePath(string relativeOrAbsolute, string workspaceRoot,
        out bool wasTransformed, out string error) =>
        KernelPathResolver.TryResolvePath(relativeOrAbsolute, workspaceRoot, out var resolved, out wasTransformed, out error)
            ? resolved
            : null;
}
