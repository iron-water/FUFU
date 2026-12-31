using System.Diagnostics;
using global::Fumo;
using Starry.Store;

namespace FuFuCode.Fumo.Tests;

internal static class WorkspacePolicyTests
{
    public static async Task RunAsync(Checks checks)
    {
        var home = Directory.CreateTempSubdirectory("policy-");
        try
        {
            var project = home.CreateSubdirectory("source");
            var storage = Path.Combine(home.FullName, "storage");
            var secret = Guid.NewGuid().ToString("N");
            void Write(string path, string text)
            {
                var file = Path.Combine(project.FullName, path);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllText(file, text);
            }
            Write(".gitignore", ".env\n.env.local\n*.private\n/cache/\n");
            Write(".env", secret);
            Write(".env.local", secret);
            Write(".env.example", "example");
            Write(".env.production", secret);
            Write("cache/drop.txt", "ignored");
            Write("nested/cache/keep.txt", "tracked");
            Write("nested/.gitignore", "!keep.private\nlocal/\n");
            Write("nested/keep.private", "tracked");
            Write("nested/drop.private", "ignored");
            Write("nested/local/drop.txt", "ignored");
            Write("nested/other/local", "regular file with a directory-only ignore name");
            Write("obj/stale", "old");
            Write("bin/stale", "old");
            Write("A.cs", "public class A { }");
            Write("B.cs", "public class B { }");
            Write("Fixture.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net{Environment.Version.Major}.0</TargetFramework>
                    <RestoreSources>$(MSBuildThisFileDirectory)</RestoreSources>
                    <NuGetAudit>false</NuGetAudit>
                  </PropertyGroup>
                </Project>
                """);
            var branch = WorkspaceBranch.Open(storage, project.FullName, "team");
            var store = branch.Project.Store;
            void CheckManifest(string head)
            {
                var manifest = store.Manifest(new GenerationId(head));
                foreach (var path in new[] { ".env", ".env.local", ".env.production", "cache", "nested/drop.private", "nested/local", "new.private" })
                    checks.Check(manifest.GetEntry(path) == null, "excluded from state: " + path);
                checks.Check(!manifest.Entries.Any(entry => entry.RelativePath.Split(Path.DirectorySeparatorChar)
                    .Any(segment => segment is "obj" or "bin")), "no compiler output in state");
                foreach (var path in new[] { ".env.example", "nested/cache/keep.txt", "nested/keep.private", "nested/other/local" })
                    checks.Check(manifest.GetEntry(path) != null, "tracked: " + path);
            }
            CheckManifest(branch.Head);
            // A changed project .gitignore must not silently change a live team's policy.
            Write(".gitignore", "");
            branch = WorkspaceBranch.Open(storage, project.FullName, "team", initialize: false);
            using var first = branch.ForkLogical("first");
            using var second = branch.ForkLogical("second");
            checks.Check(!Directory.Exists(second.Root), "logical fork has no seed directory");
            async Task Compile(WorkspaceBranch.Lease lease, string name)
            {
                var root = await lease.GetExecutionRootAsync();
                foreach (var path in new[] { ".env", ".env.local" })
                    checks.Check(File.ReadAllText(Path.Combine(root, path)) == secret, "seed available to build");
                checks.Check(!File.Exists(Path.Combine(root, ".env.production")), "other environments are not injected");
                File.WriteAllText(Path.Combine(root, ".env"), name);
                File.WriteAllText(Path.Combine(root, "new.private"), name);
                File.WriteAllText(Path.Combine(root, name + ".cs"), $"public class {name} {{ public const int Edited = 1; }}");
                var start = new ProcessStartInfo("dotnet")
                {
                    WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                    ArgumentList = { "build", "Fixture.csproj", "--artifacts-path", "tmp/artifacts-p0-policy", "--disable-build-servers", "-warnaserror", "--nologo" }
                };
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                var log = await output + await error;
                checks.Check(process.ExitCode == 0, process.ExitCode == 0 ? $"build {name}" : log);
                var obj = Path.Combine(root, "tmp", "artifacts-p0-policy", "obj");
                checks.Check(Directory.EnumerateFiles(obj, "Fixture.dll", SearchOption.AllDirectories).Any(), "real compiler output");
                File.WriteAllText(Path.Combine(obj, "collision"), name);
                CheckManifest(lease.Checkpoint());
            }
            await Compile(first, "A");
            await Compile(second, "B");
            foreach (var lease in new[] { first, second })
            {
                var result = branch.Publish(lease, branch.Head);
                checks.Check(result.Published && result.Plan?.HasConflicts != true && result.WorkspaceUpdateError is null,
                    $"publication {result.Published}, conflicts [{string.Join(", ", result.Plan?.Conflicts ?? [])}], update {result.WorkspaceUpdateError}");
                CheckManifest(branch.Head);
            }
            first.Destroy();
            second.Destroy();
            using var merged = branch.ForkLogical("merged");
            foreach (var path in new[] { "A.cs", "B.cs" })
                checks.Check(File.ReadAllText(Path.Combine(await merged.GetExecutionRootAsync(), path)).Contains("Edited"), "published " + path);
            checks.Check(File.ReadAllText(Path.Combine(project.FullName, ".env")) == secret &&
                File.ReadAllText(Path.Combine(await merged.GetExecutionRootAsync(), ".env")) == secret, "seed edits are private to the member");
            merged.Destroy();
            var seedBytes = System.Text.Encoding.UTF8.GetBytes(secret);
            checks.Check(!Directory.EnumerateFiles(store.Root, "*", SearchOption.AllDirectories)
                .Any(path => File.ReadAllBytes(path).AsSpan().IndexOf(seedBytes) >= 0),
                "no seed bytes in store payload or metadata");
            var link = Path.Combine(project.FullName, ".env");
            File.Delete(link);
            try { File.CreateSymbolicLink(link, Path.Combine(project.FullName, "A.cs")); }
            catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { }
            if (File.Exists(link))
            {
                using var linked = branch.ForkLogical("linked");
                await checks.ThrowsAsync<IOException>(() => linked.GetExecutionRootAsync().AsTask(), "refuse a replaced seed link");
                linked.Destroy();
                checks.Check(!Directory.Exists(branch.MemberRoot("linked")), "failed injection cleans up its new view");
            }
            branch.RetireStorage();
        }
        finally { Starry.Trees.DeleteDirectory(home.FullName); }
    }
}
