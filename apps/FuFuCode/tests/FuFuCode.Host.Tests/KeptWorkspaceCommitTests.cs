using Fumo;
using FuFuCode.Cli;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using static FuFuCode.Host.Tests.WorkspaceScenarios;

namespace FuFuCode.Host.Tests;

internal static class KeptWorkspaceCommitTests
{
    // Keep the maintenance entry point internal to Fumo. This fixture must never run a fork
    // against a user's configured pool just to exercise expiry or a failed transaction.
    private static readonly Func<string, string, CancellationToken, Task> Prune = typeof(KeptWorkspaceCommits)
        .GetMethod("PruneAsync", BindingFlags.Static | BindingFlags.NonPublic)!
        .CreateDelegate<Func<string, string, CancellationToken, Task>>();

    internal static async Task RunAsync()
    {
        var home = Directory.CreateTempSubdirectory("fumo-kept-");
        try
        {
            var root = home.CreateSubdirectory("source").FullName;
            var data = home.CreateSubdirectory("data").FullName;
            var git = Path.Combine(root, ".git");
            await Git(root, "init", "-q");
            await Git(root, "commit", "--allow-empty", "-qm", "first");
            var first = await Git(root, "rev-parse", "HEAD");
            await Git(root, "commit", "--allow-empty", "-qm", "second");
            var second = await Git(root, "rev-parse", "HEAD");
            var tree = await Git(root, "rev-parse", "HEAD^{tree}");
            var now = DateTimeOffset.UtcNow;
            string At(int days) => now.AddDays(days).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            const string prefix = "refs/fumo/kept/";
            string old = At(-31), recent = At(-29);
            var expired = $"{prefix}{old}/0123456789/{first}";
            var changed = $"{prefix}{old}/0123456789/{second}";
            var live = $"{prefix}{recent}/9876543210/{second}";
            var symbol = $"{prefix}{old}/abcdef1234/{second}";
            var guard = "refs/heads/kept-test-guard";
            var untouched = new[]
            {
                $"{prefix}0{old}/0123456789/{first}", $"{prefix}bad/0123456789/{first}",
                $"{prefix}{old}/01234567890/{first}", $"{prefix}{old}/AAAAAAAABB/{first}",
                $"{prefix}{old}/0123456789/extra/{first}", $"{prefix}{At(1)}/0123456789/{first}",
                $"refs/fumo/kept-other/{old}/0123456789/{first}", $"refs/fumo/bases/{first}"
            };
            await Git(root, "update-ref", expired, first);
            await Git(root, "update-ref", changed, second);
            await Git(root, "pack-refs", "--all", "--prune");
            await Git(root, "update-ref", changed, first);
            await Git(root, "update-ref", live, second);
            await Git(root, "update-ref", guard, second);
            await Git(root, "symbolic-ref", symbol, guard);
            Check(KeptWorkspaceCommits.Count(data, root) == 2, "只统计当前值匹配的直接保留引用，松散引用覆盖打包值");
            var packed = Path.Combine(git, "packed-refs");
            var before = File.ReadAllBytes(packed);
            var options = CliOptions.Parse(["status", "--json", "--project", root, "--app-data", data]);
            using var output = new StringWriter();
            Check(await CliStatusCommands.RunAsync(options, output, default) == 0, "保留引用状态命令成功");
            using var json = JsonDocument.Parse(output.ToString());
            var kept = json.RootElement.GetProperty("keptWorkspaceCommits");
            Check(kept.GetProperty("count").GetInt32() == 2 && kept.GetProperty("retentionDays").GetInt32() == 30 &&
                before.SequenceEqual(File.ReadAllBytes(packed)), "doctor 只读报告引用数和 30 天保留期，不清理已到期项");
            var child = Directory.CreateDirectory(Path.Combine(root, "nested")).FullName;
            Check(KeptWorkspaceCommits.Count(data, child) == null, "未知根不向上查找其他项目");
            File.WriteAllText(Path.Combine(child, ".git"), $"gitdir: {git}\n");
            Check(KeptWorkspaceCommits.Count(data, child) == null, "doctor 不跟随视图提供的 gitfile");
            var config = Path.Combine(git, "config");
            var saved = File.ReadAllBytes(config);
            try
            {
                File.WriteAllText(config, "[broken\n");
                Check(KeptWorkspaceCommits.Count(data, root) == 2, "诊断不加载项目 Git 配置");
            }
            finally { File.WriteAllBytes(config, saved); }

            await CheckShadowAsync(home, data, old, recent);
            Check(KeptWorkspaceCommits.Count(data, root) == 2, "独立项目的影子仓库不计入当前项目");
            foreach (var name in untouched) await Git(root, "update-ref", name, first);
            var notCommit = $"{prefix}{old}/0123456789/{tree}";
            await Git(root, "update-ref", notCommit, tree);
            var invalid = Path.Combine(git, $"{prefix}{old}/0123456789/{new string('a', first.Length)}");
            File.WriteAllText(invalid, "corrupt\n");
            var trailing = Path.Combine(git, $"{prefix}{old}/abcdef1234/{first}");
            File.WriteAllText(trailing, first + "\nextra data\n");
            var expiredLoose = $"{prefix}{old}/fedcba9876/{first}";
            await Git(root, "update-ref", expiredLoose, first);
            var hooks = home.CreateSubdirectory("hooks").FullName;
            var hook = Path.Combine(hooks, "reference-transaction");
            File.WriteAllText(hook, "#!/bin/sh\necho invoked > \"$(dirname \"$0\")/called\"\nexit 1\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            await Git(root, "config", "core.hooksPath", hooks);
            var referenceLock = packed + ".lock";
            File.WriteAllText(referenceLock, "owned by another writer");
            try
            {
                await Prune(git, root, default);
                Check(File.ReadAllText(referenceLock) == "owned by another writer" && await Git(root, "rev-parse", expired) == first,
                    "并发锁冲突保留引用及持锁者文件");
            }
            finally { File.Delete(referenceLock); }
            await Prune(git, root, default);
            var remaining = (await Git(root, "for-each-ref", "--format=%(refname)", "refs/fumo/")).Split('\n')
                .Select(name => name.TrimEnd('\r')).ToHashSet(StringComparer.Ordinal);
            Check(!remaining.Contains(expired) && !remaining.Contains(expiredLoose) && remaining.Contains(live) && untouched.All(remaining.Contains),
                "仅清理已满 30 天且名称完全匹配的工作区提交引用");
            Check(await Git(root, "rev-parse", changed) == first && await Git(root, "rev-parse", notCommit) == tree &&
                await Git(root, "symbolic-ref", symbol) == guard && await Git(root, "rev-parse", guard) == second &&
                await Git(root, "rev-parse", "HEAD") == second && File.ReadAllText(invalid) == "corrupt\n" &&
                File.ReadAllText(trailing) == first + "\nextra data\n" && !File.Exists(Path.Combine(hooks, "called")),
                "保留值不匹配、非提交、符号引用、损坏引用和真实分支，不运行仓库钩子");
        }
        finally { CleanAndVerifyRemoved(home); }
    }

    private static async Task CheckShadowAsync(DirectoryInfo home, string data, string old, string recent)
    {
        var project = home.CreateSubdirectory("shadow-project").FullName;
        var shadow = new ShadowGitHistory(project, data);
        Check(KeptWorkspaceCommits.Count(data, project) == null && !Directory.Exists(shadow.Repository),
            "诊断不创建缺失的影子仓库");
        var id = await shadow.CheckpointAsync(default);
        var expired = $"refs/fumo/kept/{old}/0123456789/{id}";
        var live = $"refs/fumo/kept/{recent}/0123456789/{id}";
        await Git(project, "--git-dir=" + shadow.Repository, "update-ref", expired, id);
        await Git(project, "--git-dir=" + shadow.Repository, "update-ref", live, id);
        Check(KeptWorkspaceCommits.Count(data, project) == 2, "没有普通 Git 仓库时统计已初始化的影子仓库");
        await Prune(shadow.Repository, project, default);
        Check(KeptWorkspaceCommits.Count(data, project) == 1 &&
            await Git(project, "--git-dir=" + shadow.Repository, "rev-parse", live) == id,
            "影子仓库也只清理过期引用");
        File.WriteAllText(Path.Combine(shadow.Repository, "config"), "[broken\n");
        Check(KeptWorkspaceCommits.Count(data, project) == 1, "只读统计不解析影子 Git 配置");
        await Git(project, "init", "-q");
        await Git(project, "commit", "--allow-empty", "-qm", "ordinary");
        var oid = await Git(project, "rev-parse", "HEAD");
        await Git(project, "update-ref", $"refs/fumo/kept/{recent}/abcdef1234/{oid}", oid);
        Check(KeptWorkspaceCommits.Count(data, project) == 2, "同一项目的普通仓与影子仓分别计数后合计");
        File.Delete(Path.Combine(shadow.Repository, "fumo-ready"));
        Check(KeptWorkspaceCommits.Count(data, project) == 1, "没有宿主初始化标记的影子目录不参与计数");
    }
}
