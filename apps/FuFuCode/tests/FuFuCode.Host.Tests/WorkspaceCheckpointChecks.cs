using Fumo;
using System.Text.Json;
using System.Diagnostics;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

internal static class WorkspaceCheckpointChecks
{
    internal static async Task Run(string fixture)
    {
        var root = Directory.CreateDirectory(Path.Combine(fixture, "guard")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(fixture, "outside")).FullName;
        var ignored = Directory.CreateDirectory(Path.Combine(root, "cache-hidden")).FullName;
        var visible = Directory.CreateDirectory(Path.Combine(root, "cache-keep")).FullName;
        File.WriteAllText(Path.Combine(outside, "private"), "outside");
        var keepFile = Path.Combine(visible, "visible [文件].txt");
        File.WriteAllText(keepFile, "before");
        File.WriteAllText(Path.Combine(root, ".gitignore"), "cache-*/\n!cache-keep/\n");
        var link = Path.Combine(ignored, "external");
        if (OperatingSystem.IsWindows())
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            { WorkingDirectory = ignored, UseShellExecute = false, CreateNoWindow = true, Arguments = "/d /c mklink /J external \"" + outside + "\"" };
            using var child = Process.Start(start)!;
            await child.WaitForExitAsync();
            if (child.ExitCode != 0) throw new IOException("Could not create junction fixture");
        }
        else Directory.CreateSymbolicLink(link, outside);
        for (var i = 0; i < 512; i++) Directory.CreateDirectory(Path.Combine(root, "cache-" + i + "-" + new string('x', 96)));
        var history = new RefsCheckpointHistory(root, Path.Combine(fixture, "guard-data"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var first = await history.CheckpointAsync(deadline.Token);
        using (var stop = new CancellationTokenSource())
        {
            stop.Cancel();
            try { await history.CheckpointAsync(stop.Token); throw new Exception("Checkpoint did not cancel"); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        var same = await history.CheckpointAsync(deadline.Token);
        Check(first == same, "取消采集后可重试，同内容不产生空代");
        var manifest = history.Project.Store.Manifest(new(first));
        Check(manifest.GetEntry(Path.GetRelativePath(root, keepFile)) != null && manifest.GetEntry("cache-hidden") == null,
            "忽略目录不进入项目库，反忽略保留 Unicode 路径");
        File.WriteAllText(keepFile, "after");
        try { await history.RestoreAsync(first, deadline.Token); throw new Exception("User directory was switched"); }
        catch (NotSupportedException) { }
        Check(File.ReadAllText(keepFile) == "after" && File.ReadAllText(Path.Combine(outside, "private")) == "outside",
            "只采集用户目录，不还原用户文件或进入忽略目录中的外部链接");
        var readOnly = Path.Combine(ignored, "manifest.bin");
        File.WriteAllText(readOnly, "sealed");
        var privateFile = Path.Combine(outside, "private");
        File.SetAttributes(readOnly, File.GetAttributes(readOnly) | FileAttributes.ReadOnly);
        File.SetAttributes(privateFile, File.GetAttributes(privateFile) | FileAttributes.ReadOnly);
        HostTestScratch.TryDelete(ignored);
        Check(!Directory.Exists(ignored) && File.GetAttributes(privateFile).HasFlag(FileAttributes.ReadOnly) &&
            File.ReadAllText(privateFile) == "outside", "清理测试根内的只读 manifest，保留外部链接目标的内容和属性");
        Directory.CreateDirectory(Path.Combine(root, "nested", ".git"));
        File.WriteAllText(Path.Combine(root, "nested", ".git", "config"), "private");
        File.WriteAllText(Path.Combine(root, "nested", "source"), "nested");
        var nested = history.Project.Store.Manifest(new(await history.CheckpointAsync(deadline.Token)));
        Check(nested.GetEntry(Path.Combine("nested", ".git")) == null && nested.GetEntry(Path.Combine("nested", "source")) != null,
            "嵌套目录的 Git 元数据不进入项目库");

        var data = Path.Combine(fixture, "guard-data-root-check");
        Check(CheckpointBackends.DiagnoseRoot(Path.GetPathRoot(fixture)!, data) != null, "拒绝盘根作为检查点工作区");
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile)) Check(CheckpointBackends.DiagnoseRoot(profile, data) != null, "拒绝用户主目录");
        Check(CheckpointBackends.DiagnoseRoot(Path.GetTempPath(), data) != null, "拒绝临时目录根");
        Check(CheckpointBackends.DiagnoseRoot(fixture, data) != null, "拒绝工作区内部的数据根");
        Check(CheckpointBackends.DiagnoseRoot(Path.Combine(fixture, ".git"), data) != null, "拒绝 Git 元数据目录");
        Check(CheckpointBackends.DiagnoseRoot(root, data) == null, "正常工作区可用");

        // The commit may not contain the host configuration used when preparing this view.
        var providerData = Directory.CreateDirectory(Path.Combine(fixture, "provider-data")).FullName;
        var ws = new WorkspaceService(providerData);
        var pool = new DirectoryInfo(ws.Pool.Root);
        if (pool.Exists || File.Exists(pool.FullName)) throw new IOException("Provider fixture collision");
        try
        {
            var view = Directory.CreateDirectory(Path.Combine(ws.Pool.Views, "abcdef1234")).FullName;
            var deps = Directory.CreateDirectory(Path.Combine(view, "shared")).FullName;
            File.WriteAllText(Path.Combine(deps, "artifact"), "outside versioning");
            File.WriteAllText(Path.Combine(view, "tracked"), "source");
            var record = new WorkspaceRecord(new(root, "project", new string('a', 40), "task", view), "team", "starry",
                root, Path.Combine(root, ".git"), new(Path.Combine(view, ".git")), [new(new string('b', 64), ["shared"])], Ready: true);
            File.WriteAllText(view + ".json", JsonSerializer.Serialize(record, JsonSerializerOptions.Web));
            var managed = new RefsCheckpointHistory(view, providerData, ws);
            var captured = managed.Project.Store.Manifest(new(await managed.CheckpointAsync(deadline.Token)));
            Check(captured.GetEntry("tracked") != null && captured.GetEntry("shared") == null,
                "投影视图继承宿主提供的依赖目录规则，依赖不进入检查点");
        }
        finally { CleanAndVerifyRemoved(pool); }

        var countRoot = Directory.CreateDirectory(Path.Combine(fixture, "limit-count")).FullName;
        for (var i = 0; i < 6; i++) File.WriteAllText(Path.Combine(countRoot, $"f{i}.txt"), "x");
        bool CountAllowed() => RefsCheckpointHistory.TryCreate(countRoot, data, out _, out _, limits: new(5, 1 << 20));
        Check(!CountAllowed(), "文件数上限生效");
        File.WriteAllText(Path.Combine(countRoot, ".gitignore"), "f[2-5].txt\n");
        Check(CountAllowed(), "被忽略的文件不占数量配额");
        var sizeRoot = Directory.CreateDirectory(Path.Combine(fixture, "limit-size")).FullName;
        File.WriteAllBytes(Path.Combine(sizeRoot, "big.bin"), new byte[4096]);
        bool SizeAllowed() => RefsCheckpointHistory.TryCreate(sizeRoot, data, out _, out _, limits: new(100, 2048));
        Check(!SizeAllowed(), "文件总字节数上限生效");
        File.WriteAllText(Path.Combine(sizeRoot, ".gitignore"), "*.bin\n");
        Check(SizeAllowed(), "被忽略的文件不占字节配额");

        var policy = Directory.CreateDirectory(Path.Combine(fixture, "policy-check")).FullName;
        var config = Path.Combine(Directory.CreateDirectory(Path.Combine(policy, ".fumo")).FullName, "workspace.json");
        File.WriteAllText(Path.Combine(policy, "a.txt"), "1");
        File.WriteAllText(Path.Combine(policy, "b.txt"), "2");
        CheckpointBackends.HistorySetup Open(string global, string? host = null) =>
            CheckpointBackends.Create(policy, policy, data, global, host, null);
        Check(Open("off").UnavailableReason?.Contains("全局设置") == true && !Directory.Exists(RefsCheckpointHistory.StorePathFor(policy, data)),
            "全局关闭时不建库");
        File.WriteAllText(config, """{"checkpoints":"on","checkpointMaxFiles":2}""");
        Check(CheckpointBackends.TryResolveConfiguredLimits(policy, policy, "off", null, out var limits, out _) &&
            limits.MaxFiles == 2 && Open("off").History == null, "项目启用检查点时仍遵守项目容量上限");
        File.WriteAllText(config, """{"checkpoints":"on"}""");
        Check(CheckpointBackends.TryResolveConfiguredLimits(policy, policy, "off", null, out limits, out _) &&
            limits.IsUnlimited && Open("off").History != null, "项目开关覆盖全局设置");
        Check(Open("on", "off").UnavailableReason?.Contains("启动参数") == true, "宿主可以关闭检查点");
        File.WriteAllText(config, """{"checkpoints":"off"}""");
        Check(Open("auto").UnavailableReason?.Contains(".fumo/workspace.json") == true && Open("auto", "on").History != null,
            "宿主开关覆盖项目设置");
        File.WriteAllText(config, """{"checkpoints":"bogus"}""");
        Check(Open("auto").UnavailableReason?.Contains(".fumo/workspace.json") == true, "非法项目配置返回不可用原因");
    }
}
