using Avalonia;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Hosting;

namespace FuFuCode.Setup;

internal static class Program
{
    [STAThread]
    public static int Main(string[] rawArgs)
    {
        var args = SetupArguments.Parse(rawArgs);
        SetupApp.CurrentArgs = args;

        if (args.SelfTestHeadless)
            return RunHeadlessSelfTest(args);

        if (args.IsSilentMode)
            return RunSilentAsync(args).GetAwaiter().GetResult();

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(rawArgs);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<SetupApp>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static int RunHeadlessSelfTest(SetupArguments args)
    {
        Console.WriteLine("[FuFuCode.Setup] Headless self-test starting...");
        var audit = EnvironmentAuditor.RunAuditAsync(probeNetwork: false).GetAwaiter().GetResult();
        Console.WriteLine($"[FuFuCode.Setup] Audit checks={audit.Checks.Count}, recommendedPreset={audit.RecommendedPerformancePreset}, shells={string.Join(',', audit.DetectedShells)}");

        if (!args.PlainUi && FancyModuleLoader.TryLoad(out var fancyHost, out var diag) && fancyHost is not null)
        {
            Console.WriteLine($"[FuFuCode.Setup] {diag}");
            var fancyResult = fancyHost.RunHeadlessSelfTest(args.AvatarPath);
            Console.WriteLine($"[FuFuCode.Setup.Fancy] succeeded={fancyResult.Succeeded} summary={fancyResult.Summary}");
            foreach (var d in fancyResult.Details)
                Console.WriteLine("  - " + d);
            return fancyResult.Succeeded ? 0 : 1;
        }

        Console.WriteLine("[FuFuCode.Setup] Plain mode headless self-test passed.");
        return 0;
    }

    private static async Task<int> RunSilentAsync(SetupArguments args)
    {
        if (args.Uninstall)
        {
            var installDir = SetupApp.ResolveUninstallTargetDir(args);
            var inventory = UninstallExecutor.ScanInventory(installDir);
            // Silent uninstall strictly runs U0 only and never removes optional user data U1–U6.
            var res = await UninstallExecutor.ExecuteAsync(inventory, new UninstallSelection());
            return res.Succeeded ? 0 : 1;
        }

        var config = new SetupConfiguration
        {
            CleanupFancyGuideOnExit = true
        };
        if (!string.IsNullOrWhiteSpace(args.InstallDirOverride))
            config.InstallDirectory = args.InstallDirOverride;

        var audit = await EnvironmentAuditor.RunAuditAsync(config.InstallDirectory, probeNetwork: false);
        if (audit.ExistingInstall is { } existing)
        {
            if (string.IsNullOrWhiteSpace(args.InstallDirOverride))
                config.InstallDirectory = existing.InstallDir;
            ConfigWriter.LoadExistingInto(config, existing.DataRoot);
        }

        if (audit.HasHardIncompatibilities)
            config.UpgradePlan = UpgradePlanMode.BackupAndUpgrade;

        var result = await InstallExecutor.ExecuteAsync(args, config, audit);
        if (!result.Succeeded)
            return 1;

        InstallExecutor.FinalizeOptionalFancyGuidePack(result.InstallDirectory, cleanupFancyAssets: true);
        return 0;
    }
}
