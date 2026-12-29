namespace FuFuCode.Host.Tests;

internal static class HostTestScratch
{
    public static string BaseDir()
    {
        var envRoot = Environment.GetEnvironmentVariable("FUFUCODE_TEST_ROOT");
        var baseDir = !string.IsNullOrWhiteSpace(envRoot)
            ? envRoot
            : Path.Combine(Path.GetTempPath(), "fufucode-host-tests");
        Directory.CreateDirectory(baseDir);
        return baseDir;
    }

    public static string NewDir(string prefix, string? suffix = null)
    {
        var name = prefix + "-" + Guid.NewGuid().ToString("N")[..12] + (suffix ?? string.Empty);
        return Path.Combine(BaseDir(), name);
    }

    public static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) return;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 0)
                {
                    try
                    {
                        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                        {
                            try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                        }
                    }
                    catch { }
                }
                Thread.Sleep(30);
            }
        }
    }
}
