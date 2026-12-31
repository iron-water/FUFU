using Fumo;
using Fumo.Kernel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FuFuCode.Core.Backend;

namespace FuFuCode.Host.Tests;

internal static class ProjectionPoolTests
{
    [SupportedOSPlatform("windows")]
    internal static async Task<WorkspacePool> PrepareAsync(Fixture fixture, Checks checks)
    {
        // Elevated processes may create directories owned by BUILTIN\Administrators.
        // Set just the owner of fresh test roots so the real ownership check still runs.
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No current user SID for the projection test.");
        string CreateOwnedRoot(string name)
        {
            var directory = new DirectoryInfo(Path.Combine(fixture.Root, name));
            if (Path.Exists(directory.FullName)) throw new IOException("Projection fixture already exists.");
            directory.Create();
            var security = directory.GetAccessControl(AccessControlSections.Owner);
            security.SetOwner(user);
            directory.SetAccessControl(security);
            var actual = directory.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            checks.Check(user.Equals(actual), "current user owns test projection root " + name);
            return directory.FullName;
        }
        var data = fixture.Layout.Root;
        var normal = WorkspacePool.For(data);
        var service = new WorkspaceService(data);
        var root = CreateOwnedRoot("projection");
        var unregistered = Path.Combine(root, "v", "a000000001");
        checks.Check(service.ReadOwningIdentity(unregistered) is null, "an unregistered NTFS directory is not a managed pool");

        using (var held = File.Open(Path.Combine(root, "workspace.lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(150)))
        {
            await checks.ThrowsAsync<OperationCanceledException>(() => WorkspacePool.ConfigureProjectionAsync(data, root, deadline.Token),
                "projection registration waits for its exclusive pool lock");
            checks.Check(!File.Exists(Path.Combine(root, "projection-owner.json")), "waiting registration did not claim the directory");
        }

        var pool = await WorkspacePool.ConfigureProjectionAsync(data, root);
        checks.Check(pool.IsProjection && pool.Root == root && ReferenceEquals(normal, WorkspacePool.For(data)),
            "the opt-in pool coexists with the original Dev Drive selection or fallback");
        var same = await WorkspacePool.ConfigureProjectionAsync(data, root);
        checks.Equal(pool.Root, same.Root, "registering the same owned pool is idempotent");
        await checks.ThrowsAsync<IOException>(() => WorkspacePool.ConfigureProjectionAsync(Path.Combine(fixture.Root, "foreign"), root),
            "a second data root cannot claim the pool");
        await checks.ThrowsAsync<ArgumentException>(() => WorkspacePool.ConfigureProjectionAsync(data, Path.Combine(data, "overlap")),
            "the projection pool cannot overlap the data root");

        var otherData = Path.Combine(fixture.Root, "link-data");
        var occupied = CreateOwnedRoot("occupied");
        File.WriteAllText(Path.Combine(occupied, "workspace.lock"), "existing file");
        await checks.ThrowsAsync<IOException>(() => WorkspacePool.ConfigureProjectionAsync(otherData, occupied),
            "an existing nonempty file cannot be adopted as the pool lock");
        checks.Check(File.ReadAllText(Path.Combine(occupied, "workspace.lock")) == "existing file", "refusal preserved the original file");
        var alias = Path.Combine(fixture.Root, "alias");
        await JunctionAsync(alias, root);
        await checks.ThrowsAsync<IOException>(() => WorkspacePool.ConfigureProjectionAsync(otherData, alias), "a junction cannot be registered as a projection pool");
        checks.Throws<SessionExecutionException>(() => service.PinExecution(Path.Combine(alias, "v", "a000000001")).VerifyLocal(),
            "a path alias inside the projection pool cannot launch on the host");
        Directory.Delete(alias);

        var linkedLockRoot = CreateOwnedRoot("linked-lock");
        var linkedLock = Path.Combine(linkedLockRoot, "workspace.lock");
        await JunctionAsync(linkedLock, root);
        await checks.ThrowsAsync<IOException>(() => WorkspacePool.ConfigureProjectionAsync(otherData, linkedLockRoot),
            "the projection lock itself may not be linked");
        Directory.Delete(linkedLock);

        var replaced = CreateOwnedRoot("replaced");
        await WorkspacePool.ConfigureProjectionAsync(otherData, replaced);
        var original = replaced + "-original";
        Directory.Move(replaced, original);
        _ = CreateOwnedRoot("replaced");
        File.Copy(Path.Combine(original, "projection-owner.json"), Path.Combine(replaced, "projection-owner.json"));
        await checks.ThrowsAsync<IOException>(() => WorkspacePool.ConfigureProjectionAsync(otherData, replaced),
            "copying the owner marker cannot adopt a replacement directory");
        checks.Throws<SessionExecutionException>(() => new WorkspaceService(otherData).PinExecution(Path.Combine(replaced, "v", "a000000001")).VerifyLocal(),
            "the replaced projection directory cannot fall back to local execution");

        Directory.CreateDirectory(unregistered);
        var local = new WorkspaceRecord(new(fixture.ProjectDirectory, null, null, null, unregistered), "chat", "starry", fixture.ProjectDirectory,
            Path.Combine(fixture.Root, "git"), new("git"), [], true);
        File.WriteAllText(unregistered + ".json", JsonSerializer.Serialize(local, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        checks.Throws<SessionExecutionException>(() => service.PinExecution(unregistered).VerifyLocal(),
            "a normal Starry record cannot turn the projection pool into a local execution route");
        File.Delete(unregistered + ".json");
        Directory.Delete(unregistered);
        return pool;
    }

    private static async Task JunctionAsync(string link, string target)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{link}\" \"{target}\"")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var tool = Process.Start(start) ?? throw new IOException("Could not create the test junction.");
        await tool.WaitForExitAsync();
        if (tool.ExitCode != 0) throw new IOException(await tool.StandardError.ReadToEndAsync());
    }
}
