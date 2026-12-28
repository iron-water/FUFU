using Fumo.Kernel;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.Integration;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Tests;

internal static class WindowsJumpListTests
{
    internal static void Run(Checks checks)
    {
        TestOptionsAndForwarding(checks);
        TestIconGeneration(checks);
        TestSnapshotSelectionAndDisambiguation(checks);
        TestFuiLaunchPlan(checks);
        TestWindowsComShellLinkRoundTrip(checks);
    }

    private static void TestOptionsAndForwarding(Checks checks)
    {
        var newWin = AppOptions.Parse(["--new-window"]);
        checks.Check(newWin.NewWindow && !newWin.OpenFui && !newWin.NewSession,
            "AppOptions.Parse parses --new-window");
        checks.Equal("new-window", FuFuCode.App.Program.BuildForwardActivationPayload(newWin),
            "Single-instance forward encodes --new-window");

        var openFui = AppOptions.Parse(["--open-fui", "--project", @"C:\Projects\FuFuCode"]);
        checks.Check(openFui.OpenFui && openFui.ProjectPath == @"C:\Projects\FuFuCode",
            "AppOptions.Parse parses --open-fui with optional --project");

        var proj = AppOptions.Parse(["--project", @"C:\Projects\OneIn"]);
        checks.Equal(@"project:C:\Projects\OneIn", FuFuCode.App.Program.BuildForwardActivationPayload(proj),
            "Single-instance forward encodes --project");

        var projNew = AppOptions.Parse(["--project", @"C:\Projects\OneIn", "--new-session"]);
        checks.Equal(@"new-session-project:C:\Projects\OneIn", FuFuCode.App.Program.BuildForwardActivationPayload(projNew),
            "Single-instance forward encodes --project + --new-session");

        var sid = Guid.NewGuid().ToString("D");
        checks.Equal("resume:" + sid, FuFuCode.App.Program.BuildForwardActivationPayload(AppOptions.Parse(["--resume", sid])),
            "Single-instance forward encodes --resume");
        checks.Equal("new-session", FuFuCode.App.Program.BuildForwardActivationPayload(AppOptions.Parse(["--new-session"])),
            "Single-instance forward encodes --new-session");
        checks.Equal("topology", FuFuCode.App.Program.BuildForwardActivationPayload(AppOptions.Parse(["--topology"])),
            "Single-instance forward encodes --topology");

        // 自测/mock/隔离数据根/dotnet 宿主绝不写用户真实任务栏
        checks.Check(!WindowsJumpListService.ShouldUpdateSystemJumpList(AppOptions.Mock, @"C:\App\FuFuCode.App.exe"),
            "JumpList skips Mock mode");
        checks.Check(!WindowsJumpListService.ShouldUpdateSystemJumpList(
            new AppOptions(AppSessionMode.Real, null, null, AppDataRootOverride: @"C:\tmp\root"),
            @"C:\App\FuFuCode.App.exe"),
            "JumpList skips isolated --data-root");
        checks.Check(!WindowsJumpListService.ShouldUpdateSystemJumpList(
            new AppOptions(AppSessionMode.Real, null, null, ParallelReview: true),
            @"C:\App\FuFuCode.App.exe"),
            "JumpList skips --parallel-review");
        checks.Check(!WindowsJumpListService.ShouldUpdateSystemJumpList(
            new AppOptions(AppSessionMode.Real, null, null),
            @"C:\Program Files\dotnet\dotnet.exe"),
            "JumpList skips dotnet host executable");
    }

    private static void TestIconGeneration(Checks checks)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fufucode-jumplist-icons-" + Guid.NewGuid().ToString("N"));
        try
        {
            var dark = WindowsJumpListIcons.EnsureIcons(tempRoot, useLightTaskbar: false);
            var light = WindowsJumpListIcons.EnsureIcons(tempRoot, useLightTaskbar: true);
            checks.Check(dark.ContinueSessionPath != light.ContinueSessionPath &&
                         dark.ContinueSessionPath.EndsWith("continue-dark.ico", StringComparison.OrdinalIgnoreCase) &&
                         light.ContinueSessionPath.EndsWith("continue-light.ico", StringComparison.OrdinalIgnoreCase),
                "Dark and light taskbar icons use distinct cache files");

            foreach (var path in new[]
            {
                dark.ContinueSessionPath, dark.NewChatPath, dark.OpenFuiPath, dark.NewWindowPath,
                light.ContinueSessionPath, light.NewChatPath, light.OpenFuiPath, light.NewWindowPath,
            })
            {
                var bytes = File.ReadAllBytes(path);
                checks.Check(bytes.Length > 256 &&
                             bytes[0] == 0 && bytes[1] == 0 &&
                             bytes[2] == 1 && bytes[3] == 0 &&
                             bytes[4] == 4 && bytes[5] == 0,
                    $"Generated valid 4-size ICO header for {Path.GetFileName(path)}");

                // 校验第 1 个图像切片确实以 PNG 签名开头
                var firstOffset = BitConverter.ToInt32(bytes, 6 + 12);
                checks.Check(firstOffset == 6 + 16 * 4 &&
                             bytes[firstOffset] == 0x89 && bytes[firstOffset + 1] == 0x50 &&
                             bytes[firstOffset + 2] == 0x4E && bytes[firstOffset + 3] == 0x47,
                    $"Generated PNG-in-ICO payload for {Path.GetFileName(path)}");
            }

            // 二次调用命中缓存不重写
            var mtimeBefore = File.GetLastWriteTimeUtc(dark.NewChatPath);
            var darkAgain = WindowsJumpListIcons.EnsureIcons(tempRoot, useLightTaskbar: false);
            checks.Equal(dark.NewChatPath, darkAgain.NewChatPath, "Repeated EnsureIcons returns cached path");
            checks.Equal(mtimeBefore, File.GetLastWriteTimeUtc(darkAgain.NewChatPath), "Cached ICO is not rewritten");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestSnapshotSelectionAndDisambiguation(Checks checks)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "fufucode-jumplist-snap-" + Guid.NewGuid().ToString("N"));
        try
        {
            var layout = new AppDataLayout(Path.Combine(tempRoot, "appdata"));
            var metadata = new DesktopMetadataStore(layout);
            var icons = WindowsJumpListIcons.EnsureIcons(layout.Root, useLightTaskbar: false);
            var exe = @"C:\CustomPrograms\FuFuCode\app\FuFuCode.App.exe";

            // 无历史项目/会话时：不出现「最近使用的文件夹」条目与「继续」任务，仅保留 3 个常驻任务
            var emptySnap = WindowsJumpListService.BuildSnapshot(layout, metadata, exe, icons, @"C:\Windows\System32\shell32.dll");
            checks.Equal(0, emptySnap.RecentFolders.Count, "Empty store yields 0 recent folders");
            checks.Equal(3, emptySnap.Tasks.Count, "Empty store omits Continue task and keeps 3 core tasks");
            checks.Equal("新建对话", emptySnap.Tasks[0].Title, "Task[0] when empty is 新建对话");
            checks.Equal("在终端打开 FUI", emptySnap.Tasks[1].Title, "Task[1] when empty is 在终端打开 FUI");
            checks.Equal("新建窗口", emptySnap.Tasks[2].Title, "Task[2] when empty is 新建窗口");

            // 准备 5 个目录（含 1 个已删除、1 个临时工作区、2 个同名末级目录）
            var dirA = Directory.CreateDirectory(Path.Combine(tempRoot, "work", "FuFuCode")).FullName;
            var dirB = Directory.CreateDirectory(Path.Combine(tempRoot, "lab", "FuFuCode")).FullName;
            var dirC = Directory.CreateDirectory(Path.Combine(tempRoot, "projects", "OneIn")).FullName;
            var dirD = Directory.CreateDirectory(Path.Combine(tempRoot, "projects", "ExtraFourth")).FullName;
            var missingDir = Directory.CreateDirectory(Path.Combine(tempRoot, "projects", "DeletedFolder")).FullName;
            var scratchDir = ScratchWorkspace.Ensure(layout);

            // 按倒序记录打开，使最终最近顺序为：scratch(过滤) -> dirA -> missing(随后删除并过滤) -> dirB -> dirC -> dirD(超3条裁掉)
            ProjectPreferences.RecordOpened(metadata, dirD);
            ProjectPreferences.RecordOpened(metadata, dirC);
            ProjectPreferences.RecordOpened(metadata, dirB);
            ProjectPreferences.RecordOpened(metadata, missingDir);
            ProjectPreferences.RecordOpened(metadata, dirA);
            ProjectPreferences.RecordOpened(metadata, scratchDir);
            Directory.Delete(missingDir);

            // 创建 3 条会话：1) 最新但无人类消息的空 ghost 会话（须过滤）；2) 次新真实人类会话（须命中）；3) 更旧真实人类会话
            var projA = metadata.GetOrCreateProject(dirA);
            var projC = metadata.GetOrCreateProject(dirC);
            var now = DateTimeOffset.UtcNow;

            var oldHuman = metadata.CreateSession(projA, "早先会话");
            WriteHumanSessionLog(layout, projA.Id, oldHuman.Id, "早先提问");
            metadata.SetSessionLastOpened(oldHuman.Id, now.AddMinutes(-30));

            var latestHuman = metadata.CreateSession(projC, "FUFU宇宙五分钟视频计划");
            WriteHumanSessionLog(layout, projC.Id, latestHuman.Id, "做五分钟视频计划");
            metadata.SetSessionLastOpened(latestHuman.Id, now.AddMinutes(-5));

            var ghostSession = metadata.CreateSession(projA, "空会话不应抢占继续入口");
            metadata.SetSessionLastOpened(ghostSession.Id, now);

            var snap = WindowsJumpListService.BuildSnapshot(
                layout, metadata, exe, icons, @"C:\Windows\System32\shell32.dll", folderIconIndex: 3);

            checks.Equal(WindowsJumpListService.RecentFoldersCategoryTitle, snap.RecentCategoryTitle, "Recent category title");
            checks.Equal(3, snap.RecentFolders.Count, "Recent folders capped at 3 excluding scratch and deleted dirs");
            checks.Equal("FuFuCode (work)", snap.RecentFolders[0].Title, "Duplicate leaf name disambiguated with parent (1)");
            checks.Equal("FuFuCode (lab)", snap.RecentFolders[1].Title, "Duplicate leaf name disambiguated with parent (2)");
            checks.Equal("OneIn", snap.RecentFolders[2].Title, "Unique leaf name stays concise");
            checks.Check(snap.RecentFolders[0].Arguments == $"--project {WindowsJumpListService.QuoteArg(dirA)}" &&
                         snap.RecentFolders[0].IconPath.EndsWith("shell32.dll", StringComparison.OrdinalIgnoreCase) &&
                         snap.RecentFolders[0].IconIndex == 3,
                "Recent folder entry carries exact --project arg and shell32.dll,3 folder icon");

            checks.Equal(4, snap.Tasks.Count, "Resumable session produces 4 Jump List tasks");
            checks.Equal("继续「FUFU宇宙五分钟视频计划」", snap.Tasks[0].Title, "Continue task selects latest resumable human session and skips ghost");
            checks.Equal($"--resume {WindowsJumpListService.QuoteArg(latestHuman.Id)}", snap.Tasks[0].Arguments,
                "Continue task carries exact --resume argument");
            checks.Equal("--new-session", snap.Tasks[1].Arguments, "New chat task carries --new-session");
            checks.Equal("--open-fui", snap.Tasks[2].Arguments, "Open FUI task carries --open-fui");
            checks.Equal("--new-window", snap.Tasks[3].Arguments, "New window task carries --new-window");

            // 超长标题截断检查
            var clipped = WindowsJumpListService.FormatSessionTitleForJumpList(new string('测', 40));
            checks.Check(clipped.Length <= 26 && clipped.EndsWith('…'), "Long session title truncated cleanly");

            // 动态 Windows Shell 槽位预算：BeginList 报告更多槽位时不应写死 3 条
            checks.Equal(6, WindowsJumpListService.ComputeRecentFolderSlots(shellMinSlots: 10, taskCount: 4),
                "ComputeRecentFolderSlots derives folder slot budget from shell minSlots minus task count");
            checks.Equal(3, WindowsJumpListService.ComputeRecentFolderSlots(shellMinSlots: 5, taskCount: 4),
                "ComputeRecentFolderSlots retains minimum floor of 3 when shell reports few slots");
            var expandedSnap = WindowsJumpListService.BuildSnapshot(
                layout, metadata, exe, icons, @"C:\Windows\System32\shell32.dll", folderIconIndex: 3, maxRecentFolders: 6);
            checks.Equal(4, expandedSnap.RecentFolders.Count,
                "BuildSnapshot honors dynamic maxRecentFolders slot budget and includes 4th recent folder");
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void TestFuiLaunchPlan(Checks checks)
    {
        var tempBase = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var fuiExe = Path.Combine(tempBase, "CustomPrograms", "FuFuCode", "fui", "fui.exe");
        var semiDir = Path.Combine(tempBase, "Projects", "semi;dir");
        var wtExe = Path.Combine(tempBase, "Fixtures", "WindowsApps", "wt.exe");
        var altData = Path.Combine(tempBase, "tmp", "alt-data");
        var expectedSemiArg = Path.TrimEndingDirectorySeparator(Path.GetFullPath(semiDir)).Replace(";", "\\;", StringComparison.Ordinal);
        var expectedDataArg = Path.TrimEndingDirectorySeparator(Path.GetFullPath(altData));

        var wtPlan = WindowsJumpListService.BuildFuiLaunchPlan(
            fuiExe,
            semiDir,
            wtExe,
            dataRootOverride: altData);
        checks.Check(!wtPlan.UseShellExecute &&
                     wtPlan.FileName.EndsWith("wt.exe", StringComparison.OrdinalIgnoreCase) &&
                     wtPlan.Arguments.Contains("new-tab") &&
                     wtPlan.Arguments.Contains(expectedSemiArg) &&
                     wtPlan.Arguments.Contains("--app-data") &&
                     wtPlan.Arguments.Contains(expectedDataArg),
            "Windows Terminal launch plan escapes semicolons and forwards --project and --app-data");

        var plainDir = Path.Combine(tempBase, "Projects", "FuFuCode");
        var expectedPlainDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(plainDir));
        var fallbackPlan = WindowsJumpListService.BuildFuiLaunchPlan(
            fuiExe,
            plainDir,
            windowsTerminalExecutable: null);
        checks.Check(fallbackPlan.UseShellExecute &&
                     fallbackPlan.FileName.EndsWith("fui.exe", StringComparison.OrdinalIgnoreCase) &&
                     fallbackPlan.Arguments.SequenceEqual(["--project", expectedPlainDir]),
            "Direct fui.exe fallback uses ShellExecute when wt.exe is unavailable");
    }

    private static void TestWindowsComShellLinkRoundTrip(Checks checks)
    {
        if (!OperatingSystem.IsWindows()) return;
        Exception? failure = null;
        (string Path, string Arguments, string IconPath, int IconIndex, string Title) roundTrip = default;
        var entry = new JumpListEntry(
            Title: "继续「FUFU宇宙五分钟视频计划」",
            Description: "继续对话测试",
            ExecutablePath: Path.Combine(Environment.SystemDirectory, "notepad.exe"),
            Arguments: "--resume \"11111111-2222-3333-4444-555555555555\"",
            IconPath: Path.Combine(Environment.SystemDirectory, "shell32.dll"),
            IconIndex: 3,
            WorkingDirectory: Environment.SystemDirectory);

        var sta = new Thread(() =>
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                roundTrip = WindowsJumpListService.VerifyShellLinkComRoundTripForTesting(entry);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        checks.Check(failure is null, "Windows Shell COM IShellLinkW/IPropertyStore/IObjectCollection round-trip succeeds without exception" +
            (failure is null ? "" : ": " + failure));
        checks.Check(string.Equals(roundTrip.Path, entry.ExecutablePath, StringComparison.OrdinalIgnoreCase),
            "COM IShellLinkW preserves executable path");
        checks.Equal(entry.Arguments, roundTrip.Arguments, "COM IShellLinkW preserves command-line arguments");
        checks.Equal(entry.IconIndex, roundTrip.IconIndex, "COM IShellLinkW preserves icon index");
        checks.Equal(entry.Title, roundTrip.Title, "COM IPropertyStore preserves Unicode PKEY_Title");
    }

    private static void WriteHumanSessionLog(AppDataLayout layout, string projectId, string sessionId, string userText)
    {
        var path = NativeSessionFactory.SessionFilePath(layout, projectId, sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var log = new KernelEventLog();
        log.Bind(path);
        log.Append(new KernelEvent("generation", Detail: "start") { View = Array.Empty<PureAgentMessage>() });
        log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.User, userText)));
    }
}
