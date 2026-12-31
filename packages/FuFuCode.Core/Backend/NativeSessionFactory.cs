using Fumo.Extensions;
using Fumo;
using Fumo.Kernel;
using Fumo.Protocols;
using Fumo.Scripting;
using Fumo.Security;
using Fumo.Shell;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Core;

/// <summary>
/// FUMO 原生内核（纯 C# 实现）的会话工厂：
/// 不启动任何外部进程，直接从应用设置中的端点配置构建模型客户端并返回原生会话。
/// 这是默认后端的持久化路径——会话记录由桌面元数据保存，历史由原生引擎维护。
/// </summary>
public static class NativeSessionFactory
{
    /// <summary>
    /// 依据设置创建会话。端点未配置时返回一个可启动但会在发送时报凭据错误的会话，
    /// 由 UI 的设置页引导用户配置；此处不伪造成功。
    /// </summary>
    public static IChatSession Create(AppSettingsStore settings, string? sessionId, string? workspaceRoot,
        Func<IEnumerable<Capability>>? extensionTools = null, Func<string?>? extensionPrompt = null,
        string? persistFilePath = null, string? apiKey = null,
        bool supportsImages = true, SkillRegistry? skills = null, McpManager? mcp = null,
        KernelHost? host = null, Func<bool>? projectTrusted = null) =>
        CreateBound(settings, sessionId, workspaceRoot, null, extensionTools, extensionPrompt, persistFilePath,
            apiKey, supportsImages, skills, mcp, host, projectTrusted);

    internal static IChatSession CreateBound(AppSettingsStore settings, string? sessionId, string? workspaceRoot,
        Func<WorkspaceBranch.Lease>? logicalLeaseFactory,
        Func<IEnumerable<Capability>>? extensionTools = null, Func<string?>? extensionPrompt = null,
        string? persistFilePath = null, string? apiKey = null,
        bool supportsImages = true, SkillRegistry? skills = null, McpManager? mcp = null,
        KernelHost? host = null, Func<bool>? projectTrusted = null,
        Extensions.ExtensionRuntime? extensions = null,
        Extensions.ISidebarPanelRegistry? sidebarPanels = null,
        Surfaces.ISurfaceController? surfaces = null,
        IPureModelClient? modelClientOverride = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // run_command 的默认 shell、超时等高级设置按存储实时读取。
        Fumo.Shell.FumoRuntimeSettings.Use(() => settings.Current.Fumo);
        var current = settings.Current;
        IPureModelClient? client = modelClientOverride;
        var modelId = current.ResolveEffectiveModelId();
        if (client is null && current.Endpoint is { } endpoint)
        {
            var key = apiKey ?? Environment.GetEnvironmentVariable(endpoint.ApiKeyEnvironmentVariable);
            // 线协议由端点配置决定；未知协议直接报错，不悄悄退回 Chat Completions。
            // connect-only 网关（如 Magpie）只写 models 清单而不锁 modelId 时，使用解析后的有效模型初始化客户端。
            client = ModelApi.CreateClient(endpoint.Api, endpoint.BaseUrl, key, modelId ?? string.Empty);
        }

        host ??= new("chat", Path.GetFullPath(workspaceRoot ?? Environment.CurrentDirectory));
        workspaceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(host.Workspace));
        var sessionDirectories = host.SessionDirectories ?? new SessionDirectorySet(workspaceRoot);
        var workspaces = new WorkspaceService(settings.DataRoot, host.ApplicationServices);
        var executionRoute = workspaces.PinExecution(workspaceRoot, host.WorkspaceIdentity);
        var identity = executionRoute.Identity ?? new(workspaceRoot, null, null, null, workspaceRoot);
        var projectRoot = identity.ProjectPath;
        var agent = host.Agent ?? new AgentIdentity(string.IsNullOrWhiteSpace(sessionId) ? host.Identity : sessionId);
        var permissions = agent.Permissions;
        var baseAllowed = host.Allowed;
        var baseDispatch = host.Dispatch;
        var dispatch = permissions.Dispatch.Validate().Intersect(baseDispatch);
        var effects = permissions.Dispatch.AllowedEffects & baseAllowed;
        var effectiveApproval = (ApprovalLevel)Math.Max((int)host.Permissions.Level, (int)permissions.Approval);
        // 根会话初始化尊重 fumo.default-approval 以及 locks.json 对 session.approval 的范围锁。
        var lockStore = new PermissionLockStore(settings.DataRoot, projectRoot);
        if (agent.OperatorChain.Count == 0)
        {
            var configuredDefault = current.Fumo?.EffectiveDefaultApproval ?? ApprovalLevel.Full;
            if (configuredDefault > effectiveApproval) effectiveApproval = configuredDefault;
            var approvalLock = lockStore.Resolve(CapabilityRegistry.SessionApproval);
            if (approvalLock.IsBounded && approvalLock.Bound is { } bound)
            {
                if (!PermissionLockBound.Allows(bound, JsonSerializer.SerializeToElement(effectiveApproval.ToString())))
                {
                    var allowedLevels = Enum.GetValues<ApprovalLevel>()
                        .Where(lv => PermissionLockBound.Allows(bound, JsonSerializer.SerializeToElement(lv.ToString())))
                        .ToArray();
                    if (allowedLevels.Length > 0)
                    {
                        effectiveApproval = allowedLevels.FirstOrDefault(lv => lv >= effectiveApproval);
                        if (!allowedLevels.Contains(effectiveApproval)) effectiveApproval = allowedLevels[0];
                    }
                }
            }
        }
        var effectiveDispatch = dispatch with { AllowedEffects = dispatch.AllowedEffects & effects };
        var dynamicAgent = host.ResolveAgent is not null;
        var existingResolveAllowed = host.ResolveAllowed;
        var existingResolveDispatch = host.ResolveDispatch;
        var resolvedPermissions = host.Permissions;
        if (effectiveApproval > host.Permissions.Level)
        {
            if (agent.OperatorChain.Count == 0 && host.Permissions.Minimum <= effectiveApproval)
            {
                resolvedPermissions = new KernelPermissions(host.Permissions.Minimum, host.Permissions.Locked);
                resolvedPermissions.SetByHost(effectiveApproval);
            }
            else
            {
                resolvedPermissions = new KernelPermissions(effectiveApproval);
            }
        }
        host = host with
        {
            WorkspaceIdentity = identity,
            SessionDirectories = sessionDirectories,
            ManagedWorkspace = host.ManagedWorkspace || executionRoute.RequiresProvider,
            Agent = agent with { Permissions = permissions with { Approval = effectiveApproval, Dispatch = effectiveDispatch } },
            Allowed = effects,
            ResolveAllowed = existingResolveAllowed is not null
                ? () => existingResolveAllowed() & baseAllowed
                : dynamicAgent
                    ? () => (host.ResolveAgent!() ?? agent).Permissions.Dispatch.AllowedEffects & baseAllowed
                    : null,
            Dispatch = effectiveDispatch,
            ResolveDispatch = existingResolveDispatch is not null
                ? () => existingResolveDispatch()?.Validate().Intersect(baseDispatch)
                : dynamicAgent
                    ? () =>
                    {
                        var currentDispatch = (host.ResolveAgent!() ?? agent).Permissions.Dispatch.Validate().Intersect(baseDispatch);
                        return currentDispatch with { AllowedEffects = currentDispatch.AllowedEffects & baseAllowed };
                    }
                    : null,
            Permissions = resolvedPermissions,
            GrantCeiling = dynamicAgent || permissions.Grants.HasFlag(AgentGrants.DynamicTools) ? host.GrantCeiling :
                host.GrantCeiling & ~(ModelGrant.SessionScripts | ModelGrant.SessionCSharp),
        };
        var log = new KernelEventLog { CurrentGenerationOnly = true };
        log.Bind(persistFilePath);
        // 新会话默认优先 Starry.Store，不可用时回退影子 Git；已有会话保留原检查点格式。
        // FUFUCODE_CHECKPOINT_BACKEND 或项目 .fumo/workspace.json 的 history 可显式指定 shadow-git / refs / dual。
        var checkpoints = executionRoute.RequiresProvider
            ? new CheckpointBackends.HistorySetup(null, null, "provider", "此工作区不能用宿主检查点后端替代其执行提供者。", null)
            : CheckpointBackends.Create(workspaceRoot, projectRoot, settings.DataRoot,
                current.Fumo?.Checkpoints, host.CheckpointsMode, workspaces,
                report: detail => log.Append(new("history-compare", Detail: detail)), currentCheckpoint: log.CurrentCheckpoint);
        if (checkpoints.Backend != CheckpointBackends.ShadowGit)
            log.Append(new("history-backend", Detail: checkpoints.Backend));
        if (checkpoints.Notice is { } historyNotice)
            log.Append(new("history-backend", Detail: historyNotice));
        var timeline = checkpoints.History is { } checkpointHistory
            ? WorkspaceTimeline.ForBackend(checkpointHistory, checkpoints.Shadow, log, host.CheckpointPerRound, host.RoundCheckpoint, checkpoints.Backend)
            : WorkspaceTimeline.Unavailable(log, checkpoints.UnavailableReason!, host.CheckpointPerRound, host.RoundCheckpoint, checkpoints.Backend);
        var parameters = KernelParameters.Load(projectRoot);
        var directoryGrants = host.ManagedWorkspace ? null : new Fumo.Security.CommandDirectoryGrants { SessionDirectories = sessionDirectories };
        var prefixGrants = new Fumo.Security.CommandPrefixGrants();
        AgentIdentity CurrentIdentity() => AgentIdentity.Require(host.ResolveAgent is null ? host.Agent : host.ResolveAgent(), agent.MemberId);
        AgentGrants CurrentGrants() => CurrentIdentity().Permissions.Grants;
        string? SharedScriptTeam()
        {
            var identity = CurrentIdentity();
            return identity.Permissions.Dispatch.AllowScripts && (baseDispatch?.AllowScripts ?? true) ? identity.TeamId : null;
        }
        var securityStore = new Fumo.Security.SecurityPolicyStore(settings.DataRoot);
        var audit = new Fumo.Security.SecurityAuditStore(settings.DataRoot);
        var sessionLocks = new SessionLockTracker(log);
        var sessionElevations = new SessionElevationTracker(log);
        var authority = new ModelAuthority(
            () => securityStore.Current.GrantsFor(projectRoot) & ~sessionElevations.GetRevokedSessionModelGrants(),
            host.GrantCeiling,
            () => host.ResolveAgent is null ? host.Agent : host.ResolveAgent(),
            sessionElevations.GetElevatedModelGrants);
        var scripts = new ScriptCatalog(projectRoot, settings.DataRoot, authority, log, () => host.Permissions,
            projectTrusted: projectTrusted) { AgentGrantsProvider = CurrentGrants, TeamIdProvider = SharedScriptTeam };
        PureCSharpAgentEngine? activeEngine = null;
        NativeCSharpChatSession? activeChat = null;
        var effectiveSessionId = string.IsNullOrWhiteSpace(sessionId) ? agent.MemberId : sessionId!;
        var effectiveSurfaceStore = (surfaces as Surfaces.LocalSurfaceController)?.Store ?? new Surfaces.SurfaceStore(settings.DataRoot);
        var ownsLocalSurfaces = surfaces is null;
        var dynamicSources = new List<IEntrySource>
        {
            effectiveSurfaceStore.AsEntrySource(() => projectRoot, () => activeChat?.SessionId ?? effectiveSessionId),
        };
        if (extensions is not null) dynamicSources.Add(new ExtensionEntrySource(extensions));
        if (sidebarPanels is not null) dynamicSources.Add(new SidebarPanelEntrySource(sidebarPanels));
        var effectiveSurfaces = surfaces ?? new Surfaces.LocalSurfaceController(
            effectiveSurfaceStore,
            lockStore,
            projectTrusted,
            () => authority.Effective,
            sidebarPanels is null ? null : () => sidebarPanels.All);
        var permissionDispatcher = host.ApplicationServices is { } applicationServices
            ? new ScopedExtensionPermissionDispatcher(applicationServices, executionRoute) : null;
        var buildPermissionDispatcher = host.ApplicationServices is { } buildServices
            ? new ScopedExtensionPermissionDispatcher(buildServices) : null;
        (string ProviderId, ExtensionPermissionTarget Target)? DescribeWorkspaceProvider(string? settingsScope = null)
        {
            if (!executionRoute.RequiresProvider) return null;
            WorkspacePermissionBinding? owner;
            var record = settingsScope is null ? executionRoute.VerifyOwnedTarget(out owner) :
                executionRoute.VerifyOwnedSettingsTarget(settingsScope, out owner);
            return owner is not null && record.ExecutionProviderId is { } id && record.ExecutionBinding is { } binding
                ? (id, new(owner.ExtensionId, effectiveSessionId, record.Identity, owner.TargetId, owner.Scope, binding.Clone()))
                : null;
        }
        ExtensionPermissionTarget? ExtensionTarget() => DescribeWorkspaceProvider()?.Target;
        var governance = new PermissionCatalogService(
            settings,
            securityStore,
            host,
            projectRoot,
            extensions,
            projectTrusted,
            level =>
            {
                activeChat?.SyncApprovalFromGovernance(level);
                return null;
            },
            locks: lockStore,
            sessionLocks: sessionLocks,
            isPlanMode: () => activeEngine?.Mode == PermissionMode.Plan,
            dynamicSources: dynamicSources,
            sessionElevations: sessionElevations,
            extensionTarget: ExtensionTarget,
            extensionDispatcher: permissionDispatcher,
            sessionDirectories: sessionDirectories,
            syncPlanMode: enabled =>
            {
                activeChat?.SetPlanModeAsync(enabled).GetAwaiter().GetResult();
                return null;
            },
            auditStore: audit,
            sessionIdProvider: () => activeChat?.SessionId ?? effectiveSessionId);
        var evaluator = new Fumo.Security.SecurityPolicyEvaluator(securityStore, workspaceRoot)
        {
            EffectiveSettingsProvider = governance.EffectiveSecuritySettings,
            ApprovalLevelProvider = () => host.Permissions.Level,
            SessionIdProvider = () => activeChat?.SessionId ?? effectiveSessionId,
            AgentGrantsProvider = CurrentGrants,
            ManagedWorkspaceRoot = host.ManagedWorkspace ? workspaceRoot : null,
            CommandDirectories = directoryGrants,
            SessionDirectories = sessionDirectories,
            CommandPrefixes = prefixGrants
        };
        log.RulesStamp = () => $"1:{host.EffectiveAllowed}:{host.Permissions.Level}:{evaluator.Store.Revision}";
        Action IssueWorkspaceMutation(WorkspaceBuild build, WorkspacePermissionBinding owner, JsonElement binding,
            IReadOnlyDictionary<string, JsonElement> candidate)
        {
            var canonicalSource = Path.GetFullPath(build.Request.ProjectPath);
            if (!PlatformFs.PathComparer.Equals(canonicalSource, projectRoot) || !PlatformFs.PathComparer.Equals(build.Pool.DataRoot, settings.DataRoot) ||
                projectTrusted?.Invoke() != true || buildPermissionDispatcher is null || binding.ValueKind != JsonValueKind.Object ||
                string.IsNullOrWhiteSpace(owner.ExtensionId) || string.IsNullOrWhiteSpace(owner.Scope) || string.IsNullOrWhiteSpace(owner.TargetId))
                throw new UnauthorizedAccessException("No verified provider mutation scope for this workspace build.");
            if (executionRoute.RequiresProvider) _ = ExtensionTarget() ?? throw new UnauthorizedAccessException("The source workspace route changed.");
            else executionRoute.VerifyLocal();
            var target = new ExtensionPermissionTarget(owner.ExtensionId, effectiveSessionId,
                new(canonicalSource, build.Request.ProjectId, build.Commit, build.Request.TaskId, build.ViewRoot),
                owner.TargetId, owner.Scope, binding);
            ExtensionPermissionTarget? CurrentPlan()
            {
                build.VerifyCurrent();
                if (executionRoute.RequiresProvider) _ = ExtensionTarget() ?? throw new UnauthorizedAccessException("The source workspace route changed.");
                else executionRoute.VerifyLocal();
                return target;
            }
            var scoped = new PermissionCatalogService(settings, evaluator.Store, host, projectRoot, extensions, projectTrusted,
                locks: lockStore, sessionLocks: sessionLocks, isPlanMode: () => activeEngine?.Mode == PermissionMode.Plan,
                dynamicSources: dynamicSources, sessionElevations: sessionElevations, extensionTarget: CurrentPlan,
                extensionDispatcher: buildPermissionDispatcher);
            return scoped.AuthorizeExtensionMutation(target, candidate);
        }
        var surfaceTool = SurfaceCapability.For(effectiveSurfaces, () =>
        {
            var controls = effectiveSurfaceStore.LoadControls();
            return new Surfaces.SurfaceEvalContext(
                activeChat?.SessionId ?? effectiveSessionId,
                projectRoot,
                key => key switch
                {
                    "session.id" => activeChat?.SessionId ?? effectiveSessionId,
                    "model.current" => activeChat?.CurrentModel ?? modelId,
                    "thinking.level" => activeChat?.ThinkingLevel ?? settings.Current.ThinkingLevel,
                    "approval.level" => host.Permissions.Level.ToString(),
                    "execution.mode" => activeChat?.ExecutionMode,
                    "workspace.root" => workspaceRoot,
                    "project.root" => projectRoot,
                    "session.directories" => string.Join(";", sessionDirectories.Snapshot().Select(static b => b.FormatSpec())),
                    "project.trusted" => projectTrusted?.Invoke().ToString().ToLowerInvariant() ?? "false",
                    _ => null,
                },
                AllowNativeCSharp: controls.NativeCompile &&
                                    (projectTrusted?.Invoke() ?? true) &&
                                    authority.Effective.HasFlag(ModelGrant.SessionCSharp));
        });
        var kernelTool = KernelCapability.For(
            log,
            permissions: host.Permissions,
            authority: authority,
            engine: () => activeEngine ?? throw new InvalidOperationException("会话尚未启动。"),
            scripts: scripts,
            compactionThreshold: () => activeEngine?.CompactionThreshold ?? parameters.CompactionThreshold,
            models: () =>
            {
                var snapshot = settings.Current;
                var ep = snapshot.Endpoint;
                var memberPolicy = evaluator.Store.Current.Dispatch.Intersect(host.EffectiveDispatch);
                var currentModel = activeChat?.CurrentModel ?? modelId ?? snapshot.ResolveEffectiveModelId();
                var currentLevel = activeChat?.ThinkingLevel ?? snapshot.ThinkingLevel;
                var available = (ep?.AvailableModels is { Count: > 0 } epModels
                        ? epModels
                        : string.IsNullOrWhiteSpace(currentModel) ? Array.Empty<string>() : [currentModel])
                    .Where(m => !string.IsNullOrWhiteSpace(m))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                var levels = string.IsNullOrWhiteSpace(currentLevel) ||
                             string.Equals(currentLevel, "off", StringComparison.OrdinalIgnoreCase)
                    ? ThinkingLevels.KnownOrder
                    : ThinkingLevels.KnownOrder
                        .Append(ThinkingLevels.Normalize(currentLevel))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToArray();
                var apiName = ep is null ? null : ModelApi.Normalize(ep.Api);
                return new KernelModelSnapshot(
                    CurrentModel: currentModel,
                    ThinkingLevel: currentLevel,
                    AvailableModels: available,
                    ThinkingLevels: levels,
                    Provider: ep?.ProviderName,
                    Api: apiName,
                    MemberDefaultModel: memberPolicy.DefaultModel,
                    MemberDefaultEffort: memberPolicy.DefaultEffort,
                    MemberAllowedModels: memberPolicy.AllowedModels);
            },
            governance: governance,
            resolveGuide: target => activeChat is not null
                ? activeChat.ResolveAndActivateGuide(target)
                : (false, "会话尚未初始化，暂时无法读取工具手册。"));
        Fumo.Security.SecuritySettings? RequiredIsolation(PureToolCall call)
        {
            var policy = governance.EffectiveSecuritySettings();
            if (!policy.WriteIsolation || policy.DisableIsolationInFullMode && host.Permissions.Level == ApprovalLevel.Full) return null;
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            if (Fumo.Security.CommandPrefixGrants.IsEscalateRequested(args.RootElement))
            {
                var cmd = args.RootElement.TryGetProperty("command", out var cmdElem) && cmdElem.ValueKind == JsonValueKind.String
                    ? cmdElem.GetString() ?? string.Empty
                    : string.Empty;
                if (prefixGrants.Permits(call, cmd)) return null;
            }
            return policy;
        }
        Action CaptureExecutionPolicy(PureToolCall? call)
        {
            (string Locks, long SessionLocks, string Security, string Authority, ApprovalLevel Approval) SnapshotPolicy()
            {
                try
                {
                    var security = evaluator.Store.Current;
                    var currentAgent = CurrentIdentity();
                    var allowed = call is null ? host.EffectiveAllowed.HasFlag(ToolEffect.Write) :
                        host.Allows(ProductionToolDispatcher.Describe(call.Name)) && evaluator.Evaluate(call).Action != Fumo.Security.SecurityAction.Deny;
                    if (projectTrusted?.Invoke() != true || activeEngine?.Mode == PermissionMode.Plan ||
                        !allowed || host.EffectiveDispatch?.AllowExtensions == false ||
                        !currentAgent.Permissions.Dispatch.AllowExtensions || !security.Dispatch.AllowExtensions)
                        throw new SessionExecutionException("lockDenied", "Current session or project policy denies provider execution.");
                    return (lockStore.ReadPolicyGeneration(), sessionLocks.PolicySequence, evaluator.Store.Revision,
                        JsonSerializer.Serialize(new { Agent = currentAgent, host.EffectiveAllowed, host.EffectiveDispatch }), host.Permissions.Level);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Fumo.Security.SecurityPolicyException)
                {
                    throw new SessionExecutionException("lockDenied", "Current provider execution policy could not be verified.");
                }
            }
            var captured = SnapshotPolicy();
            return () =>
            {
                if (captured != SnapshotPolicy())
                    throw new SessionExecutionException("lockDenied", "Execution policy changed; no automatic retry is safe.");
            };
        }
        var builtin = new ProductionToolDispatcher(workspaceRoot) { SecurityEvaluator = evaluator, SessionDirectories = sessionDirectories, CommandServices = host.ApplicationServices,
            FumoSettingsProvider = governance.EffectiveFumoSettings,
            ProcessEnvironment = host.ProcessEnvironment,
            LogicalLeaseFactory = logicalLeaseFactory,
            CommandExecutionRoute = executionRoute,
            CommandExecutionSessionId = effectiveSessionId,
            RequiresWriteIsolation = call => RequiredIsolation(call) is not null,
            CaptureExecutionPolicy = CaptureExecutionPolicy,
            SessionExecutionAudit = (call, entry) => log.Append(new(entry.State, Call: call,
                Detail: JsonSerializer.Serialize(new { entry.ProviderId, entry.TargetId, entry.ExecutionId }), ExternalEffects: true)),
            WriteIsolation = call =>
            {
                if (RequiredIsolation(call) is not { } policy) return null;
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Linux 3.0 暂不支持写入隔离（fumo.write-isolation 仅支持 Windows）。");
                var extraWritable = sessionDirectories.WritableAdditionalRoots();
                IReadOnlyList<string> mergedRoots = extraWritable.Count == 0
                    ? policy.WritableRoots
                    : [.. policy.WritableRoots, .. extraWritable];
                return new WindowsWriteSandbox(workspaceRoot, settings.DataRoot, mergedRoots);
            } };
        builtin.HostExecutionAudit = (call, state, pid) =>
        {
            if (state is "process-started" or "process-exited" or "effects-unknown")
                log.Append(new(state, Call: call, ProcessId: pid,
                    ExternalEffects: ProductionToolDispatcher.Describe(call.Name).ExternalEffects));
        };
        bool discoverSkills = skills is null, discoverMcp = mcp is null;
        skills ??= SkillRegistry.DiscoverLive(projectRoot, authority: authority,
            onChanged: (action, name, scope, hash) => log.Append(new("skill-changed", Detail: $"{action}:{scope}:{name}:{hash}")),
            projectTrusted: projectTrusted);
        skills.AgentGrantsProvider = CurrentGrants;
        skills.Authority ??= authority;
        skills.OnChanged ??= (action, name, scope, hash) => log.Append(new("skill-changed", Detail: $"{action}:{scope}:{name}:{hash}"));
        mcp ??= McpManager.LoadLive(projectRoot, executionRoot: workspaceRoot, projectTrusted: projectTrusted);
        var gateway = new McpGatewayDispatcher(builtin, mcp)
        {
            Authority = authority,
            AgentGrantsProvider = CurrentGrants,
            OnChanged = (action, name, scope) => log.Append(new("mcp-changed", Detail: $"{action}:{scope}:{name}"))
        };
        // 未物化的逻辑 fork 只有占位根路径（尚未实际创建）。mcp、动态脚本与外部扩展都先按需完整物化
        // 成员自己的视图，再在同一目录内执行；物化失败返回工具错误，绝不改在真实项目目录或半成品目录上运行。
        Capability Materialized(Capability capability, Func<PureToolCall, bool>? withoutSideEffects = null)
        {
            if (logicalLeaseFactory == null) return capability;
            return capability with
            {
                Execute = async (call, ct) =>
                {
                    if (withoutSideEffects?.Invoke(call) == true)
                        return await capability.Execute(call, ct).ConfigureAwait(false);
                    try { await builtin.EnsureExecutionRootAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException
                        or NotSupportedException or ObjectDisposedException or TimeoutException)
                    {
                        return new PureToolResult(call.Id, false,
                            $"成员工作区尚未物化，未运行 {capability.Descriptor.Name}：{error.Message}");
                    }
                    return await capability.Execute(call, ct).ConfigureAwait(false);
                }
            };
        }
        ICapabilityBus? activeBus = null;
        IPureToolDispatcher? activeDispatcher = null;
        var extGatewayTool = ExtensionGatewayCapability.For(
            () => activeBus,
            () => activeDispatcher,
            () => activeChat?.DeclaredTools.Select(d => d.Name).ToHashSet(StringComparer.Ordinal)
                  ?? new HashSet<string>(StringComparer.Ordinal),
            approvalGateProvider: () => activeChat is not null ? activeChat.RequestApprovalForGatewayAsync : null);
        IEnumerable<Capability> BaseRoutes()
        {
            yield return kernelTool;
            yield return Materialized(surfaceTool, SurfaceCapability.IsReadOnlyCall);
            yield return Materialized(scripts.Tool(), ScriptCatalog.IsReadOnlyCall);
            foreach (var script in scripts.Capabilities) yield return Materialized(script);
            foreach (var c in builtin.Capabilities) yield return c;
            foreach (var tool in timeline.Tools()) yield return tool;
            // 纯 C# 宿主按会话注入的受管能力：保留宿主声明的效应与资源锁，严禁覆盖内置原语或元工具。
            if (host.CapabilityProviders is { } hostProviders)
            {
                foreach (var provider in hostProviders())
                {
                    if (provider is null) continue;
                    foreach (var capability in provider.Capabilities)
                    {
                        if (ProductionToolDispatcher.IsBuiltinToolName(capability.Descriptor.Name))
                            throw new InvalidOperationException($"宿主能力 '{capability.Descriptor.Name}' 与 FUMO 内置保留工具同名。");
                        yield return Materialized(capability);
                    }
                }
            }
            // 扩展自报效应不可信：一律按外部能力登记。
            foreach (var c in extensionTools?.Invoke() ?? [])
            {
                if (CapabilityNames.IsLabmem(c.Descriptor.Name))
                    throw new InvalidOperationException($"扩展不能注册宿主协作能力 '{c.Descriptor.Name}'。");
                yield return Materialized(c with
                {
                    Descriptor = c.Descriptor with
                    {
                        Effects = ToolEffect.Unknown,
                        Trust = TrustTier.External,
                        Source = ToolSource.Extension,
                        Origin = c.Descriptor.Origin ?? "extension",
                        IsReadOnlyCall = null,
                        TracksOwnCheckpoints = false,
                        CustomClaim = null,
                        CustomClaims = null,
                    }
                });
            }
            yield return new(CapabilityDescriptor.External(SkillRegistry.Definition, ToolSource.Meta, "gateway:skill") with
            {
                MaxResultChars = 48 * 1024,
                IsReadOnlyCall = SkillRegistry.IsReadOnlyCall,
                CustomClaim = SkillRegistry.BuildClaim,
                Prompt = SkillRegistry.PromptMetadata,
            }, skills.DispatchAsync);
            yield return Materialized(new(CapabilityDescriptor.External(McpGatewayDispatcher.Definition, ToolSource.Meta, "gateway:mcp") with
            {
                Pools = [new("mcp", 4)],
                MaxResultChars = 48 * 1024,
                IsReadOnlyCall = McpGatewayDispatcher.IsReadOnlyCall,
                CustomClaim = McpGatewayDispatcher.BuildClaim,
                Prompt = McpGatewayDispatcher.PromptMetadata,
            }, gateway.DispatchAsync));
            yield return Materialized(extGatewayTool, ExtensionGatewayCapability.IsReadOnlyCall);
        }
        IEnumerable<Capability> Routes()
        {
            foreach (var c in BaseRoutes()) yield return c;
            foreach (var capability in host.GetLabmemCapabilities()) yield return capability;
        }
        var bus = activeBus = new CapabilityBus(() => Routes().Select(timeline.Track), host)
        {
            WorkspaceEvents = log,
            Observe = entry => log.Append(entry)
        };
        evaluator.Describe = name => bus.Find(name) ?? ProductionToolDispatcher.Describe(name);
        var dispatcher = activeDispatcher = new Fumo.Security.SecurityToolDispatcher(bus, evaluator, audit);
        var engine = activeEngine = new PureCSharpAgentEngine(dispatcher, client, host.Budget.Rounds)
            { Host = host, Bus = bus, Primitives = builtin, Events = log, Workspace = timeline, Parameters = parameters, CompactionThreshold = parameters.CompactionThreshold };

        // 上下文压缩阈值来自模型目录声明的真实窗口，而不是写死的字符数。
        // 目录不可用时返回 null，引擎退回物理内存保护。
        if (client is not null && current.Endpoint is { } contextEndpoint &&
            !string.IsNullOrWhiteSpace(contextEndpoint.BaseUrl))
        {
            var baseUrl = contextEndpoint.BaseUrl;
            var api = contextEndpoint.Api;
            var key = apiKey ?? Environment.GetEnvironmentVariable(contextEndpoint.ApiKeyEnvironmentVariable);
            var fallbackModel = modelId;
            engine.ContextLengthResolver = async (requestedModel, cancellationToken) =>
            {
                var target = string.IsNullOrWhiteSpace(requestedModel) ? fallbackModel : requestedModel;
                if (string.IsNullOrWhiteSpace(target)) return null;
                using var catalog = new ModelCatalogClient();
                var entries = await catalog.ListAsync(baseUrl, key, cancellationToken, api).ConfigureAwait(false);
                return entries.FirstOrDefault(entry =>
                    string.Equals(entry.Id, target, StringComparison.OrdinalIgnoreCase))?.ContextLength;
            };
        }
        var chat = activeChat = new NativeCSharpChatSession(
            engine, sessionId, modelId,
            extensionPrompt: extensionPrompt,
            extensionTools: extensionTools,
            persistFilePath: persistFilePath,
            supportsImages: supportsImages,
            skills: skills,
            mcp: mcp,
            workspaceRoot: workspaceRoot,
            ownedResource: client as IDisposable, scripts: scripts,
            globalInstructionsRoot: settings.DataRoot,
            projectInstructionsMaxChars: parameters.ProjectDocMaxChars
                ?? current.Fumo?.ProjectDocMaxChars ?? FumoSettings.DefaultProjectDocMaxChars,
            rulesMaxChars: parameters.RulesMaxChars
                ?? current.Fumo?.RulesMaxChars ?? FumoSettings.DefaultRulesMaxChars,
            sessionDirectories: sessionDirectories,
            loadAdditionalDirInstructions: () =>
            {
                settings.ReloadIfChanged();
                return settings.Current.Fumo?.LoadAdditionalDirectoryInstructions ?? true;
            })
        {
            Governance = governance,
            AuditStore = audit,
            IsRuleApproved = call => Security.ApprovalRuleStore.IsAllowed(settings.DataRoot, projectRoot, call.Name),
            IsProjectTrusted = projectTrusted is null ? null : governance.EffectiveProjectTrusted,
            ExtensionPromptEntries = extensions is not null ? extensions.ComposePromptEntries : null,
            ModelAuthority = authority,
            WorkspaceExecutionPolicy = IssueWorkspaceMutation,
            WorkspaceExecutionPolicySnapshot = () => CaptureExecutionPolicy(null),
            WorkspaceProviderTarget = DescribeWorkspaceProvider
        };

        // 若默认审批档位或范围锁使初始审批高于 Full，同步到 ExecutionMode（不破坏已有 .jsonl 恢复的选择）。
        if (host.Permissions.Level != ApprovalLevel.Full && string.Equals(chat.ExecutionMode, "full", StringComparison.Ordinal))
        {
            chat.SyncApprovalFromGovernance(host.Permissions.Level);
        }

        chat.RefreshSources = async token =>
        {
            token.ThrowIfCancellationRequested();
            if (discoverSkills) skills.SyncIfChanged();
            if (discoverMcp) await mcp.SyncFromDiskIfChangedAsync(token).ConfigureAwait(false);
            chat.UpdateSources(skills, mcp);
        };

        if (!string.IsNullOrWhiteSpace(current.ThinkingLevel) && current.ThinkingLevel != "off")
            chat.SetThinkingLevel(current.ThinkingLevel);

        if (ownsLocalSurfaces)
            chat.RegisterDisposeAction(() => effectiveSurfaceStore.ClearSession(chat.SessionId));

        return chat;
    }

    /// <summary>FUMO 会话的持久化文件相对路径（按项目与会话 id 存放）。</summary>
    public static string SessionFilePath(AppDataLayout layout, string projectId, string sessionId) =>
        Path.Combine(layout.ProjectSessionsDirectory(projectId), "fumo", sessionId + ".jsonl");
}
