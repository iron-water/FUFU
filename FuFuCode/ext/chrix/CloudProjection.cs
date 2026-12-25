// SPDX-License-Identifier: GPL-2.0-or-later
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using FuFuCode.Core.Backend;
using Microsoft.Win32.SafeHandles;

namespace FuFuCode.Extensions.Chrix;

internal sealed record DirectoryStamp(ulong Volume, ulong Low, ulong High);
internal sealed record ProjectionStamp(DirectoryStamp Root, DirectoryStamp Witness);

/// <summary>Only Cloud Files currently supplies a read-only connected-provider query. A ProjFS
/// reparse tag can survive PrjStopVirtualizing and does not prove an active projection.</summary>
internal static class CloudProjection
{
    private const uint Directory = 0x10, Reparse = 0x400;
    private const uint FileReadAttributes = 0x80, OpenExisting = 3, NoFollowDirectory = 0x02200000;

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag { internal uint Attributes, Tag; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { internal ulong Volume, Low, High; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, FileShare share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, nint security);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out AttributeTag info, uint size);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileId info, uint size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder name, uint count, uint flags);
    [DllImport("cldapi.dll", ExactSpelling = true)]
    private static extern int CfGetSyncRootInfoByHandle(SafeFileHandle handle, int kind, [Out] byte[] info, uint capacity, out uint length);

    internal static string HostPath(string raw)
    {
        ChrixApi.Require(raw.Length is >= 4 and <= 4096 && char.IsAsciiLetter(raw[0]) && raw[1] == ':' && raw[2] == '\\' &&
            raw[3..].Split('\\').All(Leaf), "cwdOutsideMapping", "Expected a canonical local drive path.");
        var full = char.ToUpperInvariant(raw[0]) + raw[1..];
        ChrixApi.Require(Path.GetFullPath(full) == full, "cwdOutsideMapping", "Expected a canonical local drive path.");
        return full;
    }

    private static bool Leaf(string leaf) => leaf.Length is >= 1 and <= 255 && leaf is not ("." or "..") &&
        leaf[^1] is not ('.' or ' ') && !leaf.Any(c => c is < ' ' or '\x7f' or '"' or '<' or '>' or '|' or ':' or '/' or '\\' or '*' or '?') &&
        !DeviceName(leaf.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant());

    private static bool DeviceName(string stem) => stem is "AUX" or "CON" or "NUL" or "PRN" or "CONIN$" or "CONOUT$" ||
        stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
        stem[^1] is >= '0' and <= '9' or '¹' or '²' or '³';

    internal static string[] RelativeParts(string root, string cwd)
    {
        root = HostPath(root);
        cwd = HostPath(cwd);
        if (root == cwd) return [];
        ChrixApi.Require(cwd.StartsWith(root + "\\", StringComparison.Ordinal), "cwdOutsideMapping", "The approved directory is outside the exact Chrix view.");
        var parts = cwd[(root.Length + 1)..].Split('\\');
        ChrixApi.Require(parts.Length <= 32, "cwdOutsideMapping", "The projected directory is too deep.");
        return parts;
    }

    internal sealed class Pins : IDisposable
    {
        private readonly List<SafeFileHandle> handles = [];
        internal SafeFileHandle Pin(string path, bool directory, bool cloud)
        {
            var handle = CreateFileW(path, FileReadAttributes, FileShare.ReadWrite, 0, OpenExisting, NoFollowDirectory, 0);
            try
            {
                ChrixApi.Require(!handle.IsInvalid && GetFileInformationByHandleEx(handle, 9, out AttributeTag tag, 8) &&
                    ((tag.Attributes & Directory) != 0) == directory &&
                    ((tag.Attributes & Reparse) == 0 || cloud && (tag.Tag & 0xffff0fffu) == 0x9000001au),
                    "bindingInvalid", "The projection contains an unapproved link or replaced entry.");
                var name = new StringBuilder(path.Length + 16);
                uint count = GetFinalPathNameByHandleW(handle, name, (uint)name.Capacity, 0);
                ChrixApi.Require(count > 4 && count < name.Capacity && name.ToString() == "\\\\?\\" + path,
                    "bindingInvalid", "The projection's canonical host path changed.");
                handles.Add(handle);
                return handle;
            }
            catch { handle.Dispose(); throw; }
        }

        internal SafeFileHandle Root(string root, bool cloud)
        {
            ChrixApi.Require(new DriveInfo(root[..3]).DriveType == DriveType.Fixed, "bindingInvalid", "The projection must be on a fixed local drive.");
            string current = root[..3];
            SafeFileHandle? result = null;
            foreach (string part in root[3..].Split('\\'))
            {
                current = Path.Join(current, part);
                result = Pin(current, directory: true, cloud && current == root);
            }
            return result!;
        }
        public void Dispose()
        {
            for (int i = handles.Count - 1; i >= 0; --i) handles[i].Dispose();
            handles.Clear();
        }
    }

    private static DirectoryStamp Stamp(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandleEx(handle, 18, out FileId raw, 24) || raw.Volume == 0 || (raw.Low | raw.High) == 0)
            throw ChrixApi.Error("bindingInvalid", "No stable Windows identity for the projection.");
        return new(raw.Volume, raw.Low, raw.High);
    }

    private static void VerifySyncRoot(SafeFileHandle entry, DirectoryStamp expected)
    {
        var basic = new byte[8]; // CF_SYNC_ROOT_BASIC_INFO.SyncRootFileId (NTFS)
        ChrixApi.Require(CfGetSyncRootInfoByHandle(entry, 0, basic, (uint)basic.Length, out var bytes) == 0 && bytes == basic.Length &&
            BinaryPrimitives.ReadUInt64LittleEndian(basic) == expected.Low && expected.High == 0,
            "bindingInvalid", "The entry does not belong to the recorded Cloud Files sync root.");
    }

    private static void VerifyConnected(SafeFileHandle root, DirectoryStamp expected)
    {
        try
        {
            VerifySyncRoot(root, expected);
            var provider = new byte[1028]; // DWORD status + WCHAR[256] name + WCHAR[256] version
            ChrixApi.Require(CfGetSyncRootInfoByHandle(root, 2, provider, (uint)provider.Length, out var bytes) == 0 && bytes == provider.Length,
                "bindingInvalid", "The Cloud Files provider could not be verified.");
            uint status = BinaryPrimitives.ReadUInt32LittleEndian(provider);
            string providerName = Encoding.Unicode.GetString(provider.AsSpan(4, 512)).Split('\0', 2)[0];
            ChrixApi.Require(providerName == "Chrix Linux" && status != 0 && (status & ~0x3fu) == 0,
                "bindingInvalid", "The Chrix Cloud Files provider is disconnected or unhealthy.");
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        { throw ChrixApi.Error("capabilityUnavailable", "A verifiable Cloud Files projection is unavailable."); }
    }

    internal static void RequireNtfs(string root)
    {
        var drive = new DriveInfo(root[..3]);
        ChrixApi.Require(drive.DriveType == DriveType.Fixed && drive.IsReady && drive.DriveFormat == "NTFS",
            "capabilityUnavailable", "Chrix requires a dedicated workspace projection pool on local NTFS.");
    }

    internal static DirectoryStamp Reserve(Pins pins, string root)
    {
        pins.Root(Path.GetDirectoryName(root)!, cloud: false);
        ChrixApi.Require(CreateDirectoryW(root, 0), "bindingInvalid", "Cannot reserve a new directory at the exact projection path.");
        var handle = pins.Root(root, cloud: false);
        ChrixApi.Require(!System.IO.Directory.EnumerateFileSystemEntries(root).Any(), "bindingInvalid", "The reserved projection destination is not empty.");
        return Stamp(handle);
    }

    // Settings have no projected file I/O. A stopped guest can unregister its sync root
    // and lose its placeholders; retain the host-recorded root identity, not a witness read.
    internal static void PinSettingsRoot(Pins pins, OwnedView owned)
    {
        RequireNtfs(owned.View);
        ChrixApi.Require(owned.Projection is { Root: var expected } && Stamp(pins.Root(owned.View, cloud: true)) == expected,
            "bindingInvalid", "The settings workspace root was replaced or is unavailable.");
    }

    internal static ProjectionStamp Verify(Pins pins, string root, string witness, ProjectionStamp? expected, string[]? cwdParts = null)
    {
        var rootHandle = pins.Root(root, cloud: true);
        var identity = Stamp(rootHandle);
        VerifyConnected(rootHandle, identity);
        var markerHandle = pins.Pin(Path.Join(root, witness), directory: false, cloud: true);
        VerifySyncRoot(markerHandle, identity);
        var actual = new ProjectionStamp(identity, Stamp(markerHandle));
        ChrixApi.Require(identity.Volume == actual.Witness.Volume && actual.Witness.High == 0 && actual.Witness != identity &&
            (expected is null || expected == actual),
            "bindingInvalid", "The projection or its witness was replaced.");
        string current = root;
        foreach (var part in cwdParts ?? [])
        {
            current = Path.Join(current, part);
            var component = pins.Pin(current, directory: true, cloud: true);
            VerifySyncRoot(component, identity);
        }
        return actual;
    }
}
