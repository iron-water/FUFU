using System.Text.Json;
using Fumo;
using Fumo.Kernel;
using Fumo.Security;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;

namespace FuFuCode.Host.Tests;

internal static class ProjectRelocationTests
{
    private static readonly JsonSerializerOptions ViewJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static async Task RunAsync()
    {
        await TestInPlaceRelocateAndResumeAsync();
        TestAbsorbEmptyTargetAndMerge();
        await TestLiveFumoHostAndCliAsync();
        TestCliOptionsAndHelpContract();
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException("ProjectRelocationTests failed: " + message);
    }

    private static async Task TestInPlaceRelocateAndResumeAsync()
    {
        var root = Fixture.NewRoot("proj-reloc-inplace");
        try
        {
            var layout = new AppDataLayout(Path.Combine(root, "data"));
            layout.EnsureCreated();
            var oldDir = Directory.CreateDirectory(Path.Combine(root, "FuFuReFS")).FullName;
            var newDir = Path.Combine(root, "Starry");
            var otherDir = Directory.CreateDirectory(Path.Combine(root, "OtherRepo")).FullName;

            var manager = new PersistentSessionManager(layout);
            var store = manager.Metadata;
            manager.SetProjectTrustDecision(oldDir, ProjectTrustDecision.Trust);

            await using (var s1 = await manager.CreateAsync(oldDir, "老会话一"))
            {
                store.SetDraft(s1.Session.Id, "未发送的草稿");
                // 故意预先绑定 newDir 作为附加目录，验证迁移后自动去重且不留自绑定。
                Directory.CreateDirectory(newDir);
                store.AddSessionDirectory(s1.Session.Id, new SessionDirectoryBinding(newDir, SessionDirectoryAccess.ReadWrite, "self-dup"));
                Directory.Delete(newDir);
            }

            // 另一个项目的会话把 oldDir 绑为附加目录，验证跨项目引用同步更新。
            var otherProject = store.GetOrCreateProject(otherDir);
            var otherSession = store.CreateSession(otherProject, "跨项目会话");
            store.AddSessionDirectory(otherSession.Id, new SessionDirectoryBinding(oldDir, SessionDirectoryAccess.ReadOnly, "refs-lib"));

            // 写入 app.recentProjects 与 security.json。
            store.SetPreference("app.recentProjects", JsonSerializer.Serialize(new[] { oldDir, otherDir }));
            var securityStore = new SecurityPolicyStore(layout.Root);
            securityStore.Update(s => s with
            {
                ProjectModelGrants = new Dictionary<string, ModelGrant>(StringComparer.OrdinalIgnoreCase)
                {
                    [oldDir] = ModelGrant.SessionScripts | ModelGrant.SaveProject,
                    [otherDir] = ModelGrant.Parameters
                },
                WritableRoots = [oldDir, otherDir]
            });

            var oldProject = store.TryGetProjectByPathWithoutExistence(oldDir)!;
            var oldSessions = store.ListSessions(oldProject.Id);
            Assert(oldSessions.Count == 1, "seeded 1 direct session");
            var sessionId = oldSessions[0].Id;

            // 造出三类工作区检查点库（FuFuReFS v3 / 旧 refs / ShadowGit）与一个托管分叉视图元数据 JSON。
            var oldRefsV3 = WorkspaceRelocation.RefsV3StorePathFor(oldDir, layout.Root);
            Directory.CreateDirectory(oldRefsV3);
            File.WriteAllText(Path.Combine(oldRefsV3, "manifest.txt"), "refs-v3-ok");

            var oldLegacyRefs = WorkspaceRelocation.LegacyRefsStorePathFor(oldDir, layout.Root);
            Directory.CreateDirectory(oldLegacyRefs);
            File.WriteAllText(Path.Combine(oldLegacyRefs, "legacy.txt"), "legacy-ok");

            var oldShadowGit = ShadowGitHistory.RepositoryPath(oldDir, layout.Root);
            Directory.CreateDirectory(oldShadowGit);
            File.WriteAllText(Path.Combine(oldShadowGit, "HEAD"), "ref: refs/heads/main\n");

            var pool = WorkspacePool.For(layout.Root);
            Directory.CreateDirectory(pool.Views);
            var viewPath = Path.Combine(pool.Views, "abcdef1234.json");
            var viewDir = Path.Combine(pool.Views, "abcdef1234");
            var viewRecord = new WorkspaceRecord(
                new WorkspaceIdentity(oldDir, oldProject.Id, "deadbeef", "task-1", viewDir),
                "team",
                "git-worktree",
                oldDir,
                oldRefsV3,
                new WorkspaceMaterialization(Path.Combine(viewDir, ".git")),
                [],
                Ready: true)
            {
                HistoryStoreKey = Path.GetFileName(oldRefsV3)
            };
            File.WriteAllText(viewPath, JsonSerializer.Serialize(viewRecord, ViewJsonOptions));

            // 模拟用户在磁盘上把目录从 FuFuReFS 改名为 Starry。
            Directory.Move(oldDir, newDir);

            // 盘点列表应准确识别缺失项目、检查点与跨项目引用。
            var inventory = ProjectRelocation.ListProjects(layout, store);
            var oldEntry = inventory.First(p => p.Id == oldProject.Id);
            Assert(!oldEntry.ExistsOnDisk && oldEntry.SessionCount == 1 && oldEntry.AdditionalDirectoryRefCount == 1 &&
                   oldEntry.HasRefsCheckpoints && oldEntry.HasShadowGitCheckpoints &&
                   oldEntry.TrustDecision == ProjectTrustDecision.Trust,
                "inventory detects missing dir, session count, additional dir ref, checkpoints, and trust");

            // 1) DryRun 绝不改动任何数据库或磁盘文件。
            var dry = ProjectRelocation.Relocate(layout, oldDir, newDir, new ProjectRelocationOptions(DryRun: true), store);
            Assert(dry.DryRun && dry.Mode == ProjectRelocationMode.InPlace && dry.SessionsCount == 1 &&
                   dry.AdditionalDirectoryBindingsUpdated == 1 && dry.RecentProjectsUpdated &&
                   dry.TrustPreserved && dry.SecurityPolicyUpdated &&
                   dry.Workspace.RefsV3Status == CheckpointStoreMoveStatus.WouldMove &&
                   dry.Workspace.LegacyRefsStatus == CheckpointStoreMoveStatus.WouldMove &&
                   dry.Workspace.ShadowGitStatus == CheckpointStoreMoveStatus.WouldMove &&
                   dry.Workspace.ForkViewsUpdated == 1,
                "dry-run predicts every affected component accurately");
            Assert(store.TryGetProjectByPathWithoutExistence(oldDir) is not null &&
                   store.TryGetProjectByPathWithoutExistence(newDir) is null &&
                   Directory.Exists(oldRefsV3) && Directory.Exists(oldShadowGit),
                "dry-run leaves database and disk untouched");

            // 2) 正式执行无损重定位。
            var relocated = ProjectRelocation.Relocate(layout, oldDir, newDir, new ProjectRelocationOptions(), store);
            Assert(!relocated.DryRun && relocated.Mode == ProjectRelocationMode.InPlace &&
                   relocated.OldProjectId == oldProject.Id && relocated.EffectiveProjectId == oldProject.Id &&
                   relocated.AdditionalDirectoryBindingsUpdated == 1 && relocated.RecentProjectsUpdated &&
                   relocated.TrustPreserved && relocated.SecurityPolicyUpdated &&
                   relocated.Workspace.RefsV3Status == CheckpointStoreMoveStatus.Moved &&
                   relocated.Workspace.LegacyRefsStatus == CheckpointStoreMoveStatus.Moved &&
                   relocated.Workspace.ShadowGitStatus == CheckpointStoreMoveStatus.Moved &&
                   relocated.Workspace.ForkViewsUpdated == 1,
                "in-place relocation succeeds and reports all updates");

            // 验证 DB、marker、草稿、信任、最近项目、附加目录、安全策略、检查点库与分叉视图元数据。
            var normNewDir = AppDataLayout.NormalizeProjectPath(newDir);
            var updatedProj = store.TryGetProjectByPathWithoutExistence(newDir);
            Assert(updatedProj is not null && updatedProj.Id == oldProject.Id, "project row points to newDir with same ID");
            Assert(store.TryGetProjectByPathWithoutExistence(oldDir) is null, "old path no longer registered");
            Assert(store.GetDraft(sessionId) == "未发送的草稿", "session draft preserved");
            Assert(manager.GetProjectTrustStatus(newDir).Decision == ProjectTrustDecision.Trust, "project trust preserved");

            var markerJson = File.ReadAllText(SessionAdoption.MarkerPath(layout, oldProject.Id));
            Assert(markerJson.Contains("Starry", StringComparison.OrdinalIgnoreCase) &&
                   !markerJson.Contains("FuFuReFS", StringComparison.OrdinalIgnoreCase),
                "project.json marker updated to newDir");

            var recent = JsonSerializer.Deserialize<string[]>(store.GetPreference("app.recentProjects")!)!;
            Assert(recent.Length == 2 && string.Equals(recent[0], normNewDir, StringComparison.OrdinalIgnoreCase),
                "app.recentProjects updated to newDir");

            var otherDirsAfter = store.ListSessionDirectories(otherSession.Id);
            Assert(otherDirsAfter.Count == 1 &&
                   string.Equals(otherDirsAfter[0].Path, normNewDir, StringComparison.OrdinalIgnoreCase) &&
                   otherDirsAfter[0].Alias == "refs-lib" && otherDirsAfter[0].IsReadOnly,
                "cross-project additional directory binding repointed with alias & access preserved");

            var ownDirsAfter = store.ListSessionDirectories(sessionId);
            Assert(ownDirsAfter.Count == 0, "redundant self-binding to newDir automatically pruned");

            var newSecurity = new SecurityPolicyStore(layout.Root).Current;
            Assert(newSecurity.ProjectModelGrants.TryGetValue(normNewDir, out var grant) &&
                   grant == (ModelGrant.SessionScripts | ModelGrant.SaveProject) &&
                   !newSecurity.ProjectModelGrants.ContainsKey(oldDir) &&
                   newSecurity.WritableRoots.Any(r => string.Equals(r, normNewDir, StringComparison.OrdinalIgnoreCase)) &&
                   !newSecurity.WritableRoots.Any(r => string.Equals(r, oldDir, StringComparison.OrdinalIgnoreCase)),
                "security.json ProjectModelGrants and WritableRoots repointed");

            var newRefsV3 = WorkspaceRelocation.RefsV3StorePathFor(newDir, layout.Root);
            var newLegacyRefs = WorkspaceRelocation.LegacyRefsStorePathFor(newDir, layout.Root);
            var newShadowGit = ShadowGitHistory.RepositoryPath(newDir, layout.Root);
            Assert(File.ReadAllText(Path.Combine(newRefsV3, "manifest.txt")) == "refs-v3-ok" && !Directory.Exists(oldRefsV3),
                "FuFuReFS v3 checkpoint store moved to new hash");
            Assert(File.ReadAllText(Path.Combine(newLegacyRefs, "legacy.txt")) == "legacy-ok" && !Directory.Exists(oldLegacyRefs),
                "legacy refs checkpoint store moved to new hash");
            Assert(File.ReadAllText(Path.Combine(newShadowGit, "HEAD")).Contains("main", StringComparison.Ordinal) && !Directory.Exists(oldShadowGit),
                "ShadowGit checkpoint store moved to new UPPERCASE hash");

            var updatedView = JsonSerializer.Deserialize<WorkspaceRecord>(File.ReadAllText(viewPath), ViewJsonOptions)!;
            Assert(string.Equals(updatedView.Identity.ProjectPath, normNewDir, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(updatedView.Repository, normNewDir, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(updatedView.SourceGit, newRefsV3, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(updatedView.HistoryStoreKey, Path.GetFileName(newRefsV3), StringComparison.OrdinalIgnoreCase),
                "fork view metadata JSON rewritten cleanly");

            // 验证 SessionAdoption.Reconcile 不会复活旧路径。
            SessionAdoption.Reconcile(layout, store);
            Assert(store.TryGetProjectByPathWithoutExistence(oldDir) is null &&
                   store.ListSessions(oldProject.Id).Count == 1,
                "SessionAdoption.Reconcile stays idempotent after relocation");

            // 端到端续接老会话！
            await using var resumed = await manager.ResumeAsync(sessionId);
            Assert(string.Equals(resumed.Project.Path, normNewDir, StringComparison.OrdinalIgnoreCase),
                "relocated session resumes cleanly against newDir");
        }
        finally { Fixture.TryDelete(root); }
    }

    private static void TestAbsorbEmptyTargetAndMerge()
    {
        var root = Fixture.NewRoot("proj-reloc-merge");
        try
        {
            var layout = new AppDataLayout(Path.Combine(root, "data"));
            layout.EnsureCreated();
            var store = new DesktopMetadataStore(layout);

            // --- Case A: 目标路径已有 0 会话空占位 -> 自动吸收，无需 --merge ---
            var oldA = Directory.CreateDirectory(Path.Combine(root, "OldA")).FullName;
            var newA = Directory.CreateDirectory(Path.Combine(root, "NewA")).FullName;
            var projOldA = store.GetOrCreateProject(oldA);
            store.CreateSession(projOldA, "旧会话 A1");
            store.SetPreference(ProjectTrustState.PreferenceKey(projOldA.Id), "trust");
            SessionAdoption.WriteMarker(layout, projOldA.Id, oldA, required: true);

            // 模拟用户先在新目录打开了一次空 FuFuCode，留下 0 会话占位行和 marker。
            var projEmptyNewA = store.GetOrCreateProject(newA);
            SessionAdoption.WriteMarker(layout, projEmptyNewA.Id, newA, required: true);
            Directory.Delete(oldA);

            var absorbed = ProjectRelocation.Relocate(layout, oldA, newA, new ProjectRelocationOptions(Merge: false), store);
            Assert(absorbed.Mode == ProjectRelocationMode.AbsorbEmptyTarget &&
                   absorbed.EffectiveProjectId == projOldA.Id &&
                   store.ListSessions(projOldA.Id).Count == 1 &&
                   store.GetPreference(ProjectTrustState.PreferenceKey(projOldA.Id)) == "trust" &&
                   !Directory.Exists(layout.ProjectSessionsDirectory(projEmptyNewA.Id)),
                "empty target placeholder auto-absorbed, sessions & trust preserved, stale placeholder dir cleaned");

            // --- Case B: 目标路径已有会话 -> 默认拒绝；显式 --merge 搬移会话文件、伴随资产与子分叉归属 ---
            var oldB = Directory.CreateDirectory(Path.Combine(root, "OldB")).FullName;
            var newB = Directory.CreateDirectory(Path.Combine(root, "NewB")).FullName;
            var projOldB = store.GetOrCreateProject(oldB);
            var projNewB = store.GetOrCreateProject(newB);

            var sessOldB = store.CreateSession(projOldB, "旧项目 B 会话");
            var oldFile = NativeSessionFactory.SessionFilePath(layout, projOldB.Id, sessOldB.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(oldFile)!);
            File.WriteAllText(oldFile, $"{{\"type\":\"session\",\"id\":\"{sessOldB.Id}\"}}\n");
            Directory.CreateDirectory(oldFile + ".assets");
            File.WriteAllText(Path.Combine(oldFile + ".assets", "img.txt"), "img-bytes");
            File.WriteAllText(oldFile + ".subagents.json", "[]");
            store.UpdateSessionFile(sessOldB.Id, oldFile);
            SessionAdoption.WriteMarker(layout, projOldB.Id, oldB, required: true);

            var sessNewB = store.CreateSession(projNewB, "目标项目 B 现有会话");
            var newFile = NativeSessionFactory.SessionFilePath(layout, projNewB.Id, sessNewB.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(newFile)!);
            File.WriteAllText(newFile, $"{{\"type\":\"session\",\"id\":\"{sessNewB.Id}\"}}\n");
            store.UpdateSessionFile(sessNewB.Id, newFile);
            SessionAdoption.WriteMarker(layout, projNewB.Id, newB, required: true);

            // 给 OldB 挂一个子分叉视图项目。
            var forkDir = Directory.CreateDirectory(Path.Combine(root, "fork-view-b")).FullName;
            var forkProj = store.GetOrCreateProject(forkDir);
            BindForkSource(layout, forkProj.Id, projOldB.Id);
            var sessForkB = store.CreateSession(forkProj, "分叉子会话");

            // 同时给 OldB 与 NewB 建 FuFuReFS 检查点库，验证冲突时不覆盖目标且发出警告。
            var oldBCp = WorkspaceRelocation.RefsV3StorePathFor(oldB, layout.Root);
            var newBCp = WorkspaceRelocation.RefsV3StorePathFor(newB, layout.Root);
            Directory.CreateDirectory(oldBCp);
            File.WriteAllText(Path.Combine(oldBCp, "sentinel.txt"), "old-cp");
            Directory.CreateDirectory(newBCp);
            File.WriteAllText(Path.Combine(newBCp, "sentinel.txt"), "new-cp-keep");

            // 默认无 --merge 必须拒绝。
            var refused = false;
            try { ProjectRelocation.Relocate(layout, oldB, newB, new ProjectRelocationOptions(Merge: false), store); }
            catch (InvalidOperationException ex) when (ex.Message.Contains("--merge", StringComparison.Ordinal)) { refused = true; }
            Assert(refused, "relocation refuses non-empty target without --merge");

            // 显式 --merge 执行合并。
            var merged = ProjectRelocation.Relocate(layout, oldB, newB, new ProjectRelocationOptions(Merge: true), store);
            Assert(merged.Mode == ProjectRelocationMode.MergeIntoTarget &&
                   merged.OldProjectId == projOldB.Id &&
                   merged.EffectiveProjectId == projNewB.Id &&
                   merged.SessionFilesMoved == 3 &&
                   merged.ForkProjectsUpdated == 1 &&
                   merged.Workspace.RefsV3Status == CheckpointStoreMoveStatus.SkippedConflict &&
                   merged.Warnings.Count > 0,
                "merge mode moves session file + companion assets/subagents, repoints fork, skips conflicting checkpoint store with warning");

            var movedFile = NativeSessionFactory.SessionFilePath(layout, projNewB.Id, sessOldB.Id);
            Assert(File.Exists(movedFile) &&
                   File.ReadAllText(Path.Combine(movedFile + ".assets", "img.txt")) == "img-bytes" &&
                   File.Exists(movedFile + ".subagents.json"),
                "session jsonl, .assets dir, and .subagents.json moved cleanly under target project");
            Assert(store.GetSession(sessOldB.Id).ProjectId == projNewB.Id &&
                   string.Equals(store.GetSession(sessOldB.Id).FilePath, Path.GetFullPath(movedFile), StringComparison.OrdinalIgnoreCase),
                "merged session DB record points to target project & moved file");
            Assert(ReadForkSource(layout, forkProj.Id) == projNewB.Id &&
                   store.BelongsToProject(forkProj.Id, newB),
                "child fork project source_id repointed to target project");
            Assert(File.ReadAllText(Path.Combine(newBCp, "sentinel.txt")) == "new-cp-keep" &&
                   Directory.Exists(oldBCp),
                "conflicting checkpoint store never overwrites target and preserves source");
            Assert(!Directory.Exists(layout.ProjectSessionsDirectory(projOldB.Id)),
                "emptied old project session directory cleaned up");

            SessionAdoption.Reconcile(layout, store);
            var afterList = store.ListSessions(projNewB.Id);
            Assert(afterList.Count == 3 && afterList.Any(s => s.Id == sessForkB.Id),
                "target project owns both direct sessions + child fork session after Reconcile");
        }
        finally { Fixture.TryDelete(root); }
    }

    private static void BindForkSource(AppDataLayout layout, string forkProjectId, string sourceProjectId)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = layout.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE projects SET source_id = $source WHERE id = $id";
        cmd.Parameters.AddWithValue("$source", sourceProjectId);
        cmd.Parameters.AddWithValue("$id", forkProjectId);
        cmd.ExecuteNonQuery();
    }

    private static string? ReadForkSource(AppDataLayout layout, string forkProjectId)
    {
        using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = layout.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source_id FROM projects WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", forkProjectId);
        return cmd.ExecuteScalar() as string;
    }

    private static async Task TestLiveFumoHostAndCliAsync()
    {
        await using var fixture = await Fixture.CreateAsync();
        var oldDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "LiveOld")).FullName;
        var newDir = Path.Combine(fixture.Root, "LiveNew");

        string sessionId;
        var client = new RemoteHostClient(fixture.RemoteOptions("reloc-client"));

        await using (var opened = await RemoteSession.CreateAsync(
            fixture.RemoteOptions("fui-live"),
            new HostCreateArgs(oldDir, Name: "宿主活会话", Trust: true)))
        {
            sessionId = opened.Id;

            var list = await client.ListProjectsAsync();
            Assert(list.Any(p => string.Equals(p.Path, AppDataLayout.NormalizeProjectPath(oldDir), StringComparison.OrdinalIgnoreCase) && p.SessionCount == 1),
                "host.project.list reports live registered project");

            // 订阅中且目标目录尚未改名到位：DryRun 应成功并给出“客户端订阅”和“目标目录尚不存在”预检提示，正式执行应拒绝！
            var dryWhileOpen = await client.RelocateProjectAsync(new HostProjectRelocateArgs(oldDir, newDir, DryRun: true));
            Assert(dryWhileOpen.DryRun &&
                   dryWhileOpen.Warnings.Any(w => w.Contains("客户端订阅", StringComparison.Ordinal)) &&
                   dryWhileOpen.Warnings.Any(w => w.Contains("尚不存在", StringComparison.Ordinal)),
                "live host dry-run works before rename and warns about both subscribed session and missing target dir");

            var refusedMissingTarget = false;
            try { await client.RelocateProjectAsync(new HostProjectRelocateArgs(oldDir, newDir, DryRun: false)); }
            catch (HostRequestException ex) when (ex.Error.Contains("不存在", StringComparison.Ordinal)) { refusedMissingTarget = true; }
            Assert(refusedMissingTarget, "live host refuses non-dry-run when target directory does not exist yet");

            Directory.CreateDirectory(newDir);
            var refusedWhileOpen = false;
            try { await client.RelocateProjectAsync(new HostProjectRelocateArgs(oldDir, newDir, DryRun: false)); }
            catch (HostRequestException ex) when (ex.Error.Contains("客户端订阅", StringComparison.Ordinal)) { refusedWhileOpen = true; }
            Assert(refusedWhileOpen, "live host refuses relocation while a client is subscribed");
            Directory.Delete(newDir);
        }

        // 客户端断开后，会话在 SessionHub._live 里仍处于 0 订阅空闲驻留态（IdleGrace = 5min）。
        // 重命名目录，然后通过 CLI 走运行中的 FumoHost 完成 list --missing、--dry-run 与正式迁移！
        Directory.Move(oldDir, newDir);

        var listOut = new StringWriter();
        var listOpts = CliOptions.Parse(["projects", "list", "--missing", "--json", "--app-data", fixture.Layout.Root]);
        Assert(await CliProjectCommands.RunAsync(listOpts, listOut, CancellationToken.None) == 0, "CLI projects list --missing succeeded");
        var missingList = JsonSerializer.Deserialize<ProjectInventoryEntry[]>(listOut.ToString(), HostProtocol.Json)!;
        Assert(missingList.Any(p => string.Equals(p.Path, AppDataLayout.NormalizePathWithoutExistence(oldDir), StringComparison.OrdinalIgnoreCase)),
            "CLI projects list --missing finds renamed project via running host");

        // DryRun 不应对宿主自持空闲会话误报“被其他进程占用”警告。
        var dryOut = new StringWriter();
        var dryOpts = CliOptions.Parse(["projects", "relocate", oldDir, newDir, "--dry-run", "--json", "--app-data", fixture.Layout.Root]);
        Assert(await CliProjectCommands.RunAsync(dryOpts, dryOut, CancellationToken.None) == 0, "CLI dry-run succeeded");
        var dryResult = JsonSerializer.Deserialize<ProjectRelocationResult>(dryOut.ToString(), HostProtocol.Json)!;
        Assert(dryResult.DryRun && dryResult.Warnings.Count == 0,
            "live host dry-run produces zero spurious lease warnings for host-owned idle session");

        // 正式通过 CLI -> FumoHost 迁移，宿主应自动卸载空闲会话并重定位成功。
        var relocOut = new StringWriter();
        var relocOpts = CliOptions.Parse(["projects", "relocate", oldDir, newDir, "--json", "--app-data", fixture.Layout.Root]);
        Assert(await CliProjectCommands.RunAsync(relocOpts, relocOut, CancellationToken.None) == 0, "CLI relocate succeeded");
        var relocResult = JsonSerializer.Deserialize<ProjectRelocationResult>(relocOut.ToString(), HostProtocol.Json)!;
        Assert(!relocResult.DryRun && relocResult.Mode == ProjectRelocationMode.InPlace && relocResult.SessionsCount == 1,
            "CLI relocate routed through live FumoHost and succeeded");

        // 在同一个活 FumoHost 上立即重新订阅该老会话 ID，验证无损续接且 ProjectPath 已变为 newDir！
        await using var reopened = await RemoteSession.OpenAsync(fixture.RemoteOptions("fui-after"), sessionId);
        Assert(string.Equals(reopened.Info.ProjectPath, AppDataLayout.NormalizeProjectPath(newDir), StringComparison.OrdinalIgnoreCase),
            "reopening relocated session on same live FumoHost binds to newDir");
    }

    private static void TestCliOptionsAndHelpContract()
    {
        var opts1 = CliOptions.Parse(["projects", "relocate", "C:\\Old", "C:\\New", "--merge", "--dry-run", "--json"]);
        Assert(opts1.Command == "projects" && opts1.Json &&
               opts1.Arguments.SequenceEqual(["relocate", "C:\\Old", "C:\\New", "--merge", "--dry-run"]),
            "CliOptions parses projects relocate flags");

        var opts2 = CliOptions.Parse(["project", "list", "--missing"]);
        Assert(opts2.Command == "project" && opts2.Arguments.SequenceEqual(["list", "--missing"]),
            "CliOptions recognizes 'project' alias");

        var zhHelp = CliHelp.RenderTopic("projects", CliHelp.Zh);
        var enHelp = CliHelp.RenderTopic("project", CliHelp.En);
        Assert(zhHelp.Contains("relocate", StringComparison.Ordinal) && zhHelp.Contains("--dry-run", StringComparison.Ordinal),
            "CliHelp renders Chinese projects topic");
        Assert(enHelp.Contains("Relocate", StringComparison.OrdinalIgnoreCase) && enHelp.Contains("--merge", StringComparison.Ordinal),
            "CliHelp renders English project alias topic");
    }
}
