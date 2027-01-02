using Avalonia.Controls;
using FuFuCode.Setup.Engine;

namespace FuFuCode.Setup.Hosting;

public sealed record SetupSelfTestResult(
    bool Succeeded,
    string Summary,
    IReadOnlyList<string> Details);

/// <summary>
/// Dynamic plugin contract implemented by the optional FuFuCode.Setup.Fancy assembly.
/// Keeping this contract isolated allows setup/fancy/ to be deleted cleanly after onboarding
/// while leaving FuFuCode.Setup fully functional as a lightweight plain Avalonia uninstaller.
/// </summary>
public interface ISetupGuideHost
{
    Window CreateInstallWindow(SetupArguments args, SetupConfiguration config);
    Window CreateUninstallWindow(SetupArguments args, UninstallInventory inventory);
    SetupSelfTestResult RunHeadlessSelfTest(string? avatarPath);
}
