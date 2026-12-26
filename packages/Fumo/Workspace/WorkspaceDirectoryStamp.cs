using Fumo.Kernel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Fumo;

/// <summary>Identity of the actual opened directory, not just its spelling, timestamp, or link target.
/// This is a local precondition only; the provider still needs the daemon's instance guard.</summary>
internal readonly record struct WorkspaceDirectoryStamp(ulong Device, ulong Lo, ulong Hi, ulong Extra)
{
    internal static WorkspaceDirectoryStamp Capture(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            // Open the directory or projection root itself; do not follow name-surrogate reparse points.
            using var handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            return ReadWindowsIdentity(handle);
        }
        if (OperatingSystem.IsLinux())
        {
            const uint typeAndInode = 0x101;
            const uint birthAndMount = 0x1800;
            try
            {
                if (Statx(-100, path, 0x100, typeAndInode | birthAndMount, out var s) != 0 ||
                    (s.Mask & typeAndInode) != typeAndInode || (s.Mode & 0xf000) != 0x4000 || s.Inode == 0)
                    throw new IOException("Cannot verify directory inode identity.");
                return new(((ulong)s.DeviceMajor << 32) | s.DeviceMinor, s.Inode,
                    (s.Mask & 0x1000) == 0 ? 0 : s.Mount,
                    (s.Mask & 0x800) == 0 ? 0 : unchecked((ulong)s.BirthSeconds * 1_000_000_000 + s.BirthNanoseconds));
            }
            catch (EntryPointNotFoundException) { throw new NotSupportedException("Stable Linux directory identity is unavailable."); }
        }
        throw new NotSupportedException("This host does not have a verified bound directory identity implementation.");
    }

    internal static SafeFileHandle PinWindowsDirectory(string path, out WorkspaceDirectoryStamp stamp)
    {
        WorkspaceFiles.NoLinks(path);
        var handle = CreateFile(path, 0x80, 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try
        {
            stamp = ReadWindowsIdentity(handle);
            WorkspaceFiles.NoLinks(path);
            if (!Directory.Exists(path)) throw new IOException("The projection pool directory is unavailable.");
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    private static WorkspaceDirectoryStamp ReadWindowsIdentity(SafeFileHandle handle)
    {
        if (handle.IsInvalid || !GetFileInformation(handle, 18, out var info, 24) || (info.Lo == 0 && info.Hi == 0))
            throw new IOException("Cannot verify directory file identity.");
        return new(info.Volume, info.Lo, info.Hi, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { public ulong Volume, Lo, Hi; }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint Mask;
        [FieldOffset(28)] public ushort Mode;
        [FieldOffset(32)] public ulong Inode;
        [FieldOffset(80)] public long BirthSeconds;
        [FieldOffset(88)] public uint BirthNanoseconds;
        [FieldOffset(136)] public uint DeviceMajor;
        [FieldOffset(140)] public uint DeviceMinor;
        [FieldOffset(144)] public ulong Mount;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformation(SafeFileHandle handle, int infoClass, out FileId info, uint size);

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int Statx(int dirfd, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, uint mask, out LinuxStatx data);
}
