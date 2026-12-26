using global::Fumo;
using global::Fumo.Kernel;
using global::Fumo.Security;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 会话多目录绑定核心回归测试：规格解析、最长前缀匹配、ro/rw 与安全/命令授权、
/// 逻辑分叉读附加目录不物化、CapabilityRegistry 治理锁，以及上下文/约定注入。
/// </summary>
internal static class SessionDirectoriesTests
{
    public static async Task RunAsync(Checks checks)
    {
        TestSpecParsingAndSetSemantics(checks);
        TestSecurityAndCommandGrants(checks);
        await TestToolDispatcherAndLogicalForkAsync(checks);
        TestGovernanceAndLocks(checks);
        await TestContextAndInstructionsInjectionAsync(checks);
    }

    private static void TestSpecParsingAndSetSemantics(Checks checks)
    {
        var root = TestTemp.Create("sdir-set");
        try
        {
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var repoB = Directory.CreateDirectory(Path.Combine(root, "repoB")).FullName;
            var docs = Directory.CreateDirectory(Path.Combine(root, "docs")).FullName;
            var nestedRo = Directory.CreateDirectory(Path.Combine(primary, "frozen")).FullName;

            checks.Check(SessionDirectoryBinding.TryParseSpec(repoB, primary, out var b1, out _) &&
                         b1 is { Access: SessionDirectoryAccess.ReadWrite, Alias: null } &&
                         b1.DisplayName == "repoB",
                "TryParseSpec parses bare path as rw");

            checks.Check(SessionDirectoryBinding.TryParseSpec($"ro:ref={docs}", primary, out var b2, out _) &&
                         b2 is { Access: SessionDirectoryAccess.ReadOnly, Alias: "ref" } &&
                         b2.DisplayName == "ref" &&
                         b2.FormatSpec() == $"ro:ref={docs}",
                "TryParseSpec and FormatSpec round-trip ro:alias=path");

            checks.Check(SessionDirectoryBinding.TryParseSpec("rw:../repoB", primary, out var bRel, out _) &&
                         string.Equals(bRel!.Path, repoB, PlatformFs.PathComparison),
                "TryParseSpec resolves relative path against baseDirectory");

            checks.Check(!SessionDirectoryBinding.TryParseSpec(Path.Combine(root, "missing"), primary, out _, out var missingErr) &&
                         missingErr.Contains("不存在", StringComparison.Ordinal),
                "TryParseSpec rejects nonexistent directory when requireExists=true");

            checks.Check(!SessionDirectoryBinding.IsValidAlias("bad/alias") &&
                         !SessionDirectoryBinding.IsValidAlias("..") &&
                         SessionDirectoryBinding.IsValidAlias("docs-v2"),
                "IsValidAlias validates legal and illegal aliases");

            var set = new SessionDirectorySet(primary);
            var changeCount = 0;
            set.Changed += _ => changeCount++;

            checks.Throws<ArgumentException>(() => set.AddOrUpdate(primary),
                "AddOrUpdate rejects duplicate binding of primary directory");

            // Bind parent directory as ro AND subfolder of primary as ro to test longest-prefix precedence.
            set.AddOrUpdate(root, SessionDirectoryAccess.ReadOnly, "parent");
            set.AddOrUpdate(nestedRo, SessionDirectoryAccess.ReadOnly, "frozen");
            set.AddOrUpdate(repoB, SessionDirectoryAccess.ReadWrite, "repoB");
            checks.Equal(3, changeCount, "Changed fires once per actual mutation");

            // File inside primary wins over ro parent (primary prefix is longer than root).
            var primaryFile = Path.Combine(primary, "code.cs");
            checks.Check(set.TryFindContaining(primaryFile, out var m1, out var isPrimary1) &&
                         isPrimary1 && m1 is null && !set.IsExplicitlyReadOnly(primaryFile),
                "longest prefix: primary beats ro parent directory");

            // File inside primary/frozen hits ro child binding (frozen prefix is longer than primary).
            var frozenFile = Path.Combine(nestedRo, "spec.md");
            checks.Check(set.TryFindContaining(frozenFile, out var m2, out var isPrimary2) &&
                         !isPrimary2 && m2 is { Alias: "frozen", IsReadOnly: true } && set.IsExplicitlyReadOnly(frozenFile),
                "longest prefix: ro child beats primary directory");

            // Sibling outside primary hits ro parent.
            var parentFile = Path.Combine(docs, "guide.md");
            checks.Check(set.IsExplicitlyReadOnly(parentFile),
                "ro parent covers sibling directory not bound separately");

            // Idempotent upsert preserves alias when alias omitted and updates access cleanly.
            var updated = set.AddOrUpdate(repoB, SessionDirectoryAccess.ReadOnly);
            checks.Check(updated.Alias == "repoB" && updated.IsReadOnly,
                "AddOrUpdate updates access while preserving existing alias");
            var beforeNoop = changeCount;
            set.AddOrUpdate(repoB, SessionDirectoryAccess.ReadOnly, "repoB");
            checks.Equal(beforeNoop, changeCount, "identical AddOrUpdate does not emit spurious Changed");

            checks.Check(set.Remove("frozen", out var removed) && removed?.Alias == "frozen",
                "Remove deletes by alias");
            checks.Check(!set.IsExplicitlyReadOnly(frozenFile),
                "removing ro child restores primary writability");
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestSecurityAndCommandGrants(Checks checks)
    {
        var root = TestTemp.Create("sdir-sec");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var rwDir = Directory.CreateDirectory(Path.Combine(root, "rw")).FullName;
            var roDir = Directory.CreateDirectory(Path.Combine(root, "ro")).FullName;
            var worktree = Directory.CreateDirectory(Path.Combine(root, "worktree")).FullName;

            var dirs = new SessionDirectorySet(primary, [
                new SessionDirectoryBinding(rwDir, SessionDirectoryAccess.ReadWrite, "rw"),
                new SessionDirectoryBinding(roDir, SessionDirectoryAccess.ReadOnly, "ro"),
            ]);

            var policyStore = new SecurityPolicyStore(data);
            // Security center disabled by default: ro write protection MUST still hold.
            var eval = new SecurityPolicyEvaluator(policyStore, primary) { SessionDirectories = dirs };
            PureToolCall Call(string tool, object args) => new("t1", tool, JsonSerializer.Serialize(args));

            checks.Equal(SecurityAction.Deny, eval.Evaluate(Call("write_file", new { path = Path.Combine(roDir, "a.txt"), content = "x" })).Action,
                "ro binding denies write_file even when security center is disabled");
            checks.Equal(SecurityAction.Deny, eval.Evaluate(Call("edit_file", new { path = Path.Combine(roDir, "a.txt"), old_string = "a", new_string = "b" })).Action,
                "ro binding denies edit_file even when security center is disabled");
            checks.Equal(SecurityAction.Allow, eval.Evaluate(Call("read_file", new { path = Path.Combine(roDir, "a.txt") })).Action,
                "ro binding allows read");
            checks.Equal(SecurityAction.Allow, eval.Evaluate(Call("write_file", new { path = Path.Combine(rwDir, "a.txt"), content = "x" })).Action,
                "rw binding allows write");

            // Relative FileRules match inside additional bound directories.
            policyStore.Update(s => s with
            {
                Enabled = true,
                FileRules = [new FileSecurityRule(".env", Read: SecurityAction.Allow, Write: SecurityAction.Deny, Delete: SecurityAction.Deny)]
            });
            checks.Equal(SecurityAction.Deny, eval.Evaluate(Call("write_file", new { path = Path.Combine(rwDir, ".env"), content = "x" })).Action,
                "relative FileRules apply inside additional directories");

            // CommandDirectoryGrants automatically covers bound additional directories.
            var grants = new CommandDirectoryGrants { SessionDirectories = dirs };
            checks.Check(grants.Covers(rwDir) && grants.Covers(Path.Combine(roDir, "sub")),
                "CommandDirectoryGrants covers bound additional directories and subdirectories");
            checks.Check(!grants.Covers(worktree),
                "CommandDirectoryGrants does not cover unbound directories");

            // Managed worktree allows read of bound additional directories while keeping writes inside worktree.
            var wtEval = new SecurityPolicyEvaluator(new SecurityPolicyStore(Path.Combine(root, "data2")), primary)
            {
                ManagedWorkspaceRoot = worktree,
                SessionDirectories = dirs,
            };
            checks.Equal(SecurityAction.Allow, wtEval.Evaluate(Call("read_file", new { path = Path.Combine(roDir, "readme.md") })).Action,
                "managed worktree allows reading inherited additional directories");
            checks.Equal(SecurityAction.Deny, wtEval.Evaluate(Call("write_file", new { path = Path.Combine(rwDir, "out.txt"), content = "x" })).Action,
                "managed worktree denies writing outside worktree even to rw additional dir");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task TestToolDispatcherAndLogicalForkAsync(Checks checks)
    {
        var root = TestTemp.Create("sdir-tools");
        try
        {
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var rwDir = Directory.CreateDirectory(Path.Combine(root, "rw")).FullName;
            var roDir = Directory.CreateDirectory(Path.Combine(root, "ro")).FullName;
            File.WriteAllText(Path.Combine(primary, "seed.txt"), "primary-seed\n");
            var roFile = Path.Combine(roDir, "ref.txt");
            File.WriteAllText(roFile, "reference-only\n");

            var dirs = new SessionDirectorySet(primary, [
                new SessionDirectoryBinding(rwDir, SessionDirectoryAccess.ReadWrite, "rw"),
                new SessionDirectoryBinding(roDir, SessionDirectoryAccess.ReadOnly, "ro"),
            ]);

            var dispatcher = new ProductionToolDispatcher(primary) { SessionDirectories = dirs };

            var roWrite = await dispatcher.DispatchAsync(new PureToolCall("c1", "write_file",
                JsonSerializer.Serialize(new { path = Path.Combine(roDir, "blocked.txt"), content = "nope" })));
            checks.Check(!roWrite.Success && roWrite.Content.Contains("只读", StringComparison.Ordinal),
                "ProductionToolDispatcher rejects write_file in ro directory");

            var rwTarget = Path.Combine(rwDir, "ok.txt");
            var rwWrite = await dispatcher.DispatchAsync(new PureToolCall("c2", "write_file",
                JsonSerializer.Serialize(new { path = rwTarget, content = "written" })));
            checks.Check(rwWrite.Success && File.ReadAllText(rwTarget) == "written",
                "ProductionToolDispatcher allows write_file in rw directory");

            // Logical fork: reading a file in an additional bound dir MUST NOT materialize the primary logical fork.
            var storage = Path.Combine(root, "branch-store");
            var branch = WorkspaceBranch.Open(storage, primary, "logical-sdir");
            if (branch.Backend == CheckpointBackends.Refs)
            {
                using var lease = branch.ForkLogical("reader");
                var logicalRoot = lease.Root;
                lease.Dispose();
                var logicalTools = new ProductionToolDispatcher(logicalRoot)
                {
                    SessionDirectories = dirs,
                    LogicalLeaseFactory = () => WorkspaceBranch.Open(storage, primary, "logical-sdir", initialize: false).Resume("reader"),
                    SecurityEvaluator = new SecurityPolicyEvaluator(new SecurityPolicyStore(Path.Combine(root, "data")), primary)
                    {
                        ManagedWorkspaceRoot = logicalRoot,
                        SessionDirectories = dirs,
                    }
                };
                var readRes = await logicalTools.DispatchAsync(new PureToolCall("c3", "read_file",
                    JsonSerializer.Serialize(new { path = roFile })));
                checks.Check(readRes.Success && readRes.Content.Contains("reference-only", StringComparison.Ordinal),
                    "logical fork reads file from bound additional directory");
                checks.Check(!Path.Exists(logicalRoot),
                    "reading bound additional directory does NOT materialize primary logical fork");
                using var after = branch.Resume("reader");
                checks.Check(after.IsLogical, "logical lease stays logical after reading additional dir");
                after.Destroy();
            }
        }
        finally { TestTemp.Delete(root); }
    }

    private static void TestGovernanceAndLocks(Checks checks)
    {
        var root = TestTemp.Create("sdir-gov");
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var extraA = Directory.CreateDirectory(Path.Combine(root, "extraA")).FullName;
            var extraB = Directory.CreateDirectory(Path.Combine(root, "extraB")).FullName;

            var settingsStore = new AppSettingsStore(new AppDataLayout(data));
            var securityStore = new SecurityPolicyStore(data);
            var dirs = new SessionDirectorySet(primary);
            var host = new KernelHost(primary, primary)
            {
                Agent = new AgentIdentity("root", "team"),
                SessionDirectories = dirs,
            };
            var lockStore = new PermissionLockStore(data, primary);
            var gov = new PermissionCatalogService(settingsStore, securityStore, host, primary, locks: lockStore, sessionDirectories: dirs);

            var entries = gov.ListEntries();
            checks.Check(entries.Any(e => e.Key == "session.directories" && !e.Locked),
                "session.directories is exposed and unlocked by default");
            var instrEntry = entries.FirstOrDefault(e => e.Key == SettingKeys.FumoAdditionalDirInstructions);
            checks.Check(instrEntry is not null && instrEntry.Value is true && !instrEntry.Locked,
                "fumo.additional-dir-instructions is exposed, defaults to true, and is unlocked");

            // Model adds via +spec, updates via array, removes via -alias.
            var rAdd = gov.SetValue("session.directories", JsonSerializer.SerializeToElement($"+ro:a={extraA}"), human: false);
            checks.Check(rAdd.Success && dirs.Snapshot().Count == 1 && dirs.Snapshot()[0] is { Alias: "a", IsReadOnly: true },
                "model can add ro additional dir via +spec");

            var rReplace = gov.SetValue("session.directories", JsonSerializer.SerializeToElement(new[] { extraA, $"b={extraB}" }), human: false);
            checks.Check(rReplace.Success && dirs.Snapshot().Count == 2 && !dirs.Snapshot()[0].IsReadOnly,
                "model can replace directory list via JSON array");

            var rRem = gov.SetValue("session.directories", JsonSerializer.SerializeToElement("-b"), human: false);
            checks.Check(rRem.Success && dirs.Snapshot().Count == 1,
                "model can remove directory via -alias");

            // Lock session.directories -> model blocked, human allowed.
            lockStore.SetHumanLocked("session.directories", true);
            var rBlocked = gov.SetValue("session.directories", JsonSerializer.SerializeToElement($"+{extraB}"), human: false);
            checks.Check(!rBlocked.Success && dirs.Snapshot().Count == 1,
                "locked session.directories blocks model SetValue");

            var rHuman = gov.SetValue("session.directories", JsonSerializer.SerializeToElement($"+{extraB}"), human: true);
            checks.Check(rHuman.Success && dirs.Snapshot().Count == 2,
                "human can still mutate locked session.directories");

            // Toggle fumo.additional-dir-instructions.
            var rToggle = gov.SetValue(SettingKeys.FumoAdditionalDirInstructions, JsonSerializer.SerializeToElement(false), human: false);
            checks.Check(rToggle.Success && settingsStore.Current.Fumo?.LoadAdditionalDirectoryInstructions == false,
                "model toggles fumo.additional-dir-instructions cleanly");
        }
        finally { TestTemp.Delete(root); }
    }

    private static async Task TestContextAndInstructionsInjectionAsync(Checks checks)
    {
        var root = TestTemp.Create("sdir-ctx");
        try
        {
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName;
            File.WriteAllText(Path.Combine(extra, "AGENTS.md"), "# Extra Agents\nEXTRA_DIR_AGENT_MARKER_42");
            var extraRulesDir = Directory.CreateDirectory(Path.Combine(extra, ".fumo", "rules")).FullName;
            File.WriteAllText(Path.Combine(extraRulesDir, "style.md"), "EXTRA_RULE_MARKER_99");

            var dirs = new SessionDirectorySet(primary);
            var loadExtraInstructions = true;
            var engine = new PureCSharpAgentEngine(modelClient: new CapturingTextClient("ok"));
            await using var session = new NativeCSharpChatSession(
                engine,
                "sdir-ctx-1",
                "m",
                workspaceRoot: primary,
                sessionDirectories: dirs,
                loadAdditionalDirInstructions: () => loadExtraInstructions);

            async Task SendTurnAsync(string prompt)
            {
                var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnEvent(object? _, SessionEvent e) { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); }
                session.Event += OnEvent;
                try
                {
                    await session.SendAsync(prompt);
                    await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
                }
                finally { session.Event -= OnEvent; }
            }

            // Turn 1: no additional directories -> single-root workspace text & no extra instructions note.
            await SendTurnAsync("turn1");
            var hist1 = engine.GetState().History!;
            var notes1 = hist1.Where(NativeCSharpChatSession.IsContextDeltaNote).Select(m => m.Content).ToArray();
            checks.Check(notes1.Any(n => n.Contains($"【工作区】\n当前工作区根目录：{primary}", StringComparison.Ordinal)) &&
                         !notes1.Any(n => n.Contains("【附加目录约定】", StringComparison.Ordinal)),
                "single-root session emits compact 【工作区】 and zero 【附加目录约定】");

            // Turn 2: bind extra dir -> next turn emits multi-dir 【工作区】 and 【附加目录约定】 with AGENTS.md & .fumo/rules.
            dirs.AddOrUpdate(extra, SessionDirectoryAccess.ReadOnly, "extra");
            await SendTurnAsync("turn2");
            var hist2 = engine.GetState().History!;
            var notes2 = hist2.Where(NativeCSharpChatSession.IsContextDeltaNote).Select(m => m.Content).ToArray();
            checks.Check(notes2.Any(n => n.Contains("已绑定附加目录", StringComparison.Ordinal) && n.Contains($"- [extra] {extra} (ro)", StringComparison.Ordinal)),
                "binding extra dir emits structured multi-dir 【工作区】 delta note");
            checks.Check(notes2.Any(n => n.Contains("【附加目录约定", StringComparison.Ordinal) &&
                                         n.Contains("EXTRA_DIR_AGENT_MARKER_42", StringComparison.Ordinal) &&
                                         n.Contains("EXTRA_RULE_MARKER_99", StringComparison.Ordinal)),
                "binding extra dir auto-loads AGENTS.md and .fumo/rules/*.md into 【附加目录约定】");

            // Turn 3: disable fumo.additional-dir-instructions -> 【附加目录约定】 removed on next turn.
            loadExtraInstructions = false;
            await SendTurnAsync("turn3");
            var hist3 = engine.GetState().History!;
            var lastNote = hist3.Where(NativeCSharpChatSession.IsContextDeltaNote).Last().Content;
            checks.Check(lastNote.Contains("【附加目录约定", StringComparison.Ordinal) &&
                         lastNote.Contains("已移除", StringComparison.Ordinal),
                "disabling loadAdditionalDirInstructions emits removal delta for 【附加目录约定】");
        }
        finally { TestTemp.Delete(root); }
    }
}
