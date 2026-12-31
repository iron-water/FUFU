using global::Fumo;
using global::Fumo.Kernel;
using global::Fumo.Security;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.Fumo.Tests;

internal static class ElevationTests
{
    public static async Task RunAsync(Checks checks)
    {
        TestAskUserParsing(checks);
        TestModelGrantElevationScopesAndReplay(checks);
        TestLockedAndBoundedElevationAndNewerSelfLock(checks);
        TestSubordinateCeilingAndAntiSpoof(checks);
        TestSessionScopeValueOverrideAndRevoke(checks);
        TestBrowserSetValueAtomicPatch(checks);
        TestCapabilityRegistryIncludesHumanSettings(checks);
        await TestMcpTrustProjectConfigAndSessionOverrideAsync(checks);
        TestProjectTrustedPersistenceAndDefaultGrantTrue(checks);
        TestBrowserExternalEnabledAndExtHonestScopes(checks);
        await TestSurfaceControllerSessionElevationAsync(checks);
    }

    private static void TestAskUserParsing(Checks checks)
    {
        // Elevations-only request (no questions) is valid
        const string validJson = """
            {
              "elevations": [
                {
                  "key": "fumo.model-grant.saveproject",
                  "action": "grant",
                  "reason": "持久化项目级 MCP 配置",
                  "suggestedScope": "project"
                }
              ]
            }
            """;
        checks.Check(ProductionToolDispatcher.TryParseAskUserRequest(validJson, out var req, out var err),
            $"ask_user elevations-only parses cleanly ({err})");
        checks.Equal(1, req?.Elevations?.Count ?? 0, "parsed 1 elevation item");
        checks.Equal(0, req?.Questions.Count ?? -1, "questions can be omitted when elevations present");
        checks.Equal("fumo.model-grant.saveproject", req!.Elevations![0].Key, "elevation key preserved");

        // Reject invalid action / missing key / empty both
        checks.Check(!ProductionToolDispatcher.TryParseAskUserRequest("{}", out _, out _),
            "empty ask_user request rejected");
        checks.Check(!ProductionToolDispatcher.TryParseAskUserRequest(
                """{"elevations":[{"key":"fumo.command-timeout","action":"destroy"}]}""", out _, out _),
            "invalid elevation action rejected");
        checks.Check(!ProductionToolDispatcher.TryParseAskUserRequest(
                """{"elevations":[{"action":"grant"}]}""", out _, out _),
            "missing elevation key rejected");
    }

    private static void TestModelGrantElevationScopesAndReplay(Checks checks)
    {
        var root = TestTemp.Create("elev-grants");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.Defaults });
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("root", "team")
            };
            var authority = new ModelAuthority(
                () => securityStore.Current.GrantsFor(project),
                ModelGrant.All,
                () => host.Agent,
                sessionElevations.GetElevatedModelGrants);
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            checks.Check(!authority.Effective.HasFlag(ModelGrant.SaveProject), "precondition: SaveProject denied under Defaults");

            // Demand error mentions exact key and ask_user elevations
            string demandMsg = "";
            try { authority.Demand(ModelGrant.SaveProject | ModelGrant.SaveGlobal); }
            catch (UnauthorizedAccessException ex) { demandMsg = ex.Message; }
            checks.Check(demandMsg.Contains("SaveProject", StringComparison.Ordinal) &&
                         demandMsg.Contains("SaveGlobal", StringComparison.Ordinal) &&
                         demandMsg.Contains("fumo.model-grant.saveproject", StringComparison.Ordinal) &&
                         demandMsg.Contains("ask_user", StringComparison.Ordinal),
                $"ModelAuthority.Demand guides ask_user elevation cleanly: {demandMsg}");

            // 1. Deny leaves denied
            var prepSp = gov.PrepareElevation("e1", "fumo.model-grant.saveproject", "grant", "true", null, "保存 MCP", "project");
            checks.Check(prepSp.Supported && prepSp.AllowedScopes.Contains("session") &&
                         prepSp.AllowedScopes.Contains("project") && prepSp.AllowedScopes.Contains("global"),
                "root session SaveProject elevation offers session/project/global scopes");
            var denyRes = gov.ApplyHumanElevation(prepSp, ElevationDecisionScope.Deny);
            checks.Check(!denyRes.Applied && denyRes.Decision == ElevationDecisionScope.Deny && !authority.Effective.HasFlag(ModelGrant.SaveProject),
                "Deny leaves SaveProject denied");

            // 2. Session grant does NOT mutate security.json and survives event replay
            var sesRes = gov.ApplyHumanElevation(prepSp, ElevationDecisionScope.Session);
            checks.Check(sesRes.Applied && authority.Effective.HasFlag(ModelGrant.SaveProject),
                "Session elevation immediately grants SaveProject in ModelAuthority");
            checks.Check(!securityStore.Current.GrantsFor(project).HasFlag(ModelGrant.SaveProject),
                "Session elevation does NOT mutate security.json");

            var replayedLog = new KernelEventLog();
            replayedLog.Bind(eventLogPath);
            var replayedElevations = new SessionElevationTracker(replayedLog);
            checks.Check(replayedElevations.GetElevatedModelGrants().HasFlag(ModelGrant.SaveProject),
                "Session elevation survives KernelEventLog replay");

            // 3. Project grant writes ProjectModelGrants[projectRoot]
            var prepSg = gov.PrepareElevation("e2", "fumo.model-grant.saveglobal", "grant", "true", null, "保存全局 MCP", "project");
            var projRes = gov.ApplyHumanElevation(prepSg, ElevationDecisionScope.Project);
            checks.Check(projRes.Applied && securityStore.Current.GrantsFor(project).HasFlag(ModelGrant.SaveGlobal),
                "Project elevation writes ProjectModelGrants for project root");
            checks.Check(!securityStore.Current.ModelGrants.HasFlag(ModelGrant.SaveGlobal),
                "Project elevation does not alter global ModelGrants");

            // 4. Global grant unlocks locks.json and enables global ModelGrants
            lockStore.SetHumanLocked("fumo.model-grant.timeout", true);
            var prepTo = gov.PrepareElevation("e3", "fumo.model-grant.timeout", "grant", "true", null, "调整超时", "global");
            var globRes = gov.ApplyHumanElevation(prepTo, ElevationDecisionScope.Global);
            checks.Check(globRes.Applied &&
                         !lockStore.IsLocked("fumo.model-grant.timeout") &&
                         securityStore.Current.ModelGrants.HasFlag(ModelGrant.Timeout),
                "Global elevation unlocks locks.json and sets global ModelGrants");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestLockedAndBoundedElevationAndNewerSelfLock(Checks checks)
    {
        var root = TestTemp.Create("elev-locks");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.Defaults });
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("root", "team")
            };
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            // Global lock on fumo.command-timeout -> session unlock overrides temporarily
            var bound30To60 = JsonDocument.Parse("""{"minimum":30,"maximum":60}""").RootElement.Clone();
            lockStore.SetHuman("fumo.command-timeout", new LockSpec(PermissionLockState.Bounded, bound30To60));

            var blockedBefore = gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(120), human: false);
            checks.Check(!blockedBefore.Success && blockedBefore.Message.Contains("ask_user", StringComparison.Ordinal),
                $"Bounded rejection points to ask_user elevations: {blockedBefore.Message}");

            var widenPrep = gov.PrepareElevation("w1", "fumo.command-timeout", "widen", "120", "30..180", "运行长构建", "session");
            var widenRes = gov.ApplyHumanElevation(widenPrep, ElevationDecisionScope.Session);
            checks.Check(widenRes.Applied, $"Session widen applied: {widenRes.Message}");
            checks.Check(lockStore.Resolve("fumo.command-timeout").IsBounded, "Global bound remains untouched on disk");

            // Now a strictly newer model self-lock (Sequence >) must take precedence again!
            sessionLocks.AppendModelLock("fumo.command-timeout", PermissionLockState.Locked, null);
            var blockedAfterSelfLock = gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(120), human: false);
            checks.Check(!blockedAfterSelfLock.Success, "Strictly newer model self-lock supersedes earlier session elevation");

            // Global widen updates locks.json bound directly
            var globalWiden = gov.ApplyHumanElevation(widenPrep, ElevationDecisionScope.Global);
            checks.Check(globalWiden.Applied, $"Global widen applied: {globalWiden.Message}");
            var globalRes = lockStore.Resolve("fumo.command-timeout");
            checks.Check(globalRes.IsBounded && globalRes.Bound is { } gb &&
                         PermissionLockBound.Allows(gb, JsonSerializer.SerializeToElement(120)),
                "Global widen updates locks.json to allow 120");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestSubordinateCeilingAndAntiSpoof(Checks checks)
    {
        var root = TestTemp.Create("elev-sub");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.Defaults });
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project)
            {
                Agent = new AgentIdentity("worker-1", "team")
                {
                    OperatorChain = ["root"],
                    Permissions = AgentPermissions.UnrestrictedTemplate with
                    {
                        ModelGrants = ModelGrant.SessionScripts
                    }
                }
            };
            var authority = new ModelAuthority(
                () => securityStore.Current.GrantsFor(project),
                ModelGrant.All,
                () => host.Agent,
                sessionElevations.GetElevatedModelGrants);
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            // Subordinate CAN request session-only elevation (global/project still forbidden!)
            var subGrant = gov.PrepareElevation("s1", "fumo.model-grant.saveproject", "grant", "true", null, "本会话临时授权", "global");
            checks.Check(subGrant.Supported && subGrant.AllowedScopes.SequenceEqual(["deny", "session"]),
                "subordinate SaveProject elevation is supported for session-only scope (no global/project)");
            var subGlobalApply = gov.ApplyHumanElevation(subGrant, ElevationDecisionScope.Global);
            checks.Check(!subGlobalApply.Applied && !authority.Effective.HasFlag(ModelGrant.SaveProject),
                "subordinate SaveProject global elevation is still refused at apply time");
            var subSessionApply = gov.ApplyHumanElevation(subGrant, ElevationDecisionScope.Session);
            checks.Check(subSessionApply.Applied && authority.Effective.HasFlag(ModelGrant.SaveProject) &&
                         !securityStore.Current.GrantsFor(project).HasFlag(ModelGrant.SaveProject),
                "subordinate SaveProject session elevation grants in-session without mutating security.json");

            // Subordinate CAN request session-only elevation for approval, workspace, and effects
            var subApp = gov.PrepareElevation("s2", "session.approval", "grant", "Full", null, "临时批准", "session");
            checks.Check(subApp.Supported && subApp.AllowedScopes.SequenceEqual(["deny", "session"]),
                "subordinate unlocked session.approval offers only deny/session");
            var subWs = gov.PrepareElevation("s3", CapabilityRegistry.AgentWorkspace, "grant", "rw", null, "升级可写", "session");
            var subEff = gov.PrepareElevation("s4", CapabilityRegistry.AgentEffects, "grant", "Read, Write", null, "允许写入", "session");
            checks.Check(subWs.Supported && subWs.AllowedScopes.SequenceEqual(["deny", "session"]) &&
                         subEff.Supported && subEff.AllowedScopes.SequenceEqual(["deny", "session"]),
                "subordinate agent.workspace and agent.effects support session-only ask_user elevation");

            // project.trusted is now a first-class lockable & elevatable permission entry
            var projTrustPrep = gov.PrepareElevation("pt1", CapabilityRegistry.ProjectTrusted, "grant", "true", null, "信任项目", "project");
            checks.Check(projTrustPrep.Supported, "project.trusted is elevatable via ask_user");

            // Anti-spoof: composite fumo.model-grants and unknown rejected
            checks.Check(!gov.PrepareElevation("bad1", "fumo.model-grants", "grant", "all", null, null, "global").Supported,
                "composite fumo.model-grants rejected");
            checks.Check(!gov.PrepareElevation("bad3", "nonexistent.perm", "grant", "true", null, null, "global").Supported,
                "unknown permission key rejected");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestSessionScopeValueOverrideAndRevoke(Checks checks)
    {
        var root = TestTemp.Create("elev-session-override");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.Defaults });
            var lockStore = new PermissionLockStore(data, project);
            var eventLogPath = Path.Combine(data, "events.jsonl");
            var eventLog = new KernelEventLog();
            eventLog.Bind(eventLogPath);
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project) { Agent = new AgentIdentity("root", "team") };
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            var originalTimeout = (settingsStore.Current.Fumo ?? new FumoSettings()).CommandTimeoutSeconds;
            var setRes = gov.SetValue("fumo.command-timeout", JsonSerializer.SerializeToElement(45), human: true, scope: "session");
            checks.Check(setRes.Success, $"session-scope SetValue succeeds: {setRes.Message}");
            checks.Equal(originalTimeout, (settingsStore.Current.Fumo ?? new FumoSettings()).CommandTimeoutSeconds,
                "session-scope SetValue does NOT mutate global settings.json on disk");
            checks.Check(gov.FindEntry("fumo.command-timeout")?.Value?.ToString() == "45" &&
                         gov.ListSessionOverrides().Any(o => o.Key == "fumo.command-timeout"),
                "session-scope value override appears in FindEntry and ListSessionOverrides");

            // Replay restores session value override
            var replayedLog = new KernelEventLog();
            replayedLog.Bind(eventLogPath);
            var replayedElev = new SessionElevationTracker(replayedLog);
            checks.Check(replayedElev.GetSessionValue("fumo.command-timeout") is { } replayedVal &&
                         replayedVal.GetInt32() == 45,
                "session-scope value override survives KernelEventLog replay");

            // Human revoke restores original value cleanly
            var revokeRes = gov.RevokeSessionOverride("fumo.command-timeout");
            checks.Check(revokeRes.Success &&
                         gov.ListSessionOverrides().Count == 0 &&
                         gov.FindEntry("fumo.command-timeout")?.Value?.ToString() == originalTimeout.ToString(),
                "RevokeSessionOverride restores original global value cleanly");

            // Human proactive session unlock on locked key
            lockStore.SetHumanLocked("fumo.native-web-search", true);
            checks.Check(!gov.SetValue("fumo.native-web-search", JsonSerializer.SerializeToElement(false), human: false).Success,
                "locked key blocks AI before human session unlock");
            var unlockRes = gov.ApplyHumanSessionOverride("fumo.native-web-search", "unlock");
            checks.Check(unlockRes.Success && lockStore.IsLocked("fumo.native-web-search"),
                "human session unlock leaves global locks.json untouched");
            checks.Check(gov.SetValue("fumo.native-web-search", JsonSerializer.SerializeToElement(false), human: false, scope: "session").Success,
                "after human session unlock, AI can mutate in session scope");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestBrowserSetValueAtomicPatch(Checks checks)
    {
        var root = TestTemp.Create("elev-browser");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var browserPath = Path.Combine(data, "browser-settings.json");
            File.WriteAllText(browserPath, """{"version":1,"browserUseEnabled":false,"userAgent":"KeepMe/1.0","allowedSites":[{"host":"example.com","permission":"allow"}]}""");

            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.Defaults });
            var lockStore = new PermissionLockStore(data, project);
            var gov = new PermissionCatalogService(settingsStore, securityStore, null, project, locks: lockStore);

            var r = gov.SetValue(CapabilityRegistry.BrowserEnabled, JsonSerializer.SerializeToElement(true), human: true);
            checks.Check(r.Success, $"browser.enabled SetValue succeeds: {r.Message}");

            var doc = JsonNode.Parse(File.ReadAllText(browserPath))!.AsObject();
            checks.Equal(true, doc["browserUseEnabled"]!.GetValue<bool>(), "browserUseEnabled updated");
            checks.Equal("KeepMe/1.0", doc["userAgent"]!.GetValue<string>(), "unrelated userAgent preserved");
            checks.Equal(1, doc["allowedSites"]!.AsArray().Count, "unrelated allowedSites preserved");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestCapabilityRegistryIncludesHumanSettings(Checks checks)
    {
        checks.Check(CapabilityRegistry.TryResolve("notifications.completion-policy", out var notif) && !notif.ModelExposed && !notif.Lockable,
            "App notifications setting registered as pure-human");
        checks.Check(CapabilityRegistry.TryResolve("fui.theme", out var fuiTheme) && !fuiTheme.ModelExposed && !fuiTheme.Lockable && fuiTheme.Ui?.Page is null,
            "FUI theme registered as pure-human with null App page");
        checks.Check(CapabilityRegistry.TryResolve("fui.key.settings", out var fuiKey) && !fuiKey.ModelExposed && !fuiKey.Lockable,
            "FUI keybinding registered as pure-human");

        // Verify pure-human settings do NOT leak into PermissionCatalogService.ListEntries()
        var root = TestTemp.Create("elev-reg");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var gov = new PermissionCatalogService(new AppSettingsStore(new AppDataLayout(data)), new SecurityPolicyStore(data), null, project);
            var keys = gov.ListEntries().Select(e => e.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            checks.Check(!keys.Contains("fui.theme") && !keys.Contains("notifications.completion-policy"),
                "pure-human settings do not pollute kernel(permissions)");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task TestMcpTrustProjectConfigAndSessionOverrideAsync(Checks checks)
    {
        var root = TestTemp.Create("elev-mcp-trust");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var fakeHome = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;

            checks.Check(CapabilityRegistry.TryResolve(CapabilityRegistry.McpTrustProjectConfig, out var def) &&
                         def.ModelExposed && def.Lockable,
                "mcp.trust-project-config registered as ModelExposed & Lockable");
            checks.Check(CapabilityRegistry.TryCanonicalize("trustProjectConfig") == CapabilityRegistry.McpTrustProjectConfig,
                "trustProjectConfig alias resolves to mcp.trust-project-config");

            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            securityStore.Update(s => s with { ModelGrants = ModelGrant.All });
            var lockStore = new PermissionLockStore(data, project);
            var eventLog = new KernelEventLog();
            eventLog.Bind(Path.Combine(data, "events.jsonl"));
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project) { Agent = new AgentIdentity("root", "team") };

            var projectTrusted = true;
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                projectTrusted: () => projectTrusted,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            // Model cannot unilaterally flip mcp.trust-project-config; refusal guides to ask_user
            var direct = gov.SetValue(CapabilityRegistry.McpTrustProjectConfig, JsonSerializer.SerializeToElement(true), human: false);
            checks.Check(!direct.Success && direct.Message.Contains("ask_user", StringComparison.Ordinal) &&
                         direct.Message.Contains("mcp.trust-project-config", StringComparison.Ordinal),
                $"direct model mutation of mcp.trust-project-config guides to ask_user: {direct.Message}");

            // PrepareElevation supports deny / session / global
            var prep = gov.PrepareElevation("m1", CapabilityRegistry.McpTrustProjectConfig, "grant", null, null, "挂载项目级 MCP", "session");
            checks.Check(prep.Supported &&
                         prep.AllowedScopes.Contains("session") &&
                         prep.AllowedScopes.Contains("global"),
                "mcp.trust-project-config elevation supports session and global scopes");

            // McpManager before elevation rejects project write with explicit mcp.trust-project-config + ask_user guidance
            await using var mcp = McpManager.LoadLive(
                project,
                userHome: fakeHome,
                projectTrusted: gov.EffectiveProjectTrusted,
                trustProjectConfig: () => gov.EffectiveMcpTrustProjectConfig(fakeHome));
            var cfgElem = JsonDocument.Parse("""{"transport":"http","url":"http://127.0.0.1:9999/mcp"}""").RootElement.Clone();
            var parsedCfg = McpConfigLoader.ParseServerElement("demo", cfgElem);
            string? blockedMsg = null;
            try
            {
                await mcp.UpsertServerAsync(parsedCfg, cfgElem, "project");
            }
            catch (UnauthorizedAccessException ex)
            {
                blockedMsg = ex.Message;
            }
            checks.Check(blockedMsg is not null &&
                         blockedMsg.Contains("mcp.trust-project-config", StringComparison.Ordinal) &&
                         blockedMsg.Contains("ask_user", StringComparison.Ordinal),
                $"McpManager refusal names mcp.trust-project-config and ask_user: {blockedMsg}");

            // Human approves in Session scope (with omitted value -> defaults to true!)
            var applied = gov.ApplyHumanElevation(prep, ElevationDecisionScope.Session);
            checks.Check(applied.Applied && gov.EffectiveMcpTrustProjectConfig(fakeHome),
                $"session elevation enables mcp.trust-project-config even when value omitted: {applied.Message}");
            checks.Check(!File.Exists(McpConfigLoader.UserConfigPath(fakeHome)),
                "session elevation does NOT create or touch ~/.fumo/mcp.json on disk");

            // Live McpManager immediately allows writing project .fumo/mcp.json
            var upserted = await mcp.UpsertServerAsync(parsedCfg, cfgElem, "project");
            checks.Check(File.Exists(McpConfigLoader.ProjectConfigPath(project)) &&
                         upserted.Contains("project:demo", StringComparison.Ordinal),
                $"McpManager immediately persists project server after session elevation: {upserted}");

            // Auto-lock on human tighten for mcp.trust-project-config
            PermissionLockStore.AutoLockOnHumanTighten(lockStore, CapabilityRegistry.McpTrustProjectConfig, true, false);
            checks.Check(lockStore.IsLocked(CapabilityRegistry.McpTrustProjectConfig),
                "human disabling mcp.trust-project-config triggers auto-lock");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestProjectTrustedPersistenceAndDefaultGrantTrue(Checks checks)
    {
        var root = TestTemp.Create("elev-proj-trust-persist");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var persisted = false;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);
            var eventLog = new KernelEventLog();
            eventLog.Bind(Path.Combine(data, "events.jsonl"));
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project) { Agent = new AgentIdentity("root", "team") };

            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                projectTrusted: () => persisted,
                persistProjectTrust: v => persisted = v,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            // First set stale session value false, then approve project-level grant with omitted value
            _ = gov.SetValue(CapabilityRegistry.ProjectTrusted, JsonSerializer.SerializeToElement(false), human: true, scope: "session");
            checks.Check(!gov.EffectiveProjectTrusted(), "session false before project grant");

            var prep = gov.PrepareElevation("pt1", CapabilityRegistry.ProjectTrusted, "grant", null, null, "信任项目", "project");
            var res = gov.ApplyHumanElevation(prep, ElevationDecisionScope.Project);
            checks.Check(res.Applied && persisted && gov.EffectiveProjectTrusted(),
                $"project.trusted project-scope elevation persists and clears stale session override: {res.Message}");

            // NativeSessionFactory.Create wires persistProjectTrust cleanly
            var factoryPersisted = false;
            using var session = (NativeCSharpChatSession)NativeSessionFactory.Create(
                settingsStore, "s-trust", project,
                persistFilePath: Path.Combine(data, "s-trust.jsonl"),
                projectTrusted: () => factoryPersisted,
                persistProjectTrust: v => factoryPersisted = v);
            var fPrep = session.Governance!.PrepareElevation("pt2", CapabilityRegistry.ProjectTrusted, "grant", "true", null, "信任", "project");
            var fRes = session.Governance.ApplyHumanElevation(fPrep, ElevationDecisionScope.Project);
            checks.Check(fRes.Applied && factoryPersisted,
                $"NativeSessionFactory wires persistProjectTrust end-to-end: {fRes.Message}");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestBrowserExternalEnabledAndExtHonestScopes(Checks checks)
    {
        var root = TestTemp.Create("elev-browser-ext");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);
            var eventLog = new KernelEventLog();
            eventLog.Bind(Path.Combine(data, "events.jsonl"));
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project) { Agent = new AgentIdentity("root", "team") };
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            var duplicateKeys = CapabilityRegistry.StaticEntries
                .GroupBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .ToArray();
            checks.Check(duplicateKeys.Length == 0,
                $"CapabilityRegistry.StaticEntries has no duplicate keys: [{string.Join(", ", duplicateKeys)}]");

            checks.Check(CapabilityRegistry.TryResolve(CapabilityRegistry.BrowserExternalEnabled, out var bDef) &&
                         bDef.ModelExposed && bDef.Lockable &&
                         CapabilityRegistry.TryCanonicalize("externalBrowserEnabled") == CapabilityRegistry.BrowserExternalEnabled,
                "browser.external-enabled registered with externalBrowserEnabled alias");

            // Session elevation enables EffectiveBrowserBool without touching disk
            var bPrep = gov.PrepareElevation("b1", CapabilityRegistry.BrowserExternalEnabled, "grant", null, null, "启用外部浏览器桥", "session");
            var bSess = gov.ApplyHumanElevation(bPrep, ElevationDecisionScope.Session);
            checks.Check(bSess.Applied && gov.EffectiveBrowserBool(CapabilityRegistry.BrowserExternalEnabled, false),
                $"session elevation enables browser.external-enabled: {bSess.Message}");
            checks.Check(!File.Exists(Path.Combine(data, "browser-settings.json")),
                "session browser.external-enabled elevation does not write browser-settings.json");

            // Global elevation writes browser-settings.json and clears stale session override
            var bGlob = gov.ApplyHumanElevation(bPrep, ElevationDecisionScope.Global);
            checks.Check(bGlob.Applied && File.Exists(Path.Combine(data, "browser-settings.json")),
                $"global elevation writes browser-settings.json: {bGlob.Message}");
            var doc = JsonNode.Parse(File.ReadAllText(Path.Combine(data, "browser-settings.json")))!.AsObject();
            checks.Equal(true, doc["externalBrowserEnabled"]!.GetValue<bool>(), "externalBrowserEnabled persisted as true");

            // ext.<id> elevation honestly restricts to global scope (no silent session no-op)
            var extPrep = gov.PrepareElevation("x1", "ext.agent.browser-use", "grant", "true", null, "启用扩展", "session");
            checks.Check(extPrep.Supported &&
                         extPrep.AllowedScopes.SequenceEqual(["deny", "global"]) &&
                         extPrep.SuggestedScope == "global",
                "ext.<id> elevation honestly exposes global scope only");

            // Subordinate ext.<id> elevation clearly directs to fumo.dispatch.allow-extensions
            var subHost = new KernelHost(project, project) { Agent = new AgentIdentity("sub", "team") { OperatorChain = ["root"] } };
            var subGov = new PermissionCatalogService(
                settingsStore, securityStore, subHost, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);
            var subExtPrep = subGov.PrepareElevation("x2", "ext.agent.browser-use", "grant", "true", null, "启用扩展", "session");
            checks.Check(!subExtPrep.Supported &&
                         (subExtPrep.UnsupportedReason?.Contains("fumo.dispatch.allow-extensions", StringComparison.Ordinal) ?? false),
                "subordinate ext.<id> directs to fumo.dispatch.allow-extensions");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task TestSurfaceControllerSessionElevationAsync(Checks checks)
    {
        var root = TestTemp.Create("elev-surface");
        try
        {
            var project = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var lockStore = new PermissionLockStore(data, project);
            var eventLog = new KernelEventLog();
            eventLog.Bind(Path.Combine(data, "events.jsonl"));
            var sessionLocks = new SessionLockTracker(eventLog);
            var sessionElevations = new SessionElevationTracker(eventLog);
            var host = new KernelHost(project, project) { Agent = new AgentIdentity("root", "team") };
            var gov = new PermissionCatalogService(
                settingsStore, securityStore, host, project,
                locks: lockStore, sessionLocks: sessionLocks, sessionElevations: sessionElevations);

            var surfaceStore = new FuFuCode.Core.Surfaces.SurfaceStore(data);
            FuFuCode.Core.Surfaces.SurfaceControlsFile.Update(data, c => c with { SidebarControl = FuFuCode.Core.Surfaces.SurfaceControlConfig.SidebarReadOnly });
            lockStore.SetHumanLocked(CapabilityRegistry.UiSidebarControl, true);

            var controller = new FuFuCode.Core.Surfaces.LocalSurfaceController(
                surfaceStore,
                lockStore,
                gov.EffectiveProjectTrusted,
                controlsProvider: gov.EffectiveSurfaceControls,
                lockResolver: gov.ResolveEffectiveLock);

            var ctx = new FuFuCode.Core.Surfaces.SurfaceEvalContext("s1", project);
            var cmd = new FuFuCode.Core.Surfaces.SurfaceCommand { Action = "layout", TabId = "sessions", Visible = true };
            var blocked = await controller.ExecuteAsync(cmd, ctx, isModelCall: true);
            checks.Check(!blocked.Success && blocked.Message.Contains("ask_user", StringComparison.Ordinal),
                $"LocalSurfaceController rejects readonly layout with ask_user hint: {blocked.Message}");

            var prep = gov.PrepareElevation("ui1", CapabilityRegistry.UiSidebarControl, "grant", "full", null, "调整侧栏", "session");
            var applied = gov.ApplyHumanElevation(prep, ElevationDecisionScope.Session);
            checks.Check(applied.Applied, $"session ui.sidebar.control elevation succeeds: {applied.Message}");

            var allowed = await controller.ExecuteAsync(cmd, ctx, isModelCall: true);
            checks.Check(allowed.Success, $"LocalSurfaceController honors session ui.sidebar.control elevation: {allowed.Message}");
            checks.Equal(FuFuCode.Core.Surfaces.SurfaceControlConfig.SidebarReadOnly,
                FuFuCode.Core.Surfaces.SurfaceControlsFile.Load(data).SidebarControl,
                "disk surfaces.json SidebarControl remains readonly after session elevation");
        }
        finally { TestTemp.Delete(root); }
    }
}
