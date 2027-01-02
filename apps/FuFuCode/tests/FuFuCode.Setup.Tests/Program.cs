using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fumo.Security;
using FuFuCode.Core;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Fancy;
using FuFuCode.Setup.Hosting;
using Microsoft.Data.Sqlite;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static string CreateIsolatedTempDir(string tag)
{
    var dir = Path.Combine(Path.GetTempPath(), $"fufucode-setup-test-{tag}-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    return dir;
}

static void SafeDeleteDir(string path)
{
    try
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }
    catch { }
}

static string ComputeSha256Hex(byte[] bytes) =>
    Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

static string CreateSyntheticPayloadZip(string workDir, bool tamperManifest = false)
{
    var src = Path.Combine(workDir, "payload-src");
    Directory.CreateDirectory(Path.Combine(src, "cli"));
    Directory.CreateDirectory(Path.Combine(src, "app", "versions", "3.2.0"));
    Directory.CreateDirectory(Path.Combine(src, "fui", "versions", "3.2.0"));
    Directory.CreateDirectory(Path.Combine(src, "host", "versions", "3.2.0"));
    Directory.CreateDirectory(Path.Combine(src, "ext", "shipped-sample"));

    var files = new Dictionary<string, byte[]>
    {
        ["FuFuCode.exe"] = Encoding.UTF8.GetBytes("synthetic-launcher"),
        ["cli/build-info.json"] = Encoding.UTF8.GetBytes("""{"version":"3.2.0","channel":"local"}"""),
        ["app/versions/3.2.0/app.txt"] = Encoding.UTF8.GetBytes("app-payload"),
        ["fui/versions/3.2.0/fui.txt"] = Encoding.UTF8.GetBytes("fui-payload"),
        ["host/versions/3.2.0/host.txt"] = Encoding.UTF8.GetBytes("host-payload"),
        ["ext/shipped-sample/manifest.json"] = Encoding.UTF8.GetBytes("""{"id":"shipped-sample","sdk":2}""")
    };

    var shaFiles = new JsonObject();
    foreach (var (rel, content) in files)
    {
        var full = Path.Combine(src, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, content);
        var sha = ComputeSha256Hex(content);
        if (tamperManifest && rel == "app/versions/3.2.0/app.txt")
            sha = new string('0', 64);
        shaFiles[rel] = sha;
    }

    var manifest = new JsonObject { ["version"] = 1, ["files"] = shaFiles };
    File.WriteAllText(
        Path.Combine(src, InstallExecutor.IntegrityManifestName),
        manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }),
        new UTF8Encoding(false));

    var zipPath = Path.Combine(workDir, tamperManifest ? "tampered.zip" : "payload.zip");
    ZipFile.CreateFromDirectory(src, zipPath, CompressionLevel.Fastest, includeBaseDirectory: false);
    return zipPath;
}

var cases = new (string Id, string Tag, Action Run)[]
{
    ("sfx-trailer", "fast", () =>
    {
        var dir = CreateIsolatedTempDir("sfx");
        try
        {
            var innerZip = CreateSyntheticPayloadZip(dir);
            var zipBytes = File.ReadAllBytes(innerZip);
            var fakeStub = new byte[128];
            Random.Shared.NextBytes(fakeStub);
            var fakeBoot = Encoding.UTF8.GetBytes("fake-boot-overlay");

            var sfxFile = Path.Combine(dir, "FakeSetup.exe");
            using (var fs = File.Create(sfxFile))
            {
                fs.Write(fakeStub);
                var payloadOffset = (ulong)fs.Position;
                fs.Write(zipBytes);
                var bootOffset = (ulong)fs.Position;
                fs.Write(fakeBoot);
                var trailer = new SfxTrailer(
                    BootOffset: bootOffset,
                    BootSize: (ulong)fakeBoot.Length,
                    PayloadOffset: payloadOffset,
                    PayloadSize: (ulong)zipBytes.Length,
                    Flags: SfxTrailer.FlagSelfContained);
                fs.Write(trailer.ToBytes());
            }

            Require(SfxTrailer.TryReadFromFile(sfxFile, out var parsed), "SfxTrailer failed to parse valid SFX file.");
            Require(parsed.IsSelfContained && !parsed.HasBundledAvatar, "SfxTrailer flags mismatch.");
            Require(parsed.PayloadSize == (ulong)zipBytes.Length, "SfxTrailer payload size mismatch.");
            Require(parsed.BootSize == (ulong)fakeBoot.Length, "SfxTrailer boot size mismatch.");

            // Stream embedded payload directly via SubReadStream without copying.
            var argsObj = new SetupArguments { PayloadPath = sfxFile };
            using (var arc = PayloadStreamOpener.OpenPayloadArchive(argsObj))
            {
                Require(arc.GetEntry("cli/build-info.json") is not null, "SubReadStream failed to read embedded ZIP.");
            }

            // Flip one byte in trailer -> CRC-32 must reject.
            var raw = File.ReadAllBytes(sfxFile);
            raw[^10] ^= 0x5A;
            var badFile = Path.Combine(dir, "BadSetup.exe");
            File.WriteAllBytes(badFile, raw);
            Require(!SfxTrailer.TryReadFromFile(badFile, out _), "Corrupted trailer CRC-32 was accepted.");
        }
        finally { SafeDeleteDir(dir); }
    }),

    ("cli-args", "fast", () =>
    {
        var parsed = SetupArguments.Parse([
            "/SILENT", "/NORESTART", "/CLOSEAPPLICATIONS",
            @"/DIR=C:\CustomDir\FuFuCode",
            "--plain", "--preview", "--avatar", @"C:\Models\guide.vrm", "--app-version=3.2.0"
        ]);
        Require(parsed.IsSilentMode && parsed.NoRestart && parsed.CloseApplications, "Inno-compat flags failed.");
        Require(parsed.InstallDirOverride == @"C:\CustomDir\FuFuCode", "Install dir override failed.");
        Require(parsed.PlainUi && parsed.PreviewMode, "Plain/Preview flags failed.");
        Require(parsed.AvatarPath == @"C:\Models\guide.vrm", "Avatar path parsing failed.");
        Require(parsed.AppVersionOverride == "3.2.0", "App version override parsing failed.");

        var uninst = SetupArguments.Parse(["--uninstall", "/VERYSILENT", "--install-dir", @"D:\Apps\FuFuCode"]);
        Require(uninst.Uninstall && uninst.VerySilent && uninst.IsSilentMode, "Uninstall flags failed.");
        Require(uninst.InstallDirOverride == @"D:\Apps\FuFuCode", "Uninstall install-dir failed.");
    }),

    ("audit-compat", "fast", () =>
    {
        var dir = CreateIsolatedTempDir("audit");
        try
        {
            var dataRoot = Path.Combine(dir, "data");
            var installDir = Path.Combine(dir, "install");
            Directory.CreateDirectory(Path.Combine(dataRoot, "sessions", "proj1", "fumo"));
            File.WriteAllText(Path.Combine(dataRoot, "sessions", "proj1", "fumo", "old.json"), "{}");

            // Create desktop.db with schema v8 and a retired 'pi' backend session row.
            var dbPath = Path.Combine(dataRoot, "desktop.db");
            using (var conn = new SqliteConnection($"Data Source={dbPath}"))
            {
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA user_version = 8;
                    CREATE TABLE sessions (id TEXT PRIMARY KEY, backend_id TEXT);
                    INSERT INTO sessions (id, backend_id) VALUES ('s1', 'pi');
                    """;
                cmd.ExecuteNonQuery();
            }
            SqliteConnection.ClearAllPools();

            File.WriteAllText(Path.Combine(dataRoot, "security.json"), "{ invalid-json");
            Directory.CreateDirectory(Path.Combine(dataRoot, "workspace-history-starry-v3"));
            Directory.CreateDirectory(Path.Combine(installDir, "ext", "old-ext"));
            File.WriteAllText(Path.Combine(installDir, "ext", "old-ext", "manifest.json"), """{"id":"old-ext","sdk":1}""");

            var report = EnvironmentAuditor.RunAuditAsync(installDir, dataRoot, probeNetwork: false).GetAwaiter().GetResult();
            Require(report.HasHardIncompatibilities, "Expected hard incompatibilities to be detected.");
            Require(report.IncompatibilityReasons.Count >= 5,
                $"Expected >=5 incompatibility reasons, got {report.IncompatibilityReasons.Count}: {string.Join(" | ", report.IncompatibilityReasons)}");
            Require(report.IncompatibilityReasons.Any(r => r.Contains("1.x")), "Missing 1.x snapshot detection.");
            Require(report.IncompatibilityReasons.Any(r => r.Contains("v8")), "Missing desktop.db v8 detection.");
            Require(report.IncompatibilityReasons.Any(r => r.Contains("已退役后端")), "Missing legacy backend_id detection.");
            Require(report.IncompatibilityReasons.Any(r => r.Contains("security.json")), "Missing corrupt security.json detection.");
            Require(report.IncompatibilityReasons.Any(r => r.Contains("Starry v3")), "Missing Starry v3 detection.");
            Require(report.IncompatibilityReasons.Any(r => r.Contains("sdk=1")), "Missing sdk!=2 extension detection.");

            var exported = EnvironmentAuditor.ExportAuditReport(report, Path.Combine(dir, "compat.json"));
            Require(File.Exists(exported), "Exported report missing.");
            using var doc = JsonDocument.Parse(File.ReadAllText(exported));
            Require(doc.RootElement.GetProperty("HasHardIncompatibilities").GetBoolean(), "Exported JSON report invalid.");
        }
        finally { SafeDeleteDir(dir); }
    }),

    ("config-merge", "fast", () =>
    {
        var dir = CreateIsolatedTempDir("cfg");
        try
        {
            var installDir = Path.Combine(dir, "install");
            var dataRoot = Path.Combine(dir, "data");
            Directory.CreateDirectory(installDir);
            Directory.CreateDirectory(dataRoot);

            // Pre-seed untouched fields that ConfigWriter MUST preserve non-destructively.
            File.WriteAllText(Path.Combine(dataRoot, "settings.json"), """
                {
                  "version": 1,
                  "theme": "dark",
                  "selectedModel": "keep-my-model"
                }
                """);

            var cfg = new SetupConfiguration
            {
                InstallDirectory = installDir,
                UseCustomDataRoot = true,
                CustomDataRoot = dataRoot,
                ProxyUrl = "http://127.0.0.1:7890",
                ConfigureEndpoint = true,
                EndpointProviderName = "OpenAI-Compatible",
                EndpointBaseUrl = "https://api.example.com/v1",
                EndpointModelId = "gpt-5",
                EndpointApiKeyEnvVar = "OPENAI_API_KEY",
                EndpointApiProtocol = "openai-completions",
                SoftwareRendering = true,
                ReduceTerminalScrollback = true,
                PreferredShell = "pwsh",
                StarryCheckpointsMode = "on",
                DefaultApprovalLevel = "Automatic",
                CustomShellId = "nushell",
                CustomShellExecutable = @"C:\Tools\nu.exe",
                CustomShellAliasesCsv = "nu",
                EnableSecurityPolicy = true,
                LoadSensitiveFilePresets = true,
                EnableWriteIsolation = true,
                WritableRootsSemicolon = dir,
                WorkspacePoolRoot = Path.Combine(dir, "pool"),
                WorkspacePoolBudgetGb = 15
            };

            ConfigWriter.ApplyConfiguration(cfg, installDir, dataRoot);

            // 1. data-root.txt marker written.
            Require(File.ReadAllText(Path.Combine(installDir, "data-root.txt")).Trim() == dataRoot, "data-root.txt mismatch.");

            // 2. Real FuFuCode.Core AppSettingsStore deserializes settings.json cleanly and preserves untouched fields!
            var appStore = new AppSettingsStore(new AppDataLayout(dataRoot));
            Require(appStore.LastLoadError is null, $"AppSettingsStore failed to load generated settings.json: {appStore.LastLoadError}");
            var loaded = appStore.Current;
            Require(loaded.Theme == "dark" && loaded.SelectedModel == "keep-my-model", "Pre-existing settings fields were clobbered.");
            Require(loaded.ProxyUrl == "http://127.0.0.1:7890", "ProxyUrl mismatch.");
            Require(loaded.Endpoint?.BaseUrl == "https://api.example.com/v1" && loaded.Endpoint.ModelId == "gpt-5", "Endpoint mismatch.");
            Require(loaded.Performance?.SoftwareRendering == true && loaded.Performance.ReduceTerminalScrollback, "Performance mismatch.");
            Require(loaded.Fumo?.Shell == "pwsh" && loaded.Fumo.Checkpoints == "on" && loaded.Fumo.DefaultApproval == "Automatic", "Fumo settings mismatch.");
            Require(loaded.Fumo?.CustomShells?.Count == 1 && loaded.Fumo.CustomShells[0].Id == "nushell", "CustomShellSpec mismatch.");

            // 3. Real Fumo.Security SecurityPolicyStore deserializes security.json cleanly!
            var secStore = new SecurityPolicyStore(dataRoot);
            var sec = secStore.Current;
            Require(sec.Enabled && sec.WriteIsolation, "Security flags mismatch.");
            Require(sec.WritableRoots.Contains(dir, StringComparer.OrdinalIgnoreCase), "WritableRoots mismatch.");
            Require(sec.FileRules.Count >= 10, "Sensitive file presets missing.");

            // 4. workspace-root.json valid.
            using var wsDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(dataRoot, "workspace-root.json")));
            Require(wsDoc.RootElement.GetProperty("budgetBytes").GetInt64() == 15L * 1024 * 1024 * 1024, "Workspace budget mismatch.");
        }
        finally { SafeDeleteDir(dir); }
    }),

    ("install-and-cleanup", "fast", () =>
    {
        var dir = CreateIsolatedTempDir("install");
        try
        {
            var validZip = CreateSyntheticPayloadZip(dir, tamperManifest: false);
            var badZip = CreateSyntheticPayloadZip(dir, tamperManifest: true);

            // 1. Tampered SHA-256 must fail installation immediately!
            var badInstall = Path.Combine(dir, "bad-inst");
            var badData = Path.Combine(dir, "bad-data");
            var cleanAudit = EnvironmentAuditor.RunAuditAsync(badInstall, badData, probeNetwork: false).GetAwaiter().GetResult();
            var badRes = InstallExecutor.ExecuteAsync(
                new SetupArguments { PayloadPath = badZip },
                new SetupConfiguration { InstallDirectory = badInstall, UseCustomDataRoot = true, CustomDataRoot = badData },
                cleanAudit,
                skipSystemRegistration: true).GetAwaiter().GetResult();
            Require(!badRes.Succeeded && (badRes.ErrorMessage?.Contains("完整性校验失败") == true),
                $"Expected SHA-256 tamper rejection, got Succeeded={badRes.Succeeded} Error={badRes.ErrorMessage}");

            // 2. Clean install + simulated setup/fancy/ self-destruct vs preserve behavior.
            var goodInstall = Path.Combine(dir, "good-inst");
            var goodData = Path.Combine(dir, "good-data");
            var goodRes = InstallExecutor.ExecuteAsync(
                new SetupArguments { PayloadPath = validZip },
                new SetupConfiguration { InstallDirectory = goodInstall, UseCustomDataRoot = true, CustomDataRoot = goodData },
                cleanAudit,
                skipSystemRegistration: true).GetAwaiter().GetResult();
            Require(goodRes.Succeeded && goodRes.AppVersion == "3.2.0" && goodRes.FilesExtracted >= 6,
                $"Install failed: {goodRes.ErrorMessage}");
            Require(File.Exists(Path.Combine(goodInstall, "FuFuCode.exe")), "Launcher missing after install.");

            // Seed a simulated setup/fancy/FuFuCode.Setup.Fancy.dll to test preserve vs self-destruct.
            var fancyDir = Path.Combine(goodInstall, "setup", "fancy");
            Directory.CreateDirectory(fancyDir);
            File.WriteAllText(Path.Combine(fancyDir, "FuFuCode.Setup.Fancy.dll"), "placeholder");
            Require(InstallExecutor.HasInstalledFancyGuidePack(goodInstall), "Expected fancy pack present.");

            // Keep choice (cleanupFancyAssets = false) -> fancy pack stays.
            Require(InstallExecutor.FinalizeOptionalFancyGuidePack(goodInstall, cleanupFancyAssets: false, updateRegistry: false), "Keep finalize failed.");
            Require(InstallExecutor.HasInstalledFancyGuidePack(goodInstall), "Fancy pack should remain when kept.");

            // Default choice (cleanupFancyAssets = true) -> fancy pack destroyed, plain uninstaller remains.
            Require(InstallExecutor.FinalizeOptionalFancyGuidePack(goodInstall, cleanupFancyAssets: true, updateRegistry: false), "Cleanup finalize failed.");
            Require(!InstallExecutor.HasInstalledFancyGuidePack(goodInstall), "Fancy pack was not removed on cleanup.");
            Require(!Directory.Exists(fancyDir), "setup/fancy directory should be removed.");
            Require(!FancyModuleLoader.TryLoad(out _, out _, Path.Combine(goodInstall, "setup")), "FancyModuleLoader must gracefully return false after cleanup.");

            // 3. UpgradePlanMode.BackupAndUpgrade creates timestamped backup of old data root.
            var incompatAudit = cleanAudit with { HasHardIncompatibilities = true, IncompatibilityReasons = ["synthetic"] };
            File.WriteAllText(Path.Combine(goodData, "legacy-marker.txt"), "keep-me");
            var backupRes = InstallExecutor.ExecuteAsync(
                new SetupArguments { PayloadPath = validZip },
                new SetupConfiguration
                {
                    InstallDirectory = goodInstall,
                    UseCustomDataRoot = true,
                    CustomDataRoot = goodData,
                    UpgradePlan = UpgradePlanMode.BackupAndUpgrade
                },
                incompatAudit,
                skipSystemRegistration: true).GetAwaiter().GetResult();
            Require(backupRes.Succeeded && !string.IsNullOrWhiteSpace(backupRes.BackupDirectory), "BackupAndUpgrade did not create backup.");
            Require(File.Exists(Path.Combine(backupRes.BackupDirectory!, "legacy-marker.txt")), "Backup missing user marker.");
        }
        finally { SafeDeleteDir(dir); }
    }),

    ("uninstall-zero-leftover", "fast", () =>
    {
        var dir = CreateIsolatedTempDir("uninstall");
        try
        {
            var zip = CreateSyntheticPayloadZip(dir);
            var installDir = Path.Combine(dir, "inst");
            var dataRoot = Path.Combine(dir, "data");
            var poolDir = Path.Combine(dir, "ws-pool");
            Directory.CreateDirectory(poolDir);
            File.WriteAllText(Path.Combine(poolDir, "cache.bin"), "pool");

            var audit = EnvironmentAuditor.RunAuditAsync(installDir, dataRoot, probeNetwork: false).GetAwaiter().GetResult();
            var cfg = new SetupConfiguration
            {
                InstallDirectory = installDir,
                UseCustomDataRoot = true,
                CustomDataRoot = dataRoot,
                WorkspacePoolRoot = poolDir
            };
            var res = InstallExecutor.ExecuteAsync(new SetupArguments { PayloadPath = zip }, cfg, audit, skipSystemRegistration: true).GetAwaiter().GetResult();
            Require(res.Succeeded, "Install before uninstall failed.");

            // Add a user-installed extension (NOT listed in integrity-native.sha256.json).
            var userExtDir = Path.Combine(installDir, "ext", "my-custom-user-ext");
            Directory.CreateDirectory(userExtDir);
            File.WriteAllText(Path.Combine(userExtDir, "ext.txt"), "user-ext-data");

            var inv = UninstallExecutor.ScanInventory(installDir, dataRoot);
            Require(inv.UserInstalledExtensions.Count == 1 && inv.UserInstalledExtensions[0] == "my-custom-user-ext",
                "Uninstall inventory failed to distinguish user extension from shipped extension.");
            Require(inv.WorkspacePoolDirs.Contains(poolDir, StringComparer.OrdinalIgnoreCase), "Workspace pool not detected.");

            // Run default U0 uninstall (keeps user data AND automatically preserves user extensions!).
            var u0 = UninstallExecutor.ExecuteAsync(inv, new UninstallSelection(), skipSystemRegistryAndTemp: true).GetAwaiter().GetResult();
            Require(u0.Succeeded, $"U0 uninstall failed: {u0.ErrorMessage}");
            Require(!Directory.Exists(installDir), "Install directory still exists after U0 uninstall.");
            Require(Directory.Exists(dataRoot), "Data root should be preserved under U0.");
            Require(!string.IsNullOrWhiteSpace(u0.PreservedExtensionsDir) &&
                    File.Exists(Path.Combine(u0.PreservedExtensionsDir!, "my-custom-user-ext", "ext.txt")),
                "User extension was not preserved during U0 uninstall.");
            Require(Directory.Exists(poolDir), "Workspace pool should remain when U5 unchecked.");

            // Now opt in to U1 + U5 -> removes data root & workspace pool cleanly.
            var uAll = UninstallExecutor.ExecuteAsync(
                inv,
                new UninstallSelection { RemoveUserDataRoot = true, RemoveWorkspacePools = true },
                skipSystemRegistryAndTemp: true).GetAwaiter().GetResult();
            Require(uAll.Succeeded && !Directory.Exists(dataRoot) && !Directory.Exists(poolDir),
                "Opt-in U1+U5 cleanup failed.");
        }
        finally { SafeDeleteDir(dir); }
    }),

    ("fancy-stage-headless", "fast", () =>
    {
        var factory = new SetupGuideFactory();
        var result = factory.RunHeadlessSelfTest(avatarPath: null);
        Require(result.Succeeded, $"Fancy stage headless self-test failed: {result.Summary} ({string.Join("; ", result.Details)})");
    }),

    ("boundary-isolation", "fast", () =>
    {
        var setupRefs = typeof(InstallExecutor).Assembly.GetReferencedAssemblies();
        Require(!setupRefs.Any(a =>
            string.Equals(a.Name, "FuFuCode.Setup.Fancy", StringComparison.OrdinalIgnoreCase) ||
            (a.Name?.StartsWith("FuFuVrm", StringComparison.OrdinalIgnoreCase) ?? false)),
            "FuFuCode.Setup must NOT hold any static reference to FuFuCode.Setup.Fancy or FuFuVrm*.");
    })
};

var caseFilters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var tagFilters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
var listOnly = false;

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg is "--list" or "-l") { listOnly = true; continue; }
    if (arg is "--all") { continue; }
    if (arg is "--parallel" && i + 1 < args.Length) { i++; continue; }
    if (arg.StartsWith("--parallel=", StringComparison.OrdinalIgnoreCase)) { continue; }
    if (arg is "--case" && i + 1 < args.Length)
    {
        foreach (var token in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            caseFilters.Add(token);
        continue;
    }
    if (arg.StartsWith("--case=", StringComparison.OrdinalIgnoreCase))
    {
        foreach (var token in arg[7..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            caseFilters.Add(token);
        continue;
    }
    if (arg is "--tag" && i + 1 < args.Length)
    {
        foreach (var token in args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            tagFilters.Add(token);
        continue;
    }
    if (arg.StartsWith("--tag=", StringComparison.OrdinalIgnoreCase))
    {
        foreach (var token in arg[6..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            tagFilters.Add(token);
        continue;
    }
    Console.Error.WriteLine($"Unknown argument: {arg}");
    return 2;
}

if (listOnly)
{
    foreach (var c in cases)
        Console.WriteLine($"{c.Id}\t{c.Tag}\tparallel");
    return 0;
}

var unknownCases = caseFilters.Where(f => !cases.Any(c => string.Equals(c.Id, f, StringComparison.OrdinalIgnoreCase))).ToArray();
if (unknownCases.Length > 0)
{
    Console.Error.WriteLine($"Unknown --case id(s): {string.Join(", ", unknownCases)}");
    return 2;
}

var selected = cases.Where(c =>
    (caseFilters.Count == 0 || caseFilters.Contains(c.Id)) &&
    (tagFilters.Count == 0 || tagFilters.Contains(c.Tag))).ToArray();
if (selected.Length == 0)
{
    Console.Error.WriteLine("No setup test cases matched filters.");
    return 2;
}

foreach (var c in selected)
{
    c.Run();
    Console.WriteLine($"PASS {c.Id}");
}
Console.WriteLine($"Setup tests passed ({selected.Length}/{cases.Length})");
return 0;
