using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Hosting;
using FuFuCode.Setup.UI;

namespace FuFuCode.Setup;

public sealed class SetupApp : Application
{
    public static SetupArguments CurrentArgs { get; set; } = new();

    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        Styles.Add(new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var args = CurrentArgs;
            ISetupGuideHost? fancyHost = null;
            if (!args.PlainUi)
                FancyModuleLoader.TryLoad(out fancyHost, out _);

            if (args.Uninstall)
            {
                var installDir = ResolveUninstallTargetDir(args);
                var inventory = args.PreviewMode
                    ? CreateMockUninstallInventory(installDir)
                    : UninstallExecutor.ScanInventory(installDir);
                desktop.MainWindow = fancyHost is not null
                    ? fancyHost.CreateUninstallWindow(args, inventory)
                    : new PlainUninstallWindow(args, inventory);
            }
            else
            {
                var config = new SetupConfiguration();
                if (!string.IsNullOrWhiteSpace(args.InstallDirOverride))
                    config.InstallDirectory = args.InstallDirOverride;

                desktop.MainWindow = fancyHost is not null
                    ? fancyHost.CreateInstallWindow(args, config)
                    : new PlainInstallWindow(args, config);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    public static string ResolveUninstallTargetDir(SetupArguments args)
    {
        if (!string.IsNullOrWhiteSpace(args.InstallDirOverride))
            return Path.GetFullPath(args.InstallDirOverride);

        if (OperatingSystem.IsWindows())
        {
            var existing = RegistrySetupHelper.ProbeExistingRegistryInstall();
            if (existing is not null && !string.IsNullOrWhiteSpace(existing.InstallDir))
                return existing.InstallDir;
        }

        // If invoked from <InstallDir>\setup\, parent directory is <InstallDir>.
        var baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
        if (Path.GetFileName(baseDir).Equals(InstallExecutor.SetupSubDirectoryName, StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(baseDir);
            if (!string.IsNullOrWhiteSpace(parent)) return parent;
        }

        return SetupConfiguration.ResolveDefaultInstallDirectory();
    }

    public static UninstallInventory CreateMockUninstallInventory(string installDir)
    {
        var dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FuFuCode");
        return new UninstallInventory(
            InstallDirectory: installDir,
            DataRoot: dataRoot,
            InstallDirBytes: 295L * 1024 * 1024,
            DataRootBytes: 142L * 1024 * 1024,
            UserInstalledExtensions: ["backend.acp", "tool.headless-ui"],
            UserExtensionsBytes: 4L * 1024 * 1024,
            SavedCredentialTargets: ["FuFuCode.CompatibleEndpoint.OPENAI_API_KEY"],
            GlobalFumoDir: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fumo"),
            GlobalFumoBytes: 8L * 1024 * 1024,
            WorkspacePoolDirs: [@"C:\Users\Public\Documents\Fumo"],
            WorkspacePoolBytes: 680L * 1024 * 1024,
            HasDevDriveTaskOrVhdx: false,
            DevDriveVhdxPath: string.Empty,
            DevDriveBytes: 0,
            HasFancyGuidePack: true,
            RunningProcessIds: []);
    }

    public static WindowIcon? TryLoadWindowIcon()
    {
        try
        {
            var uri = new Uri("avares://FuFuCode.Setup/Assets/fufucode.ico");
            if (AssetLoader.Exists(uri))
            {
                using var s = AssetLoader.Open(uri);
                return new WindowIcon(s);
            }
        }
        catch { }
        return null;
    }
}
