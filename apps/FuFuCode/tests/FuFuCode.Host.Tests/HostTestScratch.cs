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
                // Keep retries local. The single worker preserves the original I/O exception,
                // removes read-only manifests and never follows a fixture's junctions.
                Starry.Trees.DeleteDirectory(path, maxParallelism: 1);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2) Thread.Sleep(30);
                else Console.Error.WriteLine($"Test cleanup failed for {path}: {ex.Message}");
            }
        }
    }
}
