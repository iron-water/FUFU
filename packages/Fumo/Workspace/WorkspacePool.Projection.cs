using Fumo.Kernel;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Fumo;

public sealed partial class WorkspacePool
{
    private const string ProjectionSettings = "workspace-projection-pool.json";
    private const string ProjectionConfigLock = "workspace-pools.lock";
    private const string ProjectionOwner = "projection-owner.json";
    private const string ProjectionLock = "workspace.lock";
    private sealed record ProjectionRegistration(string Root, string DataRoot, WorkspaceDirectoryStamp Identity);
    private readonly ProjectionRegistration? projection;
    public bool IsProjection => projection is not null;

    private WorkspacePool(ProjectionRegistration projection)
    {
        this.projection = projection;
        Root = projection.Root;
        DataRoot = projection.DataRoot;
        Options = new();
        Support = new(false, "NTFS projection pool");
        symbolicLinkIssue = new(() => null);
    }

    /// <summary>Explicitly register a separate NTFS pool for projected workspaces. The pool remains
    /// bound to this data root and directory identity. Calling again with the same root is safe.</summary>
    public static async Task<WorkspacePool> ConfigureProjectionAsync(string data, string root, CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("NTFS projection pools require Windows.");
        data = WorkspaceFiles.Full(data);
        root = ProjectionPath(root);
        if (Overlaps(root, data) || Overlaps(root, For(data).Root))
            throw new ArgumentException("The projection pool must be separate from the Fumo data root and ordinary workspace pool.");
        var drive = new DriveInfo(Path.GetPathRoot(root)!);
        if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.DriveFormat != "NTFS")
            throw new ArgumentException("The projection pool requires a fixed local NTFS volume.");

        using var settingsLease = await WorkspaceFiles.LockAsync(Path.Combine(data, ProjectionConfigLock), ct).ConfigureAwait(false);
        if (Overlaps(root, For(data).Root)) throw new ArgumentException("The projection pool overlaps the ordinary workspace pool.");
        if (GetProjection(data) is { } prior)
        {
            if (!WorkspaceFiles.Comparer.Equals(prior.Root, root)) throw new IOException("This data root already owns a different projection pool.");
            prior.VerifyProjectionOwner();
            return prior;
        }

        WorkspaceFiles.NoLinks(root);
        PlatformFs.EnsurePrivateDirectory(root);
        using var rootPin = WorkspaceDirectoryStamp.PinWindowsDirectory(root, out var stamp);
        DemandCurrentWindowsOwner(root);
        var registration = new ProjectionRegistration(root, data, stamp);
        var owner = Path.Combine(root, ProjectionOwner);
        CheckClaim();
        using var poolLease = await WorkspaceFiles.LockAsync(Path.Combine(root, ProjectionLock), ct).ConfigureAwait(false);
        CheckClaim();
        if (poolLease.Length != 0) throw new IOException("The projection pool lock contains unexpected data.");
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(owner)) WorkspaceFiles.Save(owner, registration);
        WorkspaceFiles.Save(Path.Combine(data, ProjectionSettings), registration);
        return new(registration);

        void CheckClaim()
        {
            WorkspaceFiles.NoLinks(owner);
            if (File.Exists(owner))
            {
                if (WorkspaceFiles.Read<ProjectionRegistration>(owner) != registration)
                    throw new IOException("The projection pool belongs to another data root or directory.");
            }
            else if (Directory.EnumerateFileSystemEntries(root).Any(path => Path.GetFileName(path) != ProjectionLock))
                throw new IOException("A new projection pool must be empty.");
        }
    }

    internal static WorkspacePool? GetProjection(string data)
    {
        var settings = Path.Combine(data, ProjectionSettings);
        if (!File.Exists(settings) && !Directory.Exists(settings) && !PlatformFs.IsSymlinkOrReparsePoint(settings)) return null;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("NTFS projection pools require Windows.");
        var registration = WorkspaceFiles.Read<ProjectionRegistration>(settings);
        if (registration.Root != ProjectionPath(registration.Root) || !WorkspaceFiles.Comparer.Equals(registration.DataRoot, data) ||
            Overlaps(registration.Root, data) || Overlaps(registration.Root, For(data).Root))
            throw new IOException("The projection pool registration does not match this data root.");
        return new(registration);
    }

    internal void VerifyProjectionOwner()
    {
        if (projection is null) return;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("NTFS projection pools require Windows.");
        WorkspaceFiles.NoLinks(Views);
        if (Overlaps(Root, For(DataRoot).Root) || WorkspaceDirectoryStamp.Capture(Root) != projection.Identity ||
            WorkspaceFiles.Read<ProjectionRegistration>(Path.Combine(Root, ProjectionOwner)) != projection ||
            WorkspaceFiles.Read<ProjectionRegistration>(Path.Combine(DataRoot, ProjectionSettings)) != projection)
            throw new IOException("The projection pool ownership or directory identity changed.");
        DemandCurrentWindowsOwner(Root);
    }

    private async Task<IDisposable> EnterProjectionAsync(CancellationToken ct)
    {
        VerifyProjectionOwner();
        var rootPin = WorkspaceDirectoryStamp.PinWindowsDirectory(Root, out var stamp);
        FileStream? lease = null;
        try
        {
            if (stamp != projection!.Identity) throw new IOException("The projection pool directory was replaced.");
            lease = await WorkspaceFiles.LockAsync(Path.Combine(Root, ProjectionLock), ct).ConfigureAwait(false);
            if (lease.Length != 0) throw new IOException("The projection pool lock contains unexpected data.");
            VerifyProjectionOwner();
            Directory.CreateDirectory(Views);
            var viewsPin = WorkspaceDirectoryStamp.PinWindowsDirectory(Views, out _);
            return new ProjectionLease(rootPin, lease, viewsPin);
        }
        catch { lease?.Dispose(); rootPin.Dispose(); throw; }
    }

    private static string ProjectionPath(string root)
    {
        if (root is not { Length: > 3 } || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
            throw new ArgumentException("The projection pool requires an absolute local drive path.");
        var full = WorkspaceFiles.Full(root);
        if (full.Length <= 3 || full[3..].Split('\\').Any(part => part.Length == 0 || part[^1] is '.' or ' ' ||
                part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("The projection pool requires a canonical directory beneath the drive root.");
        return char.ToUpperInvariant(full[0]) + full[1..];
    }

    private static bool Overlaps(string first, string second) => WorkspaceFiles.Within(first, second) || WorkspaceFiles.Within(second, first);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void DemandCurrentWindowsOwner(string root)
    {
        using var current = WindowsIdentity.GetCurrent();
        var owner = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
        if (current.User is null || !current.User.Equals(owner)) throw new UnauthorizedAccessException("The projection pool must belong to the current Windows user.");
    }

    private sealed class ProjectionLease(SafeFileHandle root, FileStream lease, SafeFileHandle views) : IDisposable
    {
        public void Dispose()
        {
            views.Dispose();
            lease.Dispose();
            root.Dispose();
        }
    }
}
