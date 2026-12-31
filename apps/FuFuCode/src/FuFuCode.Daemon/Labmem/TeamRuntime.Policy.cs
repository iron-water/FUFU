using Fumo.Kernel;
using Fumo.Security;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;

namespace FuFuCode.Daemon;

internal sealed partial class TeamRuntime
{
    private static AgentIdentity MemberIdentity(TeamMember member)
    {
        var identity = AgentIdentity.Require(member.Identity, member.Id);
        if (string.IsNullOrWhiteSpace(identity.TeamId) || identity.OperatorChain.FirstOrDefault() != member.OperatorId ||
            member.OperatorId == null && identity.OperatorChain.Count != 0)
            throw new UnauthorizedAccessException("成员与签发的操作者不匹配。");
        return identity;
    }

    internal static TeamPolicy Issued(TeamMember m)
    {
        var p = MemberIdentity(m).Permissions;
        var d = p.Dispatch;
        return new(p.Approval, d.AllowedEffects, p.Grants, p.Edges, d.AllowedWorkspaces, d.Enabled,
            d.AllowAttach, p.RequirePublishCheck, d.MaxDepth, d.MaxConcurrency, d.MaxBatchSize,
            m.Tools == null ? null : Array.AsReadOnly(m.Tools.ToArray()), d.AllowMcp, d.AllowSkills, d.AllowScripts, d.AllowExtensions,
            ModelGrants: p.ModelGrants, AllowModelOverride: d.AllowModelOverride, Locks: p.EffectiveLocks,
            DefaultModel: d.DefaultModel, DefaultEffort: d.DefaultEffort, AllowedModels: Array.AsReadOnly(d.AllowedModels.ToArray()),
            MaxTurnsCeiling: d.MaxTurnsCeiling, Transferable: p.Transferable, NonTransferable: p.NonTransferable)
        {
            ReportDelivery = m.ReportDelivery,
            IdleWake = m.IdleWake,
        };
    }

    private static string[]? LimitTools(IReadOnlyList<string>? requested, IReadOnlyList<string>? allowed) =>
        requested == null ? allowed?.ToArray() : allowed == null ? requested.Distinct().ToArray() : requested.Intersect(allowed).ToArray();

    private static ModelGrant ProjectGrants(SecuritySettings settings, TeamMember m) =>
        !string.IsNullOrWhiteSpace(m.Project) && Path.IsPathFullyQualified(m.Project) ? settings.GrantsFor(m.Project) : ModelGrant.None;

    private static AgentPermissions IssuerOf(AgentIdentity identity, TeamMember parent)
    {
        var issuer = MemberIdentity(parent);
        if (issuer.TeamId != identity.TeamId || identity.OperatorChain.FirstOrDefault() != parent.Id ||
            !identity.OperatorChain.Skip(1).SequenceEqual(issuer.OperatorChain))
            throw new UnauthorizedAccessException("操作者链不匹配。");
        var permissions = issuer.Permissions.Validate();
        if (parent.PolicyCeiling is not { } limit) return permissions;
        return permissions with
        {
            Transferable = permissions.Transferable & (limit.Transferable ?? AgentGrants.All),
            NonTransferable = permissions.NonTransferable.Union(limit.NonTransferable ?? default),
        };
    }

    // Host-created roots have no issuer. Only their built-in grant/edge defaults are suggestions;
    // never widen an explicit ceiling, a nonstandard host mask, or a legacy subordinate snapshot.
    private static AgentPermissions RootAuthority(AgentPermissions issued) => issued with
    {
        Grants = issued.Grants == AgentGrants.Default ? AgentGrants.All : issued.Grants,
        Edges = issued.Edges == (AgentEdges.All & ~AgentEdges.Peer) ? AgentEdges.All : issued.Edges,
    };

    private static TeamPolicy CeilingOf(TeamMember member)
    {
        if (member.PolicyCeiling != null) return member.PolicyCeiling;
        if (member.OperatorId != null) return Issued(member);
        var identity = MemberIdentity(member);
        return Issued(member with { Identity = identity with { Permissions = RootAuthority(identity.Permissions) } });
    }

    private static DispatchPolicy InWorkspace(DispatchPolicy dispatch, string workspace) => workspace switch
    {
        "none" => dispatch with { AllowedEffects = dispatch.AllowedEffects & ToolEffect.Session,
            AllowedWorkspaces = dispatch.AllowedWorkspaces & MemberWorkspaceFlags.None },
        "ro" => dispatch with { AllowedEffects = dispatch.AllowedEffects & (ToolEffect.Read | ToolEffect.Session),
            AllowedWorkspaces = dispatch.AllowedWorkspaces & (MemberWorkspaceFlags.None | MemberWorkspaceFlags.Ro) },
        "rw" => dispatch,
        _ => throw new UnauthorizedAccessException("未知的成员工作区。"),
    };

    // Capture the hard bounds before applying defaults. A restricted workspace can never be widened by a policy patch.
    internal static TeamMember InitializeMember(TeamMember member, TeamMember owner, AgentPermissions ceiling,
        SecuritySettings settings, bool lockTools = false, AgentPermissions? incoming = null)
    {
        var identity = MemberIdentity(member);
        var issuer = IssuerOf(identity, owner);
        var issuedByParent = issuer.Delegate();
        // Current permission is always intersected below. Keep a separate *potential* upper bound so
        // a later human opt-in at the root can be followed by explicit opt-ins at each lower level.
        var ownerLimit = CeilingOf(owner);
        var inherited = issuer.NonTransferable;
        var grantLimit = (ownerLimit.Grants ?? issuer.Grants) & issuer.Transferable & ~inherited.Grants;
        var edgeLimit = (ownerLimit.Edges ?? issuer.Edges) & ~inherited.Edges;
        if (incoming != null)
        {
            var incomingLimit = RootAuthority(incoming);
            grantLimit &= incomingLimit.Grants;
            edgeLimit &= incomingLimit.Edges;
        }
        // An additional restriction on this issuance is not an inherited default.
        if (ceiling.Grants != (issuedByParent.Grants & (incoming?.Grants ?? AgentGrants.All))) grantLimit &= ceiling.Grants;
        if (ceiling.Edges != (issuedByParent.Edges & (incoming?.Edges ?? AgentEdges.All))) edgeLimit &= ceiling.Edges;
        ceiling = ceiling.Intersect(issuedByParent) with { Locks = ceiling.EffectiveLocks.Union(issuedByParent.Locks) };
        var dispatch = InWorkspace(ceiling.Dispatch.Intersect(settings.Dispatch), member.Workspace);
        var hard = issuer.FilterTransferredDefaults(ceiling with
        {
            Dispatch = dispatch, Grants = ceiling.Grants & grantLimit, Edges = ceiling.Edges & edgeLimit,
            Transferable = ceiling.Transferable & (incoming?.Transferable ?? AgentGrants.All),
            NonTransferable = ceiling.NonTransferable.Union(incoming?.NonTransferable ?? default),
            ModelGrants = ceiling.ModelGrants & ProjectGrants(settings, member),
        }).Validate();
        ceiling.EffectiveLocks.DemandUnchanged(ceiling, hard);
        string[]? issuedTools = inherited.Has(AgentPolicyField.Tools) ? [] : owner.Tools;
        var issued = member with { Identity = identity with { Permissions = hard }, Tools = issuedTools };
        var defaults = issuer.FilterTransferredDefaults(hard.WithTemplate(settings.MemberDefaults));
        var defaultTools = LimitTools(settings.MemberTools, issuedTools);
        hard.Locks.DemandUnchanged(hard, defaults, issuedTools, defaultTools);
        var permissions = issuer.FilterTransferredDefaults(defaults.WithTemplate(identity.Permissions));
        var tools = LimitTools(member.Tools, defaultTools);
        defaults.Locks.DemandUnchanged(defaults, permissions, defaultTools, tools);
        if (lockTools)
            permissions = permissions with { Locks = permissions.Locks.Union(new(AgentPolicyField.Tools, Workspaces: MemberWorkspaceFlags.All)) };
        var initial = member with { Identity = identity with { Permissions = permissions }, Tools = tools,
            PolicyCeiling = Issued(issued) with { Grants = grantLimit, Edges = edgeLimit } };
        return initial with { PolicyPrefill = Issued(initial) };
    }

    // In a snapshot null means unbounded. In a patch it means unchanged. Restore returns nullable fields to their host bounds.
    private static AgentPermissions ReadValues(AgentPermissions seed, TeamPolicy values, bool snapshot = false)
    {
        var d = seed.Dispatch;
        return (seed with
        {
            Approval = values.Approval ?? seed.Approval,
            Grants = values.Grants ?? seed.Grants,
            // Legacy snapshots omitted these masks. Preserve signed restrictions, never infer new rights.
            Transferable = values.Transferable ?? seed.Transferable,
            NonTransferable = values.NonTransferable ?? seed.NonTransferable,
            Edges = values.Edges ?? seed.Edges,
            ModelGrants = values.ModelGrants ?? seed.ModelGrants,
            RequirePublishCheck = values.RequirePublishCheck ?? seed.RequirePublishCheck,
            Dispatch = d with
            {
                Enabled = values.Enabled ?? d.Enabled,
                AllowedEffects = values.Effects ?? d.AllowedEffects,
                AllowedWorkspaces = values.Workspaces ?? d.AllowedWorkspaces,
                AllowAttach = values.AllowAttach ?? d.AllowAttach,
                AllowMcp = values.AllowMcp ?? d.AllowMcp,
                AllowSkills = values.AllowSkills ?? d.AllowSkills,
                AllowScripts = values.AllowScripts ?? d.AllowScripts,
                AllowExtensions = values.AllowExtensions ?? d.AllowExtensions,
                AllowModelOverride = values.AllowModelOverride ?? d.AllowModelOverride,
                MaxDepth = snapshot ? values.MaxDepth : values.MaxDepth ?? d.MaxDepth,
                MaxBatchSize = snapshot ? values.MaxBatchSize : values.MaxBatchSize ?? d.MaxBatchSize,
                MaxConcurrency = snapshot ? values.MaxConcurrency : values.MaxConcurrency ?? d.MaxConcurrency,
                MaxTurnsCeiling = snapshot ? values.MaxTurnsCeiling : values.MaxTurnsCeiling ?? d.MaxTurnsCeiling,
                AllowedModels = values.AllowedModels ?? d.AllowedModels,
                DefaultModel = snapshot ? values.DefaultModel : values.DefaultModel ?? d.DefaultModel,
                DefaultEffort = snapshot ? values.DefaultEffort : values.DefaultEffort ?? d.DefaultEffort,
            },
        }).Validate();
    }

    private static void DemandWithin(AgentPermissions requested, AgentPermissions limit,
        IReadOnlyList<string>? tools, IReadOnlyList<string>? allowedTools)
    {
        var d = requested.Dispatch;
        var max = limit.Dispatch;
        static bool Exceeds(int? n, int? bound) => bound != null && (n == null || n > bound);
        if (requested.Approval < limit.Approval || (requested.Grants & ~limit.Grants) != 0 ||
            (requested.Transferable & ~limit.Transferable) != 0 ||
            requested.NonTransferable.Union(limit.NonTransferable) != requested.NonTransferable ||
            (requested.ModelGrants & ~limit.ModelGrants) != 0 || (requested.Edges & ~limit.Edges) != 0 ||
            (d.AllowedEffects & ~max.AllowedEffects) != 0 || (d.AllowedWorkspaces & ~max.AllowedWorkspaces) != 0 ||
            d.Enabled && !max.Enabled || d.AllowAttach && !max.AllowAttach ||
            d.AllowMcp && !max.AllowMcp || d.AllowSkills && !max.AllowSkills || d.AllowScripts && !max.AllowScripts ||
            d.AllowExtensions && !max.AllowExtensions || d.AllowModelOverride && !max.AllowModelOverride ||
            !requested.RequirePublishCheck && limit.RequirePublishCheck || Exceeds(d.MaxDepth, max.MaxDepth) ||
            Exceeds(d.MaxConcurrency, max.MaxConcurrency) || Exceeds(d.MaxBatchSize, max.MaxBatchSize) ||
            Exceeds(d.MaxTurnsCeiling, max.MaxTurnsCeiling) || allowedTools != null && (tools == null || tools.Except(allowedTools).Any()) ||
            max.AllowedModels.Count != 0 && (d.AllowedModels.Count == 0 || d.AllowedModels.Any(m => m.Contains('*')
                ? !max.AllowedModels.Contains(m, StringComparer.OrdinalIgnoreCase) : !max.IsModelAllowed(m))) ||
            d.DefaultModel is { } model && !d.IsModelAllowed(model))
            throw new UnauthorizedAccessException("超出宿主或当前操作者授权。");
    }

    // Launch restrictions and physical workspace boundaries must survive the idle rebind, even
    // after the original launch has gone away. The live parent and project policy remain dynamic.
    private static TeamPolicy ExecutionCeiling(TeamMember m, SessionLaunch? launch)
    {
        var original = CeilingOf(m);
        var identity = MemberIdentity(m);
        var hard = ReadValues(identity.Permissions, original, snapshot: true);
        var dispatch = InWorkspace(hard.Dispatch, m.Workspace);
        var tools = original.Tools;
        if (m.IsScribe) tools = LimitTools([CapabilityNames.Board], tools);
        if (launch?.Execution is { } exec)
        {
            if (exec.BlockAllTools) tools = [];
            else if (exec.AllowedToolNames is { Count: > 0 }) tools = LimitTools(tools, exec.AllowedToolNames);
            if (exec.PlanSafeOnly) dispatch = InWorkspace(dispatch, "ro");
            dispatch = dispatch with { AllowedEffects = dispatch.AllowedEffects & (exec.AllowedEffects ?? ToolEffect.All) };
            hard = hard with { ModelGrants = hard.ModelGrants & (exec.GrantCeiling ?? ModelGrant.All) };
        }
        if (launch?.MaxIterations is > 0 and var turns && (dispatch.MaxTurnsCeiling == null || turns < dispatch.MaxTurnsCeiling))
            dispatch = dispatch with { MaxTurnsCeiling = turns };
        return Issued(m with { Identity = identity with { Permissions = hard with { Dispatch = dispatch } }, Tools = tools?.ToArray() });
    }

    private static bool HasPolicyChanges(TeamPolicy? patch) =>
        patch is not null && patch != new TeamPolicy() && patch with { Override = false } != new TeamPolicy();

    private static TeamPolicy ExpandCeiling(TeamPolicy current, TeamPolicy granted)
    {
        static int? MaxBound(int? x, int? y) => x == null || y == null ? null : Math.Max(x.Value, y.Value);
        static IReadOnlyList<string>? UnionTools(IReadOnlyList<string>? x, IReadOnlyList<string>? y) =>
            x == null || y == null ? null : Array.AsReadOnly(x.Union(y, StringComparer.Ordinal).ToArray());
        static IReadOnlyList<string> UnionModels(IReadOnlyList<string>? x, IReadOnlyList<string>? y) =>
            x == null || x.Count == 0 || y == null || y.Count == 0
                ? Array.Empty<string>()
                : Array.AsReadOnly(x.Union(y, StringComparer.OrdinalIgnoreCase).ToArray());
        return new(
            Approval: (ApprovalLevel)Math.Min((int)(current.Approval ?? ApprovalLevel.Human), (int)(granted.Approval ?? ApprovalLevel.Human)),
            Effects: (current.Effects ?? ToolEffect.None) | (granted.Effects ?? ToolEffect.None),
            Grants: (current.Grants ?? AgentGrants.None) | (granted.Grants ?? AgentGrants.None),
            Edges: (current.Edges ?? AgentEdges.None) | (granted.Edges ?? AgentEdges.None),
            Workspaces: (current.Workspaces ?? MemberWorkspaceFlags.None) | (granted.Workspaces ?? MemberWorkspaceFlags.None),
            Enabled: (current.Enabled ?? false) || (granted.Enabled ?? false),
            AllowAttach: (current.AllowAttach ?? false) || (granted.AllowAttach ?? false),
            RequirePublishCheck: (current.RequirePublishCheck ?? true) && (granted.RequirePublishCheck ?? true),
            MaxDepth: MaxBound(current.MaxDepth, granted.MaxDepth),
            MaxConcurrency: MaxBound(current.MaxConcurrency, granted.MaxConcurrency),
            MaxBatchSize: MaxBound(current.MaxBatchSize, granted.MaxBatchSize),
            Tools: UnionTools(current.Tools, granted.Tools),
            AllowMcp: (current.AllowMcp ?? false) || (granted.AllowMcp ?? false),
            AllowSkills: (current.AllowSkills ?? false) || (granted.AllowSkills ?? false),
            AllowScripts: (current.AllowScripts ?? false) || (granted.AllowScripts ?? false),
            AllowExtensions: (current.AllowExtensions ?? false) || (granted.AllowExtensions ?? false),
            ModelGrants: (current.ModelGrants ?? ModelGrant.None) | (granted.ModelGrants ?? ModelGrant.None),
            AllowModelOverride: (current.AllowModelOverride ?? false) || (granted.AllowModelOverride ?? false),
            Locks: granted.Locks ?? current.Locks,
            DefaultModel: granted.DefaultModel ?? current.DefaultModel,
            DefaultEffort: granted.DefaultEffort ?? current.DefaultEffort,
            AllowedModels: UnionModels(current.AllowedModels, granted.AllowedModels),
            MaxTurnsCeiling: MaxBound(current.MaxTurnsCeiling, granted.MaxTurnsCeiling),
            Transferable: (current.Transferable ?? AgentGrants.None) | (granted.Transferable ?? AgentGrants.None),
            NonTransferable: granted.NonTransferable ?? current.NonTransferable);
    }

    internal static TeamMember ApplyPolicy(TeamMember m, TeamPolicy patch, bool human, TeamMember? parent,
        SecuritySettings? settings = null, SessionLaunch? launch = null, bool plan = false)
    {
        var identity = MemberIdentity(m);
        var p = identity.Permissions.Validate();
        if (m.OperatorId == null ? !human || parent != null : parent == null)
            throw new UnauthorizedAccessException("只有人类可调整根身份，下属必须由有效上级授权。");
        var original = ExecutionCeiling(m, launch);
        var prefill = m.PolicyPrefill ?? (parent == null ? Issued(m) : m.PolicyCeiling ?? Issued(m));
        if (m.PolicyPrefill?.Transferable == null) prefill = prefill with { Transferable = p.Transferable };
        if (m.PolicyPrefill?.NonTransferable == null) prefill = prefill with { NonTransferable = p.NonTransferable };
        const AgentPolicyField restorable = AgentPolicyField.Tools | AgentPolicyField.MaxDepth | AgentPolicyField.MaxBatchSize |
            AgentPolicyField.MaxConcurrency | AgentPolicyField.MaxTurnsCeiling | AgentPolicyField.DefaultModel | AgentPolicyField.DefaultEffort;
        if ((patch.Restore & ~restorable) != 0) throw new ArgumentException("restore 含不可恢复的字段。");
        bool Restore(AgentPolicyField field) => (patch.Restore & field) != 0;
        if (!human && (patch.Reset || patch.Locks != null || patch.Transferable != null || patch.NonTransferable != null ||
            patch.Override || patch.Workspace != null || patch.TokenBudget != null))
            throw new UnauthorizedAccessException("仅人类可重置预填值、修改锁、传递掩码、覆写上限或调整工作区/预算。");
        if (patch.Workspace != null && !patch.Override)
            throw new UnauthorizedAccessException("调整成员工作区必须由人类显式设置 override=true。");

        // 人类显式 override：动态放开或收紧任意节点权限，可突破上级/初始上限、不可传递项与锁，同时保持树状隶属关系完整。
        if (human && patch.Override)
        {
            var targetWorkspace = m.Workspace;
            if (patch.Workspace is { } requestedWorkspace)
            {
                if (requestedWorkspace is not ("none" or "ro" or "rw"))
                    throw new ArgumentException("未知的成员工作区，可选：none、ro、rw。");
                targetWorkspace = requestedWorkspace;
            }
            else if (m.Workspace is "none" or "ro" && patch.Effects is { } requestedEffects &&
                (requestedEffects & ~(ToolEffect.Read | ToolEffect.Session)) != 0)
            {
                targetWorkspace = "rw";
            }

            var effectivePatch = patch;
            if (patch.Workspace == "rw" && patch.Effects == null && m.Workspace is "none" or "ro")
                effectivePatch = effectivePatch with { Effects = ToolEffect.All };
            else if (patch.Workspace == "ro" && patch.Effects == null && m.Workspace == "none")
                effectivePatch = effectivePatch with { Effects = ToolEffect.Read | ToolEffect.Session };

            var overrideBasis = patch.Reset ? ReadValues(p, prefill, snapshot: true) : p;
            IReadOnlyList<string>? overrideTools = patch.Reset ? prefill.Tools : m.Tools;
            if (patch.Restore != AgentPolicyField.None)
            {
                var d = overrideBasis.Dispatch;
                overrideBasis = overrideBasis with
                {
                    Dispatch = d with
                    {
                        MaxDepth = Restore(AgentPolicyField.MaxDepth) ? null : d.MaxDepth,
                        MaxBatchSize = Restore(AgentPolicyField.MaxBatchSize) ? null : d.MaxBatchSize,
                        MaxConcurrency = Restore(AgentPolicyField.MaxConcurrency) ? null : d.MaxConcurrency,
                        MaxTurnsCeiling = Restore(AgentPolicyField.MaxTurnsCeiling) ? null : d.MaxTurnsCeiling,
                        DefaultModel = Restore(AgentPolicyField.DefaultModel) ? null : d.DefaultModel,
                        DefaultEffort = Restore(AgentPolicyField.DefaultEffort) ? null : d.DefaultEffort,
                    }
                };
                if (Restore(AgentPolicyField.Tools)) overrideTools = null;
            }

            var nextOverride = ReadValues(overrideBasis, effectivePatch);
            var dispatchInWs = InWorkspace(nextOverride.Dispatch, targetWorkspace);
            if (targetWorkspace == "rw" && effectivePatch.Workspaces is null &&
                (dispatchInWs.AllowedWorkspaces == MemberWorkspaceFlags.Empty ||
                 dispatchInWs.AllowedWorkspaces == (MemberWorkspaceFlags.None | MemberWorkspaceFlags.Ro)))
            {
                dispatchInWs = dispatchInWs with { AllowedWorkspaces = MemberWorkspaceFlags.All };
            }
            nextOverride = nextOverride with { Dispatch = dispatchInWs };
            overrideTools = patch.Tools ?? overrideTools;
            if (overrideTools?.Any(string.IsNullOrWhiteSpace) == true) throw new ArgumentException("工具名不能为空。");
            if (patch.Locks is { } overrideLocks)
            {
                overrideLocks.Validate();
                nextOverride = nextOverride with { Locks = overrideLocks };
            }
            // 若人类显式放开到全效应或切换至 rw，清除静态 Excluded 封锁以防隐藏墙继续拦截。
            var nextExcluded = (effectivePatch.Effects == ToolEffect.All || patch.Workspace == "rw")
                ? null : m.Excluded;
            var nextReportDelivery = patch.Reset ? null : patch.ReportDelivery != null ? NormalizeReportDelivery(patch.ReportDelivery) : m.ReportDelivery;
            var nextIdleWake = patch.Reset ? (m.IsPeer ? false : (bool?)null) : patch.IdleWake ?? m.IdleWake;
            var overridden = m with
            {
                Workspace = targetWorkspace,
                Identity = identity with { Permissions = nextOverride },
                Tools = overrideTools?.Distinct().ToArray(),
                Excluded = nextExcluded,
                HumanOverridden = true,
                ReportDelivery = nextReportDelivery,
                IdleWake = nextIdleWake,
            };
            return overridden with
            {
                PolicyCeiling = ExpandCeiling(original, Issued(overridden)),
                PolicyPrefill = prefill,
            };
        }

        var limit = ReadValues(p, original, snapshot: true);
        // Only the issuer's mask constrains this member. Its own mask is for the next generation.
        var upper = parent == null ? null : IssuerOf(identity, parent);
        var inherited = upper?.NonTransferable ?? default;
        if (upper != null) limit = upper.FilterTransferredDefaults(limit.Intersect(upper.DescendantCeiling()));
        if (settings != null)
            limit = limit with { Dispatch = limit.Dispatch.Intersect(settings.Dispatch),
                ModelGrants = limit.ModelGrants & ProjectGrants(settings, m) };
        if (plan) limit = limit with { Dispatch = InWorkspace(limit.Dispatch, "ro") };
        if (upper != null && settings != null) limit = upper.FilterTransferredDefaults(limit);
        var basis = (patch.Reset ? ReadValues(p, prefill, snapshot: true) : p).Intersect(limit);
        string[]? allowedTools = inherited.Has(AgentPolicyField.Tools) ? [] : LimitTools(original.Tools, parent?.Tools);
        IReadOnlyList<string>? tools = LimitTools(patch.Reset ? prefill.Tools : m.Tools, allowedTools);
        if (patch.Restore != AgentPolicyField.None)
        {
            var d = basis.Dispatch;
            var max = limit.Dispatch;
            basis = basis with { Dispatch = d with
            {
                MaxDepth = Restore(AgentPolicyField.MaxDepth) ? max.MaxDepth : d.MaxDepth,
                MaxBatchSize = Restore(AgentPolicyField.MaxBatchSize) ? max.MaxBatchSize : d.MaxBatchSize,
                MaxConcurrency = Restore(AgentPolicyField.MaxConcurrency) ? max.MaxConcurrency : d.MaxConcurrency,
                MaxTurnsCeiling = Restore(AgentPolicyField.MaxTurnsCeiling) ? max.MaxTurnsCeiling : d.MaxTurnsCeiling,
                DefaultModel = Restore(AgentPolicyField.DefaultModel) ? max.DefaultModel : d.DefaultModel,
                DefaultEffort = Restore(AgentPolicyField.DefaultEffort) ? max.DefaultEffort : d.DefaultEffort,
            } };
            if (Restore(AgentPolicyField.Tools)) tools = allowedTools;
        }
        var next = ReadValues(upper?.FilterTransferredDefaults(basis) ?? basis, patch);
        if (inherited.Has(AgentPolicyField.DefaultModel) && next.Dispatch.DefaultModel != null ||
            inherited.Has(AgentPolicyField.DefaultEffort) && next.Dispatch.DefaultEffort != null)
            throw new UnauthorizedAccessException("操作者未传递模型或推理档位的默认值。");
        tools = patch.Tools ?? tools;
        if (tools?.Any(string.IsNullOrWhiteSpace) == true) throw new ArgumentException("工具名不能为空。");
        if (!human && !next.Dispatch.AllowModelOverride && (p.Dispatch.DefaultModel != next.Dispatch.DefaultModel ||
            p.Dispatch.DefaultEffort != next.Dispatch.DefaultEffort)) throw new UnauthorizedAccessException("宿主未允许模型覆写。");
        DemandWithin(next, limit, tools, allowedTools);
        if (!human) p.Locks.DemandUnchanged(p, next, m.Tools, tools);
        if (patch.Locks is { } locks)
        {
            locks.Validate();
            next = next with { Locks = locks };
        }
        var updatedReportDelivery = patch.Reset ? null : patch.ReportDelivery != null ? NormalizeReportDelivery(patch.ReportDelivery) : m.ReportDelivery;
        var updatedIdleWake = patch.Reset ? (m.IsPeer ? false : (bool?)null) : patch.IdleWake ?? m.IdleWake;
        return m with { Identity = identity with { Permissions = next }, Tools = tools?.Distinct().ToArray(),
            PolicyCeiling = original, PolicyPrefill = prefill,
            ReportDelivery = updatedReportDelivery, IdleWake = updatedIdleWake,
            HumanOverridden = patch.Reset ? false : m.HumanOverridden };
    }

    private TeamMember EffectivePolicy(TeamMember m, TeamMember? parent, HubSession? session, TeamPolicy values,
        bool human, SecuritySettings settings)
    {
        var identity = MemberIdentity(m);
        if (session != null)
        {
            var host = CollaborationHost(session);
            if (host.Agent!.TeamId != identity.TeamId) throw new UnauthorizedAccessException("会话与团队身份不符。");
            if (host.Permissions.Level > identity.Permissions.Approval)
                m = m with
                {
                    PolicyCeiling = CeilingOf(m), PolicyPrefill = m.PolicyPrefill ?? Issued(m),
                    Identity = identity with { Permissions = identity.Permissions with { Approval = host.Permissions.Level } }
                };
        }
        return ApplyPolicy(m, values, human, parent, settings, _services.Launches.Of(m.Id), session?.State.ExecutionMode == "plan");
    }

    // Project without editing the issuers. A dormant intermediate issuer cannot hide a stricter grandparent,
    // except when the human explicitly overrode an intermediate member's authority.
    private TeamMember? EffectiveIssuer(TeamSnapshot team, IEnumerable<string> chain, SecuritySettings settings)
    {
        TeamMember? upper = null;
        foreach (var key in chain.Reverse())
        {
            var member = Member(team, key);
            upper = member.HumanOverridden
                ? member
                : EffectivePolicy(member, upper, _hub.FindLive(key), new(), true, settings);
        }
        return upper;
    }

    internal void SyncMemberModel(string sessionId, string? model, string? effort)
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || _store.ForMember(sessionId) is not { } team) return;
            var member = team.Members.FirstOrDefault(m => m.Id == sessionId);
            if (member == null || IsTerminated(member)) return;
            var nextModel = string.IsNullOrWhiteSpace(model) ? member.Model : model.Trim();
            var nextEffort = string.IsNullOrWhiteSpace(effort) ? member.Effort : ThinkingLevels.Normalize(effort);
            if (string.Equals(member.Model, nextModel, StringComparison.Ordinal) &&
                string.Equals(member.Effort, nextEffort, StringComparison.OrdinalIgnoreCase))
                return;
            Save(Replace(team, member with { Model = nextModel, Effort = nextEffort }), "model-changed");
        }
    }

    internal async Task<TeamResult> SetMemberModelAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        var id = Require(command.MemberId, "memberId");
        var rawTier = string.IsNullOrWhiteSpace(command.Tier) ? null : command.Tier.Trim();
        var rawModel = string.IsNullOrWhiteSpace(command.Model) ? null : command.Model.Trim();
        var rawEffort = string.IsNullOrWhiteSpace(command.Effort) ? null : command.Effort.Trim();
        if (rawTier == null && rawModel == null && rawEffort == null)
            throw new ArgumentException("切换模型必须至少指定 tier、model 或 effort。");
        if (rawModel != null && (rawModel.Length > 200 || rawModel.Any(char.IsControl)))
            throw new ArgumentException("成员模型标识无效。");

        var resolvedTeam = Resolve(command.TeamId, actor);
        using (await AcquireTeamScopeAsync("team:" + resolvedTeam.Id, token).ConfigureAwait(false))
        {
            var team = Resolve(command.TeamId, actor);
            var target = Member(team, id);
            if (IsTerminated(target))
                throw new InvalidOperationException("成员已结束，不能切换模型。");
            // 允许对空闲、失败、挂起或等待中的成员切换模型/推理强度（下一唤醒回合生效），仅拒绝正在运行中的活跃回合。
            if (target.State == "running")
                throw new InvalidOperationException("成员正在执行回合，请等待当前回合空闲或挂起后再切换模型。");
            if (actor != null)
            {
                if (CannotAct(Member(team, actor)))
                    throw new UnauthorizedAccessException("操作者已结束。");
                if (target.OperatorId == null || (target.OperatorId != actor && !MemberIdentity(target).OperatorChain.Contains(actor)))
                    throw new UnauthorizedAccessException("模型只能切换下属成员的模型或推理强度。");
            }

            var settings = new SecurityPolicyStore(_services.Manager.Layout.Root).Current;
            var profileDispatch = target.Identity?.Permissions.Dispatch.Intersect(settings.Dispatch) ?? settings.Dispatch;
            (rawModel, rawEffort) = ResolveProfileSelection(profileDispatch, rawTier, rawModel, rawEffort);
            var normalizedEffort = rawEffort == null ? null : ThinkingLevels.Normalize(rawEffort);
            if (normalizedEffort != null && !ThinkingLevels.IsValidToken(normalizedEffort))
                throw new ArgumentException("成员推理强度无效。");

            if (IsExternalMember(target))
            {
                await SwitchExternalMemberModelAsync(team.Id, target.Id, rawModel, normalizedEffort, token).ConfigureAwait(false);
                var updated = Member(Get(team.Id), target.Id);
                var extMsg = $"已将外部成员 {updated.Name} ({updated.Id}) 切换至模型 {updated.Model ?? "默认"}" +
                             (string.IsNullOrWhiteSpace(updated.Effort) ? "" : $"（推理强度：{updated.Effort}）") +
                             "，原有外部会话 ID 与历史已保留。";
                return new([View(Get(team.Id), actor)], extMsg);
            }

            var (session, lease) = await _hub.AcquireAsync(target.Id, token).ConfigureAwait(false);
            using var pin = lease;
            if (session.State.Busy)
                throw new InvalidOperationException("成员正在执行回合，请等待空闲后再切换模型。");

            if (actor != null)
            {
                var effectivePerms = target.HumanOverridden
                    ? MemberIdentity(target).Permissions
                    : MemberIdentity(EffectivePolicy(target,
                        EffectiveIssuer(team, MemberIdentity(target).OperatorChain, settings),
                        session, new(), human: false, settings)).Permissions;
                var parentMember = Member(team, target.OperatorId!);
                var parentLive = _hub.FindLive(parentMember.Id)?.State;
                var parentModel = parentLive?.Model ?? parentMember.Model;
                var parentEffort = parentLive?.ThinkingLevel ?? parentMember.Effort;
                var requestedModel = rawModel ?? session.State.Model ?? target.Model;
                var requestedEffort = normalizedEffort ?? session.State.ThinkingLevel ?? target.Effort;
                SelectMemberModel(effectivePerms, new TeamTask("model", Model: requestedModel, Effort: requestedEffort),
                    templateModel: null, templateEffort: null, parentModel: parentModel, parentEffort: parentEffort);
            }

            if (rawModel != null)
                await session.SetModelAsync(rawModel, normalizedEffort, token).ConfigureAwait(false);
            else if (normalizedEffort != null)
                await session.SetMemberEffortAsync(normalizedEffort, token).ConfigureAwait(false);

            var finalModel = session.State.Model ?? rawModel ?? target.Model;
            var finalEffort = session.State.ThinkingLevel ?? normalizedEffort ?? target.Effort;
            TeamSnapshot saved;
            lock (_gate)
            {
                var latest = Get(team.Id);
                var currentTarget = Member(latest, id);
                if (!string.Equals(currentTarget.Model, finalModel, StringComparison.Ordinal) ||
                    !string.Equals(currentTarget.Effort, finalEffort, StringComparison.OrdinalIgnoreCase))
                    saved = Save(Replace(latest, currentTarget with { Model = finalModel, Effort = finalEffort }), "model-changed");
                else
                    saved = latest;
            }
            var msg = $"已将成员 {target.Name} ({target.Id}) 切换至模型 {finalModel ?? "默认"}" +
                      (string.IsNullOrWhiteSpace(finalEffort) ? "" : $"（推理强度：{finalEffort}）") +
                      "，原有对话历史与上下文已完整保留。";
            return new([View(saved, actor)], msg);
        }
    }

    /// <summary>
    /// 人类批准子成员经 ask_user(elevations) 发起的提权后，直接对活成员应用 override 热升级（支持只读→可写/全权、退出 Plan、扩展 ModelGrants/Grants/Edges）。
    /// </summary>
    internal ElevationApplyResult? ElevateMemberFromHumanAsk(string sessionId, string key, System.Text.Json.JsonElement? value)
    {
        TeamMember updated;
        bool syncMode = false;
        bool exitPlan = false;
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || _store.ForMember(sessionId) is not { } team)
                return null;
            var member = team.Members.FirstOrDefault(m => m.Id == sessionId);
            if (member == null || IsTerminated(member) || member.Identity is not { } ident)
                return null;
            var parent = member.OperatorId is { } op ? Member(team, op) : null;
            var raw = value is { ValueKind: System.Text.Json.JsonValueKind.String } s ? (s.GetString() ?? "").Trim()
                : value?.GetRawText().Trim() ?? "";

            TeamPolicy patch;
            if (string.Equals(key, CapabilityRegistry.SessionApproval, StringComparison.OrdinalIgnoreCase))
            {
                if (!Enum.TryParse<ApprovalLevel>(raw, ignoreCase: true, out var approval) || !Enum.IsDefined(approval))
                    return new("elev", key, ElevationDecisionScope.Session, false, $"无效审批档位：{raw}");
                // 若成员原先受限于只读/none 工作区且请求升级为 Full，顺带放开执行效应与工作区以便真正具备完全权限。
                var upgradeFull = approval == ApprovalLevel.Full && member.Workspace is "none" or "ro";
                patch = upgradeFull
                    ? new TeamPolicy(Approval: approval, Effects: ToolEffect.All, ModelGrants: ModelGrant.All,
                        AllowMcp: true, AllowSkills: true, AllowScripts: true, AllowExtensions: true)
                    { Override = true, Workspace = "rw" }
                    : new TeamPolicy(Approval: approval) { Override = true };
                syncMode = true;
                exitPlan = approval == ApprovalLevel.Full;
            }
            else if (string.Equals(key, CapabilityRegistry.SessionPlan, StringComparison.OrdinalIgnoreCase))
            {
                var enablePlan = raw.Equals("true", StringComparison.OrdinalIgnoreCase);
                exitPlan = !enablePlan;
                if (!enablePlan && member.Workspace is "none" or "ro")
                {
                    patch = new TeamPolicy(Effects: ToolEffect.All, Approval: ApprovalLevel.Full) { Override = true, Workspace = "rw" };
                    syncMode = true;
                }
                else
                {
                    return new("elev", key, ElevationDecisionScope.Session, true, enablePlan ? "已保持只读规划。" : "已退出只读规划。");
                }
            }
            else if (string.Equals(key, CapabilityRegistry.AgentEffects, StringComparison.OrdinalIgnoreCase))
            {
                var effects = string.IsNullOrWhiteSpace(raw) ? ToolEffect.All : FuFuCode.Core.Security.SecurityPolicyKeys.ParseEffects(raw);
                var needRw = member.Workspace is "none" or "ro" && (effects & ~(ToolEffect.Read | ToolEffect.Session)) != 0;
                patch = new TeamPolicy(Effects: effects) { Override = true, Workspace = needRw ? "rw" : null };
                exitPlan = needRw;
            }
            else if (string.Equals(key, CapabilityRegistry.AgentWorkspace, StringComparison.OrdinalIgnoreCase))
            {
                var ws = string.IsNullOrWhiteSpace(raw) ? "rw" : raw.ToLowerInvariant();
                patch = new TeamPolicy(Effects: ws == "rw" ? ToolEffect.All : null) { Override = true, Workspace = ws };
                exitPlan = ws == "rw";
            }
            else if (string.Equals(key, CapabilityRegistry.AgentGrantsKey, StringComparison.OrdinalIgnoreCase))
            {
                var grants = string.IsNullOrWhiteSpace(raw) || raw.Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? AgentGrants.All
                    : Enum.TryParse<AgentGrants>(raw, ignoreCase: true, out var g) ? (ident.Permissions.Grants | g) : AgentGrants.All;
                patch = new TeamPolicy(Grants: grants) { Override = true };
            }
            else if (string.Equals(key, CapabilityRegistry.AgentEdgesKey, StringComparison.OrdinalIgnoreCase))
            {
                var edges = string.IsNullOrWhiteSpace(raw) || raw.Equals("all", StringComparison.OrdinalIgnoreCase)
                    ? AgentEdges.All
                    : Enum.TryParse<AgentEdges>(raw, ignoreCase: true, out var e) ? (ident.Permissions.Edges | e) : AgentEdges.All;
                patch = new TeamPolicy(Edges: edges) { Override = true };
            }
            else if (FuFuCode.Core.Security.SecurityPolicyKeys.TryParseModelGrantKey(key, out var flag))
            {
                var enable = string.IsNullOrWhiteSpace(raw) || !raw.Equals("false", StringComparison.OrdinalIgnoreCase);
                var nextGrants = enable ? (ident.Permissions.ModelGrants | flag) : (ident.Permissions.ModelGrants & ~flag);
                patch = new TeamPolicy(ModelGrants: nextGrants) { Override = true };
            }
            else if (key.StartsWith("fumo.dispatch.", StringComparison.OrdinalIgnoreCase))
            {
                patch = BuildDispatchElevationPatch(key, raw)
                    ?? throw new ArgumentException($"不支持通过成员提权修改派发策略 '{key}'。");
            }
            else
            {
                return null;
            }

            updated = ApplyPolicy(member, patch, human: true, parent, launch: _services.Launches.Of(sessionId));
            Save(Replace(team, updated), "policy");
        }
        if (_hub.FindLive(sessionId) is { } liveSession)
            liveSession.ApplyLabmemPolicyOverride(updated, syncMode, exitPlan);
        return new("elev", key, ElevationDecisionScope.Session, true, $"已为当前成员热升级 '{key}'。");
    }

    private static TeamPolicy? BuildDispatchElevationPatch(string key, string raw)
    {
        static bool ParseBoolDefaultTrue(string text, string k) =>
            string.IsNullOrWhiteSpace(text) || FuFuCode.Core.Security.SecurityPolicyKeys.ParseBool(text, k);

        return key.ToLowerInvariant() switch
        {
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchEnabled =>
                new TeamPolicy(Enabled: ParseBoolDefaultTrue(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchWorkspaces =>
                new TeamPolicy(Workspaces: string.IsNullOrWhiteSpace(raw)
                    ? MemberWorkspaceFlags.All
                    : FuFuCode.Core.Security.SecurityPolicyKeys.ParseWorkspaces(raw)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchEffects =>
                new TeamPolicy(Effects: string.IsNullOrWhiteSpace(raw)
                    ? ToolEffect.All
                    : FuFuCode.Core.Security.SecurityPolicyKeys.ParseEffects(raw)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchMaxConcurrency =>
                new TeamPolicy(MaxConcurrency: FuFuCode.Core.Security.SecurityPolicyKeys.ParseOptionalPositiveInt(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchMaxDepth =>
                new TeamPolicy(MaxDepth: FuFuCode.Core.Security.SecurityPolicyKeys.ParseOptionalNonNegativeInt(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchMaxBatchSize =>
                new TeamPolicy(MaxBatchSize: FuFuCode.Core.Security.SecurityPolicyKeys.ParseOptionalPositiveInt(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchMaxTurns =>
                new TeamPolicy(MaxTurnsCeiling: FuFuCode.Core.Security.SecurityPolicyKeys.ParseOptionalPositiveInt(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowAttach =>
                new TeamPolicy(AllowAttach: ParseBoolDefaultTrue(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowModelOverride =>
                new TeamPolicy(AllowModelOverride: ParseBoolDefaultTrue(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchDefaultModel =>
                new TeamPolicy(DefaultModel: string.IsNullOrWhiteSpace(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : raw) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchDefaultEffort =>
                new TeamPolicy(DefaultEffort: string.IsNullOrWhiteSpace(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase) ? null : raw) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowedModels =>
                new TeamPolicy(AllowedModels: FuFuCode.Core.Security.SecurityPolicyKeys.ParseAllowedModels(raw)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowSkills =>
                new TeamPolicy(AllowSkills: ParseBoolDefaultTrue(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowMcp =>
                new TeamPolicy(AllowMcp: ParseBoolDefaultTrue(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowScripts =>
                new TeamPolicy(AllowScripts: ParseBoolDefaultTrue(raw, key)) { Override = true },
            FuFuCode.Core.Security.SecurityPolicyKeys.DispatchAllowExtensions =>
                new TeamPolicy(AllowExtensions: ParseBoolDefaultTrue(raw, key)) { Override = true },
            _ => null
        };
    }

    internal void SyncHumanModeOverride(string sessionId, ApprovalLevel approval)
    {
        lock (_gate)
        {
            if (_shutdown.IsCancellationRequested || _store.ForMember(sessionId) is not { } team) return;
            var member = team.Members.FirstOrDefault(m => m.Id == sessionId);
            if (member == null || IsTerminated(member) || member.Identity?.Permissions.Approval == approval) return;
            var parent = member.OperatorId is { } op ? Member(team, op) : null;
            var updated = ApplyPolicy(member, new TeamPolicy(Approval: approval) { Override = true },
                human: true, parent: parent, launch: _services.Launches.Of(sessionId));
            Save(Replace(team, updated), "policy");
        }
    }

    internal async Task<TeamResult> PolicyAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        if (command.Policy is not { } patch || !HasPolicyChanges(patch)) throw new ArgumentException("缺少 policy 字段。");
        var id = Require(command.MemberId);
        var resolvedPolicyTeam = Resolve(command.TeamId, actor);
        using (await AcquireTeamScopeAsync("team:" + resolvedPolicyTeam.Id, token).ConfigureAwait(false))
        {
            var team = Resolve(command.TeamId, actor);
            var target = Member(team, id);
            if (actor != null && (target.OperatorId == null || !MemberIdentity(target).OperatorChain.Contains(actor)))
                throw new UnauthorizedAccessException("模型只能调整下属成员的权限。");
            var members = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
            if (team.Members.Count(m => m.OperatorId == null) != 1)
                throw new UnauthorizedAccessException("无法确定唯一的团队根身份。");
            foreach (var m in team.Members)
            {
                var identity = MemberIdentity(m);
                if (identity.TeamId != team.Id) throw new UnauthorizedAccessException("成员身份与团队不匹配。");
                if (m.OperatorId == null) continue;
                if (!members.TryGetValue(m.OperatorId, out var issuer)) throw new UnauthorizedAccessException("成员缺失上级身份。");
                IssuerOf(identity, issuer);
            }

            // 仅调整团队预算时直接热更新，不要求全队停工。
            if (actor == null && patch.TokenBudget != null && !patch.Override &&
                patch with { TokenBudget = null } == new TeamPolicy())
            {
                lock (_gate)
                {
                    team = Get(team.Id);
                    var budget = patch.TokenBudget is > 0 ? patch.TokenBudget : null;
                    team = Save(team with { TokenBudget = budget }, "policy");
                    return new([View(team, null)], Policy: Issued(Member(team, id)));
                }
            }

            // 人类显式 override：允许直接对活跃或空闲成员热生效，不要求整棵子树停机。
            if (actor == null && patch.Override)
            {
                var settings = new SecurityPolicyStore(_services.Manager.Layout.Root).Current;
                TeamMember updatedTarget;
                TeamSnapshot saved;
                lock (_gate)
                {
                    team = Get(team.Id);
                    var currentTarget = Member(team, id);
                    if (IsTerminated(currentTarget))
                        throw new InvalidOperationException("成员已结束，不能调整权限。");
                    var parent = currentTarget.OperatorId is { } op ? Member(team, op) : null;
                    updatedTarget = ApplyPolicy(currentTarget, patch, human: true, parent, settings, _services.Launches.Of(id), plan: false);
                    team = Replace(team, updatedTarget);
                    if (patch.TokenBudget is { } budget)
                        team = team with { TokenBudget = budget > 0 ? budget : null };
                    token.ThrowIfCancellationRequested();
                    saved = Save(team, "policy");
                }
                if (_hub.FindLive(id) is { } liveSession)
                    liveSession.ApplyLabmemPolicyOverride(updatedTarget, syncMode: patch.Approval != null,
                        exitPlan: patch.Approval == ApprovalLevel.Full || patch.Workspace == "rw" || patch.Effects == ToolEffect.All);
                return new([View(saved, null)], Policy: Issued(updatedTarget));
            }

            // The creation gate fixes the subtree until the journal and every idle binding have switched together.
            var ids = team.Members.Where(m => m.Id == id || m.Identity!.OperatorChain.Contains(id))
                .OrderBy(m => m.Identity!.OperatorChain.Count).Select(m => m.Id).ToArray();
            return await _hub.RebindIdleAsync(ids, false, live =>
            {
                var settings = new SecurityPolicyStore(_services.Manager.Layout.Root).Current;
                lock (_gate)
                {
                    team = Get(team.Id);
                    if (actor != null && IsTerminated(Member(team, actor)))
                        throw new UnauthorizedAccessException("操作者已结束。");
                    var upper = EffectiveIssuer(team, MemberIdentity(target).OperatorChain, settings);
                    var updated = team.Members.ToDictionary(m => m.Id, StringComparer.Ordinal);
                    foreach (var key in ids)
                    {
                        var m = updated[key];
                        // 保护已由人类显式 override 放宽的子孙节点，避免上级后续普通 team policy 悄悄把其重新压回旧天花板。
                        if (key != id && m.HumanOverridden) continue;
                        if (key == id && m.State != "idle" || Unsettled(m) || m.WaitCall != null || m.WaitingFor != null)
                            throw new InvalidOperationException("只有成员及其下属均空闲时才能调整权限。");
                        var parent = key == id ? upper : updated[m.OperatorId!];
                        updated[key] = EffectivePolicy(m, parent, live.GetValueOrDefault(key), key == id ? patch : new(), actor == null, settings);
                    }
                    team = team with { Members = team.Members.Select(m => updated[m.Id]).ToArray() };
                    if (actor == null && patch.TokenBudget is { } budget)
                        team = team with { TokenBudget = budget > 0 ? budget : null };
                    token.ThrowIfCancellationRequested();
                    team = Save(team, "policy");
                    return new([View(team, actor)], Policy: Issued(Member(team, id)));
                }
            }, token).ConfigureAwait(false);
        }
    }

    private static KernelHost CollaborationHost(HubSession session)
    {
        if (session.Session.Chat is not NativeCSharpChatSession { Host: { Agent: not null, LabmemCapabilities: not null } host })
            throw new UnauthorizedAccessException("该会话没有协作授权。");
        var agent = AgentIdentity.Require(host.ResolveAgent == null ? host.Agent : host.ResolveAgent(), session.Info.Id);
        return host with { Agent = agent };
    }

    // MemberId is the existing ordinary session; OtherId optionally selects its operator (default: caller or root).
    internal async Task<TeamResult> AttachAsync(TeamCommand command, string? actor, CancellationToken token)
    {
        var id = Require(command.MemberId);
        var resolvedAttachTeam = Resolve(command.TeamId, actor);
        using (await AcquireTeamScopeAsync("team:" + resolvedAttachTeam.Id, token).ConfigureAwait(false))
        {
            var team = Resolve(command.TeamId, actor);
            if (_store.ForMember(id) != null) throw new UnauthorizedAccessException("该会话已在团队内。");
            var ownerId = command.OtherId ?? actor ?? team.Members.Single(m => m.OperatorId == null).Id;
            if (actor != null && ownerId != actor)
                throw new UnauthorizedAccessException("模型只能将已有会话接入自己名下。");
            var owner = Member(team, ownerId);
            if (actor != null && CannotAct(owner))
                throw new UnauthorizedAccessException("操作者已结束，不能接入新成员。");
            var (parent, pin) = await _hub.AcquireAsync(owner.Id, token).ConfigureAwait(false);
            using var lease = pin;
            var host = CollaborationHost(parent);
            var settings = new SecurityPolicyStore(_services.Manager.Layout.Root).Current;
            owner = EffectiveIssuer(team, [owner.Id, .. MemberIdentity(owner).OperatorChain], settings)!;
            var ownerIdentity = MemberIdentity(owner);
            var policy = settings.Dispatch.Intersect(host.EffectiveDispatch).Intersect(ownerIdentity.Permissions.Dispatch);
            if (!policy.Enabled || !policy.AllowAttach || ownerIdentity.TeamId != team.Id)
                throw new UnauthorizedAccessException("当前操作者不允许接入。");
            return await _hub.RebindIdleAsync([id], true, live =>
            {
                var session = live[id];
                var incoming = CollaborationHost(session);
                if (session.Info.ProjectId != parent.Info.ProjectId || incoming.ManagedWorkspace || incoming.Agent!.TeamId != null ||
                    incoming.Agent.MemberId != id || incoming.Dispatch?.AllowAttach != true || _services.Launches.Of(id)?.Execution != null)
                    throw new UnauthorizedAccessException("只能接入同项目且允许接入的普通会话。");
                var mode = command.Workspace ?? owner.Workspace;
                var workspace = MemberWorkspaceExtensions.TryParse(mode) ?? throw new ArgumentException("无效的接入工作区。");
                var readOnly = parent.State.ExecutionMode == "plan" || session.State.ExecutionMode == "plan";
                var dispatch = policy.Intersect(incoming.Dispatch);
                if (!dispatch.Enabled || !dispatch.AllowedWorkspaces.Allows(workspace) ||
                    readOnly && workspace == MemberWorkspace.Rw)
                    throw new UnauthorizedAccessException("接入工作区未获授权。");
                var issuer = ownerIdentity with { Permissions = ownerIdentity.Permissions.Intersect(host.Agent!.Permissions) with
                    { Dispatch = policy, ModelGrants = ownerIdentity.Permissions.ModelGrants & host.GrantCeiling } };
                var identity = issuer.Delegate(id, team.Id, "default", incoming.Agent.Permissions with
                    { Approval = incoming.Permissions.Level, Dispatch = dispatch, ModelGrants = incoming.Agent.Permissions.ModelGrants & incoming.GrantCeiling });
                var delegated = identity.Permissions.Dispatch;
                if (!delegated.IsModelAllowed(session.State.Model ?? "") || !delegated.AllowModelOverride && session.State.Model != parent.State.Model)
                    throw new UnauthorizedAccessException("接入模型未获授权。");
                var attached = new TeamMember(id, session.Info.Name ?? "member", command.Goal ?? team.Goal, "idle", owner.Id,
                    workspace.ToWireName(), Identity: identity, ForkKey: Key(), Project: session.Info.ProjectPath, Tools: owner.Tools, Excluded: owner.Excluded)
                {
                    UsageThrough = ((KernelEventLog)((NativeCSharpChatSession)session.Session.Chat).KernelEvents).Count,
                    Model = session.State.Model,
                    Effort = session.State.ThinkingLevel,
                };
                attached = InitializeMember(attached, owner, identity.Permissions, settings, incoming: incoming.Agent.Permissions);
                attached = ApplyPolicy(attached, command.Policy ?? new(), actor == null, owner, settings, _services.Launches.Of(id), readOnly);
                attached = PrepareView(team, attached, owner, token);
                try
                {
                    lock (_gate)
                    {
                        team = Get(team.Id);
                        if (IsTerminated(Member(team, owner.Id))) throw new UnauthorizedAccessException("操作者已结束。");
                        token.ThrowIfCancellationRequested();
                        team = Save(team with { Members = [.. team.Members, attached], Edges = [.. team.Edges, new(owner.Id, id, "operator")] }, "attach");
                        return new([View(team, actor)], Policy: Issued(attached));
                    }
                }
                catch { TryDestroyFork(attached); throw; }
            }, token).ConfigureAwait(false);
        }
    }
}
