using Starry;

namespace Fumo;

/// <summary>Supported indicates native file cloning at the workspace location. Only automatic
/// Windows drive selection also requires a confirmed Dev Drive.</summary>
public sealed record DevDriveSupport(bool Supported, string Reason)
{
    public string? FileSystem { get; init; }
    public bool IsDevDrive { get; init; }

    public static DevDriveSupport Probe(string path)
    {
        try
        {
            var volume = Trees.Probe(ExistingDirectory(path));
            var supported = volume.Has(VolumeFeatures.FileClone);
            var name = volume.FileSystem ?? "当前卷";
            if (volume.IsDevDrive == true) name += " Dev Drive";
            var reason = supported ? $"{name} 支持写时复制" : $"{name} 未检测到可用的写时复制能力";
            if (!supported && volume.FileSystem is null && volume.UnavailableReason is { Length: > 0 } error)
                reason += $"（{error}）";
            return new(supported, reason) { FileSystem = volume.FileSystem, IsDevDrive = volume.IsDevDrive == true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return new(false, $"无法探测工作区所在卷（{ex.Message}）");
        }
    }

    // statfs needs an existing path. Ascend only through missing components, never past
    // an access denial that could conceal a different mount below the readable parent.
    internal static string ExistingDirectory(string path)
    {
        var current = WorkspaceFiles.Full(path);
        while (true)
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.Directory) == 0)
                    throw new IOException($"工作区路径不是目录（{current}）");
                return current;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                if (Path.GetDirectoryName(current) is not { } parent) throw;
                current = parent;
            }
        }
    }
}
