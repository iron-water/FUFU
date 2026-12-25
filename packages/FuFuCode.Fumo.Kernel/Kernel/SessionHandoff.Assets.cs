using System.Text;

namespace FuFuCode.Core.Backend;

public static partial class SessionHandoff
{
    // Never call SessionImageStore.Resolve on a mirror. Its cache and path-based open are for trusted local logs.
    private static byte[] ReadImage(string directory, string leaf, int limit)
    {
        if (!Path.IsPathFullyQualified(directory) || leaf.Length is 0 or > 255 || Encoding.UTF8.GetByteCount(leaf) > 255 ||
            leaf[^1] is '.' or ' ' || leaf.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 || leaf.Any(char.IsControl))
            throw new InvalidDataException("交接图片路径无效。");
        var stem = leaf.Split('.', 2)[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("交接图片不能使用设备名称。");

        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
            var volume = Path.GetPathRoot(root)!;
            if (OperatingSystem.IsWindows() && (volume.Length != 3 || !char.IsAsciiLetter(volume[0])))
                throw new InvalidDataException("交接图片需要本地目录。");
            using var handle = SessionExport.OpenRegularFile(root, leaf, anchor: volume);
            var length = RandomAccess.GetLength(handle);
            if (length <= 0 || length > limit) throw new InvalidDataException("交接图片为空或超过容量上限。");
            var data = new byte[(int)length];
            var offset = 0;
            while (offset < data.Length)
            {
                var read = RandomAccess.Read(handle, data.AsSpan(offset), offset);
                if (read == 0) throw new EndOfStreamException();
                offset += read;
            }
            if (RandomAccess.GetLength(handle) != length) throw new InvalidDataException("交接图片在读取时发生变化。");
            return data;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new InvalidDataException("无法安全读取镜像中的交接图片。");
        }
    }

}
