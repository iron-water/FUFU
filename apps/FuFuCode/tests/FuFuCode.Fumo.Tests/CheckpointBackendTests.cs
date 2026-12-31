using global::Fumo;
using System.Security.Cryptography;
using Starry.Store;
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

            // Starry.Store 是硬依赖（Store/逻辑合并/延迟分叉源码与程序集不再可选，工作区项目直接构建引用）。
            // refs 历史实现与 CheckpointBackends 同属工作区程序集 Fumo：用编译期类型引用核对归属，
            // 不再写死反射类型全名——命名空间或类型改名会直接编译失败，而不是静默退回 shadow-git 期望的假通过。
            check.Check(typeof(RefsCheckpointHistory).Assembly == typeof(CheckpointBackends).Assembly &&
                        typeof(RefsCheckpointHistory).Namespace == typeof(CheckpointBackends).Namespace &&
                        typeof(CheckpointBackends).Assembly.GetName().Name == "Fumo",
                "Starry.Store 检查点实现 RefsCheckpointHistory 随工作区程序集 Fumo 一起构建");
            check.Check(typeof(RefsCheckpointHistory).Assembly.GetReferencedAssemblies()
                    .Any(a => a.Name == "Starry.Store"),
                "工作区程序集直接引用 Starry.Store（Store 为硬依赖）");

            // Store 的 Auto 模式仅在 Windows 启用；Linux 3.0 运行期只支持影子 Git（平台降级，不是缺少 Store 程序集）。
            var refsSupported = CheckpointBackends.IsRefsSupported;
            var fresh = Open();
            check.Check(refsSupported
                ? fresh is { Backend: "refs", History: ICheckpointForkHistory, Shadow: null, Notice: null }
                : fresh is { Backend: "shadow-git", History: ShadowGitHistory },
                "新会话在受支持平台使用 Store refs，Linux 3.0 运行期只支持影子 Git：" + fresh.Notice);
            var id = await fresh.History!.CheckpointAsync(default);
            check.Check(refsSupported ? Guid.TryParseExact(id, "N", out _) : id.Length is 40 or 64,
                "实际检查点标识与所选后端一致");
            var reopened = Open(refsSupported ? "shadow-git" : "refs", id);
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
            check.Check(dual.Shadow != null && (refsSupported
                ? dual is { Backend: "dual", History: DualCheckpointHistory }
                : dual is { Backend: "shadow-git", History: ShadowGitHistory, Notice.Length: > 0 }),
                "显式 dual 以影子 Git 为主；平台不支持 Store 时运行期降级为纯影子 Git 并如实提示");

            // Store 已是硬依赖，仍要实际走一次运行期无法创建存储目录的降级路径（新会话回退影子 Git）。
            var blocked = Directory.CreateDirectory(Path.Combine(temp, "blocked")).FullName;
            File.WriteAllText(Path.Combine(blocked, "project-starry-v4"), "occupied");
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

            if (refsSupported)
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

                    await check.ThrowsAsync<NotSupportedException>(() => setup.History.RestoreAsync(cp1, default), "用户目录不可切换");
                    check.Equal("v2", File.ReadAllText(Path.Combine(dirtyRoot, "keep.txt")), "用户目录保持不变");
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

                // Store v4 语义与旧 v2 目录隔离验证：
                // 1) 已有 FuFuReFS v2/v3 目录保持不变，新会话在独立 project-starry-v4 初始化；
                // 2) 直接打开 v2 存储目录抛出 InvalidDataException 且不改写任何字节；
                // 3) >= 1 MiB 文件使用 Merkle 根摘要（与 SnapshotStore.ContentDigest 一致、不同于平坦 SHA-256），
                //    < 1 MiB 文件保留平坦 SHA-256，且 dual CompareShadowAsync（VisitFilesBatch QD=64）零差异通过；
                // 4) RefsDaemonAdapter 无管道/不可达管道透明降级，RefsColdBatch 与 RefsSecurityAudit 正常工作。
                var v3Root = Directory.CreateDirectory(Path.Combine(temp, "v3-project")).FullName;
                var v3Data = Directory.CreateDirectory(Path.Combine(temp, "v3-data")).FullName;
                var smallBytes = "small-v3-payload\n"u8.ToArray();
                var largeBytes = new byte[(1 << 20) + 128 * 1024];
                new Random(42).NextBytes(largeBytes);
                File.WriteAllBytes(Path.Combine(v3Root, "small.txt"), smallBytes);
                File.WriteAllBytes(Path.Combine(v3Root, "large.bin"), largeBytes);

                var v3StorePath = RefsCheckpointHistory.StorePathFor(v3Root, v3Data);
                var legacyKey = Path.GetFileName(v3StorePath);
                var legacyV2Dir = Directory.CreateDirectory(Path.Combine(v3Data, "workspace-history-refs", legacyKey)).FullName;
                var legacyFormatPath = Path.Combine(legacyV2Dir, "format");
                var legacySentinelPath = Path.Combine(legacyV2Dir, "sentinel.txt");
                File.WriteAllText(legacyFormatPath, "\"FuFuReFS.Store/2/Windows\"");
                File.WriteAllText(legacySentinelPath, "legacy-v2-untouched");

                check.Throws<InvalidDataException>(() => SnapshotStore.Open(legacyV2Dir),
                    "Store v4 拒绝直接打开旧 v2 目录");
                check.Equal("\"FuFuReFS.Store/2/Windows\"", File.ReadAllText(legacyFormatPath),
                    "拒绝打开旧 v2 目录时绝不修改其 format 文件");
                check.Equal("legacy-v2-untouched", File.ReadAllText(legacySentinelPath),
                    "拒绝打开旧 v2 目录时绝不删改已有文件");

                var legacyV3Dir = Directory.CreateDirectory(Path.Combine(v3Data, "workspace-history-refs-v3", legacyKey)).FullName;
                var legacyV3Format = Path.Combine(legacyV3Dir, "format");
                File.WriteAllText(legacyV3Format, "\"FuFuReFS.Store/3/Windows\"");
                var legacyId = Guid.NewGuid().ToString("N");
                CheckpointBackends.HistorySetup Reopen(string checkpoint) =>
                    CheckpointBackends.Create(v3Root, v3Root, v3Data, "on", null, null, currentCheckpoint: checkpoint);
                check.Check(Reopen(legacyId) is { Backend: "refs", History: null, UnavailableReason.Length: > 0 } &&
                    !Directory.Exists(v3StorePath), "旧代标识不得创建新的空历史库");
                var v3Setup = CheckpointBackends.Create(v3Root, v3Root, v3Data, "on", null, null, backendOverride: "refs");
                check.Check(v3Setup is { Backend: "refs", History: RefsCheckpointHistory }, "存在旧 v2 目录时新建独立 v4 目录初始化成功");
                var v3History = (RefsCheckpointHistory)v3Setup.History!;
                var v3Cp = await v3History.CheckpointAsync(default);
                check.Check(File.ReadAllText(Path.Combine(v3History.StorePath, "format")).Contains("Starry.Store/4/", StringComparison.Ordinal),
                    "新初始化的历史库写入 Store v4 格式标记");
                check.Equal("legacy-v2-untouched", File.ReadAllText(legacySentinelPath),
                    "初始化独立 v4 目录后旧 v2 目录完好无损");

                check.Check(Reopen(v3Cp) is { History: RefsCheckpointHistory } &&
                    Reopen(legacyId) is { Backend: "refs", History: null, UnavailableReason.Length: > 0 },
                    "同一项目已有 Starry 检查点时仍拒绝混用旧代标识");
                check.Check(File.ReadAllText(legacyV3Format) == "\"FuFuReFS.Store/3/Windows\"" &&
                    Directory.GetFileSystemEntries(legacyV3Dir).Length == 1, "旧版 v3 库完整且没有新写入");
                var openedV3 = SnapshotStore.Open(v3History.StorePath);
                var manifestV3 = openedV3.Manifest(new GenerationId(v3Cp));
                var smallEntry = manifestV3.GetEntry("small.txt")!;
                var largeEntry = manifestV3.GetEntry("large.bin")!;
                var smallFlat = Convert.ToHexString(SHA256.HashData(smallBytes));
                var largeFlat = Convert.ToHexString(SHA256.HashData(largeBytes));
                check.Equal(smallFlat, smallEntry.Sha256, "< 1 MiB 文件 TreeEntry.Sha256 保持平坦 SHA-256");
                check.Equal(SnapshotStore.ContentDigest(smallBytes), smallEntry.Sha256, "< 1 MiB 文件与 ContentDigest 一致");
                check.Equal(SnapshotStore.ContentDigest(largeBytes), largeEntry.Sha256, ">= 1 MiB 文件 TreeEntry.Sha256 为长度绑定 Merkle 根");
                check.Check(!string.Equals(largeFlat, largeEntry.Sha256, StringComparison.OrdinalIgnoreCase),
                    ">= 1 MiB 文件 Merkle 根与平坦 SHA-256 明确区分");

                // Dual 对照路径走 CompareShadowAsync -> VisitFilesBatch(QD=64)，同时覆盖 < 1 MiB 与 >= 1 MiB 文件
                var dualReports = new List<string>();
                var dualV3 = CheckpointBackends.Create(v3Root, v3Root, v3Data, "on", null, null,
                    report: dualReports.Add, backendOverride: "dual");
                check.Check(dualV3 is { Backend: "dual", History: DualCheckpointHistory }, "Store v4 下 dual 模式创建成功");
                _ = await dualV3.History!.CheckpointAsync(default);
                check.Check(dualReports.Any(m => m.Contains("不一致路径数=0", StringComparison.Ordinal)),
                    "Dual CompareShadowAsync 经 VisitFilesBatch(QD=64) 校验大小文件零差异：" + string.Join(" | ", dualReports));

                // RefsColdBatch 批量冷读（快照 + 物理文件）
                var batchVisited = 0;
                RefsColdBatch.VisitSnapshotFiles(v3History.StorePath, v3Cp, (_, span) => { if (span.Length > 0) batchVisited++; });
                check.Equal(2, batchVisited, "RefsColdBatch.VisitSnapshotFiles 校验并访问全部快照文件");

                var coldDir = Directory.CreateDirectory(Path.Combine(temp, "cold-batch")).FullName;
                var coldPaths = new string[32];
                for (var i = 0; i < coldPaths.Length; i++)
                {
                    coldPaths[i] = Path.Combine(coldDir, $"f{i:00}.txt");
                    File.WriteAllText(coldPaths[i], $"payload-{i}");
                }
                var coldMatched = 0;
                RefsColdBatch.ReadFiles(coldPaths, (idx, bytes) =>
                {
                    if (System.Text.Encoding.UTF8.GetString(bytes) == $"payload-{idx}") coldMatched++;
                });
                check.Equal(coldPaths.Length, coldMatched, "RefsColdBatch.ReadFiles(QD=64) 精确投递全部索引与内容");

                // RefsDaemonAdapter 无管道纯库直连 + 不可达管道透明 fallbackStore 回退
                using (var direct = v3History.OpenDaemonAdapter(pipeName: null))
                {
                    check.Check(!direct.IsDaemonConfigured && direct.Status().LocalFallback, "未配置管道时直连纯库模式");
                    check.Check(direct.ReadFile("small.txt").SequenceEqual(smallBytes), "纯库直连 ReadFile 内容一致");
                    var multi = direct.ReadFiles(["small.txt", "large.bin"]);
                    check.Check(multi.Length == 2 && multi[0].SequenceEqual(smallBytes) && multi[1].SequenceEqual(largeBytes),
                        "纯库直连 ReadFiles 批量内容一致");
                    check.Check(direct.Stat("large.bin")?.Length == largeBytes.Length && direct.List().Count >= 2,
                        "纯库直连 Stat / List 正常");
                }
                using (var fallbackAdapter = v3History.OpenDaemonAdapter(pipeName: "fufucode-missing-" + Guid.NewGuid().ToString("N")[..12], connectTimeoutMs: 50))
                {
                    check.Check(fallbackAdapter.IsDaemonConfigured, "配置了不可达管道名时识别已配置");
                    check.Check(fallbackAdapter.Status().LocalFallback, "Daemon 未启动时透明通过 fallbackStore 降级本地会话");
                    check.Check(fallbackAdapter.ReadFile("small.txt").SequenceEqual(smallBytes), "fallbackStore ReadFile 校验通过");
                    var lease = fallbackAdapter.Fork();
                    File.WriteAllText(Path.Combine(lease.Root, "daemon-fallback.txt"), "ok");
                    var cp = fallbackAdapter.Checkpoint(lease.Id);
                    check.Check(Guid.TryParseExact(cp.Id, "N", out _), "fallbackStore Fork + Checkpoint 成功");
                    _ = fallbackAdapter.Return(lease.Id);
                }

                // 显式按需离线安全审计 RefsSecurityAudit（清洁目录 + ADS 检出）
                if (OperatingSystem.IsWindows())
                {
                    var auditDir = Directory.CreateDirectory(Path.Combine(temp, "audit-tree")).FullName;
                    var cleanFile = Path.Combine(auditDir, "clean.txt");
                    File.WriteAllText(cleanFile, "hello");
                    var cleanReport = RefsSecurityAudit.Audit(auditDir);
                    check.Check(cleanReport.Complete && cleanReport.Clean && cleanReport.Files == 1 && cleanReport.NamedStreams == 0,
                        "RefsSecurityAudit 清洁目录报告 complete=true clean=true");
                    File.WriteAllText(cleanFile + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
                    var adsReport = RefsSecurityAudit.Audit(auditDir);
                    check.Check(adsReport.Complete && !adsReport.Clean && adsReport.NamedStreams == 1 && adsReport.EntriesWithNamedStreams == 1,
                        "RefsSecurityAudit 精确检出命名数据流 ADS 并标记 clean=false");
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
