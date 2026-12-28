using Fumo.Kernel;
using System.ComponentModel;

namespace Fumo;

/// <summary>
/// 识别工作区内因 ACL 拒绝访问或外部进程独占锁而不可读的严格非链接子路径，
/// 供 <see cref="WorkspaceBranch"/> 建基与 <see cref="RefsCheckpointHistory"/> 检查点共用。
/// 绝不放宽符号链接 / junction / reparse point 防线。
/// </summary>
internal static class UnreadableWorkspacePaths
{
    public static bool TryExtract(Exception ex, string root, out string relativeSlashPath, out bool isTransientLock)
    {
        relativeSlashPath = string.Empty;
        isTransientLock = false;
        var canonicalRoot = WorkspaceFiles.Full(root);
        foreach (var leaf in EnumerateLeafExceptions(ex))
        {
            if (!TryClassify(leaf, out var transient)) continue;
            foreach (var candidate in EnumerateErrorPathCandidates(leaf))
            {
                string full;
                try { full = WorkspaceFiles.Full(candidate); }
                catch { continue; }
                if (!WorkspaceFiles.Within(full, canonicalRoot) || WorkspaceFiles.Comparer.Equals(canonicalRoot, full))
                    continue;
                try
                {
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                catch (Exception attrEx) when (attrEx is IOException or UnauthorizedAccessException)
                {
                    // 属性读取同样拒绝访问时放行跳过（FuFuReFS 已在权限判定前先拦截 reparse point）。
                }
                var rel = Path.GetRelativePath(canonicalRoot, full)
                    .Replace(Path.DirectorySeparatorChar, '/')
                    .TrimEnd('/');
                if (string.IsNullOrEmpty(rel) || rel == "." || rel.StartsWith("../", StringComparison.Ordinal) || rel == "..")
                    continue;
                relativeSlashPath = rel;
                isTransientLock = transient;
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<Exception> EnumerateLeafExceptions(Exception ex)
    {
        if (ex is AggregateException aggregate)
        {
            foreach (var inner in aggregate.Flatten().InnerExceptions)
                yield return inner;
            yield break;
        }
        yield return ex;
    }

    private static bool TryClassify(Exception ex, out bool isTransientLock)
    {
        isTransientLock = false;
        if (ex.Message.Contains("must not pass through links", StringComparison.OrdinalIgnoreCase))
            return false;
        if (ex is UnauthorizedAccessException)
            return true;
        if (ex is not IOException)
            return false;
        if (ex.InnerException is UnauthorizedAccessException)
            return true;
        if (ex.InnerException is Win32Exception win32)
        {
            if (win32.NativeErrorCode == 5) return true;
            if (win32.NativeErrorCode is 32 or 33) { isTransientLock = true; return true; }
            return false;
        }
        if (OperatingSystem.IsWindows() || (ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000))
        {
            var win32Code = ex.HResult & 0xFFFF;
            if (win32Code == 5) return true;
            if (win32Code is 32 or 33) { isTransientLock = true; return true; }
            return false;
        }
        // POSIX 平台（Linux / macOS）上 .NET 将原始 errno 直接写入 IOException.HResult：
        // EPERM(1) / EACCES(13) 为权限拒绝；EAGAIN(Linux=11, macOS=35) / ETXTBSY(26) 为锁或占用冲突。
        if (ex.HResult is 1 or 13) return true;
        var eagain = OperatingSystem.IsMacOS() ? 35 : 11;
        if (ex.HResult == eagain || ex.HResult == 26) { isTransientLock = true; return true; }
        return false;
    }

    private static IEnumerable<string> EnumerateErrorPathCandidates(Exception ex)
    {
        if (ExtractPathFromMessage(ex.InnerException?.Message) is { } innerPath) yield return innerPath;
        if (ExtractPathFromMessage(ex.Message) is { } directPath) yield return directPath;
    }

    private static string? ExtractPathFromMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return null;
        var trimmed = message.Trim();
        var firstQuote = trimmed.IndexOf('\'');
        if (firstQuote >= 0)
        {
            var secondQuote = trimmed.IndexOf('\'', firstQuote + 1);
            if (secondQuote > firstQuote + 1)
                trimmed = trimmed[(firstQuote + 1)..secondQuote].Trim();
        }
        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            trimmed = trimmed[4..];
        return Path.IsPathFullyQualified(trimmed) ? trimmed : null;
    }
}
