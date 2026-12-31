using global::Fumo;
using global::Fumo.Kernel;
using global::Fumo.Security;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;
using Fumo.Shell;

namespace FuFuCode.Fumo.Tests;

internal static class LogicalWorkspaceToolTests
{
    public static async Task RunAsync(Checks checks)
    {
        var home = Directory.CreateTempSubdirectory("fl");
        try
        {
            var source = home.CreateSubdirectory("p").FullName;
            var storage = Path.Combine(home.FullName, "s");
            var seed = Path.Combine(source, "seed.txt");
            File.WriteAllText(seed, "first\r\nsecond\r\n");
            File.WriteAllText(Path.Combine(source, ".gitignore"), "ignore.txt\n");
            File.WriteAllText(Path.Combine(source, "ignore.txt"), "first\n");
            var sub = Directory.CreateDirectory(Path.Combine(source, "nested")).FullName;
            File.WriteAllText(Path.Combine(sub, ".gitignore"), "local.txt\n");
            File.WriteAllText(Path.Combine(sub, "local.txt"), "first\n");
            File.WriteAllText(Path.Combine(sub, "b.txt"), "first\nsecond\n");
            // 放入 24 个冷批读测试文件，确保逻辑 grep 触发 SnapshotStore.VisitFilesBatch(QD=64) 路径并验证顺序与计数等价。
            var bulkDir = Directory.CreateDirectory(Path.Combine(source, "bulk")).FullName;
            for (var i = 0; i < 24; i++)
                File.WriteAllText(Path.Combine(bulkDir, $"item_{i:00}.txt"), i % 4 == 0 ? $"bulk_needle_{i}\n" : $"filler_{i}\n");
            var branch = WorkspaceBranch.Open(storage, source, "logical");
            if (branch.Backend != CheckpointBackends.Refs) { Console.WriteLine("SKIP logical-workspace needs Store"); return; }
            var basis = branch.Head;
            var a = Create("writer");
            var b = Create("peer");
            var c = Create("conflict");
            ProductionToolDispatcher Create(string member)
            {
                using var lease = branch.ForkLogical(member);
                var root = lease.Root;
                checks.Check(lease.IsLogical && !Path.Exists(root) && lease.Base == basis && lease.Current == basis,
                    "no placeholder directory for " + member);
                checks.Throws<IOException>(() => branch.Resume(member).Dispose(), "one active lease per logical member");
                return new ProductionToolDispatcher(root)
                {
                    LogicalLeaseFactory = () => WorkspaceBranch.Open(storage, source, "logical", initialize: false).Resume(member),
                    SecurityEvaluator = new SecurityPolicyEvaluator(new(Path.Combine(home.FullName, "data")), root)
                        { ManagedWorkspaceRoot = root }
                };
            }
            checks.Throws<IOException>(() => branch.RetireStorage(), "no retirement while logical branches remain");
            checks.Throws<IOException>(() => branch.Fork("writer").Dispose(), "ordinary fork cannot steal a logical root");
            async Task<PureToolResult> Call(ProductionToolDispatcher tools, string name, object args, bool ok = true)
            {
                var call = new PureToolCall(Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args));
                var result = await tools.DispatchAsync(call);
                checks.Check(result.Success == ok, $"{name}: {result.Content}");
                checks.Check(!Path.Exists(tools.WorkspaceRoot), name + " kept the fork logical");
                return result;
            }
            var read = await Call(a, "read_file", new { path = "seed.txt:2-2", limit = 200 });
            checks.Check(read.Content.Contains("second") && !read.Content.Contains("first"), "logical selected lines preserved with default limit");
            checks.Check((await Call(a, "list_dir", new { filePath = "." })).Content.Contains("nested"), "logical directory with filePath alias");
            var glob = await Call(a, "glob_files", new { pattern = "**/*.txt" });
            var grep = await Call(a, "grep_search", new { pattern = "first", glob = "**/*.txt", literal = true });
            foreach (var output in new[] { glob.Content, grep.Content })
                checks.Check(output.Contains("seed.txt") && output.Contains("nested/b.txt") && !output.Contains("ignore.txt") &&
                    !output.Contains("local.txt"), "root and nested ignore rules: " + output);
            var logicalBasenameGlob = await Call(a, "glob_files", new { pattern = "b.txt" });
            checks.Check(logicalBasenameGlob.Content.Contains("nested/b.txt"), "logical glob_files slash-less basename finds nested file");
            var logicalAnchoredGrep = await Call(a, "grep_search", new { path = "nested/b.txt", pattern = "second", glob = "nested/*.txt" });
            checks.Check(logicalAnchoredGrep.Content.Contains("second"), "logical single-file grep_search matches workspace-anchored glob");
            var logicalBulkCount = await Call(a, "grep_search", new { path = "bulk", pattern = "bulk_needle_", literal = true, output_mode = "count" });
            checks.Check(logicalBulkCount.Content.Contains("bulk/item_00.txt") && logicalBulkCount.Content.Contains("bulk/item_20.txt") &&
                !logicalBulkCount.Content.Contains("bulk/item_01.txt"), "logical bulk grep via VisitFilesBatch matches exact files: " + logicalBulkCount.Content);
            var logicalBulkFiles = await Call(a, "grep_search", new { path = "bulk", pattern = "bulk_needle_", literal = true, output_mode = "files_with_matches" });
            checks.Check(logicalBulkFiles.Content.IndexOf("bulk/item_00.txt", StringComparison.Ordinal) <
                logicalBulkFiles.Content.IndexOf("bulk/item_20.txt", StringComparison.Ordinal), "logical bulk grep preserves deterministic DFS order");
            a.Mode = PermissionMode.Plan;
            await Call(a, "write_file", new { path = "seed.txt", content = "not allowed" }, false);
            a.Mode = PermissionMode.Default;
            await Call(a, "write_file", new { path = seed, content = "outside" }, false);
            await Call(a, "edit_file", new { files = new[] {
                new { path = "seed.txt", old_string = "first", new_string = "bad" },
                new { path = "nested/b.txt", old_string = "missing", new_string = "bad" } } }, false);
            using (var viewed = branch.Resume("writer"))
                checks.Check(viewed.IsLogical && viewed.Current == basis, "rejected edits are atomic and never materialize");
            await Call(a, "write_file", new { path = "new/deep.txt", content = "one" });
            await Call(a, "write_file", new { path = "new/deep.txt", content = " two", append = true });
            await Call(a, "edit_file", new { files = new[] {
                new { path = "seed.txt", old_string = "first", new_string = "writer" },
                new { path = "new/deep.txt", old_string = "one two", new_string = "done" } } });
            await Call(b, "write_file", new { path = "peer.txt", content = "parallel" });
            await Call(c, "write_file", new { path = "seed.txt", content = "conflict" });
            checks.Check(!Path.Exists(a.WorkspaceRoot) && !Path.Exists(b.WorkspaceRoot) && !Path.Exists(c.WorkspaceRoot) &&
                branch.Head == basis && File.ReadAllText(seed).StartsWith("first"), "six tools without execution trees or publication");
            using (var peer = branch.Resume("peer"))
            {
                var published = branch.Publish(peer, basis);
                checks.Check(published.Published && published.WorkspaceUpdateError == null && peer.Base == peer.Current,
                    "logical fast-forward advances the reviewed marker");
                peer.Destroy();
            }
            using (var writer = branch.Resume("writer"))
            {
                checks.Check(!branch.Publish(writer, basis).Published, "stale target refused");
                var merged = branch.Publish(writer, branch.Head);
                checks.Check(merged.Published && merged.WorkspaceUpdateError == null && writer.IsLogical &&
                    writer.Current == writer.Base && !Path.Exists(writer.Root), "disjoint logical publication without a directory");
                checks.Check(!writer.RefreshFrom(merged.Head).HasConflicts && writer.IsLogical && writer.Current == merged.Head,
                    "refresh a nested result without materialization");
            }
            using (var conflict = branch.Resume("conflict"))
            {
                var expected = branch.Head;
                var failed = branch.Publish(conflict, expected);
                checks.Check(!failed.Published && failed.Plan is { HasConflicts: true } && branch.Head == expected &&
                    !Path.Exists(conflict.Root), "competing path leaves both heads untouched");
                conflict.Destroy();
            }
            using (var copy = branch.Fork("ordinary"))
            {
                checks.Check(File.ReadAllText(Path.Combine(await copy.GetExecutionRootAsync(), "seed.txt")) == "writer\r\nsecond\r\n" &&
                    File.ReadAllText(Path.Combine(await copy.GetExecutionRootAsync(), "new", "deep.txt")) == "done" &&
                    File.ReadAllText(Path.Combine(await copy.GetExecutionRootAsync(), "peer.txt")) == "parallel", "writable sibling sees the merged tree");
                copy.Destroy();
            }
            await Call(a, "write_file", new { path = "pending.txt", content = "ready" });
            if (OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Pwsh) != null)
            {
                var command = await Call(a, "run_command", new { shell = "pwsh",
                    command = "if ((Get-Content pending.txt) -ne 'ready') { throw 'incomplete' }; Set-Content from-command.txt live" });
                checks.Check(command.ExitCode == 0 && command.Observed is [{ Kind: ObservationKind.WholeTree }] && command.StateAfter != null && !Path.Exists(a.WorkspaceRoot),
                    "first external command sees the complete latest tree: " + command.Content);
                checks.Check((await Call(a, "read_file", new { path = "from-command.txt" })).Content.Contains("live"),
                    "logical file tools see captured source");
            }
            using (var writer = branch.Resume("writer"))
            {
                var execution = await writer.GetExecutionRootAsync();
                checks.Check(writer.IsLogical && writer.Current != writer.Base, "materialization does not mark pending work published");
                File.WriteAllText(Path.Combine(execution, "checkpoint.txt"), "sealed");
                var sealedHead = writer.Checkpoint();
                File.WriteAllText(Path.Combine(execution, "checkpoint.txt"), "unsealed");
                var published = branch.Publish(writer, branch.Head);
                checks.Check(published.Published && published.WorkspaceUpdateError == null && published.Head == sealedHead,
                    "publish only the reviewed physical checkpoint");
            }
            using (var writer = branch.Resume("writer"))
            {
                checks.Check(writer.Base != writer.Current && writer.IsLogical, "return captures later edits without moving the publication marker");
                writer.Destroy();
            }
            using (var verify = branch.Fork("verify"))
            {
                checks.Check(File.ReadAllText(Path.Combine(await verify.GetExecutionRootAsync(), "checkpoint.txt")) == "sealed", "no unsealed publication");
                verify.Destroy();
            }
            using (var orphan = branch.ForkLogical("orphan")) { }
            var unknown = Directory.CreateDirectory(branch.MemberRoot("orphan")).FullName;
            File.WriteAllText(Path.Combine(unknown, "keep"), "untouched");
            checks.Throws<IOException>(() => branch.Resume("orphan").Dispose(), "directory without binding refused");
            checks.Check(File.ReadAllText(Path.Combine(unknown, "keep")) == "untouched", "preserve unowned files");
            Directory.Delete(unknown, true);
            using (var orphan = branch.Resume("orphan")) orphan.Destroy();
            branch.RetireStorage();
        }
        finally
        {
            foreach (var path in Directory.EnumerateFiles(home.FullName, "*", SearchOption.AllDirectories))
                File.SetAttributes(path, FileAttributes.Normal);
            home.Delete(true);
        }
    }
}
