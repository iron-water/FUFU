namespace FuFuCode.Fumo.Tests;

/// <summary>
/// All test scratch data lives under a per-run unique system-temp directory and is deleted in finally.
/// Never uses the repository bin directory or a real user data root.
/// </summary>
internal static class TestTemp
{
    public static string Create(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), "fufucode-nativecore-tests",
            label + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    public static void Delete(string path)
    {
        // Immutable manifests may be read-only. Do not change attributes through a link.
        for (var attempt = 0; attempt < 3 && Directory.Exists(path); attempt++)
        {
            try { Starry.Trees.DeleteDirectory(path, maxParallelism: 1); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < 2) Thread.Sleep(30);
                else Console.Error.WriteLine($"Test cleanup failed for {path}: {ex.Message}");
            }
        }
    }
}
