using Fumo.Kernel;
namespace Fumo.Coding;

/// <summary>Translate only sandbox paths. No URI, user profile, foreign drive or shell expansion.</summary>
internal sealed class CodingWorkspace(string root)
{
    internal const string Mount = "/workspace";
    internal Func<string, bool>? AllowRegularFile { get; set; }
    private const string Denied = "访问被拒绝。路径须位于 /workspace 内，不能包含父目录、设备名或链接。";

    internal static string ValidateRoot(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root)) throw new ArgumentException("工作区根必须是绝对路径。", nameof(root));
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Path.GetDirectoryName(full) is null || !Directory.Exists(full) || !IsPhysicalDirectory(full))
            throw new ArgumentException("工作区根必须是已存在的独立目录，不能使用链接。", nameof(root));
        return full;
    }

    private static bool IsPhysicalDirectory(string directory)
    {
        // Walk from the volume down so an intermediate junction cannot redirect later probes.
        var parent = Path.GetDirectoryName(directory);
        if (parent is not null && !IsPhysicalDirectory(parent)) return false;
        var attributes = File.GetAttributes(directory);
        return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;
    }

    internal string? Resolve(string input, out string error)
    {
        error = Denied;
        if (string.IsNullOrWhiteSpace(input) || input.Contains('\\') || input.Contains(':') || input.Contains('\0') ||
            input == "~" || input.StartsWith("~/", StringComparison.Ordinal)) return null;
        var relative = input == Mount ? "." : input.StartsWith(Mount + "/", StringComparison.Ordinal)
            ? input[(Mount.Length + 1)..] : input;
        if (relative.StartsWith('/') || Path.IsPathRooted(relative)) return null;
        foreach (var part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == ".." || (OperatingSystem.IsWindows() && (part.EndsWith('.') || part.EndsWith(' ') ||
                CodingToolSet.IsWindowsReservedDeviceName(part)))) return null;
        }
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(relative.Length == 0 ? "." : relative, root));
        if (!Allows(full)) return null;
        error = string.Empty;
        return full;
    }

    // Also called for implicit reads (tree traversal, search candidates and ignore rules) and before writes.
    internal bool Allows(string path)
    {
        try
        {
            if (!PlatformFs.IsSubPathOf(path, root) || !IsPhysicalDirectory(root)) return false;
            var current = root;
            var relative = Path.GetRelativePath(root, path);
            if (relative == ".") return true;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar))
            {
                current = Path.Combine(current, part);
                FileAttributes attributes;
                try { attributes = File.GetAttributes(current); }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
                {
                    // A missing tail is valid for write_file, a dangling link is never a missing tail.
                    return new FileInfo(current).LinkTarget is null;
                }
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) return false;
                if ((attributes & FileAttributes.Directory) == 0 &&
                    (PlatformFs.TryGetNonRegularFileKind(current, out _, followSymlinks: false) ||
                     AllowRegularFile?.Invoke(current) == false)) return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal string DisplayError(string message) => message.Replace(root, Mount, PlatformFs.PathComparison);
}
