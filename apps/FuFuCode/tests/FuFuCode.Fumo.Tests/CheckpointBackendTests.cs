using global::Fumo;
using System.Security.Cryptography;
using Starry.Store;
namespace FuFuCode.Fumo.Tests;

internal static class CheckpointBackendTests
{
    public static async Task RunAsync(Checks check)
    {
        var temp = TestTemp.Create("checkpoint-backends");
        try
        {
            var root = Directory.CreateDirectory(Path.Combine(temp, "work")).FullName;
            var data = Path.Combine(temp, "data");
            File.WriteAllText(Path.Combine(root, "sample.txt"), "baseline");
            CheckpointBackends.HistorySetup Open(string? checkpoint = null, string? storage = null) =>
                CheckpointBackends.Create(root, root, storage ?? data, "on", null, null, currentCheckpoint: checkpoint);
            var disabled = CheckpointBackends.Create(root, root, data, "off", null, null);
            var hostDisabled = CheckpointBackends.Create(root, root, data, "on", "off", null);
            check.Check(disabled is { History: null, UnavailableReason.Length: > 0 } &&
                hostDisabled is { History: null, UnavailableReason.Length: > 0 } && !Directory.Exists(data),
                "关闭检查点不初始化项目库");
            check.Check(Open(new string('a', 40)) is { History: null, UnavailableReason.Length: > 0 } && !Directory.Exists(data),
                "拒绝非本库代号且不创建空库");
            var fresh = Open();
            check.Check(fresh is { Backend: "refs", History: not null, UnavailableReason: null }, "新会话使用项目存储");
            var id = await fresh.History!.CheckpointAsync(default);
            check.Check(Guid.TryParseExact(id, "N", out _) && Open(id).History?.Project == fresh.History.Project,
                "相同项目的历史共享同一个 Store");
            var blocked = Path.Combine(temp, "blocked");
            var blockedStore = RefsCheckpointHistory.StorePathFor(root, blocked);
            Directory.CreateDirectory(Path.GetDirectoryName(blockedStore)!);
            File.WriteAllText(blockedStore, "occupied");
            check.Check(Open(storage: blocked) is { History: null, UnavailableReason.Length: > 0 } &&
                File.ReadAllText(blockedStore) == "occupied", "项目库不可用时报告原因，保留原有文件");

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

                var setup = CheckpointBackends.Create(dirtyRoot, dirtyRoot, dirtyData, "on", null, null);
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
            //    < 1 MiB 文件保留平坦 SHA-256；
            // 4) RefsDaemonAdapter 无管道/不可达管道透明降级，RefsColdBatch 与 RefsSecurityAudit 正常工作。
            var v4Root = Directory.CreateDirectory(Path.Combine(temp, "v4-project")).FullName;
            var v4Data = Directory.CreateDirectory(Path.Combine(temp, "v4-data")).FullName;
            var smallBytes = "small-v4-payload\n"u8.ToArray();
            var largeBytes = new byte[(1 << 20) + 128 * 1024];
            new Random(42).NextBytes(largeBytes);
            File.WriteAllBytes(Path.Combine(v4Root, "small.txt"), smallBytes);
            File.WriteAllBytes(Path.Combine(v4Root, "large.bin"), largeBytes);

            var v4StorePath = RefsCheckpointHistory.StorePathFor(v4Root, v4Data);
            var legacyKey = Path.GetFileName(v4StorePath);
            var legacyV2Dir = Directory.CreateDirectory(Path.Combine(v4Data, "workspace-history-refs", legacyKey)).FullName;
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

            var legacyV3Dir = Directory.CreateDirectory(Path.Combine(v4Data, "workspace-history-refs-v3", legacyKey)).FullName;
            var legacyV3Format = Path.Combine(legacyV3Dir, "format");
            File.WriteAllText(legacyV3Format, "\"FuFuReFS.Store/3/Windows\"");
            var legacyId = Guid.NewGuid().ToString("N");
            CheckpointBackends.HistorySetup Reopen(string checkpoint) =>
                CheckpointBackends.Create(v4Root, v4Root, v4Data, "on", null, null, currentCheckpoint: checkpoint);
            check.Check(Reopen(legacyId) is { Backend: "refs", History: null, UnavailableReason.Length: > 0 } &&
                !Directory.Exists(v4StorePath), "旧代标识不得创建新的空历史库");
            var v4Setup = CheckpointBackends.Create(v4Root, v4Root, v4Data, "on", null, null);
            check.Check(v4Setup is { Backend: "refs", History: RefsCheckpointHistory }, "存在旧 v2 目录时新建独立 v4 目录初始化成功");
            var v4History = (RefsCheckpointHistory)v4Setup.History!;
            var v4Cp = await v4History.CheckpointAsync(default);
            check.Check(File.ReadAllText(Path.Combine(v4History.StorePath, "format")).Contains("Starry.Store/4/", StringComparison.Ordinal),
                "新初始化的历史库写入 Store v4 格式标记");
            check.Equal("legacy-v2-untouched", File.ReadAllText(legacySentinelPath),
                "初始化独立 v4 目录后旧 v2 目录完好无损");

            check.Check(Reopen(v4Cp) is { History: RefsCheckpointHistory } &&
                Reopen(legacyId) is { Backend: "refs", History: null, UnavailableReason.Length: > 0 },
                "同一项目已有 Starry 检查点时仍拒绝混用旧代标识");
            check.Check(File.ReadAllText(legacyV3Format) == "\"FuFuReFS.Store/3/Windows\"" &&
                Directory.GetFileSystemEntries(legacyV3Dir).Length == 1, "旧版 v3 库完整且没有新写入");
            var openedV4 = SnapshotStore.Open(v4History.StorePath);
            var manifestV4 = openedV4.Manifest(new GenerationId(v4Cp));
            var smallEntry = manifestV4.GetEntry("small.txt")!;
            var largeEntry = manifestV4.GetEntry("large.bin")!;
            var smallFlat = Convert.ToHexString(SHA256.HashData(smallBytes));
            var largeFlat = Convert.ToHexString(SHA256.HashData(largeBytes));
            check.Equal(smallFlat, smallEntry.Sha256, "< 1 MiB 文件 TreeEntry.Sha256 保持平坦 SHA-256");
            check.Equal(SnapshotStore.ContentDigest(smallBytes), smallEntry.Sha256, "< 1 MiB 文件与 ContentDigest 一致");
            check.Equal(SnapshotStore.ContentDigest(largeBytes), largeEntry.Sha256, ">= 1 MiB 文件 TreeEntry.Sha256 为长度绑定 Merkle 根");
            check.Check(!string.Equals(largeFlat, largeEntry.Sha256, StringComparison.OrdinalIgnoreCase),
                ">= 1 MiB 文件 Merkle 根与平坦 SHA-256 明确区分");

            // RefsColdBatch 批量冷读（快照 + 物理文件）
            var batchVisited = 0;
            RefsColdBatch.VisitSnapshotFiles(v4History.StorePath, v4Cp, (_, span) => { if (span.Length > 0) batchVisited++; });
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
            using (var direct = v4History.OpenDaemonAdapter(pipeName: null))
            {
                check.Check(!direct.IsDaemonConfigured && direct.Status().LocalFallback, "未配置管道时直连纯库模式");
                check.Check(direct.ReadFile("small.txt").SequenceEqual(smallBytes), "纯库直连 ReadFile 内容一致");
                var multi = direct.ReadFiles(["small.txt", "large.bin"]);
                check.Check(multi.Length == 2 && multi[0].SequenceEqual(smallBytes) && multi[1].SequenceEqual(largeBytes),
                    "纯库直连 ReadFiles 批量内容一致");
                check.Check(direct.Stat("large.bin")?.Length == largeBytes.Length && direct.List().Count >= 2,
                    "纯库直连 Stat / List 正常");
            }
            using (var fallbackAdapter = v4History.OpenDaemonAdapter(pipeName: "fufucode-missing-" + Guid.NewGuid().ToString("N")[..12], connectTimeoutMs: 50))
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
        finally
        {
            TestTemp.Delete(temp);
            check.Check(!Directory.Exists(temp), "清除私有测试目录及其中的只读清单");
        }
    }
}
