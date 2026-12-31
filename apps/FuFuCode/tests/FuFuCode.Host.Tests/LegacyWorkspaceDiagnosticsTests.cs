using System.Diagnostics;
using System.Text.Json;
using Fumo;
using FuFuCode.Cli;

namespace FuFuCode.Host.Tests;

/// <summary>旧版工作区目录只读诊断与 CLI doctor（status）路径回归；只使用临时夹具，不触碰真实数据根。</summary>
internal static class LegacyWorkspaceDiagnosticsTests
{
    public static async Task RunAsync()
    {
        await ScannerAsync();
        await CliDoctorAsync();
    }

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception(name);
        Console.WriteLine("PASS " + name);
    }

    /// <summary>Windows 用 junction（无需额外权限）；其他平台用目录符号链接。</summary>
    private static bool TryMakeDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateSymbolicLink(linkPath, targetPath);
                return Directory.Exists(linkPath);
            }
            var start = new ProcessStartInfo("cmd.exe", $"/d /c mklink /J \"{linkPath}\" \"{targetPath}\"")
            {
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true,
            };
            using var process = Process.Start(start);
            if (process is null) return false;
            process.WaitForExit(10_000);
            return process.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    private static bool IsEnumerationDenied(string directory)
    {
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
            _ = entries.MoveNext();
            return false;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    private static async Task ScannerAsync()
    {
        var root = HostTestScratch.NewDir("legacy-diagnostics");
        var linkRoot = HostTestScratch.NewDir("legacy-diagnostics-link");
        string? deniedDir = null;
        System.Security.AccessControl.FileSystemAccessRule? denyRule = null;
        try
        {
            Directory.CreateDirectory(root);
            // 当前 Starry 目录不是旧格式，不能被诊断为旧数据。
            var current = Directory.CreateDirectory(RefsCheckpointHistory.StorePathFor(Path.Combine(root, "project"), root)).FullName;
            File.WriteAllBytes(Path.Combine(current, "blob.bin"), new byte[1000]);
            Directory.CreateDirectory(Path.Combine(root, "labmem-workspaces-starry-v3"));
            var oldStarry = Directory.CreateDirectory(Path.Combine(root, "workspace-history-starry-v3", "store")).FullName;
            File.WriteAllBytes(Path.Combine(oldStarry, "manifest.bin"), new byte[320]);
            var oldHistory = Directory.CreateDirectory(Path.Combine(root, "workspace-history", "project")).FullName;
            File.WriteAllBytes(Path.Combine(oldHistory, "index"), new byte[224]);

            var refsV3 = Directory.CreateDirectory(Path.Combine(root, "workspace-history-refs-v3", "store-a")).FullName;
            File.WriteAllBytes(Path.Combine(refsV3, "format"), new byte[512]);
            File.WriteAllBytes(Path.Combine(refsV3, "blob.bin"), new byte[2048]);

            var labmemV3 = Directory.CreateDirectory(Path.Combine(root, "labmem-workspaces-v3", "team")).FullName;
            File.WriteAllBytes(Path.Combine(labmemV3, "branch.bin"), new byte[4096]);

            var legacyRefs = Directory.CreateDirectory(Path.Combine(root, "workspace-history-refs", "store-b")).FullName;
            File.WriteAllBytes(Path.Combine(legacyRefs, "format"), new byte[128]);

            var labmemLegacy = Directory.CreateDirectory(Path.Combine(root, "labmem-workspaces", "team")).FullName;
            File.WriteAllBytes(Path.Combine(labmemLegacy, "old.bin"), new byte[64]);

            var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
            File.WriteAllBytes(Path.Combine(outside, "big.bin"), new byte[8192]);
            var linkMade = TryMakeDirectoryLink(Path.Combine(refsV3, "linked-outside"), outside);

            const int hiddenBytes = 4096;
            deniedDir = Directory.CreateDirectory(Path.Combine(legacyRefs, "denied-sandbox")).FullName;
            File.WriteAllBytes(Path.Combine(deniedDir, "hidden.bin"), new byte[hiddenBytes]);
            var deniedVerified = false;
            if (OperatingSystem.IsWindows())
            {
                try
                {
                    var dirInfo = new DirectoryInfo(deniedDir);
                    var denyAcl = dirInfo.GetAccessControl();
                    var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
                    denyRule = new System.Security.AccessControl.FileSystemAccessRule(
                        me,
                        System.Security.AccessControl.FileSystemRights.ListDirectory |
                        System.Security.AccessControl.FileSystemRights.ReadData,
                        System.Security.AccessControl.AccessControlType.Deny);
                    denyAcl.AddAccessRule(denyRule);
                    dirInfo.SetAccessControl(denyAcl);
                    deniedVerified = IsEnumerationDenied(deniedDir);
                }
                catch
                {
                    deniedVerified = false;
                }
            }

            var refsEntriesBefore = Directory.EnumerateFileSystemEntries(refsV3).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            var scan = WorkspaceLegacyDiagnostics.Inspect(root);
            var refsEntriesAfter = Directory.EnumerateFileSystemEntries(refsV3).OrderBy(path => path, StringComparer.Ordinal).ToArray();

            Check(scan.Count == 7, "legacy diagnostics reports only existing retired data roots");
            Check(scan.Select(item => item.Name).SequenceEqual(
                    ["workspace-history-starry-v3", "labmem-workspaces-starry-v3", "workspace-history",
                     "workspace-history-refs-v3", "labmem-workspaces-v3", "workspace-history-refs", "labmem-workspaces"]),
                "legacy diagnostics keeps deterministic legacy root order");
            var v3 = scan.Single(item => item.Name == "workspace-history-refs-v3");
            var v3Path = Path.GetFullPath(Path.Combine(root, "workspace-history-refs-v3"));
            Check(v3.Path == v3Path && Path.IsPathFullyQualified(v3.Path), "legacy diagnostics reports absolute paths");
            Check(v3.LogicalBytes == 2560, $"legacy diagnostics sums nested logical bytes ({v3.LogicalBytes})");
            Check(scan.Single(item => item.Name == "labmem-workspaces-v3").LogicalBytes == 4096, "legacy diagnostics measures labmem-workspaces-v3");
            var refs = scan.Single(item => item.Name == "workspace-history-refs");
            var expectedRefsBytes = deniedVerified ? 128L : 128L + hiddenBytes;
            Check(refs.LogicalBytes == expectedRefsBytes, $"legacy diagnostics handles inaccessible subdirectories ({refs.LogicalBytes}/{expectedRefsBytes})");
            if (deniedVerified) Check(refs.SkippedEntries >= 1, "legacy diagnostics counts inaccessible entries as skipped");
            Check(scan.Single(item => item.Name == "labmem-workspaces").LogicalBytes == 64, "legacy diagnostics measures labmem-workspaces");
            Check(scan.Single(item => item.Name == "workspace-history-starry-v3").LogicalBytes == 320 &&
                scan.Single(item => item.Name == "workspace-history").LogicalBytes == 224 &&
                scan.All(item => item.Name != "project-starry-v4"), "retired histories are reported separately from the active project store");
            if (linkMade)
                Check(v3.LogicalBytes == 2560 && v3.SkippedEntries >= 1, "legacy diagnostics skips nested links without following them");
            Check(refsEntriesBefore.SequenceEqual(refsEntriesAfter), "legacy diagnostics never writes into legacy roots");
            var described = WorkspaceLegacyDiagnostics.Describe(v3);
            Check(described.Contains(v3.Path, StringComparison.Ordinal) &&
                  described.Contains("逻辑占用", StringComparison.Ordinal) &&
                  described.Contains(WorkspaceLegacyDiagnostics.Message, StringComparison.Ordinal),
                "legacy diagnostics description contains absolute path, logical usage and retention notice");
            var skipped = WorkspaceLegacyDiagnostics.Describe(v3 with { SkippedEntries = 2 });
            Check(skipped.Contains("跳过 2", StringComparison.Ordinal), "legacy diagnostics description notes skipped links/inaccessible entries");
            Check(WorkspaceLegacyDiagnostics.Inspect(null).Count == 0 &&
                  WorkspaceLegacyDiagnostics.Inspect("  ").Count == 0, "legacy diagnostics ignores empty data roots");

            // 顶层旧目录本身是链接 / 普通文件 / 不存在时都跳过；扫描不创建数据根。
            Directory.CreateDirectory(linkRoot);
            var linkTarget = Directory.CreateDirectory(Path.Combine(linkRoot, "target")).FullName;
            File.WriteAllBytes(Path.Combine(linkTarget, "big.bin"), new byte[2048]);
            var topLinkMade = TryMakeDirectoryLink(Path.Combine(linkRoot, "workspace-history-refs-v3"), linkTarget);
            File.WriteAllText(Path.Combine(linkRoot, "labmem-workspaces-v3"), "not-a-directory");
            Check(WorkspaceLegacyDiagnostics.Inspect(linkRoot).Count == 0,
                topLinkMade ? "legacy diagnostics skips a linked legacy root and non-directory entries"
                            : "legacy diagnostics skips non-directory legacy entries");
            var alias = Path.Combine(linkRoot, "data-alias");
            if (TryMakeDirectoryLink(alias, root))
                Check(WorkspaceLegacyDiagnostics.Inspect(alias).Count == 0, "legacy diagnostics refuses a linked data root");
            var missingRoot = Path.Combine(linkRoot, "missing-root");
            Check(WorkspaceLegacyDiagnostics.Inspect(missingRoot).Count == 0 && !Directory.Exists(missingRoot),
                "legacy diagnostics never creates the data root or legacy directories");
        }
        finally
        {
            if (OperatingSystem.IsWindows() && denyRule is not null && deniedDir is not null && Directory.Exists(deniedDir))
            {
                try
                {
                    var dirInfo = new DirectoryInfo(deniedDir);
                    var acl = dirInfo.GetAccessControl();
                    acl.RemoveAccessRule(denyRule);
                    dirInfo.SetAccessControl(acl);
                }
                catch { }
            }
            HostTestScratch.TryDelete(root);
            HostTestScratch.TryDelete(linkRoot);
        }
    }

    private static async Task CliDoctorAsync()
    {
        var root = HostTestScratch.NewDir("legacy-cli-status");
        try
        {
            Directory.CreateDirectory(root);
            var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
            var legacy = Directory.CreateDirectory(Path.Combine(root, "workspace-history-refs", "store")).FullName;
            File.WriteAllBytes(Path.Combine(legacy, "blob.bin"), new byte[1536]);

            var options = CliOptions.Parse(["status", "--json", "--project", project, "--app-data", root]);
            using var jsonOut = new StringWriter();
            var exit = await CliStatusCommands.RunAsync(options, jsonOut, default);
            Check(exit == 0, "CLI status with legacy roots exits 0");
            using var doc = JsonDocument.Parse(jsonOut.ToString());
            Check(doc.RootElement.GetProperty("sessions").GetProperty("count").GetInt32() == 0,
                "CLI status still reports sessions alongside legacy diagnostics");
            var legacyJson = doc.RootElement.GetProperty("legacyStores");
            Check(legacyJson.GetArrayLength() == 1, "CLI status --json reports the existing legacy root");
            var item = legacyJson[0];
            Check(item.GetProperty("name").GetString() == "workspace-history-refs" &&
                  item.GetProperty("path").GetString() == Path.GetFullPath(Path.Combine(root, "workspace-history-refs")) &&
                  item.GetProperty("logicalBytes").GetInt64() == 1536 &&
                  item.GetProperty("message").GetString() == WorkspaceLegacyDiagnostics.Message,
                "CLI status --json legacy entry carries absolute path, logical bytes and notice");

            using var textOut = new StringWriter();
            exit = await CliStatusCommands.RunAsync(options with { Json = false }, textOut, default);
            var text = textOut.ToString();
            Check(exit == 0 &&
                  text.Contains(Path.GetFullPath(Path.Combine(root, "workspace-history-refs")), StringComparison.Ordinal) &&
                  text.Contains("逻辑占用 1.5 KB", StringComparison.Ordinal) &&
                  text.Contains(WorkspaceLegacyDiagnostics.Message, StringComparison.Ordinal),
                "CLI status text shows legacy path, logical usage and notice");
        }
        finally
        {
            HostTestScratch.TryDelete(root);
        }
    }
}
