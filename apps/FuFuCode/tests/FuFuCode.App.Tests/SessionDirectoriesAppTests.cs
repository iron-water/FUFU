using FuFuCode.Extensions.Sdk;
using Fumo.Kernel;
using FuFuCode.App.Features.FilePreview;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core;
using FuFuCode.Core.Extensions;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Tests;

/// <summary>
/// 桌面端多目录绑定回归测试：--add-dir 参数解析、多根文件引用解析与 SafeFileReader 预览边界、
/// SidebarProjection 状态同步、AdvancedSettingsViewModel 开关落盘。
/// </summary>
internal static class SessionDirectoriesAppTests
{
    internal static async Task RunAsync(Checks checks)
    {
        TestAppOptions(checks);
        await TestFileReferenceAndSafeReaderAsync(checks);
        TestSidebarProjectionAndHeader(checks);
        TestAdvancedSettingsToggle(checks);
    }

    private static void TestAppOptions(Checks checks)
    {
        var opts = AppOptions.Parse(["--project", "C:\\p", "--add-dir", "C:\\repoB", "--add-dir=ro:docs=C:\\docs"]);
        checks.Check(opts.AddDirs is { Count: 2 } &&
                     opts.AddDirs[0] == "C:\\repoB" &&
                     opts.AddDirs[1] == "ro:docs=C:\\docs",
            "AppOptions.Parse collects repeatable --add-dir arguments");
    }

    private static async Task TestFileReferenceAndSafeReaderAsync(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("app-sdir-").FullName;
        try
        {
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName;
            var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;

            var pFile = Path.Combine(primary, "a.txt");
            var eFile = Path.Combine(extra, "b.txt");
            var oFile = Path.Combine(outside, "secret.txt");
            File.WriteAllText(pFile, "primary-content");
            File.WriteAllText(eFile, "extra-content");
            File.WriteAllText(oFile, "outside-content");

            var vmPrimary = new MessageFileViewModel("a.txt");
            vmPrimary.Resolve(primary, [extra]);
            checks.Check(vmPrimary.Exists && string.Equals(vmPrimary.ResolvedPath, pFile, StringComparison.OrdinalIgnoreCase),
                "MessageFileViewModel resolves file inside primary root");

            var vmExtra = new MessageFileViewModel("b.txt");
            vmExtra.Resolve(primary, [extra]);
            checks.Check(vmExtra.Exists && string.Equals(vmExtra.ResolvedPath, eFile, StringComparison.OrdinalIgnoreCase),
                "MessageFileViewModel resolves relative file inside additional root");

            var vmOutside = new MessageFileViewModel(oFile);
            vmOutside.Resolve(primary, [extra]);
            checks.Check(!vmOutside.Exists,
                "MessageFileViewModel rejects file outside primary and additional roots");

            var reader = new SafeFileReader();
            var okPrimary = await reader.ReadAsync(new FilePreviewRequest(primary, pFile, [extra]));
            checks.Check(okPrimary.Success && okPrimary.Text == "primary-content",
                "SafeFileReader reads file in primary root");

            var okExtra = await reader.ReadAsync(new FilePreviewRequest(primary, eFile, [extra]));
            checks.Check(okExtra.Success && okExtra.Text == "extra-content",
                "SafeFileReader reads file in bound additional root");

            var deniedOutside = await reader.ReadAsync(new FilePreviewRequest(primary, oFile, [extra]));
            checks.Check(!deniedOutside.Success,
                "SafeFileReader rejects file outside all bound roots");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void TestSidebarProjectionAndHeader(Checks checks)
    {
        var extra = new SessionDirectoryBinding("C:\\extra", SessionDirectoryAccess.ReadOnly, "docs");
        var state = new HostSessionState(
            FuFuCode.App.Abstractions.SessionConnection.Connected,
            FuFuCode.App.Abstractions.SessionActivity.Idle,
            LastOutcome: null,
            Busy: false,
            CanSend: true,
            CanStop: false,
            Model: "m1",
            ThinkingLevel: null,
            ExecutionMode: "full",
            Title: null,
            Queue: [],
            RecoverableQueue: [],
            PlanSnippet: null,
            BackgroundCommands: [],
            PreviousRunInterrupted: false,
            CanSendImages: false,
            ContextWindow: null,
            Usage: null,
            AdditionalDirectories: [extra]);

        var projected = SidebarProjection.Project(SidebarSessionSnapshot.Empty, state, null, []);
        checks.Check(projected.AdditionalDirectories.Count == 1 &&
                     projected.AdditionalDirectories[0] is { Alias: "docs", IsReadOnly: true },
            "SidebarProjection propagates AdditionalDirectories from HostSessionState");

        var header = new ConversationHeaderViewModel("s1", "demo", "C:\\Projects\\OldRepo", null, [extra]);
        var notified = new List<string>();
        header.PropertyChanged += (_, args) => { if (args.PropertyName is not null) notified.Add(args.PropertyName); };
        header.UpdateProject("C:\\Projects\\NewRepo");
        checks.Check(header.ProjectPath == "C:\\Projects\\NewRepo" &&
                     header.ProjectName == "NewRepo" &&
                     header.ProjectDisplayName == "NewRepo (+1)" &&
                     notified.Contains(nameof(ConversationHeaderViewModel.ProjectPath)) &&
                     notified.Contains(nameof(ConversationHeaderViewModel.ProjectDisplayName)),
            "ConversationHeaderViewModel.UpdateProject updates live primary workspace metadata and notifies bindings");
    }

    private static void TestAdvancedSettingsToggle(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("app-sdir-set-").FullName;
        try
        {
            var store = new AppSettingsStore(new AppDataLayout(root));
            var vm = new AgentSettingsViewModel();
            vm.Attach(store);
            checks.Check(vm.Current.LoadAdditionalDirectoryInstructions,
                "LoadAdditionalDirectoryInstructions defaults to true");
            vm.SetLoadAdditionalDirectoryInstructions(false);
            checks.Check(!vm.Current.LoadAdditionalDirectoryInstructions &&
                         store.Current.Fumo?.LoadAdditionalDirectoryInstructions == false,
                "SetLoadAdditionalDirectoryInstructions persists false cleanly");
            vm.SetLoadAdditionalDirectoryInstructions(true);
            checks.Check(vm.Current.LoadAdditionalDirectoryInstructions &&
                         (store.Current.Fumo?.LoadAdditionalDirectoryInstructions ?? true),
                "SetLoadAdditionalDirectoryInstructions persists true cleanly");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
