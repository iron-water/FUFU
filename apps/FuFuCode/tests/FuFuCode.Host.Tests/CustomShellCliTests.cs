using System.Text;
using System.Text.Json;
using Fumo.Kernel;
using Fumo.Shell;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Host.Tests;

internal static class CustomShellCliTests
{
    public static async Task RunAsync()
    {
        var root = Fixture.NewRoot("custom-shells-cli");
        try
        {
            var dataRoot = Path.Combine(root, "data");
            var projectDir = Directory.CreateDirectory(Path.Combine(root, "proj")).FullName;

            string wrapperExe;
            if (OperatingSystem.IsWindows())
            {
                wrapperExe = Path.Combine(root, "srbk.cmd");
                File.WriteAllText(wrapperExe, """
                    @echo off
                    if "%~1"=="--no-profile" shift
                    if "%~1"=="-c" (
                        echo SHIROBAKO_OK:%~2
                        exit /b 0
                    )
                    echo SHIROBAKO_RAW:%*
                    exit /b 0
                    """, new UTF8Encoding(false));
            }
            else
            {
                wrapperExe = Path.Combine(root, "srbk.sh");
                File.WriteAllText(wrapperExe, """
                    #!/bin/sh
                    if [ "$1" = "--no-profile" ]; then shift; fi
                    if [ "$1" = "-c" ]; then
                      echo "SHIROBAKO_OK:$2"
                      exit 0
                    fi
                    echo "SHIROBAKO_RAW:$*"
                    exit 0
                    """, new UTF8Encoding(false));
                File.SetUnixFileMode(wrapperExe,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            // 1. CLI Help 契约
            var zhHelp = CliHelp.RenderTopic("shells", CliHelp.Zh);
            var enHelp = CliHelp.RenderTopic("shell", CliHelp.En);
            Assert(zhHelp.Contains("shirobako", StringComparison.OrdinalIgnoreCase) && zhHelp.Contains("--file-arg", StringComparison.Ordinal),
                "CliHelp renders Chinese shells help");
            Assert(enHelp.Contains("custom shells", StringComparison.OrdinalIgnoreCase) && enHelp.Contains("--alias", StringComparison.Ordinal),
                "CliHelp renders English shell alias help");

            // 2. fufucode shells add（重点测试 --arg -c 不被全局 -c/--continue 吞掉）
            var addOut = new StringWriter();
            var addOpts = CliOptions.Parse([
                "shells", "add", "shirobako", wrapperExe,
                "--name", "Shirobako",
                "--alias", "srbk,sb",
                "--family", "powershell",
                "--arg", "-c",
                "--arg", "{command}",
                "--file-arg", "-f",
                "--file-arg", "{script}",
                "--no-profile-arg", "--no-profile",
                "--ext", ".sb",
                "--hint", "Shirobako pwsh 风味",
                "--env", "SB_MODE=test",
                "--json",
                "--app-data", dataRoot
            ]);
            Assert(addOpts.Command == "shells" && !addOpts.Continue,
                "CliOptions passes '-c' after '--arg' to shells add without triggering global --continue");
            Assert(await CliShellCommands.RunAsync(addOpts, addOut, CancellationToken.None) == 0,
                "shells add succeeded");
            using (var addDoc = JsonDocument.Parse(addOut.ToString()))
            {
                Assert(addDoc.RootElement.GetProperty("action").GetString() == "added" &&
                       addDoc.RootElement.GetProperty("available").GetBoolean(),
                    "shells add reports added + available");
            }

            // 3. fufucode shells list --json & show sb --json
            var listOut = new StringWriter();
            var listOpts = CliOptions.Parse(["shells", "list", "--json", "--app-data", dataRoot]);
            Assert(await CliShellCommands.RunAsync(listOpts, listOut, CancellationToken.None) == 0, "shells list succeeded");
            using (var listDoc = JsonDocument.Parse(listOut.ToString()))
            {
                var found = listDoc.RootElement.GetProperty("shells").EnumerateArray()
                    .FirstOrDefault(e => e.GetProperty("id").GetString() == "shirobako");
                Assert(found.ValueKind == JsonValueKind.Object &&
                       found.GetProperty("custom").GetBoolean() &&
                       found.GetProperty("available").GetBoolean(),
                    "shells list includes registered shirobako backend");
            }

            var showOut = new StringWriter();
            var showOpts = CliOptions.Parse(["shell", "show", "sb", "--json", "--app-data", dataRoot]);
            Assert(await CliShellCommands.RunAsync(showOpts, showOut, CancellationToken.None) == 0, "shell show by alias succeeded");
            Assert(showOut.ToString().Contains("Shirobako", StringComparison.Ordinal), "shell show outputs display name");

            // 4. fufucode shells test sb "ping-srbk" 真实走 run_command 管线
            var testOut = new StringWriter();
            var testOpts = CliOptions.Parse(["shells", "test", "sb", "ping-srbk", "--json", "--project", projectDir, "--app-data", dataRoot]);
            Assert(await CliShellCommands.RunAsync(testOpts, testOut, CancellationToken.None) == 0, "shells test succeeded");
            using (var testDoc = JsonDocument.Parse(testOut.ToString()))
            {
                Assert(testDoc.RootElement.GetProperty("shell").GetString() == "shirobako" &&
                       testDoc.RootElement.GetProperty("exitCode").GetInt32() == 0 &&
                       testDoc.RootElement.GetProperty("output").GetString()!.Contains("SHIROBAKO_OK:ping-srbk", StringComparison.Ordinal),
                    "shells test executes command via shirobako backend cleanly");
            }

            // 5. fufucode settings set fumo.shell sb 与 fufucode shells use
            var settingsStore = new AppSettingsStore(new AppDataLayout(dataRoot));
            var setOut = new StringWriter();
            await CliSettingsCommands.RunAsync(["set", "fumo.shell", "sb"], settingsStore,
                new EnvironmentCredentialResolver(), json: true, setOut, CancellationToken.None);
            Assert(settingsStore.Current.Fumo?.Shell == "shirobako",
                "settings set fumo.shell accepts custom shell alias and stores canonical id");

            // 6. CapabilityRegistry 动态反映 fumo.shell 可选值（验证后立即还原 FumoRuntimeSettings）
            var prev = FumoRuntimeSettings.Current;
            try
            {
                FumoRuntimeSettings.Use(() => settingsStore.Current.Fumo);
                Assert(CapabilityRegistry.TryResolve("fumo.shell", out var shellEntry) &&
                       shellEntry.AllowedText!.Contains("shirobako", StringComparison.Ordinal) &&
                       shellEntry.Ui!.ChoiceItems!.Any(c => c.Value == "shirobako"),
                    "CapabilityRegistry dynamically hydrates custom shells into fumo.shell schema & choices");
            }
            finally
            {
                FumoRuntimeSettings.Use(() => prev);
            }

            // 7. fufucode shells remove srbk：移除后自动将默认 fumo.shell 回退为 auto
            var rmOut = new StringWriter();
            var rmOpts = CliOptions.Parse(["shells", "remove", "srbk", "--json", "--app-data", dataRoot]);
            Assert(await CliShellCommands.RunAsync(rmOpts, rmOut, CancellationToken.None) == 0, "shells remove succeeded");
            using (var rmDoc = JsonDocument.Parse(rmOut.ToString()))
            {
                Assert(rmDoc.RootElement.GetProperty("removed").GetString() == "shirobako" &&
                       rmDoc.RootElement.GetProperty("resetDefaultToAuto").GetBoolean(),
                    "shells remove clears custom backend and resets default fumo.shell back to auto");
            }
            settingsStore.ReloadIfChanged();
            Assert(settingsStore.Current.Fumo?.Shell is null &&
                   (settingsStore.Current.Fumo?.CustomShells is null || settingsStore.Current.Fumo.CustomShells.Count == 0),
                "settings.json has neither stale fumo.shell nor removed custom shell");
        }
        finally { Fixture.TryDelete(root); }
    }

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException("CustomShellCliTests failed: " + message);
    }
}
