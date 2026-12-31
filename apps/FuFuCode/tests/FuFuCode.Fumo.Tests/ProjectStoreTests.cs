using System.Text.Json;
using Fumo;
using Fumo.Kernel;
using Starry.Store;

namespace FuFuCode.Fumo.Tests;

internal static class ProjectStoreTests
{
    public static async Task RunAsync(Checks checks)
    {
        var temp = Directory.CreateTempSubdirectory("fumo-project-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        try
        {
            var windows = OperatingSystem.IsWindows();
            var shell = windows ? "pwsh" : "sh";
            var toolchain = shell + "-fixture";
            var source = temp.CreateSubdirectory("project").FullName;
            var data = temp.CreateSubdirectory("data").FullName;
            await CheckDerivedPoliciesAsync(checks, temp, data, ct);
            string FilePath(string path) => Path.Combine(source, path);
            foreach (var directory in new[] { ".idea", ".vs", "cache", "src", ".fumo" })
                Directory.CreateDirectory(FilePath(directory));
            File.WriteAllText(FilePath(".gitignore"), ".env\n*.ignored\n");
            File.WriteAllText(FilePath(".env"), "local-1");
            File.WriteAllText(FilePath("src/index.txt"), "one");
            File.WriteAllText(FilePath("custom.lock"), "version-a");
            File.WriteAllText(FilePath(".fumo/workspace.json"), JsonSerializer.Serialize(new
            {
                slotCapacity = 1, toolchain, lockfiles = new[] { "custom.lock" },
                derived = new[] { "cache/" }, exclude = new[] { "private.txt" }, track = new[] { "keep.ignored" },
                check = windows ? "if ((Get-Content src/index.txt) -ne 'one' -and !(Test-Path cache/reused)) { exit 7 }"
                    : "test -f cache/reused || grep -qx one src/index.txt || exit 7",
                checkShell = shell
            }));
            foreach (var file in new[] { ".vs/header", ".idea/header", "private.txt", "keep.ignored", "skip.ignored", "cache/build" })
                File.WriteAllText(FilePath(file), "test");
            File.WriteAllBytes(FilePath("image.png"), Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/w8AAgMBAp6pVjMAAAAASUVORK5CYII="));
            var history = new RefsCheckpointHistory(source, data);
            var before = await history.CheckpointAsync(ct);
            var team = WorkspaceBranch.Open(data, source, "test", ct: ct);
            var other = WorkspaceBranch.Open(data, source, "other", ct: ct);
            var project = history.Project;
            checks.Check(ReferenceEquals(team.Project, project) && ReferenceEquals(other.Project, project),
                "ordinary history and two independent teams resolve one project database and scheduler");
            var manifest = project.Store.Manifest(new(before));
            checks.Check(manifest.GetEntry("keep.ignored") != null && new[] { ".vs", ".idea", ".env", "cache", "skip.ignored", "private.txt" }
                .All(file => manifest.GetEntry(file) == null), "configuration overrides ignored outputs and always excludes IDE state");
            await checks.ThrowsAsync<NotSupportedException>(() => history.RestoreAsync(before, ct), "user directory is never a restore target");
            await using var fork = await history.ForkAsync(new(source, source), before, ct);
            var chat = new RefsCheckpointHistory(fork.Root, data);
            checks.Check(!Directory.Exists(fork.Root) && chat.LogicalLeaseFactory != null && ReferenceEquals(chat.Project, project),
                "ordinary fork opens logically in the same project");
            var tools = new ProductionToolDispatcher(fork.Root) { LogicalLeaseFactory = chat.LogicalLeaseFactory };
            Task<PureToolResult> Call(string name, object args, string? id = null) =>
                tools.DispatchAsync(new(id ?? Guid.NewGuid().ToString("N"), name, JsonSerializer.Serialize(args)), ct);
            var media = await Call("read_file", new { path = "image.png" });
            checks.Check(media.Success && media.Observed is [{ Kind: ObservationKind.File }] && !Path.Exists(project.Store.Root + ".slots"),
                "single media extraction records the original digest without borrowing a slot " + media.Content);
            var write = await Call("write_file", new { path = "custom.lock", content = "version-b" });
            checks.Check(write.Success && project.KeyFor(new(write.StateAfter!)) != project.KeyFor(new(before)), "configured locks key the dependency cache");
            await chat.RestoreAsync(before, ct);
            checks.Check(await chat.CheckpointAsync(ct) == before, "restore advances only the logical chat reference");
            var sessionA = WorkspaceTimeline.CreateSessionRef(project, "session-a", before, ct);
            var sessionB = WorkspaceTimeline.CreateSessionRef(project, "session-b", before, ct);
            using (var a = sessionA())
            using (var b = sessionB())
            {
                checks.Check(a.Root == source && b.Root == source, "chat views share a declared root");
                await using (var running = await a.BorrowAsync(ct))
                {
                    b.Destroy();
                    checks.Throws<IOException>(() => a.Destroy(), "retirement checks the running session ref, not the project path");
                    checks.Check(WorkspaceTimeline.ResolveSessionRef(project, "session-b") == null &&
                        WorkspaceTimeline.ResolveSessionRef(project, "session-a") != null, "retiring the idle session preserves the active ref");
                }
                a.Destroy();
            }
            var head = new GenerationId(team.Head);
            checks.Check(project.FindCheckEvidence(head, head, true, ct) == null, "missing export evidence does not run a check");
            await using (var warm = await project.Slots.BorrowAsync(head, project.KeyFor(head), ct: ct))
            {
                Directory.CreateDirectory(Path.Combine(warm.Root, "cache"));
                File.WriteAllText(Path.Combine(warm.Root, "cache", "reused"), "derived artifact");
            }
            var warmHead = await project.CheckAsync(head, head, false, ct);
            checks.Check(!warmHead.CleanSlot && warmHead.ExitCode == 0 && project.FindCheckEvidence(head, head, true, ct) == null,
                "hot evidence cannot satisfy a clean export lookup");
            var change = await Call("write_file", new { path = "src/index.txt", content = "two" });
            var changed = new GenerationId(change.StateAfter!);
            var hot = await project.CheckAsync(head, changed, false, ct);
            checks.Check(hot.ExitCode == 0 && hot.SlotId == warmHead.SlotId && !hot.CleanSlot, "one warm slot produces two passing observations");
            var failed = await project.CheckAsync(head, changed, true, ct);
            checks.Check(failed is { CleanSlot: true, ExitCode: 7 } && project.Slots.IsFlaky(failed.Before) &&
                project.FindCheckEvidence(head, changed, false, ct) == null && project.Slots.EffectivePolicy(toolchain) == DerivedPolicy.CleanAll,
                "a nonzero exit reaches the ledger and invalidates hot evidence while lowering the toolchain policy");
            checks.Check(project.Slots.PendingRechecks().Count == 0 && project.FindCheckEvidence(head, head, true, ct) is { CleanSlot: true, ExitCode: 0 },
                "after releasing the sole slot the host cleanly rechecks the affected team head once");
            await chat.RestoreAsync(before, ct);
            var verify = await project.CheckAsync(new(before), new(before), true, ct);
            var hit = await project.CheckAsync(new(before), new(before), false, ct);
            checks.Check(verify == hit && verify.Before == verify.After && verify.ExitCode == 0, "host check reuses passing evidence for an identical environment");
            var result = await Call("run_command", new
            {
                shell, cwd = "src",
                command = windows
                    ? "Write-Output $pwd.Path; Write-Output ($pwd.Path | ConvertTo-Json); Write-Output ([int]$env:FUMO_PORT_END - [int]$env:FUMO_PORT_START); Set-Content ../from-command.txt written; exit 7"
                    : "pwd; echo $((FUMO_PORT_END - FUMO_PORT_START)); echo written > ../from-command.txt; exit 7"
            });
            checks.Check(result is { Success: true, ExitCode: 7, Observed: [{ Kind: ObservationKind.WholeTree }] } &&
                result.StateAfter != before && result.Content.Contains("63") && result.Content.Contains(ProductionToolDispatcher.LogicalRoot) &&
                !result.Content.Contains(".slots") && !File.Exists(FilePath("from-command.txt")), "scoped cwd, ports, redaction and capture on nonzero exit " + result.Content);
            checks.Check((await Call("read_file", new { path = "from-command.txt" })).Content.Contains("written") && !Path.Exists(fork.Root),
                "file tools return to the logical view after a command");
            var escape = await Call("run_command", new { shell, cwd = "..", command = "exit 0" });
            checks.Check(!escape.Success && !escape.Content.Contains(".slots"), "command cannot escape through cwd");
            if (OperatingSystem.IsWindows())
            {
                var mapped = await Call("run_command", new { shell = "pwsh", command = "Write-Output ([uri]'file:///C:/WORKSPACE/src/index.txt').AbsoluteUri; Get-Content c:/WoRkSpAcE/src/index.txt" });
                checks.Check(mapped.ExitCode == 0 && mapped.Content.Contains("file:///C:/workspace/src/index.txt") &&
                    mapped.Content.Contains("one") && !mapped.Content.Contains(".slots"), "case-insensitive slash and URI mappings " + mapped.Content);
                var children = await Call("run_command", new { shell = "pwsh", command = "$child=Start-Process pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep 30' -PassThru; [Console]::WriteLine('child=' + $child.Id)" });
                var pid = int.Parse(System.Text.RegularExpressions.Regex.Match(children.Content, @"child=(\d+)").Groups[1].Value);
                bool running;
                try { using var child = System.Diagnostics.Process.GetProcessById(pid); running = !child.HasExited; }
                catch (ArgumentException) { running = false; }
                checks.Check(!running, "the job has no live descendants when the slot returns");
            }
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tools.HostExecutionAudit = (_, phase, _) => { if (phase == "process-started") started.TrySetResult(); };
            var background = Call("run_command", new
            {
                shell,
                command = windows
                    ? "$limit=[DateTime]::UtcNow.AddSeconds(8); while (-not (Test-Path signal.txt)) { if ([DateTime]::UtcNow -gt $limit) { exit 9 }; Start-Sleep -Milliseconds 40 }; Copy-Item signal.txt echoed.txt"
                    : "i=0; until test -f signal.txt; do i=$((i+1)); test $i -lt 200 || exit 9; sleep 0.04; done; cp signal.txt echoed.txt"
            }, "watch");
            await started.Task.WaitAsync(ct);
            checks.Check(WorkspaceExecution.ForegroundActive(fork.Root), "in-flight command owns a foreground lease");
            tools.SuspendCommand("watch");
            checks.Check(!WorkspaceExecution.ForegroundActive(fork.Root), "suspension transfers ownership to the background");
            var queued = Call("run_command", new { shell, command = windows ? "Write-Output $env:FUMO_PORT_START" : "echo $FUMO_PORT_START" });
            checks.Check(!queued.IsCompleted, "a second process waits for the only slot");
            var signal = await Call("write_file", new { path = "signal.txt", content = "followed" });
            var done = await background;
            checks.Check((await queued).ExitCode == 0, "command admission resumes after the server exits");
            checks.Check(signal.Success && done.ExitCode == 0 && (await Call("read_file", new { path = "echoed.txt" })).Content.Contains("followed"),
                "Follow updates a running reader and captures its output when it exits " + done.Content);
            using (var member = team.ForkLogical("external", ct))
            {
                await using (var cli = await member.BorrowAsync(ct))
                {
                    checks.Check(cli.Ports.Count == 2 && File.ReadAllText(Path.Combine(cli.Root, ".env")) == "local-1", "external turn owns its seeded directory");
                    File.WriteAllText(Path.Combine(cli.Root, ".env"), "temporary");
                    File.WriteAllText(Path.Combine(cli.Root, "cli.txt"), "cli");
                }
                File.Delete(FilePath(".env"));
                await using (var next = await member.BorrowAsync(ct))
                    checks.Check(!File.Exists(Path.Combine(next.Root, ".env")), "a removed seed cannot leak to the next borrower");
                checks.Check(project.Store.Manifest(new(member.Checkpoint(ct))).GetEntry("cli.txt") != null, "CLI return captures even without an explicit checkpoint");
                member.Destroy();
            }
            team.RetireStorage();
            checks.Check(project.Store.Manifest(new(other.Head)).GetEntry("custom.lock") != null && !File.Exists(FilePath("signal.txt")),
                "retiring a team preserves the other team and user tree");
        }
        finally { Starry.Trees.DeleteDirectory(temp.FullName); }
    }

    private static async Task CheckDerivedPoliciesAsync(Checks checks, DirectoryInfo temp, string data, CancellationToken ct)
    {
        const string msbuild = "dotnet-msbuild";
        var cases = new (string? Toolchain, string? Policy, DerivedPolicy Expected)[]
        {
            (msbuild, "Trust", DerivedPolicy.Trust),
            (msbuild, null, DerivedPolicy.CleanAffected),
            (null, "Trust", DerivedPolicy.CleanAffected),
            ("other", "Trust", DerivedPolicy.CleanAffected),
            ("Dotnet-MSBuild", "Trust", DerivedPolicy.CleanAffected),
            (msbuild, "trust", DerivedPolicy.CleanAffected),
            (msbuild, "CleanAll", DerivedPolicy.CleanAll)
        };
        var json = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        foreach (var (toolchain, derivedPolicy, expected) in cases)
        {
            var source = temp.CreateSubdirectory("policy-" + Guid.NewGuid().ToString("N"));
            var config = source.CreateSubdirectory(".fumo");
            File.WriteAllText(Path.Combine(config.FullName, "workspace.json"), JsonSerializer.Serialize(new
            {
                slotCapacity = 1, toolchain, derivedPolicy,
                check = OperatingSystem.IsWindows() ? "if (!(Test-Path obj/previous.cs)) { exit 7 }" : "test -f obj/previous.cs || exit 7"
            }, json));
            File.WriteAllText(Path.Combine(source.FullName, "Probe.csproj"), "<Project />");
            File.WriteAllText(Path.Combine(source.CreateSubdirectory("other").FullName, "Other.csproj"), "<Project />");
            var input = Path.Combine(source.FullName, "Required.cs");
            File.WriteAllText(input, "class Required {}");
            var project = ProjectStore.Open(source.FullName, data, ct);
            var before = project.Collect(ct);
            File.Delete(input);
            var deleted = project.Collect(ct);
            using var session = WorkspaceTimeline.CreateSessionRef(project, "switch", before.Value, ct)();

            async Task SwitchAsync(DerivedPolicy policy)
            {
                if (session.Current != before.Value) session.SetCurrent(before.Value, ct);
                string root;
                await using (var warm = await session.BorrowAsync(ct))
                {
                    root = warm.Root;
                    foreach (var directory in new[] { "obj", "other/obj" })
                    {
                        var output = Directory.CreateDirectory(Path.Combine(root, directory));
                        File.Copy(Path.Combine(root, "Required.cs"), Path.Combine(output.FullName, "previous.cs"), overwrite: true);
                    }
                }
                session.SetCurrent(deleted.Value, ct);
                await using var next = await session.BorrowAsync(ct);
                checks.Check(next.Root == root && !File.Exists(Path.Combine(root, "Required.cs")) &&
                    File.Exists(Path.Combine(root, "obj/previous.cs")) == (policy == DerivedPolicy.Trust) &&
                    File.Exists(Path.Combine(root, "other/obj/previous.cs")) == (policy != DerivedPolicy.CleanAll),
                    $"{toolchain ?? "unset"}/{derivedPolicy ?? "unset"} switches the same slot with {policy}");
            }

            await SwitchAsync(expected);
            if (expected != DerivedPolicy.Trust) continue;
            var hot = await project.CheckAsync(before, deleted, false, ct);
            var clean = await project.CheckAsync(before, deleted, true, ct);
            checks.Check(hot is { CleanSlot: false, ExitCode: 0 } && clean is { CleanSlot: true, ExitCode: 7 } &&
                project.Slots.IsFlaky(hot.Before) && project.Slots.EffectivePolicy(msbuild, DerivedPolicy.Trust) == DerivedPolicy.CleanAffected,
                "a stale generated file masks deletion only on the hot slot and downgrades explicit MSBuild Trust");
            await SwitchAsync(DerivedPolicy.CleanAffected);
        }
    }
}
