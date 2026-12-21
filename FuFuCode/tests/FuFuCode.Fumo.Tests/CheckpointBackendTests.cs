using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

internal static class CheckpointBackendTests
{
    public static async Task RunAsync(Checks check)
    {
        const string variable = CheckpointBackends.EnvironmentVariable;
        var previous = Environment.GetEnvironmentVariable(variable);
        var temp = TestTemp.Create("checkpoint-backends");
        try
        {
            Environment.SetEnvironmentVariable(variable, null);
            var root = Directory.CreateDirectory(Path.Combine(temp, "work")).FullName;
            var data = Path.Combine(temp, "data");
            File.WriteAllText(Path.Combine(root, "sample.txt"), "baseline");
            CheckpointBackends.HistorySetup Open(string? mode = null, string? checkpoint = null, string? storage = null) =>
                CheckpointBackends.Create(root, root, storage ?? data, "on", null, null,
                    backendOverride: mode, currentCheckpoint: checkpoint);

            var expectedDefault = CheckpointBackends.IsRefsSupported ? CheckpointBackend.Refs : CheckpointBackend.ShadowGit;
            var expectedDefaultName = CheckpointBackends.IsRefsSupported ? "refs" : "shadow-git";
            check.Check(CheckpointBackends.Default == expectedDefaultName &&
                CheckpointBackends.TryParse(" ", out var parsed, out _) && parsed == expectedDefault &&
                CheckpointBackends.Resolve(root, root, null, out var notice) == expectedDefault && notice is null,
                "未配置时默认后端符合当前平台（Windows=refs，Linux 3.0=shadow-git）");
            var disabled = CheckpointBackends.Create(root, root, data, "off", null, null);
            var disabledGit = CheckpointBackends.Create(root, root, data, "on", "off", null,
                currentCheckpoint: new string('a', 40));
            check.Check(disabled.History is null && disabled.UnavailableReason != null &&
                disabledGit is { History: null, Backend: "shadow-git", Notice: null } && !Directory.Exists(data),
                "检查点关闭时仍保留原后端且不初始化任何历史库");

            // Store 的 Auto 模式仅在 Windows 启用；Linux 3.0 暂时只支持影子 Git。
            var hasStore = CheckpointBackends.IsRefsSupported &&
                typeof(CheckpointBackends).Assembly.GetType("FuFuCode.Core.Backend.RefsCheckpointHistory") != null &&
                Type.GetType("FuFuReFS.Store.SnapshotStore, FuFuReFS.Store") != null;
            var fresh = Open();
            check.Check(hasStore
                ? fresh is { Backend: "refs", History: ICheckpointForkHistory, Shadow: null, Notice: null }
                : fresh is { Backend: "shadow-git", History: ShadowGitHistory } &&
                  (!CheckpointBackends.IsRefsSupported || fresh.Notice is { Length: > 0 }),
                "新会话使用可用的 Store，Linux 3.0 默认直接用影子 Git：" + fresh.Notice);
            var id = await fresh.History!.CheckpointAsync(default);
            check.Check(hasStore ? Guid.TryParseExact(id, "N", out _) : id.Length is 40 or 64,
                "实际检查点标识与所选后端一致");
            var reopened = Open(hasStore ? "shadow-git" : "refs", id);
            check.Check(reopened.History != null && reopened.Backend == fresh.Backend,
                "显式配置改变后重开仍保留已有时间线");
            foreach (var size in new[] { 40, 64 })
            {
                var git = new string('a', size);
                check.Check(Open(checkpoint: git) is { History: ShadowGitHistory, Notice: null } &&
                    Open("refs", git) is { History: ShadowGitHistory, Notice.Length: > 0 },
                    $"保留 {size} 位 Git 对象空间；只有显式冲突才提示");
            }
            var dual = Open("dual");
            check.Check(dual.Shadow != null && (hasStore
                ? dual is { Backend: "dual", History: DualCheckpointHistory }
                : dual is { Backend: "shadow-git", History: ShadowGitHistory, Notice.Length: > 0 }),
                "显式 dual 以影子 Git 为主，缺 Store 时仅保留主侧");

            // 即使编译时包含 Store，也要实际走一次无法创建存储目录的路径。
            var blocked = Directory.CreateDirectory(Path.Combine(temp, "blocked")).FullName;
            File.WriteAllText(Path.Combine(blocked, "workspace-history-refs"), "occupied");
            var fallback = Open(mode: "refs", storage: blocked);
            check.Check(fallback is { Backend: "shadow-git", History: ShadowGitHistory, Notice.Length: > 0 } &&
                (await fallback.History.CheckpointAsync(default)).Length is 40 or 64,
                "Store 无法打开时新会话仍可拍摄 Git 检查点");
            check.Check(Open("shadow-git", Guid.NewGuid().ToString("N"), blocked) is
                { Backend: "refs", History: null, Shadow: null, UnavailableReason.Length: > 0 },
                "已有分代历史不可用时拒绝由影子 Git 接管");

            var config = Path.Combine(Directory.CreateDirectory(Path.Combine(root, ".fumo")).FullName, "workspace.json");
            File.WriteAllText(config, """{"history":"shadow-git"}""");
            check.Check(Open() is { History: ShadowGitHistory, Notice: null }, "显式项目 history 覆盖默认后端");
            File.WriteAllText(config, """{"checkpointBackend":"dual"}""");
            check.Equal(CheckpointBackend.Dual, CheckpointBackends.Resolve(root, root, null, out _), "兼容旧项目键");
            Environment.SetEnvironmentVariable(variable, "git");
            check.Check(Open() is { History: ShadowGitHistory, Notice: null } &&
                CheckpointBackends.Resolve(root, root, "refs", out _) == CheckpointBackend.Refs,
                "启动参数优先于环境变量，环境变量优先于项目");
            check.Check(Open("invalid") is { History: ShadowGitHistory, Notice.Length: > 0 },
                "未知配置继续提示并安全回退影子 Git");

            if (hasStore)
            {
                // 真实 Windows ACL 拒绝目录 + 独占锁文件回归：RefsCheckpointHistory 不得整条时间线 checkpoint-skipped；
                // 持久 ACL 拒绝目录持续跳过，瞬时独占锁文件在解锁后自动恢复跟踪。
                var dirtyRoot = Directory.CreateDirectory(Path.Combine(temp, "dirty-refs")).FullName;
                var dirtyData = Path.Combine(temp, "dirty-data");
                File.WriteAllText(Path.Combine(dirtyRoot, "keep.txt"), "v1");
                var workDir = Directory.CreateDirectory(Path.Combine(dirtyRoot, ".work")).FullName;
                var lockedPath = Path.Combine(workDir, "transient.lock");
                var deniedDir = Directory.CreateDirectory(Path.Combine(workDir, "denied-sandbox")).FullName;
                System.Security.AccessControl.FileSystemAccessRule? denyRule = null;
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        var dirInfo = new DirectoryInfo(deniedDir);
                        var denyAcl = dirInfo.GetAccessControl();
                        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                        denyRule = new System.Security.AccessControl.FileSystemAccessRule(
                            me,
                            System.Security.AccessControl.FileSystemRights.ListDirectory |
                            System.Security.AccessControl.FileSystemRights.ReadData,
                            System.Security.AccessControl.AccessControlType.Deny);
                        denyAcl.AddAccessRule(denyRule);
                        dirInfo.SetAccessControl(denyAcl);
                    }

                    var setup = CheckpointBackends.Create(dirtyRoot, dirtyRoot, dirtyData, "on", null, null, backendOverride: "refs");
                    check.Check(setup is { Backend: "refs", History: not null }, "含不可读子目录的工作区仍正常打开 refs 后端");
                    string cp1;
                    using (var locked = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
                    {
                        locked.Write("busy"u8);
                        locked.Flush();
                        cp1 = await setup.History!.CheckpointAsync(default);
                    }
                    check.Check(Guid.TryParseExact(cp1, "N", out _), "含 ACL 拒绝目录与独占锁文件时首次基线检查点成功");

                    File.WriteAllText(Path.Combine(dirtyRoot, "keep.txt"), "v2");
                    var cp2 = await setup.History!.CheckpointAsync(default);
                    var diff12 = await setup.History.DiffAsync(cp1, cp2, default);
                    check.Check(diff12.Contains("keep.txt", StringComparison.OrdinalIgnoreCase), "后续检查点正常记录普通文件变更");
                    check.Check(diff12.Contains("transient.lock", StringComparison.OrdinalIgnoreCase), "独占锁释放后下一次检查点自动恢复跟踪该文件");

                    await setup.History.RestoreAsync(cp1, default);
                    check.Equal("v1", File.ReadAllText(Path.Combine(dirtyRoot, "keep.txt")), "存在持久不可读目录时 RestoreAsync 仍可还原普通文件");
                }
                finally
                {
                    if (OperatingSystem.IsWindows() && denyRule != null && Directory.Exists(deniedDir))
                    {
                        var dirInfo = new DirectoryInfo(deniedDir);
                        var acl = dirInfo.GetAccessControl();
                        acl.RemoveAccessRule(denyRule);
                        dirInfo.SetAccessControl(acl);
                    }
                }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, previous);
            TestTemp.Delete(temp);
        }
    }
}
