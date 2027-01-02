using System.Runtime.InteropServices;
using System.Text;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Reads, writes, enumerates, and removes FuFuCode API endpoint credentials stored in
/// the Windows Credential Manager (target prefix "FuFuCode.CompatibleEndpoint.").
/// Never returns or logs raw secret values during environment checks.
/// </summary>
public static class CredentialStoreHelper
{
    public const string TargetPrefix = "FuFuCode.CompatibleEndpoint.";
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    public static bool WriteEndpointApiKey(string envVarName, string secretValue)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrWhiteSpace(envVarName) || string.IsNullOrWhiteSpace(secretValue))
            return false;

        var target = TargetPrefix + envVarName.Trim();
        var bytes = Encoding.Unicode.GetBytes(secretValue);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var cred = new NativeCredential
            {
                Type = CredTypeGeneric,
                TargetName = target,
                CredentialBlobSize = (uint)bytes.Length,
                CredentialBlob = blob,
                Persist = CredPersistLocalMachine,
                UserName = envVarName.Trim()
            };
            return CredWriteW(ref cred, 0);
        }
        finally
        {
            Marshal.Copy(new byte[bytes.Length], 0, blob, bytes.Length);
            Marshal.FreeHGlobal(blob);
        }
    }

    public static IReadOnlyList<string> EnumerateEndpointCredentialTargets()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var list = new List<string>();
        if (!CredEnumerateW(TargetPrefix + "*", 0, out var count, out var ptr) || ptr == IntPtr.Zero)
            return list;

        try
        {
            for (var i = 0; i < count; i++)
            {
                var entryPtr = Marshal.ReadIntPtr(ptr, i * IntPtr.Size);
                if (entryPtr == IntPtr.Zero) continue;
                var cred = Marshal.PtrToStructure<NativeCredential>(entryPtr);
                if (!string.IsNullOrWhiteSpace(cred.TargetName))
                    list.Add(cred.TargetName);
            }
        }
        finally
        {
            CredFree(ptr);
        }
        return list;
    }

    public static int DeleteAllEndpointCredentials()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        var deleted = 0;
        foreach (var target in EnumerateEndpointCredentialTargets())
        {
            if (CredDeleteW(target, CredTypeGeneric, 0))
                deleted++;
        }
        return deleted;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredWriteW([In] ref NativeCredential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredEnumerateW(string? filter, uint flags, out uint count, out IntPtr credentials);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern void CredFree(IntPtr buffer);
}
