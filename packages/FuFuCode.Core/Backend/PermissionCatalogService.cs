using Fumo.Extensions;
using Fumo.Kernel;
using Fumo.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using Fumo.Shell;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 全机权限「前哨 + 三闸门 + 后哨」与两锁模型的单一事实治理服务：
/// 汇聚会话审批档位、FUMO 内核参数、安全中心规则、模型授权、团队协作策略、团队回报与已挂载扩展，
/// 统一通过 <see cref="IPermissionLocks"/>（<c>locks.json</c> + 项目层 + 会话自锁）裁决并向 <c>kernel</c> 元工具与系统提示词暴露。
/// </summary>
public sealed partial class PermissionCatalogService : IPermissionGovernance
{
    private readonly AppSettingsStore _settings;
    private readonly SecurityPolicyStore _security;
    private readonly KernelHost? _host;
    private readonly string _projectRoot;
    private readonly ExtensionRuntime? _extensions;
    private readonly Func<bool>? _projectTrusted;
    private readonly Action<bool>? _persistProjectTrust;
    private readonly Func<ApprovalLevel, string?>? _syncSessionApproval;
    private readonly Func<bool, string?>? _syncPlanMode;
    private readonly IPermissionLocks _locks;
    private readonly SessionLockTracker? _sessionLocks;
    private readonly SessionElevationTracker? _sessionElevations;
    private readonly Func<bool>? _isPlanMode;
    private readonly IReadOnlyList<IEntrySource>? _dynamicSources;
    private readonly SessionDirectorySet? _sessionDirectories;
    private readonly SecurityAuditStore? _auditStore;
    private readonly Func<string?>? _sessionIdProvider;
    private readonly Func<string?>? _memberWorkspaceProvider;

    public PermissionCatalogService(
        AppSettingsStore settings,
        SecurityPolicyStore security,
        KernelHost? host,
        string projectRoot,
        ExtensionRuntime? extensions = null,
        Func<bool>? projectTrusted = null,
        Func<ApprovalLevel, string?>? syncSessionApproval = null,
        IPermissionLocks? locks = null,
        SessionLockTracker? sessionLocks = null,
        Func<bool>? isPlanMode = null,
        IReadOnlyList<IEntrySource>? dynamicSources = null,
        SessionElevationTracker? sessionElevations = null,
        Func<ExtensionPermissionTarget?>? extensionTarget = null,
        IExtensionPermissionDispatcher? extensionDispatcher = null,
        SessionDirectorySet? sessionDirectories = null,
        Func<bool, string?>? syncPlanMode = null,
        Action<bool>? persistProjectTrust = null,
        SecurityAuditStore? auditStore = null,
        Func<string?>? sessionIdProvider = null,
        Func<string?>? memberWorkspaceProvider = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _host = host;
        _projectRoot = Path.GetFullPath(projectRoot);
        _extensions = extensions;
        _projectTrusted = projectTrusted;
        _persistProjectTrust = persistProjectTrust;
        _syncSessionApproval = syncSessionApproval;
        _syncPlanMode = syncPlanMode;
        _locks = locks ?? new PermissionLockStore(settings.DataRoot, _projectRoot);
        _sessionLocks = sessionLocks;
        _sessionElevations = sessionElevations;
        _isPlanMode = isPlanMode;
        _sessionDirectories = sessionDirectories ?? host?.SessionDirectories;
        _auditStore = auditStore;
        _sessionIdProvider = sessionIdProvider;
        _memberWorkspaceProvider = memberWorkspaceProvider;
        _extensionKeys = (_locks as PermissionLockStore)?.ExtensionKeys ?? new ExtensionPermissionKeys(settings.DataRoot);
        _extensionTarget = extensionTarget;
        _extensionDispatcher = extensionDispatcher;
        _sessionLocks?.UseExtensionKeys(_extensionKeys);
        _dynamicSources = dynamicSources is null ? [_extensionKeys] : [_extensionKeys, .. dynamicSources];
    }

    public IPermissionLocks Locks => _locks;

    /// <summary>返回叠加了当前会话覆写层的有效 FumoSettings（零磁盘写）。</summary>
    public FumoSettings EffectiveFumoSettings()
    {
        _settings.ReloadIfChanged();
        var fumo = _settings.Current.Fumo ?? new FumoSettings();
        if (_sessionElevations is null) return fumo;
        foreach (var (key, rec) in _sessionElevations.SnapshotValues())
        {
            if (!key.StartsWith("fumo.", StringComparison.OrdinalIgnoreCase) || SecurityPolicyKeys.IsKnown(key))
                continue;
            try { fumo = ApplyFumoValue(fumo, key, rec.Value); }
            catch (ArgumentException) { }
        }
        return fumo;
    }

    /// <summary>返回叠加了当前会话覆写层的有效 SecuritySettings（含本会话临时安全开关与规则，零磁盘写）。</summary>
    public SecuritySettings EffectiveSecuritySettings()
    {
        var sec = _security.Current;
        if (_sessionElevations is null) return sec;
        var values = _sessionElevations.SnapshotValues();
        if (values.Count == 0) return sec;
        foreach (var (key, rec) in values)
        {
            if (!SecurityPolicyKeys.IsKnown(key) || SecurityPolicyKeys.TryParseModelGrantKey(key, out _))
                continue;
            try { sec = SecurityPolicyKeys.Apply(sec, key, FormatJsonValue(rec.Value)); }
            catch (ArgumentException) { }
        }
        return sec;
    }

    public TeamReportSettings EffectiveTeamReports()
    {
        _settings.ReloadIfChanged();
        var reports = _settings.Current.EffectiveTeamReports;
        if (_sessionElevations is null) return reports;
        var values = _sessionElevations.SnapshotValues();
        if (values.Count == 0) return reports;
        foreach (var (key, rec) in values)
        {
            if (key is not (SettingKeys.TeamCompletionDelivery or SettingKeys.TeamBusyOperatorSend or SettingKeys.TeamIdleRootSend))
                continue;
            try { reports = ApplyTeamReportValue(reports, key, rec.Value); }
            catch (ArgumentException) { }
        }
        return reports;
    }

    public SurfaceControlConfig EffectiveSurfaceControls()
    {
        var controls = SurfaceControlsFile.Load(_settings.DataRoot);
        if (_sessionElevations is null) return controls;
        var values = _sessionElevations.SnapshotValues();
        if (values.Count == 0) return controls;
        foreach (var (key, rec) in values)
        {
            if (!key.StartsWith("ui.sidebar.", StringComparison.OrdinalIgnoreCase) &&
                !key.StartsWith("ui.island.", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(key, CapabilityRegistry.UiSurfaceNativeCompile, StringComparison.OrdinalIgnoreCase))
                continue;
            try { controls = controls.Apply(key, rec.Value); }
            catch (ArgumentException) { }
        }
        return controls;
    }

    public bool EffectiveProjectTrusted()
    {
        if (_sessionElevations?.GetSessionValue(CapabilityRegistry.ProjectTrusted) is { } v)
        {
            try { return ReadBool(v, CapabilityRegistry.ProjectTrusted); }
            catch (ArgumentException) { }
        }
        return _projectTrusted?.Invoke() ?? false;
    }

    public bool EffectiveMcpTrustProjectConfig(string? userHome = null)
    {
        if (_sessionElevations?.GetSessionValue(CapabilityRegistry.McpTrustProjectConfig) is { } v)
        {
            try { return ReadBool(v, CapabilityRegistry.McpTrustProjectConfig); }
            catch (ArgumentException) { }
        }
        return Fumo.McpConfigLoader.IsProjectConfigTrusted(userHome);
    }

    public bool EffectiveBrowserBool(string key, bool diskFallback)
    {
        if (_sessionElevations?.GetSessionValue(key) is { } v)
        {
            try { return ReadBool(v, key); }
            catch (ArgumentException) { }
        }
        return diskFallback;
    }

    public PermissionLockResolution ResolveEffectiveLock(string key)
    {
        var canonical = CapabilityRegistry.TryCanonicalize(key, IsKnownExtension, _dynamicSources)
            ?? key.Trim().ToLowerInvariant();
        return ResolveLock(canonical);
    }

    private AgentIdentity? CurrentAgent()
    {
        if (_host is null) return null;
        try { return _host.ResolveAgent is null ? _host.Agent : _host.ResolveAgent(); }
        catch (UnauthorizedAccessException) { return null; }
    }

    private static bool IsSubordinate(AgentIdentity? agent) =>
        agent is { OperatorChain.Count: > 0 };

    private bool IsKnownExtension(string extensionId) =>
        _extensions is null || _extensions.Catalog.Find(extensionId) is not null;

    private PermissionLockResolution ResolveLock(string canonicalKey)
    {
        var modelLockEntry = _sessionLocks?.GetWithSequence(canonicalKey);
        var baseRes = _locks.Resolve(canonicalKey, modelLockEntry?.Record);
        // Generic session elevation events are not target/revision-bound. Never replay them for extension values.
        if (_extensionKeys.TryResolve(canonicalKey) is not null ||
            _sessionElevations?.GetWithSequence(canonicalKey) is not { } elevEntry)
            return baseRes;

        // If the model explicitly self-locked *after* the human's session elevation, honor the newer self-lock.
        if (modelLockEntry is { } ml && ml.Sequence > elevEntry.Sequence)
            return baseRes;

        var elev = elevEntry.Record;
        if (string.Equals(elev.Action, "widen", StringComparison.OrdinalIgnoreCase) && elev.Bound is { } widenedBound)
            return new(canonicalKey, PermissionLockState.Bounded, widenedBound.Clone(), "session-elevation", "human", elev.At);
        return new(canonicalKey, PermissionLockState.Free, null, "session-elevation", "human", elev.At);
    }

    private static (bool Locked, JsonElement? Bound, string? Layer, string? SetBy) EvaluateApprovalLock(
        KernelPermissions? permissions, AgentPolicyLocks agentLocks, PermissionLockResolution lockRes)
    {
        var minLevel = permissions?.Minimum ?? ApprovalLevel.Full;
        var ceilingLevels = Enum.GetValues<ApprovalLevel>()
            .Where(l => l >= minLevel)
            .Select(l => l.ToString())
            .ToArray();
        var ceilingBound = JsonSerializer.SerializeToElement(new { @enum = ceilingLevels });

        if (lockRes.IsLocked)
            return (true, ceilingBound, lockRes.Layer, lockRes.SetBy);
        if (permissions?.Locked == true)
            return (true, ceilingBound, "host", "host");
        if (agentLocks.Has(AgentPolicyField.Approval))
            return (true, ceilingBound, "agent", "agent");

        if (lockRes.IsBounded && lockRes.Bound is { } lockBound)
        {
            JsonElement? narrowed;
            try { narrowed = PermissionLockBound.Intersect(ceilingBound, lockBound); }
            catch (ArgumentException) { narrowed = null; }
            if (narrowed is null)
                return (true, null, lockRes.Layer ?? "global", "empty-intersection");
            return (false, narrowed, lockRes.Layer, lockRes.SetBy);
        }

        if (minLevel > ApprovalLevel.Full)
            return (false, ceilingBound, "host", "ceiling");

        return (false, ceilingBound, null, null);
    }

    public IReadOnlyList<PolicyEntry> ListEntries()
    {
        var fumo = EffectiveFumoSettings();
        var reports = EffectiveTeamReports();
        var sec = EffectiveSecuritySettings();
        var browserDoc = ReadBrowserJson();
        var surfaceControls = EffectiveSurfaceControls();
        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var agentLocks = agent?.Permissions.EffectiveLocks ?? default;
        var grantCeiling = (_host?.GrantCeiling ?? ModelGrant.All) & (agent?.Permissions.ModelGrants ?? ModelGrant.All);
        var revokedSessionGrants = _sessionElevations?.GetRevokedSessionModelGrants() ?? ModelGrant.None;
        var projectGrants = (sec.GrantsFor(_projectRoot) & ~revokedSessionGrants) | (_sessionElevations?.GetElevatedModelGrants() ?? ModelGrant.None);
        var effectiveDispatch = _host is null ? sec.Dispatch : sec.Dispatch.Intersect(_host.EffectiveDispatch);

        var entries = new List<PolicyEntry>(96);
        foreach (var def in CapabilityRegistry.StaticEntries)
        {
            if (def.Kind is EntryKind.Page or EntryKind.Tool or EntryKind.Skill or EntryKind.Panel or EntryKind.Action or EntryKind.Surface)
                continue;
            if (def.Kind == EntryKind.Setting && !def.ModelExposed && !def.Lockable)
                continue;
            if (ProjectStaticEntry(def, fumo, reports, sec, browserDoc, surfaceControls, agent, subordinate, agentLocks, grantCeiling, projectGrants, effectiveDispatch) is { } projected)
                entries.Add(projected);
        }

        // 活跃扩展开关（若宿主装配了 ExtensionRuntime）
        if (_extensions is not null)
        {
            foreach (var status in _extensions.List())
            {
                if (!status.Offered) continue;
                var extDef = CapabilityRegistry.CreateExtensionEntry(
                    status.Id, status.Manifest.Name, status.Manifest.Description,
                    status.Manifest.EnabledByDefault, status.Manifest.Category, status.Phase.ToString());
                entries.Add(ProjectFromDef(extDef, status.Enabled, status.Manifest.EnabledByDefault, subordinate));
            }
        }

        // 动态 Entry 源（ui.surface.* 等）
        if (_dynamicSources is { Count: > 0 })
        {
            foreach (var source in _dynamicSources)
            {
                foreach (var dyn in source.List())
                {
                    if (dyn.ExtensionPermission is not null ||
                        dyn.Kind is EntryKind.Extension or EntryKind.Page or EntryKind.Tool or EntryKind.Skill or EntryKind.Panel or EntryKind.Action)
                        continue;
                    entries.Add(ProjectFromDef(dyn, ResolveDynamicValue(dyn), CapabilityRegistry.UnwrapJsonDefault(dyn.Default), subordinate));
                }
            }
        }

        var target = CurrentExtensionTarget();
        foreach (var def in _extensionKeys.List())
            entries.Add(ProjectExtensionEntry(def, target, null, subordinate));

        return entries;
    }

    private PolicyEntry? ProjectStaticEntry(
        RegistryEntry def,
        FumoSettings fumo,
        TeamReportSettings reports,
        SecuritySettings sec,
        JsonObject? browserDoc,
        SurfaceControlConfig surfaceControls,
        AgentIdentity? agent,
        bool subordinate,
        AgentPolicyLocks agentLocks,
        ModelGrant grantCeiling,
        ModelGrant projectGrants,
        DispatchPolicy effectiveDispatch)
    {
        if (string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
        {
            if (_host is null) return null;
            var approvalRes = ResolveLock(CapabilityRegistry.SessionApproval);
            var (approvalLocked, approvalBound, approvalLayer, approvalSetBy) =
                EvaluateApprovalLock(_host.Permissions, agentLocks, approvalRes);
            var allowedText = approvalBound is { } ab ? PermissionLockBound.Format(ab) : def.AllowedText;
            return ProjectFromDef(def, _host.Permissions.Level.ToString(), CapabilityRegistry.UnwrapJsonDefault(def.Default),
                subordinate: false, extraLocked: approvalLocked, extraBound: approvalBound,
                extraLayer: approvalLayer, extraSetBy: approvalSetBy, overrideAllowed: allowedText, useDirectLockOverride: true);
        }

        if (string.Equals(def.Key, CapabilityRegistry.SessionPlan, StringComparison.OrdinalIgnoreCase))
        {
            if (_host is null && _isPlanMode is null) return null;
            return ProjectFromDef(def, _isPlanMode?.Invoke() == true, false, subordinate: false);
        }

        if (string.Equals(def.Key, CapabilityRegistry.SessionDirectories, StringComparison.OrdinalIgnoreCase))
        {
            if (_sessionDirectories is null) return null;
            var currentSpecs = _sessionDirectories.Snapshot().Select(static b => b.FormatSpec()).ToArray();
            return ProjectFromDef(def, currentSpecs, Array.Empty<string>(), subordinate);
        }

        if (string.Equals(def.Key, CapabilityRegistry.SessionWorkspace, StringComparison.OrdinalIgnoreCase))
        {
            var currentRoot = _sessionDirectories?.PrimaryRoot ?? _projectRoot;
            return ProjectFromDef(def, currentRoot, currentRoot, subordinate);
        }

        if (string.Equals(def.Key, CapabilityRegistry.ProjectTrusted, StringComparison.OrdinalIgnoreCase))
        {
            if (_projectTrusted is null) return null;
            return ProjectFromDef(def, EffectiveProjectTrusted(), CapabilityRegistry.UnwrapJsonDefault(def.Default),
                subordinate: false);
        }

        if (string.Equals(def.Key, CapabilityRegistry.McpTrustProjectConfig, StringComparison.OrdinalIgnoreCase))
        {
            return ProjectFromDef(def, EffectiveMcpTrustProjectConfig(), CapabilityRegistry.UnwrapJsonDefault(def.Default),
                subordinate: false);
        }

        if (string.Equals(def.Key, "security.rules.summary", StringComparison.OrdinalIgnoreCase))
        {
            var val = new
            {
                fileRules = sec.FileRules.Count,
                commandRules = sec.CommandRules.Count,
                networkRules = sec.NetworkRules.Count,
                blockedPrograms = sec.BlockedPrograms,
            };
            var prefill = new { fileRules = 0, commandRules = 0, networkRules = 0, blockedPrograms = Array.Empty<string>() };
            return ProjectFromDef(def, val, prefill, subordinate: false, extraLocked: true, extraLayer: "readonly", extraSetBy: "system");
        }

        if (string.Equals(def.Key, CapabilityRegistry.AgentEffects, StringComparison.OrdinalIgnoreCase))
        {
            var effects = _host?.EffectiveAllowed ?? agent?.Permissions.Dispatch.AllowedEffects ?? ToolEffect.All;
            return ProjectFromDef(def, SecurityPolicyKeys.FormatEffects(effects), "all", subordinate: false);
        }

        if (string.Equals(def.Key, CapabilityRegistry.AgentWorkspace, StringComparison.OrdinalIgnoreCase))
        {
            var ws = _memberWorkspaceProvider?.Invoke() ?? "rw";
            return ProjectFromDef(def, ws, "rw", subordinate: false);
        }

        if (string.Equals(def.Key, CapabilityRegistry.AgentGrantsKey, StringComparison.OrdinalIgnoreCase))
        {
            if (agent is null) return null;
            return ProjectFromDef(def, agent.Permissions.Grants.ToString(), AgentGrants.All.ToString(),
                subordinate: false);
        }

        if (string.Equals(def.Key, CapabilityRegistry.AgentEdgesKey, StringComparison.OrdinalIgnoreCase))
        {
            if (agent is null) return null;
            return ProjectFromDef(def, agent.Permissions.Edges.ToString(), AgentEdges.All.ToString(),
                subordinate: false);
        }

        if (string.Equals(def.Key, SecurityPolicyKeys.WriteIsolation, StringComparison.OrdinalIgnoreCase))
        {
            return ProjectFromDef(def, sec.WriteIsolation, CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate,
                extraLocked: !SecurityPolicyKeys.IsWriteIsolationSupported, extraLayer: "platform", extraSetBy: "platform");
        }

        if (def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None)
        {
            var flag = def.DelegatedFields.ModelGrants;
            var effectiveValue = projectGrants.HasFlag(flag) && grantCeiling.HasFlag(flag);
            var agentOrCeilingLocked = (agentLocks.ModelGrants & flag) != 0 || !grantCeiling.HasFlag(flag);
            return ProjectFromDef(def, effectiveValue, true, subordinate,
                extraLocked: agentOrCeilingLocked,
                extraLayer: (agentLocks.ModelGrants & flag) != 0 ? "agent" : "host",
                extraSetBy: (agentLocks.ModelGrants & flag) != 0 ? "agent" : "ceiling");
        }

        if (def.Category == "team" && def.Store == CapabilityRegistry.StoreSecurity)
        {
            var val = ReadDispatchValue(def.Key, effectiveDispatch);
            var agentLocked = def.DelegatedFields.Fields != AgentPolicyField.None &&
                              agentLocks.Has(def.DelegatedFields.Fields);
            return ProjectFromDef(def, val, ReadDispatchDefaultValue(def), subordinate,
                extraLocked: agentLocked, extraLayer: "agent", extraSetBy: "agent");
        }

        if (def.Store == CapabilityRegistry.StoreSecurity)
        {
            var rawVal = SecurityPolicyKeys.Read(sec, def.Key);
            if (rawVal is Enum enumVal) rawVal = enumVal.ToString().ToLowerInvariant();
            return ProjectFromDef(def, rawVal, CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Store == CapabilityRegistry.StoreFumo)
        {
            return ProjectFromDef(def, ReadFumoValue(def.Key, fumo), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Store == CapabilityRegistry.StoreTeam)
        {
            return ProjectFromDef(def, ReadTeamReportValue(def.Key, reports), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Store == CapabilityRegistry.StoreBrowser)
        {
            var rawBrowser = _sessionElevations?.GetSessionValue(def.Key) is { } sBrowser
                ? CapabilityRegistry.UnwrapJsonDefault(sBrowser)
                : ReadBrowserValue(def.Key, browserDoc, CapabilityRegistry.UnwrapJsonDefault(def.Default));
            return ProjectFromDef(def, rawBrowser,
                CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        if (def.Kind == EntryKind.SurfaceControl || def.Store == CapabilityRegistry.StoreSurface)
        {
            return ProjectFromDef(def, surfaceControls.Read(def.Key), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
        }

        return ProjectFromDef(def, ResolveDynamicValue(def), CapabilityRegistry.UnwrapJsonDefault(def.Default), subordinate);
    }

    private PolicyEntry ProjectFromDef(
        RegistryEntry def,
        object? val,
        object? prefill,
        bool subordinate,
        bool extraLocked = false,
        JsonElement? extraBound = null,
        string? extraLayer = null,
        string? extraSetBy = null,
        string? overrideAllowed = null,
        bool useDirectLockOverride = false)
    {
        bool locked;
        JsonElement? bound;
        string? layer;
        string? setBy;
        if (useDirectLockOverride)
        {
            locked = extraLocked;
            bound = extraBound;
            layer = extraLayer;
            setBy = extraSetBy;
        }
        else
        {
            var res = def.Lockable ? ResolveLock(def.Key) : new PermissionLockResolution(def.Key, PermissionLockState.Free, null, null, null);
            locked = subordinate || res.IsLocked || extraLocked || !def.Lockable;
            layer = res.Layer ?? (extraLocked ? (extraLayer ?? "host") : subordinate ? "agent" : !def.Lockable ? "readonly" : null);
            setBy = res.SetBy ?? (extraLocked ? (extraSetBy ?? "host") : subordinate ? "subordinate" : !def.Lockable ? "system" : null);
            bound = extraBound ?? (res.IsBounded ? res.Bound : null);
        }

        return new PolicyEntry(
            Key: def.Key,
            Category: def.Category,
            Label: def.Title,
            Value: val,
            Prefill: prefill,
            ModelExposed: def.ModelExposed,
            PromptVisible: def.PromptVisible,
            Locked: locked,
            Advisory: def.Advisory,
            Description: def.Description,
            Allowed: overrideAllowed ?? def.AllowedText,
            Bound: bound,
            LockLayer: layer,
            LockSetBy: setBy,
            Apply: def.Apply,
            Schema: def.Schema,
            Kind: def.Kind.ToString());
    }

    private static object? ReadFumoValue(string key, FumoSettings fumo) => key.ToLowerInvariant() switch
    {
        "fumo.shell" => fumo.Shell ?? "auto",
        "fumo.shell-profile" => fumo.LoadShellProfile,
        "fumo.command-timeout" => fumo.CommandTimeoutSeconds,
        "fumo.allow-command-timeout-override" => fumo.AllowCommandTimeoutOverride,
        "fumo.native-web-search" => fumo.NativeWebSearch,
        SettingKeys.FumoCheckpoints => fumo.EffectiveCheckpoints,
        "fumo.project-doc-max-chars" => fumo.ProjectDocMaxChars,
        "fumo.rules-max-chars" => fumo.RulesMaxChars,
        SettingKeys.FumoAdditionalDirInstructions => fumo.LoadAdditionalDirectoryInstructions,
        SettingKeys.FumoDefaultApproval => fumo.EffectiveDefaultApproval.ToString(),
        _ => null,
    };

    private static object? ReadTeamReportValue(string key, TeamReportSettings reports) => key switch
    {
        SettingKeys.TeamCompletionDelivery => reports.EffectiveCompletionDelivery,
        SettingKeys.TeamBusyOperatorSend => reports.EffectiveBusyOperatorSend,
        SettingKeys.TeamIdleRootSend => reports.EffectiveIdleRootSend,
        _ => null,
    };

    private static object? ReadDispatchValue(string key, DispatchPolicy eff) => key switch
    {
        SecurityPolicyKeys.DispatchEnabled => eff.Enabled,
        SecurityPolicyKeys.DispatchWorkspaces => SecurityPolicyKeys.FormatWorkspaces(eff.AllowedWorkspaces),
        SecurityPolicyKeys.DispatchEffects => SecurityPolicyKeys.FormatEffects(eff.AllowedEffects),
        SecurityPolicyKeys.DispatchMaxConcurrency => eff.MaxConcurrency,
        SecurityPolicyKeys.DispatchMaxDepth => eff.MaxDepth,
        SecurityPolicyKeys.DispatchMaxBatchSize => eff.MaxBatchSize,
        SecurityPolicyKeys.DispatchMaxTurns => eff.MaxTurnsCeiling,
        SecurityPolicyKeys.DispatchAllowAttach => eff.AllowAttach,
        SecurityPolicyKeys.DispatchAllowModelOverride => eff.AllowModelOverride,
        SecurityPolicyKeys.DispatchDefaultModel => eff.DefaultModel,
        SecurityPolicyKeys.DispatchDefaultEffort => eff.DefaultEffort,
        SecurityPolicyKeys.DispatchAllowedModels => eff.AllowedModels,
        SecurityPolicyKeys.DispatchAllowSkills => eff.AllowSkills,
        SecurityPolicyKeys.DispatchAllowMcp => eff.AllowMcp,
        SecurityPolicyKeys.DispatchAllowScripts => eff.AllowScripts,
        SecurityPolicyKeys.DispatchAllowExtensions => eff.AllowExtensions,
        _ => null,
    };

    private static object? ReadDispatchDefaultValue(RegistryEntry def)
    {
        if (def.Key == SecurityPolicyKeys.DispatchAllowedModels)
            return DispatchPolicy.Default.AllowedModels;
        return CapabilityRegistry.UnwrapJsonDefault(def.Default);
    }

    private JsonObject? ReadBrowserJson()
    {
        try
        {
            var path = Path.Combine(_settings.DataRoot, "browser-settings.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
        }
        catch { return null; }
    }

    private static object? ReadBrowserValue(string key, JsonObject? doc, object? fallback)
    {
        if (doc is null) return fallback;
        var field = key switch
        {
            CapabilityRegistry.BrowserEnabled => "browserUseEnabled",
            CapabilityRegistry.BrowserExternalEnabled => "externalBrowserEnabled",
            CapabilityRegistry.BrowserSiteTools => "enableSiteTools",
            CapabilityRegistry.BrowserDefaultBrowse => "defaultBrowsePermission",
            CapabilityRegistry.BrowserDefaultDownload => "defaultDownloadPermission",
            CapabilityRegistry.BrowserFullCdp => "enableFullCdpAccess",
            _ => null,
        };
        if (field is null || doc[field] is not JsonValue val) return fallback;
        if (val.TryGetValue<bool>(out var b)) return b;
        if (val.TryGetValue<string>(out var s)) return s;
        return fallback;
    }

    private static object? ResolveDynamicValue(RegistryEntry def) =>
        CapabilityRegistry.UnwrapJsonDefault(def.Default);

    public PolicyEntry? FindEntry(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var canonical = CapabilityRegistry.TryCanonicalize(key, IsKnownExtension, _dynamicSources)
                        ?? SecurityPolicyKeys.CanonicalKey(key);
        return ListEntries().FirstOrDefault(e =>
            string.Equals(e.Key, key.Trim(), StringComparison.OrdinalIgnoreCase) ||
            string.Equals(e.Key, canonical, StringComparison.OrdinalIgnoreCase));
    }

    public PolicyMutationResult SetValue(string key, JsonElement value, bool human = false) =>
        SetValue(key, value, human, scope: null);

    public PolicyMutationResult SetValue(string key, JsonElement value, bool human, string? scope)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "权限键不能为空。");
        if (!CapabilityRegistry.TryResolve(key, out var keyDef, IsKnownExtension, _dynamicSources))
            return new(false, $"未知或未对模型开放的权限键：'{key}'。");

        if (keyDef.ExtensionPermission is not null)
            return new(false, "Extension values require the asynchronous, target-bound permission setter.");

        var normScope = string.IsNullOrWhiteSpace(scope) ? null : scope.Trim().ToLowerInvariant();
        if (normScope is not (null or "session" or "global"))
            return new(false, "参数 'scope' 仅支持 session 或 global。");

        if (human && string.Equals(keyDef.Key, SecurityPolicyKeys.ModelGrants, StringComparison.OrdinalIgnoreCase))
        {
            try { return SetSecurityKey(keyDef.Key, value, human: true); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or FormatException)
            { return new(false, ex.Message); }
        }

        var entry = FindEntry(keyDef.Key);
        if (entry is null || (!human && !entry.ModelExposed))
            return new(false, $"未知或未对模型开放的权限键：'{key}'。");
        if (string.Equals(keyDef.Store, CapabilityRegistry.StoreReadOnly, StringComparison.OrdinalIgnoreCase))
            return new(false, $"权限 '{entry.Key}' 为只读项，不支持修改。");

        var agent = CurrentAgent();
        var lockRes = ResolveLock(entry.Key);
        var isSessionOnlyKey = entry.Key is CapabilityRegistry.SessionApproval or CapabilityRegistry.SessionPlan
            or CapabilityRegistry.SessionDirectories or CapabilityRegistry.SessionWorkspace
            or CapabilityRegistry.AgentEffects
            or CapabilityRegistry.AgentWorkspace or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey;
        var isHumanOnlyDirectKey = entry.Key is CapabilityRegistry.ProjectTrusted
            or CapabilityRegistry.McpTrustProjectConfig
            or CapabilityRegistry.AgentEffects or CapabilityRegistry.AgentWorkspace
            or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey;

        if (!human)
        {
            if (isHumanOnlyDirectKey)
            {
                var scopeHint = entry.Key switch
                {
                    CapabilityRegistry.ProjectTrusted => "\"session\"|\"project\"",
                    CapabilityRegistry.McpTrustProjectConfig => "\"session\"|\"global\"",
                    _ => "\"session\""
                };
                return new(false, $"权限 '{entry.Key}' 需要人类批准后变更。你可自主决定绕道、或调用 ask_user(elevations=[{{key: \"{entry.Key}\", action: \"grant\", value: ..., scope: {scopeHint}, reason: \"...\"}}]) 向人类申请。");
            }
            if (entry.Locked || lockRes.IsLocked)
            {
                var source = FormatLockSource(lockRes.Layer ?? entry.LockLayer, lockRes.SetBy ?? entry.LockSetBy);
                return new(false, $"权限 '{entry.Key}' 已锁定{source}，仅人类可解锁。你可自主决定换方案，或调用 ask_user 并携带 elevations（key: \"{entry.Key}\", action: \"grant\"|\"unlock\", scope: \"session\"|\"global\", reason: \"...\"）向人类申请。");
            }
            if (IsSubordinate(agent) && normScope != "session" && !isSessionOnlyKey)
            {
                if (normScope == "global")
                    return new(false, "团队子成员不能修改宿主机全局配置；请改用 scope=\"session\" 或经 ask_user 向人类申请本会话提权。");
                normScope = "session";
            }
            if (lockRes.Layer == "session-elevation")
            {
                if (normScope == "global")
                    return new(false, $"权限 '{entry.Key}' 仅在本会话临时解锁，不能写入全局配置；请使用 scope=\"session\"，或通过 ask_user 申请全局权限。");
                normScope = "session";
            }
            if (lockRes.IsBounded && lockRes.Bound is { } bound && !PermissionLockBound.Allows(bound, value))
            {
                return new(false,
                    $"权限 '{entry.Key}' 的值超出范围锁边界（允许：{PermissionLockBound.Format(bound)}，来源：{lockRes.Layer}/{lockRes.SetBy}）。你可自主决定调整方案，或调用 ask_user 并携带 elevations（key: \"{entry.Key}\", action: \"widen\"|\"grant\", bound: ..., value: ..., scope: \"session\"|\"global\", reason: \"...\"）。");
            }
            if (entry.Bound is { } entryBound && !PermissionLockBound.Allows(entryBound, value))
            {
                return new(false,
                    $"权限 '{entry.Key}' 的值超出允许范围（允许：{PermissionLockBound.Format(entryBound)}{FormatLockSource(entry.LockLayer, entry.LockSetBy)}）。可调用 ask_user 携带 elevations 向人类申请。");
            }
        }

        try
        {
            if (string.Equals(entry.Key, PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
                return SetSessionApproval(value, human);

            if (string.Equals(entry.Key, CapabilityRegistry.SessionPlan, StringComparison.OrdinalIgnoreCase))
                return SetSessionPlan(value, human);

            if (string.Equals(entry.Key, CapabilityRegistry.SessionDirectories, StringComparison.OrdinalIgnoreCase))
                return SetSessionDirectories(value);

            if (string.Equals(entry.Key, CapabilityRegistry.SessionWorkspace, StringComparison.OrdinalIgnoreCase))
                return SetSessionWorkspace(value, human);

            if (entry.Key is CapabilityRegistry.AgentEffects or CapabilityRegistry.AgentWorkspace
                or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey)
            {
                if (!human)
                    return new(false, $"成员权限 '{entry.Key}' 仅限人类或经 ask_user(elevations) 调整。");
                var teamRes = _host?.ElevateTeamMember?.Invoke(entry.Key, value);
                if (teamRes is not null)
                    return new(teamRes.Applied, teamRes.Message, FindEntry(entry.Key));
                return new(false, $"当前会话未绑定团队成员权限控制器，无法调整 '{entry.Key}'。");
            }

            if (string.Equals(entry.Key, CapabilityRegistry.ProjectTrusted, StringComparison.OrdinalIgnoreCase))
            {
                var trustVal = ReadBool(value, entry.Key);
                if (normScope == "session")
                {
                    if (_sessionElevations is null) return new(false, "当前会话未配置事件日志，无法保存会话级项目信任。");
                    _sessionElevations.AppendSessionValue(entry.Key, JsonSerializer.SerializeToElement(trustVal), human ? "human" : "model");
                    AuditPermission("permission-value", "Set", $"本会话项目信任已设为 {trustVal}", entry.Key, "session", human ? "human" : "model");
                    return new(true, $"已在本会话临时将项目信任设为 {(trustVal ? "信任" : "不信任")}。", FindEntry(entry.Key));
                }
                if (_persistProjectTrust is null)
                    return new(false, "当前会话未挂接项目信任持久化通道。");
                _persistProjectTrust(trustVal);
                if (human) PermissionLockStore.AutoLockOnHumanTighten(_locks, entry.Key, entry.Value, trustVal);
                AuditPermission("permission-value", "Set", $"项目信任已持久化设为 {trustVal}", entry.Key, "project", human ? "human" : "model");
                return new(true, $"项目信任状态已更新为 {(trustVal ? "信任" : "不信任")}。", FindEntry(entry.Key));
            }

            if (string.Equals(entry.Key, CapabilityRegistry.McpTrustProjectConfig, StringComparison.OrdinalIgnoreCase))
            {
                var trustVal = ReadBool(value, entry.Key);
                if (normScope == "session")
                {
                    if (_sessionElevations is null) return new(false, "当前会话未配置事件日志，无法保存会话级项目 MCP 信任。");
                    _sessionElevations.AppendSessionValue(entry.Key, JsonSerializer.SerializeToElement(trustVal), human ? "human" : "model");
                    AuditPermission("permission-value", "Set", $"本会话项目级 MCP 信任已设为 {trustVal}", entry.Key, "session", human ? "human" : "model");
                    return new(true, $"已在本会话临时将项目级 MCP 信任设为 {(trustVal ? "开启" : "关闭")}（未改动 ~/.fumo/mcp.json）。", FindEntry(entry.Key));
                }
                var beforeTrust = Fumo.McpConfigLoader.IsProjectConfigTrusted();
                StaticCapabilitiesCatalog.SetMcpTrustProjectConfig(trustVal);
                if (human) PermissionLockStore.AutoLockOnHumanTighten(_locks, entry.Key, beforeTrust, trustVal);
                AuditPermission("permission-value", "Set", $"全局项目级 MCP 信任已持久化设为 {trustVal}", entry.Key, "global", human ? "human" : "model");
                return new(true, $"全局项目级 MCP 信任开关（~/.fumo/mcp.json）已设为 {(trustVal ? "开启" : "关闭")}。", FindEntry(entry.Key));
            }

            // 显式 session 作用域（或仅在当前会话解锁的键）：写入会话覆写层，零修改全局磁盘！
            if (normScope == "session")
            {
                if (_sessionElevations is null)
                    return new(false, "当前会话未配置事件日志，无法写入会话级覆写。");
                ValidateSessionValue(keyDef, value);
                _sessionElevations.AppendSessionValue(entry.Key, value, human ? "human" : "model");
                AuditPermission("permission-value", "Set", $"本会话覆写 {entry.Key} = {FormatJsonValue(value)}", entry.Key, "session", human ? "human" : "model");
                return new(true, $"已在本会话临时更新 '{entry.Label}'（未改动全局配置）。", FindEntry(entry.Key));
            }

            var beforeValue = entry.Value;
            PolicyMutationResult mutation;
            if (entry.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase))
                mutation = SetExtensionState(entry, value, human);
            else if (SecurityPolicyKeys.IsKnown(entry.Key))
                mutation = SetSecurityKey(entry.Key, value, human);
            else if (entry.Key is SettingKeys.TeamCompletionDelivery or SettingKeys.TeamBusyOperatorSend or SettingKeys.TeamIdleRootSend)
                mutation = SetTeamReportKey(entry.Key, value);
            else if (keyDef.Kind == EntryKind.Surface)
                return new(false, $"动态表面 '{entry.Key}' 请使用 surface 工具（mount/update/unmount）修改，kernel 仅支持对其进行查询与上锁。");
            else if (keyDef.Kind == EntryKind.SurfaceControl || keyDef.Store == CapabilityRegistry.StoreSurface)
                mutation = SetSurfaceControlKey(entry.Key, value);
            else if (keyDef.Store == CapabilityRegistry.StoreBrowser)
                mutation = SetBrowserKey(entry.Key, value);
            else
                mutation = SetFumoKey(entry.Key, value);

            if (mutation.Success)
            {
                if (human)
                    PermissionLockStore.AutoLockOnHumanTighten(_locks, entry.Key, beforeValue, mutation.Entry?.Value);
                AuditPermission("permission-value", "Set", $"更新 {entry.Key} = {FormatJsonValue(value)}", entry.Key, "global", human ? "human" : "model");
            }
            return mutation;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or FormatException)
        {
            return new(false, ex.Message);
        }
    }

    private void ValidateSessionValue(RegistryEntry def, JsonElement value)
    {
        if (def.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(def.Key, CapabilityRegistry.McpTrustProjectConfig, StringComparison.OrdinalIgnoreCase))
        {
            _ = ReadBool(value, def.Key);
            return;
        }
        if (SecurityPolicyKeys.IsKnown(def.Key))
        {
            _ = SecurityPolicyKeys.Apply(_security.Current, def.Key, FormatJsonValue(value));
            return;
        }
        if (def.Key is SettingKeys.TeamCompletionDelivery or SettingKeys.TeamBusyOperatorSend or SettingKeys.TeamIdleRootSend)
        {
            _ = ApplyTeamReportValue(new TeamReportSettings(), def.Key, value);
            return;
        }
        if (def.Kind == EntryKind.SurfaceControl || def.Store == CapabilityRegistry.StoreSurface)
        {
            _ = SurfaceControlConfig.Default.Apply(def.Key, value);
            return;
        }
        if (def.Store == CapabilityRegistry.StoreBrowser)
        {
            if (def.Key is CapabilityRegistry.BrowserDefaultBrowse or CapabilityRegistry.BrowserDefaultDownload)
            {
                var mode = FormatJsonValue(value).Trim().ToLowerInvariant();
                if (mode is not ("approval" or "allow" or "block"))
                    throw new ArgumentException($"{def.Key} 必须为 approval、allow 或 block。");
            }
            else _ = ReadBool(value, def.Key);
            return;
        }
        _ = ApplyFumoValue(new FumoSettings(), def.Key, value);
    }

    private void AuditPermission(string category, string action, string summary, string? key, string? scope, string? actor)
    {
        try
        {
            _auditStore?.RecordEvent(
                category,
                action,
                summary,
                settings: _security.Current,
                sessionId: _sessionIdProvider?.Invoke(),
                key: key,
                scope: scope,
                actor: actor,
                mode: _host?.Permissions.Level.ToString());
        }
        catch { }
    }

    public PolicyMutationResult LockByModel(string key, JsonElement? bound = null)
    {
        if (_sessionLocks is null)
            return new(false, "当前会话未配置事件日志，无法写入会话自锁。");
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "锁定的权限键不能为空。");
        if (!CapabilityRegistry.TryResolve(key, out var def, IsKnownExtension, _dynamicSources) || !def.ModelExposed)
            return new(false, $"未知或未对模型开放的权限键：'{key}'。");
        if (!def.Lockable)
            return new(false, $"权限 '{def.Key}' 为只读项，不支持上锁。");
        if (def.ExtensionPermission is not null)
            return new(false, "Extension model locking requires a verified target and an asynchronous current-value read.");

        var agent = CurrentAgent();
        if (IsSubordinate(agent) && !string.Equals(def.Key, PermissionKeyRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
            return new(false, "团队子成员只能在当前会话收紧 session.approval。");

        var entry = FindEntry(def.Key);
        if (entry is null)
            return new(false, $"当前会话不存在权限 '{def.Key}'。");

        var currentRes = ResolveLock(def.Key);
        if (currentRes.IsLocked || entry.Locked)
        {
            var source = FormatLockSource(currentRes.Layer ?? entry.LockLayer, currentRes.SetBy ?? entry.LockSetBy);
            return new(false, $"权限 '{def.Key}' 已锁定{source}，模型不能修改锁的归属。");
        }

        if (bound is { } incomingBound && incomingBound.ValueKind != JsonValueKind.Null && incomingBound.ValueKind != JsonValueKind.Undefined)
        {
            JsonElement? narrowed;
            try
            {
                var priorBound = entry.Bound ?? (currentRes.IsBounded ? currentRes.Bound : null);
                if (priorBound is { } prior)
                    PermissionLockBound.EnsureNotWidening(prior, incomingBound);
                narrowed = PermissionLockBound.Intersect(priorBound, incomingBound);
            }
            catch (ArgumentException ex)
            {
                return new(false, ex.Message);
            }
            if (narrowed is null)
                return new(false, "范围锁与现有边界交集为空，无法收窄。");

            var currentJson = JsonSerializer.SerializeToElement(entry.Value);
            if (!PermissionLockBound.Allows(narrowed.Value, currentJson))
                return new(false, "范围锁边界必须包含当前生效值。");

            _sessionLocks.AppendModelLock(def.Key, PermissionLockState.Bounded, narrowed);
            return new(true, $"已在当前会话收窄 '{def.Key}' 的范围锁（{PermissionLockBound.Format(narrowed.Value)}）。", FindEntry(def.Key));
        }

        _sessionLocks.AppendModelLock(def.Key, PermissionLockState.Locked, null);
        return new(true, $"已在当前会话锁定 '{def.Key}'。", FindEntry(def.Key));
    }

    public PreparedElevation PrepareElevation(
        string id,
        string key,
        string action,
        string? requestedValue,
        string? requestedBound,
        string? reason,
        string? suggestedScope)
    {
        var normAction = string.IsNullOrWhiteSpace(action) ? "grant" : action.Trim().ToLowerInvariant();
        if (normAction is not ("grant" or "unlock" or "widen"))
            normAction = "grant";
        var normScope = suggestedScope?.Trim().ToLowerInvariant() is "project" or "global"
            ? suggestedScope!.Trim().ToLowerInvariant()
            : "session";

        var canonicalInput = NormalizeElevationKey(key);
        if (!CapabilityRegistry.TryResolve(canonicalInput, out var def, IsKnownExtension, _dynamicSources))
        {
            return new(id, key, key, normAction, requestedValue, requestedBound, null, "Free", null, null, null,
                PolicyAdvisory.AskHuman.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: $"未在 CapabilityRegistry 登记的权限键：'{key}'。");
        }
        if (def.ExtensionPermission is not null)
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound, null, "Unknown", null, null, null,
                def.Advisory.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: "An extension elevation must be prepared against a live, verified target before asking the operator.");
        if (string.Equals(def.Key, SecurityPolicyKeys.ModelGrants, StringComparison.OrdinalIgnoreCase))
        {
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound, null, "Free", null, null, null,
                def.Advisory.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: "请针对具体授权位请求提权（如 fumo.model-grant.saveproject / fumo.model-grant.saveglobal），不支持整表覆盖。");
        }
        if (!def.Lockable || string.Equals(def.Store, CapabilityRegistry.StoreReadOnly, StringComparison.OrdinalIgnoreCase))
        {
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound, null, "Locked", null, "readonly", "system",
                def.Advisory.ToString(), reason, normScope, ["deny"], Supported: false,
                UnsupportedReason: $"'{def.Key}' 为只读或不可锁项，不支持经 ask_user 提权。");
        }

        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var entry = FindEntry(def.Key);
        var lockRes = ResolveLock(def.Key);
        var rawGlobalLock = _locks.Resolve(def.Key);
        var currentText = entry?.Value is null ? null : FormatJsonValue(JsonSerializer.SerializeToElement(entry.Value));
        var curBoundText = (entry?.Bound ?? lockRes.Bound) is { } cb ? PermissionLockBound.Format(cb) : null;

        var isExtensionToggle = def.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase);

        if (subordinate)
        {
            if (isExtensionToggle)
            {
                return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
                    currentText, lockRes.State.ToString(), curBoundText, lockRes.Layer, lockRes.SetBy,
                    def.Advisory.ToString(), reason, "session", ["deny"], Supported: false,
                    UnsupportedReason: $"扩展启停 '{def.Key}' 为宿主全局生命周期，团队子成员不能修改全局扩展；若当前成员被禁止使用扩展工具，请申请 'fumo.dispatch.allow-extensions'。");
            }
            // 人类最高权威：任何受限或只读派发子成员均可经 ask_user 向人类申请本会话级提权（升级为可写/全权/解锁等），
            // 但子成员绝不得修改宿主机 project 或 global 持久化配置。
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
                currentText, lockRes.State.ToString(), curBoundText, lockRes.Layer, lockRes.SetBy,
                def.Advisory.ToString(), reason, "session", ["deny", "session"], Supported: true);
        }

        if (isExtensionToggle)
        {
            // 扩展模块由 FumoHost 全局加载/卸载，不支持纯会话级启停；诚实暴露全局作用域避免静默空转。
            var extScopes = new List<string>(2) { "deny", "global" };
            var extLockState = entry?.Locked == true ? "Locked" : lockRes.State.ToString();
            return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
                currentText, extLockState, curBoundText, entry?.LockLayer ?? lockRes.Layer, entry?.LockSetBy ?? lockRes.SetBy,
                def.Advisory.ToString(), reason, "global", extScopes, Supported: true);
        }

        var isSessionOnlyElev = def.Key is CapabilityRegistry.SessionPlan or CapabilityRegistry.AgentEffects
            or CapabilityRegistry.AgentWorkspace or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey;
        var scopes = new List<string>(4) { "deny", "session" };
        if (!isSessionOnlyElev)
        {
            var isModelGrant = def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None;
            var isProjectTrust = string.Equals(def.Key, CapabilityRegistry.ProjectTrusted, StringComparison.OrdinalIgnoreCase);
            var hasProjectLayer = _locks is PermissionLockStore pls && !string.IsNullOrWhiteSpace(pls.ProjectFilePath);
            if ((isModelGrant && !rawGlobalLock.IsLocked) || isProjectTrust)
                scopes.Add("project");
            else if (!isModelGrant && hasProjectLayer && !rawGlobalLock.IsLocked && normAction is "unlock" or "widen")
                scopes.Add("project");
            if (!isProjectTrust)
                scopes.Add("global");
        }

        if (!scopes.Contains(normScope, StringComparer.Ordinal))
            normScope = scopes.Contains("session") ? "session" : "deny";

        var effectiveLockState = entry?.Locked == true ? "Locked" : lockRes.State.ToString();
        return new(id, def.Key, def.Title, normAction, requestedValue, requestedBound,
            currentText, effectiveLockState, curBoundText, entry?.LockLayer ?? lockRes.Layer, entry?.LockSetBy ?? lockRes.SetBy,
            def.Advisory.ToString(), reason, normScope, scopes, Supported: true);
    }

    public ElevationApplyResult ApplyHumanElevation(PreparedElevation request, ElevationDecisionScope decision)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (decision == ElevationDecisionScope.Deny)
        {
            AuditPermission("elevation", "Deny", $"人类拒绝提权请求：{request.Key} ({request.Action})", request.Key, "deny", "human");
            return new(request.Id, request.Key, decision, Applied: false, $"人类拒绝了 '{request.Key}' 的提权请求。");
        }
        if (!request.Supported)
            return new(request.Id, request.Key, decision, Applied: false, request.UnsupportedReason ?? $"'{request.Key}' 不支持提权。");
        var scopeToken = decision.ToString().ToLowerInvariant();
        if (!request.AllowedScopes.Contains(scopeToken, StringComparer.OrdinalIgnoreCase))
            return new(request.Id, request.Key, decision, Applied: false, $"'{request.Key}' 不支持生效范围 '{scopeToken}'。");

        if (!CapabilityRegistry.TryResolve(request.Key, out var def, IsKnownExtension, _dynamicSources) || !def.Lockable)
            return new(request.Id, request.Key, decision, Applied: false, $"无法解析可提权键：'{request.Key}'。");

        if (def.ExtensionPermission is not null)
            return new(request.Id, def.Key, decision, Applied: false, "No live, target-bound extension approval is available on the synchronous path.");

        var agent = CurrentAgent();
        if (IsSubordinate(agent) && decision != ElevationDecisionScope.Session)
            return new(request.Id, def.Key, decision, Applied: false, "团队子成员不能修改项目/全局持久化权限。");

        JsonElement? parsedValue = null;
        if (!string.IsNullOrWhiteSpace(request.RequestedValue))
        {
            parsedValue = ParseElevationValue(request.RequestedValue, def.Schema);
        }
        else if (request.Action == "grant" && ShouldDefaultGrantToTrue(def))
        {
            parsedValue = JsonSerializer.SerializeToElement(true);
        }

        JsonElement? parsedBound = null;
        var clearBound = false;
        if (request.Action == "widen")
        {
            if (string.IsNullOrWhiteSpace(request.RequestedBound))
            {
                clearBound = true;
            }
            else if (PermissionLockBound.TryParseHumanSpec(request.RequestedBound, def.Schema, out var bState, out var bElem, out var bErr))
            {
                if (bState == PermissionLockState.Free) clearBound = true;
                else if (bState == PermissionLockState.Bounded) parsedBound = bElem;
                else return new(request.Id, def.Key, decision, Applied: false, $"范围锁目标不能为 '{bState}'。");
            }
            else
            {
                return new(request.Id, def.Key, decision, Applied: false, bErr);
            }
        }

        try
        {
            if (decision == ElevationDecisionScope.Session)
            {
                if (_sessionElevations is null)
                    return new(request.Id, def.Key, decision, Applied: false, "当前会话未配置事件日志，无法保存会话级提权。");
                if (parsedValue is { } checkVal &&
                    def.Key is not (CapabilityRegistry.SessionApproval or CapabilityRegistry.SessionPlan
                        or CapabilityRegistry.SessionDirectories or CapabilityRegistry.SessionWorkspace
                        or CapabilityRegistry.ProjectTrusted
                        or CapabilityRegistry.McpTrustProjectConfig
                        or CapabilityRegistry.AgentEffects or CapabilityRegistry.AgentWorkspace
                        or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey))
                {
                    ValidateSessionValue(def, checkVal);
                }

                _sessionElevations.AppendHumanElevation(def.Key, request.Action, parsedValue, parsedBound);

                if (string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase) &&
                    parsedValue is { } approvalVal)
                {
                    var res = SetSessionApproval(approvalVal, human: true);
                    if (!res.Success) return new(request.Id, def.Key, decision, Applied: false, res.Message);
                    if (IsSubordinate(agent))
                        _host?.ElevateTeamMember?.Invoke(def.Key, approvalVal);
                }
                else if (string.Equals(def.Key, CapabilityRegistry.SessionPlan, StringComparison.OrdinalIgnoreCase))
                {
                    var planVal = parsedValue ?? JsonSerializer.SerializeToElement(false);
                    var res = SetSessionPlan(planVal, human: true);
                    if (!res.Success) return new(request.Id, def.Key, decision, Applied: false, res.Message);
                    if (IsSubordinate(agent))
                        _host?.ElevateTeamMember?.Invoke(def.Key, planVal);
                }
                else if (string.Equals(def.Key, CapabilityRegistry.SessionDirectories, StringComparison.OrdinalIgnoreCase) &&
                         parsedValue is { } dirsVal)
                {
                    var res = SetSessionDirectories(dirsVal);
                    if (!res.Success) return new(request.Id, def.Key, decision, Applied: false, res.Message);
                }
                else if (string.Equals(def.Key, CapabilityRegistry.SessionWorkspace, StringComparison.OrdinalIgnoreCase) &&
                         parsedValue is { } wsVal)
                {
                    var res = SetSessionWorkspace(wsVal, human: true);
                    if (!res.Success) return new(request.Id, def.Key, decision, Applied: false, res.Message);
                }
                else if (def.Key is CapabilityRegistry.AgentEffects or CapabilityRegistry.AgentWorkspace
                         or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey
                         || (IsSubordinate(agent) && def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None)
                         || (def.Category == "team" && def.Store == CapabilityRegistry.StoreSecurity))
                {
                    var teamRes = _host?.ElevateTeamMember?.Invoke(def.Key, parsedValue);
                    if (teamRes is { Applied: false })
                        return new(request.Id, def.Key, decision, Applied: false, teamRes.Message);
                }

                var updatedEntry = FindEntry(def.Key);
                AuditPermission("elevation", "Session",
                    $"本会话批准提权：{def.Key} ({request.Action}){(parsedValue is { } pv ? $" = {FormatJsonValue(pv)}" : "")}",
                    def.Key, "session", "human");
                var msg = parsedValue is not null
                    ? $"已在本会话临时批准并生效 '{def.Title}'（当前：{updatedEntry?.Value}，未改动全局配置）；可直接继续原操作。"
                    : $"已在本会话临时解锁/放宽 '{def.Title}'（未改动全局配置；后续调整仅落本会话）；可直接继续原操作。";
                return new(request.Id, def.Key, decision, Applied: true, msg, updatedEntry);
            }

            if (decision == ElevationDecisionScope.Project)
            {
                if (string.Equals(def.Key, CapabilityRegistry.ProjectTrusted, StringComparison.OrdinalIgnoreCase))
                {
                    var enableTrust = parsedValue is null || ReadBool(parsedValue.Value, def.Key);
                    if (_persistProjectTrust is null)
                        return new(request.Id, def.Key, decision, Applied: false, "当前会话未挂接项目信任持久化通道。");
                    _persistProjectTrust(enableTrust);
                    if (_locks is PermissionLockStore projLockStore && !string.IsNullOrWhiteSpace(projLockStore.ProjectFilePath))
                        projLockStore.ClearProject(def.Key);
                    if (_sessionElevations?.GetSessionValue(def.Key) is not null)
                        _sessionElevations.AppendRevoke(def.Key);
                    AuditPermission("elevation", "Project", $"项目级批准项目信任：{enableTrust}", def.Key, "project", "human");
                    return new(request.Id, def.Key, decision, Applied: true,
                        $"已将当前项目设为{(enableTrust ? "受信任" : "不受信任")}。", FindEntry(def.Key));
                }

                var isModelGrant = def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None;
                if (isModelGrant)
                {
                    var flag = def.DelegatedFields.ModelGrants;
                    var enable = parsedValue is null || ReadBool(parsedValue.Value, def.Key);
                    _security.Update(before =>
                    {
                        var map = new Dictionary<string, ModelGrant>(
                            before.ProjectModelGrants,
                            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
                        var currentProj = before.GrantsFor(_projectRoot);
                        map[_projectRoot] = enable ? (currentProj | flag) : (currentProj & ~flag);
                        return before with { ProjectModelGrants = map };
                    });
                }

                if (_locks is PermissionLockStore store && !string.IsNullOrWhiteSpace(store.ProjectFilePath))
                {
                    if (request.Action == "widen" && !clearBound && parsedBound is { } pb)
                        store.SetProject(def.Key, new LockSpec(PermissionLockState.Bounded, pb, SetBy: "human"));
                    else
                        store.ClearProject(def.Key);
                }
                AuditPermission("elevation", "Project", $"项目级批准提权：{def.Key} ({request.Action})", def.Key, "project", "human");
                return new(request.Id, def.Key, decision, Applied: true,
                    $"已在当前项目授权并调整 '{def.Title}'（未修改其他项目）；可直接重试原操作。", FindEntry(def.Key));
            }

            // Global scope
            if (request.Action == "widen" && !clearBound && parsedBound is { } globalBound)
            {
                var lockRes = _locks.SetHuman(def.Key, new LockSpec(PermissionLockState.Bounded, globalBound, SetBy: "human"));
                if (!lockRes.Success) return new(request.Id, def.Key, decision, Applied: false, lockRes.Message);
            }
            else
            {
                var clearRes = _locks.ClearHuman(def.Key);
                if (!clearRes.Success) return new(request.Id, def.Key, decision, Applied: false, clearRes.Message);
                if (_locks is PermissionLockStore store && !string.IsNullOrWhiteSpace(store.ProjectFilePath))
                    store.ClearProject(def.Key);
            }

            if (request.Action == "grant" && parsedValue is { } targetVal)
            {
                var mut = SetValue(def.Key, targetVal, human: true, scope: "global");
                if (!mut.Success) return new(request.Id, def.Key, decision, Applied: false, mut.Message, mut.Entry);
                if (_sessionElevations?.GetSessionValue(def.Key) is not null)
                    _sessionElevations.AppendRevoke(def.Key);
                AuditPermission("elevation", "Global", $"全局批准提权并改值：{def.Key} = {FormatJsonValue(targetVal)}", def.Key, "global", "human");
                return new(request.Id, def.Key, decision, Applied: true,
                    $"已全局永久解锁并更新 '{def.Title}'（当前：{mut.Entry?.Value}）；可直接重试原操作。", mut.Entry);
            }

            AuditPermission("elevation", "Global", $"全局批准解锁/放宽：{def.Key} ({request.Action})", def.Key, "global", "human");
            return new(request.Id, def.Key, decision, Applied: true,
                $"已全局永久解除/调整 '{def.Title}' 的锁；可直接重试原操作。", FindEntry(def.Key));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or UnauthorizedAccessException or FormatException or IOException or InvalidDataException)
        {
            return new(request.Id, def.Key, decision, Applied: false, ex.Message);
        }
    }

    private static string NormalizeElevationKey(string rawKey)
    {
        var trimmed = rawKey.Trim();
        if (trimmed.StartsWith("ModelGrant.", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["ModelGrant.".Length..].Trim();
        if (Enum.TryParse<ModelGrant>(trimmed, ignoreCase: true, out var grant) &&
            grant != ModelGrant.None && grant != ModelGrant.All &&
            System.Numerics.BitOperations.PopCount((uint)grant) == 1)
            return "fumo.model-grant." + grant.ToString().ToLowerInvariant();
        return trimmed;
    }

    private static JsonElement ParseElevationValue(string rawValue, JsonElement? schema)
    {
        var trimmed = rawValue.Trim();
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try { return JsonDocument.Parse(trimmed).RootElement.Clone(); }
            catch (JsonException) { }
        }
        if (bool.TryParse(trimmed, out var b))
            return JsonSerializer.SerializeToElement(b);
        var isNumber = schema is { ValueKind: JsonValueKind.Object } s && s.TryGetProperty("type", out var t) &&
                       ((t.ValueKind == JsonValueKind.String && t.GetString() is "integer" or "number") ||
                        (t.ValueKind == JsonValueKind.Array && t.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() is "integer" or "number")));
        if (isNumber && double.TryParse(trimmed, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var num))
            return JsonSerializer.SerializeToElement(num % 1 == 0 && Math.Abs(num) < long.MaxValue ? (object)(long)num : num);
        return JsonSerializer.SerializeToElement(trimmed);
    }

    private static bool ShouldDefaultGrantToTrue(RegistryEntry def)
    {
        if (def.Kind == EntryKind.Grant && def.DelegatedFields.ModelGrants != ModelGrant.None)
            return true;
        if (def.Key.StartsWith("ext.", StringComparison.OrdinalIgnoreCase))
            return true;
        return def.Key is CapabilityRegistry.ProjectTrusted
            or CapabilityRegistry.McpTrustProjectConfig
            or CapabilityRegistry.BrowserEnabled
            or CapabilityRegistry.BrowserExternalEnabled
            or CapabilityRegistry.BrowserSiteTools
            or CapabilityRegistry.BrowserFullCdp
            or CapabilityRegistry.UiSurfaceNativeCompile
            or CapabilityRegistry.UiIslandChip
            or "fumo.native-web-search"
            or SecurityPolicyKeys.DisableIsolationInFull
            or SecurityPolicyKeys.DispatchEnabled
            or SecurityPolicyKeys.DispatchAllowAttach
            or SecurityPolicyKeys.DispatchAllowModelOverride
            or SecurityPolicyKeys.DispatchAllowSkills
            or SecurityPolicyKeys.DispatchAllowMcp
            or SecurityPolicyKeys.DispatchAllowScripts
            or SecurityPolicyKeys.DispatchAllowExtensions;
    }

    private PolicyMutationResult SetBrowserKey(string key, JsonElement value)
    {
        var field = key switch
        {
            CapabilityRegistry.BrowserEnabled => "browserUseEnabled",
            CapabilityRegistry.BrowserExternalEnabled => "externalBrowserEnabled",
            CapabilityRegistry.BrowserSiteTools => "enableSiteTools",
            CapabilityRegistry.BrowserDefaultBrowse => "defaultBrowsePermission",
            CapabilityRegistry.BrowserDefaultDownload => "defaultDownloadPermission",
            CapabilityRegistry.BrowserFullCdp => "enableFullCdpAccess",
            _ => throw new ArgumentException($"未知浏览器权限键：{key}")
        };
        var path = Path.Combine(_settings.DataRoot, "browser-settings.json");
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) PlatformFs.EnsurePrivateDirectory(dir);
        JsonObject doc;
        try
        {
            doc = File.Exists(path) ? (JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject()) : new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"读取 browser-settings.json 失败：{ex.Message}");
        }
        if (key is CapabilityRegistry.BrowserDefaultBrowse or CapabilityRegistry.BrowserDefaultDownload)
        {
            var mode = FormatJsonValue(value).Trim().ToLowerInvariant();
            if (mode is not ("approval" or "allow" or "block"))
                throw new ArgumentException($"{key} 必须为 approval、allow 或 block。");
            doc[field] = mode;
        }
        else
        {
            doc[field] = ReadBool(value, key);
        }
        doc["version"] ??= 1;
        var bytes = System.Text.Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        PlatformFs.WritePrivateBytesAtomic(path, bytes);
        return new(true, $"浏览器权限 '{key}' 已更新。", FindEntry(key));
    }

    public IReadOnlyList<SessionOverrideEntry> ListSessionOverrides() =>
        _sessionElevations?.SnapshotOverrides(_sessionLocks) ?? [];

    public PolicyMutationResult ApplyHumanSessionOverride(string key, string action, JsonElement? value = null, JsonElement? bound = null)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "权限键不能为空。");
        var normAction = (action ?? "set").Trim().ToLowerInvariant();
        if (normAction == "revoke")
            return RevokeSessionOverride(key);
        if (!CapabilityRegistry.TryResolve(key, out var def, IsKnownExtension, _dynamicSources) || !def.Lockable)
            return new(false, $"无法解析可覆写的权限键：'{key}'。");
        if (normAction == "set")
        {
            if (value is null)
                return new(false, "set 动作需要提供 value。");
            return SetValue(def.Key, value.Value, human: true, scope: "session");
        }
        if (normAction is not ("unlock" or "widen" or "grant"))
            return new(false, $"不支持的会话覆写动作：'{action}'（可选 set / unlock / widen / grant / revoke）。");
        if (_sessionElevations is null)
            return new(false, "当前会话未配置事件日志，无法保存会话级覆写。");
        try
        {
            if (value is { } v && def.Key is not (CapabilityRegistry.SessionApproval or CapabilityRegistry.SessionPlan
                or CapabilityRegistry.SessionDirectories or CapabilityRegistry.SessionWorkspace
                or CapabilityRegistry.ProjectTrusted
                or CapabilityRegistry.AgentEffects or CapabilityRegistry.AgentWorkspace
                or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey))
            {
                ValidateSessionValue(def, v);
            }
            if (normAction == "widen" && bound is { } b)
                _ = PermissionLockBound.Validate(b);
            _sessionElevations.AppendHumanElevation(def.Key, normAction == "grant" ? "grant" : normAction, value, bound);
            if (value is { } applyVal)
            {
                if (string.Equals(def.Key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
                    SetSessionApproval(applyVal, human: true);
                else if (string.Equals(def.Key, CapabilityRegistry.SessionPlan, StringComparison.OrdinalIgnoreCase))
                    SetSessionPlan(applyVal, human: true);
                else if (string.Equals(def.Key, CapabilityRegistry.SessionDirectories, StringComparison.OrdinalIgnoreCase))
                    SetSessionDirectories(applyVal);
                else if (string.Equals(def.Key, CapabilityRegistry.SessionWorkspace, StringComparison.OrdinalIgnoreCase))
                    SetSessionWorkspace(applyVal, human: true);
                else if (def.Key is CapabilityRegistry.AgentEffects or CapabilityRegistry.AgentWorkspace
                         or CapabilityRegistry.AgentGrantsKey or CapabilityRegistry.AgentEdgesKey)
                    _host?.ElevateTeamMember?.Invoke(def.Key, applyVal);
            }
            AuditPermission("session-override", normAction, $"人类本会话{normAction}：{def.Key}", def.Key, "session", "human");
            return new(true, $"已对 '{def.Title}' 应用本会话覆写（未修改全局配置）。", FindEntry(def.Key));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or FormatException)
        {
            return new(false, ex.Message);
        }
    }

    public PolicyMutationResult RevokeSessionOverride(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return new(false, "权限键不能为空。");
        if (_sessionElevations is null)
            return new(false, "当前会话未配置事件日志。");
        var canonical = CapabilityRegistry.TryCanonicalize(key, IsKnownExtension, _dynamicSources) ?? key.Trim().ToLowerInvariant();
        _sessionElevations.AppendRevoke(canonical);
        AuditPermission("session-override", "Revoke", $"人类撤回本会话覆写：{canonical}", canonical, "session", "human");
        return new(true, $"已撤回 '{canonical}' 的本会话覆写/提权。", FindEntry(canonical));
    }

    public string BuildPromptSummary()
    {
        var planMode = _isPlanMode?.Invoke() == true;
        SecuritySettings sec;
        try { sec = EffectiveSecuritySettings(); }
        catch (SecurityPolicyException) { sec = new SecuritySettings(); }
        var agent = CurrentAgent();
        var subordinate = IsSubordinate(agent);
        var agentLocks = agent?.Permissions.EffectiveLocks ?? default;

        var level = _host?.Permissions.Level ?? ApprovalLevel.Full;
        var minLevel = _host?.Permissions.Minimum ?? ApprovalLevel.Full;
        var approvalRes = ResolveLock(PermissionKeyRegistry.SessionApproval);
        var (approvalLocked, approvalBound, approvalLayer, approvalSetBy) =
            EvaluateApprovalLock(_host?.Permissions, agentLocks, approvalRes);

        var isolationOn = sec.WriteIsolation &&
                          !(sec.DisableIsolationInFullMode && level == ApprovalLevel.Full);
        var isoRes = ResolveLock(SecurityPolicyKeys.WriteIsolation);
        var isoLocked = subordinate || isoRes.IsLocked || !SecurityPolicyKeys.IsWriteIsolationSupported;
        var isoLayer = isoRes.Layer ?? (!SecurityPolicyKeys.IsWriteIsolationSupported ? "host" : subordinate ? "agent" : null);
        var isoSetBy = isoRes.SetBy ?? (!SecurityPolicyKeys.IsWriteIsolationSupported ? "platform" : subordinate ? "subordinate" : null);

        var secRes = ResolveLock(SecurityPolicyKeys.SecurityEnabled);
        var secLocked = subordinate || secRes.IsLocked;
        var secLayer = secRes.Layer ?? (subordinate ? "agent" : null);
        var secSetBy = secRes.SetBy ?? (subordinate ? "subordinate" : null);

        static string LabelFor(string key, string fallback) =>
            CapabilityRegistry.TryResolve(key, out var e) ? e.Title : fallback;

        var planLabel = LabelFor(CapabilityRegistry.SessionPlan, "只读规划模式");
        var approvalLabel = LabelFor(PermissionKeyRegistry.SessionApproval, "会话审批档位");
        var isoLabel = LabelFor(SecurityPolicyKeys.WriteIsolation, "写入隔离");
        var secLabel = LabelFor(SecurityPolicyKeys.SecurityEnabled, "启用安全策略");

        var sb = new StringBuilder();
        sb.AppendLine("## 权限与模式");
        sb.AppendLine(planMode
            ? $"- {planLabel}（session.plan）：开启（仅允许只读与规划工具；可经 ask_user 申请退出）"
            : $"- {planLabel}（session.plan）：关闭（常规可读写执行）");

        var approvalLockText = approvalLocked
            ? $"已锁定{FormatLockSource(approvalLayer, approvalSetBy)}，仅人类可解锁"
            : "未锁定";
        var rangeText = FormatApprovalRange(minLevel, approvalBound);
        sb.AppendLine($"- {approvalLabel}（session.approval）：{DescribeApprovalLevel(level)}（{approvalLockText}；可调范围：{rangeText}）");

        var isoLockText = isoLocked ? $"已锁定{FormatLockSource(isoLayer, isoSetBy)}" : "未锁定";
        sb.AppendLine(isolationOn
            ? $"- {isoLabel}：开启（{isoLockText}）。写入落在影子副本，需显式部署才落到工作区"
            : $"- {isoLabel}：关闭（{isoLockText}）");

        var secLockText = secLocked ? $"已锁定{FormatLockSource(secLayer, secSetBy)}" : "未锁定";
        sb.AppendLine($"- {secLabel}：{(sec.Enabled ? "开启" : "关闭")}（{secLockText}）");

        if (HostElevation.IsCurrentProcessElevated())
            sb.AppendLine("- 宿主机进程权限：管理员/root（命令行调用将继承系统高权限）");

        sb.Append("- 权限规则（三闸门）：开放权限可通过 `kernel(action=\"permissions\")` 查询当前值、locked、bound 与风险建议；未锁且界内项可通过 `kernel(action=\"set_permission\", key, value, scope=\"session\"|\"global\")` 调整，也可通过 `kernel(action=\"lock\")` 本会话收紧自锁；遇到任何权限阻断（已锁、越界、缺授权、只读派发、Plan 模式或安全拒绝）时，你可自主决定绕道/放弃/汇报，或调用 `ask_user(elevations=[{key, action, value?, bound?, scope:\"session\"|\"global\", reason}])` 向人类申请提权，人类最终裁定拒绝、仅本次会话或全局生效。本段为换代快照，实时状态以 `kernel(action=\"permissions\")` 为准。");
        return sb.ToString();
    }

    private static string FormatApprovalRange(ApprovalLevel minLevel, JsonElement? bound)
    {
        if (bound is { ValueKind: JsonValueKind.Object } obj &&
            obj.TryGetProperty("enum", out var choices) && choices.ValueKind == JsonValueKind.Array)
        {
            var items = choices.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .ToArray();
            if (items.Length == 1) return items[0];
            if (items.Length >= 2)
            {
                var contiguous = Enum.GetValues<ApprovalLevel>()
                    .Where(l => l >= minLevel)
                    .Select(l => l.ToString())
                    .SequenceEqual(items, StringComparer.OrdinalIgnoreCase);
                return contiguous ? $"{items[0]}…{items[^1]}" : string.Join(", ", items);
            }
        }
        return $"{minLevel}…{ApprovalLevel.Human}";
    }

    internal static string DescribeApprovalLevel(ApprovalLevel level) => level switch
    {
        ApprovalLevel.Full => "Full（已完全授权，无需逐次请求许可）",
        ApprovalLevel.Automatic => "Automatic（低风险操作直接执行，高风险仍需确认）",
        ApprovalLevel.Rules => "Rules（按规则表放行，未命中规则时需确认）",
        ApprovalLevel.Human => "Human（每次执行前都需要人类确认）",
        _ => level.ToString(),
    };

    private static string FormatLockSource(string? layer, string? setBy)
    {
        if (string.IsNullOrWhiteSpace(layer) && string.IsNullOrWhiteSpace(setBy)) return "";
        if (string.IsNullOrWhiteSpace(setBy)) return $"（来源：{layer}）";
        if (string.IsNullOrWhiteSpace(layer)) return $"（来源：{setBy}）";
        return $"（来源：{layer}/{setBy}）";
    }

    private PolicyMutationResult SetSessionApproval(JsonElement value, bool human)
    {
        if (value.ValueKind != JsonValueKind.String ||
            !Enum.TryParse<ApprovalLevel>(value.GetString()?.Trim(), ignoreCase: true, out var level) ||
            !Enum.IsDefined(level))
            return new(false, "session.approval 的 value 必须为 Full、Automatic、Rules 或 Human。");

        if (_host is null)
            return new(false, "当前没有运行中的会话，会话审批档位只能在会话内修改。");
        if (!human)
        {
            var agent = CurrentAgent();
            if (agent is not null && agent.Permissions.EffectiveLocks.Has(AgentPolicyField.Approval))
                return new(false, "审批档位已锁定，仅人类可解锁。");
            if (!_host.Permissions.TrySetByModel(level, out var error))
                return new(false, error ?? "修改审批档位失败。");
        }
        else
        {
            // 人类明确提权或改档位时，允许突破原会话 Minimum 下限（修复 Wall A4）。
            var nextMin = level < _host.Permissions.Minimum ? level : _host.Permissions.Minimum;
            _host.Permissions.OverrideByHost(nextMin, level);
        }

        var syncError = _syncSessionApproval?.Invoke(level);
        if (!string.IsNullOrEmpty(syncError))
            return new(false, syncError);

        AuditPermission("session-mode", "Approval", $"会话审批档位切换为 {_host.Permissions.Level}", PermissionKeyRegistry.SessionApproval, "session", human ? "human" : "model");
        return new(true, $"当前会话审批档位已更新为 {_host.Permissions.Level}。", FindEntry(PermissionKeyRegistry.SessionApproval));
    }

    private PolicyMutationResult SetSessionPlan(JsonElement value, bool human)
    {
        var enabled = ReadBool(value, CapabilityRegistry.SessionPlan);
        if (_syncPlanMode is null)
            return new(false, "当前会话未挂载 Plan 模式控制器。");
        var err = _syncPlanMode(enabled);
        if (!string.IsNullOrEmpty(err))
            return new(false, err);
        AuditPermission("session-mode", "Plan", $"只读规划模式切换为 {(enabled ? "开启" : "关闭")}", CapabilityRegistry.SessionPlan, "session", human ? "human" : "model");
        return new(true, enabled ? "已开启当前会话的只读 Plan 模式。" : "已退出只读 Plan 模式，恢复常规执行权限。", FindEntry(CapabilityRegistry.SessionPlan));
    }

    private PolicyMutationResult SetSessionDirectories(JsonElement value)
    {
        if (_sessionDirectories is null)
            return new(false, "当前会话未启用附加目录集合。");

        if (value.ValueKind == JsonValueKind.String)
        {
            var raw = (value.GetString() ?? string.Empty).Trim();
            if (raw.Length == 0 || raw == "[]")
            {
                _sessionDirectories.ReplaceAll([], requireExists: true);
                return new(true, "已清空当前会话的全部附加目录。", FindEntry(CapabilityRegistry.SessionDirectories));
            }
            if (raw.StartsWith('+'))
            {
                var spec = raw[1..].Trim();
                if (!SessionDirectoryBinding.TryParseSpec(spec, _sessionDirectories.PrimaryRoot, out var item, out var error))
                    return new(false, error);
                var applied = _sessionDirectories.AddOrUpdate(item!.Path, item.Access, item.Alias, requireExists: true);
                return new(true, $"已绑定附加目录：{applied.FormatSpec()}（共 {_sessionDirectories.Snapshot().Count} 项）。",
                    FindEntry(CapabilityRegistry.SessionDirectories));
            }
            if (raw.StartsWith('-'))
            {
                var target = raw[1..].Trim();
                if (!_sessionDirectories.Remove(target, out var removed))
                    return new(false, $"当前会话未绑定目录或别名：{target}");
                return new(true, $"已移除附加目录：{removed!.Path}（剩余 {_sessionDirectories.Snapshot().Count} 项）。",
                    FindEntry(CapabilityRegistry.SessionDirectories));
            }
            var parts = raw.Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var parsedList = new List<SessionDirectoryBinding>(parts.Length);
            foreach (var part in parts)
            {
                if (!SessionDirectoryBinding.TryParseSpec(part, _sessionDirectories.PrimaryRoot, out var item, out var error))
                    return new(false, error);
                parsedList.Add(item!);
            }
            var next = _sessionDirectories.ReplaceAll(parsedList, requireExists: true);
            return new(true, $"已更新会话附加目录（共 {next.Count} 项）。", FindEntry(CapabilityRegistry.SessionDirectories));
        }

        if (value.ValueKind == JsonValueKind.Array)
        {
            var parsedList = new List<SessionDirectoryBinding>();
            foreach (var elem in value.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.String)
                    return new(false, "session.directories 数组元素必须为路径规格字符串（[ro:|rw:][alias=]path）。");
                var spec = elem.GetString();
                if (!SessionDirectoryBinding.TryParseSpec(spec, _sessionDirectories.PrimaryRoot, out var item, out var error))
                    return new(false, error);
                parsedList.Add(item!);
            }
            var next = _sessionDirectories.ReplaceAll(parsedList, requireExists: true);
            return new(true, $"已更新会话附加目录（共 {next.Count} 项）。", FindEntry(CapabilityRegistry.SessionDirectories));
        }

        return new(false, "session.directories 仅支持路径规格数组（string[]）或增量字符串（\"+spec\" / \"-pathOrAlias\"）。");
    }

    /// <summary>供 workspace(action="switch") 共用的 session.workspace 锁与范围边界校验。</summary>
    internal (bool Allowed, string? Error) CheckWorkspaceSwitchPermission(string pathOrAlias)
    {
        var agent = CurrentAgent();
        if (IsSubordinate(agent))
            return (false, "团队子成员不允许主动切换会话主工作区。");

        var entry = FindEntry(CapabilityRegistry.SessionWorkspace);
        var lockRes = ResolveLock(CapabilityRegistry.SessionWorkspace);
        if (entry?.Locked == true || lockRes.IsLocked)
        {
            var source = FormatLockSource(lockRes.Layer ?? entry?.LockLayer, lockRes.SetBy ?? entry?.LockSetBy);
            return (false, $"权限 '{CapabilityRegistry.SessionWorkspace}' 已锁定{source}，仅人类可解锁。你可自主决定换方案，或调用 ask_user 并携带 elevations（key: \"{CapabilityRegistry.SessionWorkspace}\", action: \"grant\"|\"unlock\", value: {JsonSerializer.Serialize(pathOrAlias)}, scope: \"session\", reason: \"...\"）向人类申请。");
        }

        var valueElem = JsonSerializer.SerializeToElement(pathOrAlias);
        if (lockRes.IsBounded && lockRes.Bound is { } bound && !PermissionLockBound.Allows(bound, valueElem))
        {
            return (false, $"目标主工作区超出 '{CapabilityRegistry.SessionWorkspace}' 范围锁边界（允许：{PermissionLockBound.Format(bound)}）。可调用 ask_user 携带 elevations 向人类申请。");
        }
        if (entry?.Bound is { } entryBound && !PermissionLockBound.Allows(entryBound, valueElem))
        {
            return (false, $"目标主工作区超出 '{CapabilityRegistry.SessionWorkspace}' 允许范围（允许：{PermissionLockBound.Format(entryBound)}）。可调用 ask_user 携带 elevations 向人类申请。");
        }
        return (true, null);
    }

    private PolicyMutationResult SetSessionWorkspace(JsonElement value, bool human)
    {
        string? rawPath = null;
        var keepOld = false;
        if (value.ValueKind == JsonValueKind.String)
        {
            rawPath = value.GetString()?.Trim();
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            if (value.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String)
                rawPath = p.GetString()?.Trim();
            if (value.TryGetProperty("keepOld", out var k1) && k1.ValueKind is JsonValueKind.True or JsonValueKind.False)
                keepOld = k1.GetBoolean();
            else if (value.TryGetProperty("keep_old", out var k2) && k2.ValueKind is JsonValueKind.True or JsonValueKind.False)
                keepOld = k2.GetBoolean();
        }
        if (string.IsNullOrWhiteSpace(rawPath))
            return new(false, "session.workspace 需要非空目标目录路径或已绑定的附加目录别名。");
        if (_host?.SwitchPrimaryWorkspace is not { } switcher)
            return new(false, "当前宿主未启用主工作区热切换能力。");

        var outcome = switcher(new WorkspaceSwitchRequest(rawPath, keepOld, HumanApproved: true), CancellationToken.None)
            .GetAwaiter().GetResult();
        if (!outcome.Success)
            return new(false, outcome.Message);

        AuditPermission("session-workspace", "Switch", $"请求热切换主工作区至 {outcome.NewWorkspace ?? rawPath}",
            CapabilityRegistry.SessionWorkspace, "session", human ? "human" : "model");
        return new(true, outcome.Message, FindEntry(CapabilityRegistry.SessionWorkspace));
    }

    private PolicyMutationResult SetExtensionState(PolicyEntry entry, JsonElement value, bool human)
    {
        if (_extensions is null)
            return new(false, "当前会话未挂载扩展运行时，无法切换扩展状态。");
        var id = entry.Key["ext.".Length..];
        var enabled = ReadBool(value, entry.Key);
        _extensions.State.SetEnabled(id, enabled, byModel: !human);
        _ = _extensions.ReloadStateAsync(CancellationToken.None);
        return new(true, $"扩展 {id} 已{(enabled ? "启用" : "停用")}。", FindEntry(entry.Key));
    }

    private PolicyMutationResult SetSecurityKey(string canonical, JsonElement value, bool human)
    {
        var raw = FormatJsonValue(value);
        ModelGrant beforeGrants = default;
        ModelGrant afterGrants = default;
        _security.Update(before =>
        {
            beforeGrants = before.ModelGrants;
            var next = SecurityPolicyKeys.Apply(before, canonical, raw);
            afterGrants = next.ModelGrants;
            return next;
        });
        if (human)
            PermissionLockStore.LockRevokedModelGrants(_locks, beforeGrants, afterGrants);
        return new(true, $"安全/内核策略 '{canonical}' 已更新。", FindEntry(canonical));
    }

    private PolicyMutationResult SetTeamReportKey(string key, JsonElement value)
    {
        _settings.Update(before =>
        {
            var next = ApplyTeamReportValue(before.EffectiveTeamReports, key, value);
            return before with { TeamReports = next == new TeamReportSettings() ? null : next };
        });
        return new(true, $"团队策略 '{key}' 已更新。", FindEntry(key));
    }

    private static TeamReportSettings ApplyTeamReportValue(TeamReportSettings reports, string key, JsonElement value)
    {
        var raw = FormatJsonValue(value);
        return key switch
        {
            SettingKeys.TeamCompletionDelivery => reports with
            {
                CompletionDelivery = raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                    ? TeamReportSettings.DeliveryPull
                    : TeamReportSettings.NormalizeCompletionDelivery(raw)
            },
            SettingKeys.TeamBusyOperatorSend => reports with
            {
                BusyOperatorSend = raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                    ? TeamReportSettings.SendInTurn
                    : TeamReportSettings.NormalizeBusyOperatorSend(raw)
            },
            SettingKeys.TeamIdleRootSend => reports with
            {
                IdleRootSend = raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                    ? TeamReportSettings.IdleRootPassive
                    : TeamReportSettings.NormalizeIdleRootSend(raw)
            },
            _ => throw new ArgumentException($"未知团队汇报设置：{key}")
        };
    }

    private PolicyMutationResult SetSurfaceControlKey(string key, JsonElement value)
    {
        SurfaceControlsFile.Update(_settings.DataRoot, current => current.Apply(key, value));
        return new(true, $"界面控制项 '{key}' 已更新。", FindEntry(key));
    }

    private PolicyMutationResult SetFumoKey(string key, JsonElement value)
    {
        var canonical = key.Trim().ToLowerInvariant();
        _settings.Update(before =>
        {
            var next = ApplyFumoValue(before.Fumo ?? new FumoSettings(), canonical, value);
            return before with { Fumo = next == new FumoSettings() ? null : next };
        });
        return new(true, $"FUMO 设置 '{canonical}' 已更新。", FindEntry(canonical));
    }

    private static FumoSettings ApplyFumoValue(FumoSettings fumo, string key, JsonElement value)
    {
        var canonical = key.Trim().ToLowerInvariant();
        var raw = FormatJsonValue(value);
        return canonical switch
        {
            "fumo.shell" => fumo with
            {
                Shell = string.IsNullOrWhiteSpace(raw) || raw.Equals("auto", StringComparison.OrdinalIgnoreCase) || raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                    ? null
                    : CommandShells.Find(raw.Trim(), fumo.CustomShells)?.Id ?? throw new ArgumentException($"未知命令解释器：{raw}")
            },
            "fumo.shell-profile" => fumo with { LoadShellProfile = SecurityPolicyKeys.ParseBool(raw, canonical) },
            "fumo.command-timeout" => fumo with
            {
                CommandTimeoutSeconds = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, canonical, 1, FumoSettings.MaxCommandTimeoutSeconds)
                    ?? FumoSettings.DefaultCommandTimeoutSeconds
            },
            "fumo.allow-command-timeout-override" => fumo with { AllowCommandTimeoutOverride = SecurityPolicyKeys.ParseBool(raw, canonical) },
            "fumo.native-web-search" => fumo with { NativeWebSearch = SecurityPolicyKeys.ParseBool(raw, canonical) },
            SettingKeys.FumoCheckpoints => fumo with
            {
                Checkpoints = string.IsNullOrWhiteSpace(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase)
                    ? FumoSettings.CheckpointsAuto
                    : FumoSettings.NormalizeCheckpointsMode(raw)
            },
            "fumo.project-doc-max-chars" => fumo with
            {
                ProjectDocMaxChars = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, canonical, 1000, FumoSettings.MaxProjectDocMaxChars)
                    ?? FumoSettings.DefaultProjectDocMaxChars
            },
            "fumo.rules-max-chars" => fumo with
            {
                RulesMaxChars = SecurityPolicyKeys.ParseOptionalBoundedInt(raw, canonical, 500, FumoSettings.MaxRulesMaxChars)
                    ?? FumoSettings.DefaultRulesMaxChars
            },
            SettingKeys.FumoAdditionalDirInstructions => fumo with
            {
                LoadAdditionalDirectoryInstructions = SecurityPolicyKeys.ParseBool(raw, canonical)
            },
            SettingKeys.FumoDefaultApproval => fumo with
            {
                DefaultApproval = FumoSettings.NormalizeDefaultApproval(raw)
            },
            _ => throw new ArgumentException($"未知或只读的权限键：'{key}'。")
        };
    }

    private static bool ReadBool(JsonElement value, string key) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => SecurityPolicyKeys.ParseBool(value.GetString()!, key),
        _ => throw new ArgumentException($"{key} 需要布尔值（true/false）。")
    };

    private static string FormatJsonValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null => "null",
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.String => value.GetString() ?? "",
        JsonValueKind.Array => string.Join(',', value.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() ?? "" : e.GetRawText())),
        _ => value.GetRawText()
    };
}
