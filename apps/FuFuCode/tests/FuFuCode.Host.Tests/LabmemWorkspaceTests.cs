using FuFuCode.Daemon;

namespace FuFuCode.Host.Tests;

internal static class LabmemWorkspaceTests
{
    public static async Task RunAsync()
    {
        var checks = new Checks();
        var temp = Directory.CreateTempSubdirectory("labmem-ws-").FullName;
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "repo")).FullName;
            var data = Path.Combine(temp, "data");
            File.WriteAllText(Path.Combine(source, "base"), "base");
            File.WriteAllText(Path.Combine(source, ".git"), "private metadata");
            checks.Throws<IOException>(() => LabmemWorkspace.Open(source, source, "invalid"), "refuse recursive store");
            var team = LabmemWorkspace.Open(data, source, "root");
            var expected = team.Head;
            using var first = team.ForkLogical("one");
            using var second = team.ForkLogical("../../two");
            checks.Check(!Directory.Exists(second.Root), "default logical lease has no persistent directory");
            checks.Equal("base", File.ReadAllText(Path.Combine(await second.GetExecutionRootAsync(), "base")), "deferred member read");
            checks.Check(second.Root != await second.GetExecutionRootAsync(), "command lease is separate from logical view");
            checks.Check(!File.Exists(Path.Combine(await second.GetExecutionRootAsync(), ".git")) && Path.GetDirectoryName(first.Root) == Path.GetDirectoryName(second.Root),
                "member id cannot change destination or inherit Git metadata");
            File.WriteAllText(Path.Combine(await first.GetExecutionRootAsync(), "one"), "one");
            File.WriteAllText(Path.Combine(await second.GetExecutionRootAsync(), "two"), "two");
            first.Checkpoint();
            second.Checkpoint();
            var results = await Task.WhenAll(Task.Run(() => team.Publish(first, expected)), Task.Run(() => team.Publish(second, expected)));
            checks.Equal(1, results.Count(r => r.Published), "only one concurrent CAS winner");
            var loser = results[0].Published ? second : first;
            var winner = results.Single(r => !r.Published).Head;
            checks.Equal(team.Head, winner, "CAS loser observes the winning generation");
            checks.Check(!team.PlanMerge(loser.Current, winner).HasConflicts && team.Publish(loser, winner).Published,
                "explicit three-way retry merges independent edits");
            first.Destroy();
            second.Destroy();
            using var merged = team.ForkLogical("merged");
            checks.Check(File.Exists(Path.Combine(await merged.GetExecutionRootAsync(), "one")) && File.Exists(Path.Combine(await merged.GetExecutionRootAsync(), "two")), "merged tree retains both edits");
            var child = team.Child("nested", merged.Current);
            using var nested = child.ForkLogical("n");
            File.WriteAllText(Path.Combine(await nested.GetExecutionRootAsync(), "base"), "nested");
            nested.Checkpoint();
            checks.Throws<ArgumentException>(() => team.Publish(nested, team.Head), "child cannot publish to parent branch");
            checks.Check(child.Publish(nested, child.Head).Published && merged.RefreshFrom(child.Head).Conflicts.Count == 0,
                "nested branch refreshes explicitly");
            checks.Equal("nested", File.ReadAllText(Path.Combine(await merged.GetExecutionRootAsync(), "base")), "child delta imported into member");
            checks.Equal("base", File.ReadAllText(Path.Combine(source, "base")), "user checkout unchanged");
            nested.Destroy();
            using var competing = team.ForkLogical("competing");
            File.WriteAllText(Path.Combine(await competing.GetExecutionRootAsync(), "base"), "competing");
            competing.Checkpoint();
            checks.Check(team.Publish(competing, team.Head).Published, "competing edit committed to team branch");
            var head = team.Head;
            var blocked = team.Publish(merged, head);
            checks.Check(!blocked.Published && blocked.Plan?.HasConflicts == true && team.Head == head, "same-path conflict leaves branch intact");
            var checkpoint = merged.Current;
            merged.Dispose();
            var reopened = LabmemWorkspace.Open(data, source, "root");
            using var restored = reopened.Resume("merged");
            checks.Equal(checkpoint, restored.Current, "resume member from durable binding");
            restored.Destroy();
            checks.Check(!Directory.Exists(restored.Root), "explicit retirement removes only owned fork");

            // Unreadable / locked child entries in source (e.g. AppContainer sandbox leftover or exclusively locked file)
            // must be skipped during initial fork baseline instead of crashing workspace: "rw" for the whole repo.
            var dirtySource = Directory.CreateDirectory(Path.Combine(temp, "dirty-repo")).FullName;
            File.WriteAllText(Path.Combine(dirtySource, "keep.txt"), "keep-content");
            var workDir = Directory.CreateDirectory(Path.Combine(dirtySource, ".work")).FullName;
            var lockedPath = Path.Combine(workDir, "locked.tmp");
            string? deniedDir = null;
            System.Security.AccessControl.FileSystemAccessRule? denyRule = null;
            using (var exclusiveLock = new FileStream(lockedPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                exclusiveLock.Write("busy"u8);
                exclusiveLock.Flush();
                try
                {
                    if (OperatingSystem.IsWindows())
                    {
                        deniedDir = Directory.CreateDirectory(Path.Combine(workDir, "denied-sandbox")).FullName;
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

                    var resilient = LabmemWorkspace.Open(data, dirtySource, "unreadable-skip");
                    using var isolated = resilient.ForkLogical("worker-1");
                    checks.Equal("keep-content", File.ReadAllText(Path.Combine(await isolated.GetExecutionRootAsync(), "keep.txt")),
                        "fork succeeds and preserves normal files despite unreadable/locked source children");
                    checks.Check(!File.Exists(Path.Combine(await isolated.GetExecutionRootAsync(), ".work", "locked.tmp")),
                        "exclusively locked child file is excluded from baseline");
                    if (deniedDir != null)
                        checks.Check(!Directory.Exists(Path.Combine(await isolated.GetExecutionRootAsync(), ".work", "denied-sandbox")),
                            "ACL-denied child directory is excluded from baseline");
                }
                finally
                {
                    if (deniedDir != null && denyRule != null && OperatingSystem.IsWindows())
                    {
                        var dirInfo = new DirectoryInfo(deniedDir);
                        var restoreAcl = dirInfo.GetAccessControl();
                        restoreAcl.RemoveAccessRule(denyRule);
                        dirInfo.SetAccessControl(restoreAcl);
                    }
                }
            }
        }
        finally { Starry.Trees.DeleteDirectory(temp); }
    }
}
