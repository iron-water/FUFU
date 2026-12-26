using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using FuFuCode.App.Integration;
using FuFuCode.Core;
using FuFuCode.Core.Updates;
using Microsoft.Win32;

namespace FuFuCode.App.Infrastructure;

internal sealed record JumpListEntry(
    string Title,
    string Description,
    string ExecutablePath,
    string Arguments,
    string IconPath,
    int IconIndex,
    string? WorkingDirectory = null);

internal sealed record JumpListSnapshot(
    string RecentCategoryTitle,
    IReadOnlyList<JumpListEntry> RecentFolders,
    IReadOnlyList<JumpListEntry> Tasks)
{
    internal bool ValueEquals(JumpListSnapshot? other)
    {
        if (other is null) return false;
        if (!string.Equals(RecentCategoryTitle, other.RecentCategoryTitle, StringComparison.Ordinal)) return false;
        if (RecentFolders.Count != other.RecentFolders.Count || Tasks.Count != other.Tasks.Count) return false;
        for (var i = 0; i < RecentFolders.Count; i++)
            if (!Equals(RecentFolders[i], other.RecentFolders[i])) return false;
        for (var i = 0; i < Tasks.Count; i++)
            if (!Equals(Tasks[i], other.Tasks[i])) return false;
        return true;
    }
}

internal sealed record FuiJumpLaunchPlan(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    bool UseShellExecute);

/// <summary>
/// Windows 任务栏右键跳转列表（Jump List）与「在终端打开 FUI」拉起服务。
///
/// 架构原则：
/// - 沿用进程默认隐式 AppID（与固定在任务栏的 FuFuCode.App.exe 一致），不调用 SetCurrentProcessExplicitAppUserModelID，
///   彻底避免任务栏图标分裂，未运行时右键固定图标同样可见最新列表；
/// - 使用纯 Windows Shell COM（ICustomDestinationList / IShellLinkW / IPropertyStore），零第三方依赖；
/// - 所有 COM 写入在防抖后的独立 STA 后台线程执行，绝不阻塞 UI 线程；
/// - 尊重用户在跳转列表中手工“从列表中删除”的最近文件夹项（BeginList removedItems）。
/// </summary>
internal static class WindowsJumpListService
{
    internal const string RecentFoldersCategoryTitle = "最近使用的文件夹";
    internal const int MaxRecentFolders = 3;
    private const int MaxSessionTitleChars = 26;

    /// <summary>
    /// 依据 Windows Shell <c>ICustomDestinationList.BeginList(out minSlots)</c> 报告的实际槽位容量
    /// 与任务组条目数计算最近文件夹槽位预算（尊重用户在 Windows 注册表/系统设置里配置的 Jump List 容量）。
    /// </summary>
    internal static int ComputeRecentFolderSlots(uint shellMinSlots, int taskCount)
    {
        var usable = (int)Math.Min(shellMinSlots, 64u) - Math.Max(0, taskCount);
        return Math.Max(MaxRecentFolders, usable);
    }

    private static readonly object SyncGate = new();
    private static Timer? _debounceTimer;
    private static AppOptions? _pendingOptions;
    private static string? _pendingActiveSessionId;
    private static JumpListSnapshot? _lastCommitted;
    private static int _refreshGeneration;

    /// <summary>判断是否应更新真实系统任务栏 Jump List（自测/mock/审阅/隔离数据根/dotnet 宿主全部跳过）。</summary>
    internal static bool ShouldUpdateSystemJumpList(AppOptions? options, string? executablePath = null)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (Program.SelfTestMode) return false;
        if (options is null || options.Mode != AppSessionMode.Real) return false;
        if (options.ParallelReview || !string.IsNullOrWhiteSpace(options.AppDataRootOverride)) return false;

        var exe = string.IsNullOrWhiteSpace(executablePath) ? Environment.ProcessPath : executablePath;
        if (string.IsNullOrWhiteSpace(exe)) return false;
        var name = Path.GetFileNameWithoutExtension(exe);
        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>防抖触发一次后台 STA 跳转列表刷新（启动、切项目、切会话、重命名、主题变化后调用）。</summary>
    internal static void ScheduleRefresh(AppOptions? options, string? activeSessionId = null)
    {
        if (!ShouldUpdateSystemJumpList(options)) return;
        lock (SyncGate)
        {
            _pendingOptions = options;
            if (!string.IsNullOrWhiteSpace(activeSessionId))
                _pendingActiveSessionId = activeSessionId;
            if (_debounceTimer is null)
            {
                _debounceTimer = new Timer(_ => FlushPendingOnStaThread(), null, 300, Timeout.Infinite);
            }
            else
            {
                _debounceTimer.Change(300, Timeout.Infinite);
            }
        }
    }

    internal static void Shutdown()
    {
        lock (SyncGate)
        {
            _refreshGeneration++;
            _debounceTimer?.Dispose();
            _debounceTimer = null;
            _pendingOptions = null;
        }
    }

    private static void FlushPendingOnStaThread()
    {
        AppOptions? options;
        string? activeSessionId;
        int generation;
        lock (SyncGate)
        {
            options = _pendingOptions;
            activeSessionId = _pendingActiveSessionId;
            generation = ++_refreshGeneration;
        }
        if (!ShouldUpdateSystemJumpList(options)) return;

        var thread = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindows()) return;
                var exe = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exe) || !File.Exists(exe)) return;

                var layout = options!.CreateAppDataLayout();
                var metadata = new DesktopMetadataStore(layout);
                var lightTaskbar = IsSystemLightTaskbar();
                var icons = WindowsJumpListIcons.EnsureIcons(layout.Root, lightTaskbar);
                var folderIconPath = ResolveFolderIconPath();

                // 直接在 ApplyToWindowsTaskbar 内向 Windows Shell BeginList 查询真实的 minSlots 容量，
                // 再构建对应槽位数的快照，避免丢弃系统槽位配额或写死 3 条。
                var committed = ApplyToWindowsTaskbar(
                    (shellMinSlots, removedArgs) =>
                    {
                        var full = BuildSnapshot(
                            layout,
                            metadata,
                            exe,
                            icons,
                            folderIconPath,
                            folderIconIndex: 3,
                            activeSessionId: activeSessionId,
                            dataRootOverride: options.AppDataRootOverride,
                            maxRecentFolders: (int)Math.Min(Math.Max(shellMinSlots, (uint)MaxRecentFolders) + (uint)removedArgs.Count, 64u));
                        var folderBudget = ComputeRecentFolderSlots(shellMinSlots, full.Tasks.Count);
                        var visible = full.RecentFolders
                            .Where(entry => !removedArgs.Contains(entry.Arguments))
                            .Take(folderBudget)
                            .ToArray();
                        return full with { RecentFolders = visible };
                    },
                    shouldCommit: candidate =>
                    {
                        lock (SyncGate)
                            return generation == _refreshGeneration && !candidate.ValueEquals(_lastCommitted);
                    },
                    out var appliedSnapshot);

                if (committed && appliedSnapshot is not null)
                {
                    lock (SyncGate)
                    {
                        if (generation == _refreshGeneration)
                            _lastCommitted = appliedSnapshot;
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.TraceWarning("更新任务栏跳转列表失败：{0}", ex.GetBaseException().Message);
            }
        })
        {
            IsBackground = true,
            Name = "FuFuCode.JumpList",
        };
        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    /// <summary>纯数据构建跳转列表快照（跨平台可单测，不触碰 Windows Shell COM）。</summary>
    internal static JumpListSnapshot BuildSnapshot(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        string executablePath,
        JumpListIconSet icons,
        string folderIconPath,
        int folderIconIndex = 3,
        string? activeSessionId = null,
        string? dataRootOverride = null,
        Func<string, bool>? directoryExists = null,
        int? maxRecentFolders = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(icons);

        var dirExists = directoryExists ?? Directory.Exists;
        var recentLimit = Math.Max(0, maxRecentFolders ?? MaxRecentFolders);
        var dataRootArg = !string.IsNullOrWhiteSpace(dataRootOverride)
            ? $" --data-root {QuoteArg(Path.GetFullPath(dataRootOverride))}"
            : string.Empty;

        // 1) 最近使用的文件夹（按 Windows Shell 槽位上限或调用方指定上限收集，排除临时工作区与已删除目录，消歧同名目录）
        var recentPaths = new List<string>(recentLimit);
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var raw in ProjectPreferences.LoadRecent(metadata))
        {
            if (recentPaths.Count >= recentLimit) break;
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (ScratchWorkspace.Contains(layout, raw)) continue;
            string normalized;
            try { normalized = AppDataLayout.NormalizeProjectPath(raw); }
            catch (Exception) { continue; }
            if (!seen.Add(normalized)) continue;
            if (!dirExists(normalized)) continue;
            recentPaths.Add(normalized);
        }

        var folderDisplayNames = BuildDisambiguatedFolderNames(recentPaths);
        var recentFolders = new List<JumpListEntry>(recentPaths.Count);
        for (var i = 0; i < recentPaths.Count; i++)
        {
            var path = recentPaths[i];
            recentFolders.Add(new JumpListEntry(
                Title: folderDisplayNames[i],
                Description: path,
                ExecutablePath: executablePath,
                Arguments: $"--project {QuoteArg(path)}{dataRootArg}",
                IconPath: folderIconPath,
                IconIndex: folderIconIndex,
                WorkingDirectory: path));
        }

        // 2) 任务组：继续「最近会话」（若有） + 新建对话 + 在终端打开 FUI + 新建窗口
        var tasks = new List<JumpListEntry>(4);
        var continueCandidate = ResolveContinueSession(layout, metadata, activeSessionId);
        if (continueCandidate is { } latest)
        {
            var shortTitle = FormatSessionTitleForJumpList(latest.DisplayTitle);
            var desc = string.IsNullOrWhiteSpace(latest.ProjectName)
                ? $"继续对话：{latest.DisplayTitle}"
                : $"继续对话：{latest.DisplayTitle}（{latest.ProjectName}）";
            tasks.Add(new JumpListEntry(
                Title: $"继续「{shortTitle}」",
                Description: desc,
                ExecutablePath: executablePath,
                Arguments: $"--resume {QuoteArg(latest.SessionId)}{dataRootArg}",
                IconPath: icons.ContinueSessionPath,
                IconIndex: 0));
        }

        tasks.Add(new JumpListEntry(
            Title: "新建对话",
            Description: "在当前或最近项目中新建对话",
            ExecutablePath: executablePath,
            Arguments: $"--new-session{dataRootArg}",
            IconPath: icons.NewChatPath,
            IconIndex: 0));

        tasks.Add(new JumpListEntry(
            Title: "在终端打开 FUI",
            Description: "在终端中启动 FUI 交互式工作台",
            ExecutablePath: executablePath,
            Arguments: $"--open-fui{dataRootArg}",
            IconPath: icons.OpenFuiPath,
            IconIndex: 0));

        tasks.Add(new JumpListEntry(
            Title: "新建窗口",
            Description: "打开一个新的 FuFuCode 窗口",
            ExecutablePath: executablePath,
            Arguments: $"--new-window{dataRootArg}",
            IconPath: icons.NewWindowPath,
            IconIndex: 0));

        return new JumpListSnapshot(RecentFoldersCategoryTitle, recentFolders, tasks);
    }

    internal sealed record ContinueSessionCandidate(string SessionId, string DisplayTitle, string ProjectName);

    /// <summary>
    /// 选取跨项目最近活跃的可恢复人类对话串（与 SessionAttention 口径一致：
    /// 排除空会话、无人类输入的团队成员子会话与未继续的 fork 副本）。
    /// </summary>
    internal static ContinueSessionCandidate? ResolveContinueSession(
        AppDataLayout layout,
        DesktopMetadataStore metadata,
        string? activeSessionId)
    {
        IReadOnlyList<SessionAttentionCard> cards;
        try
        {
            cards = SessionAttentionCatalog.Load(layout, metadata, currentProjectId: null, currentSessionId: activeSessionId);
        }
        catch (Exception)
        {
            return null;
        }

        var best = cards
            .Where(c => c.Resumable)
            .OrderByDescending(c => c.Record.LastOpened)
            .ThenByDescending(c => activeSessionId is not null &&
                string.Equals(c.Record.Id, activeSessionId, StringComparison.Ordinal))
            .FirstOrDefault();

        if (best is null) return null;

        var rawName = best.Record.Name?.Trim();
        var title = !string.IsNullOrWhiteSpace(rawName) && !string.Equals(rawName, SessionTitles.NewSession, StringComparison.Ordinal)
            ? rawName
            : !string.IsNullOrWhiteSpace(best.Summary.Preview)
                ? best.Summary.Preview!.Trim()
                : SessionTitles.Display(best.Record);

        var projectName = ScratchWorkspace.Contains(layout, best.Project.Path)
            ? ScratchWorkspace.DisplayName
            : LeafFolderName(best.Project.Path);

        return new ContinueSessionCandidate(best.Record.Id, title, projectName);
    }

    private static string[] BuildDisambiguatedFolderNames(IReadOnlyList<string> paths)
    {
        var leaves = paths.Select(LeafFolderName).ToArray();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var leaf in leaves)
            counts[leaf] = counts.GetValueOrDefault(leaf) + 1;

        var result = new string[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var leaf = leaves[i];
            if (counts[leaf] <= 1)
            {
                result[i] = leaf;
                continue;
            }
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(paths[i]));
            var parentLeaf = string.IsNullOrWhiteSpace(parent) ? null : LeafFolderName(parent);
            result[i] = string.IsNullOrWhiteSpace(parentLeaf) ? paths[i] : $"{leaf} ({parentLeaf})";
        }
        return result;
    }

    private static string LeafFolderName(string path)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(path);
        var leaf = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(leaf) ? path : leaf;
    }

    internal static string FormatSessionTitleForJumpList(string raw)
    {
        var single = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (single.Length == 0) return SessionTitles.NewSession;
        return single.Length <= MaxSessionTitleChars
            ? single
            : single[..(MaxSessionTitleChars - 1)].TrimEnd() + "…";
    }

    internal static string QuoteArg(string value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        // Windows CommandLineToArgvW 安全引号转义（尤其处理末尾反斜杠如 C:\）。
        var sb = new StringBuilder(value.Length + 4);
        sb.Append('"');
        var backslashes = 0;
        foreach (var ch in value)
        {
            if (ch == '\\')
            {
                backslashes++;
            }
            else if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
            }
            else
            {
                if (backslashes > 0)
                {
                    sb.Append('\\', backslashes);
                    backslashes = 0;
                }
                sb.Append(ch);
            }
        }
        if (backslashes > 0) sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>从跳转列表点击「在终端打开 FUI」时即时启动终端并退出当前引导进程（无 GUI 闪烁）。</summary>
    internal static bool TryLaunchFuiInTerminal(AppOptions options)
    {
        var layout = options.CreateAppDataLayout();
        string? projectPath = null;
        if (!string.IsNullOrWhiteSpace(options.ProjectPath) && Directory.Exists(options.ProjectPath))
        {
            projectPath = AppDataLayout.NormalizeProjectPath(options.ProjectPath);
        }
        else
        {
            try
            {
                var metadata = new DesktopMetadataStore(layout);
                projectPath = ProjectPreferences.LoadRecent(metadata)
                    .Where(p => !ScratchWorkspace.Contains(layout, p) && Directory.Exists(p))
                    .Select(AppDataLayout.NormalizeProjectPath)
                    .FirstOrDefault();
            }
            catch (Exception) { }
        }
        projectPath ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            projectPath = Environment.CurrentDirectory;

        var fuiExe = ResolveFuiExecutable(Environment.ProcessPath, AppContext.BaseDirectory);
        if (string.IsNullOrWhiteSpace(fuiExe)) return false;

        var wtExe = ResolveWindowsTerminalExecutable();
        var plan = BuildFuiLaunchPlan(
            fuiExe,
            projectPath,
            wtExe,
            dataRootOverride: options.AppDataRootOverride);

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = plan.FileName,
                WorkingDirectory = plan.WorkingDirectory,
                UseShellExecute = plan.UseShellExecute,
                CreateNoWindow = !plan.UseShellExecute,
            };
            if (plan.UseShellExecute)
            {
                psi.Arguments = string.Join(' ', plan.Arguments.Select(QuoteArg));
            }
            else
            {
                foreach (var arg in plan.Arguments)
                    psi.ArgumentList.Add(arg);
            }
            using var process = Process.Start(psi);
            return process is not null;
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("从跳转列表启动 FUI 失败：{0}", ex.GetBaseException().Message);
            return false;
        }
    }

    internal static FuiJumpLaunchPlan BuildFuiLaunchPlan(
        string fuiExecutable,
        string workingDirectory,
        string? windowsTerminalExecutable,
        string? dataRootOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fuiExecutable);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        var workDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory));
        var fuiArgs = new List<string>(6) { "--project", workDir };
        if (!string.IsNullOrWhiteSpace(dataRootOverride))
        {
            fuiArgs.Add("--app-data");
            fuiArgs.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRootOverride)));
        }

        if (!string.IsNullOrWhiteSpace(windowsTerminalExecutable))
        {
            var title = "FUI · " + LeafFolderName(workDir);
            var wtArgs = new List<string>(fuiArgs.Count + 10)
            {
                "-w", "0", "new-tab",
                "-d", EscapeWt(workDir),
                "--title", EscapeWt(title),
                "--",
                EscapeWt(fuiExecutable),
            };
            foreach (var arg in fuiArgs)
                wtArgs.Add(EscapeWt(arg));
            return new FuiJumpLaunchPlan(windowsTerminalExecutable, wtArgs, workDir, UseShellExecute: false);
        }

        return new FuiJumpLaunchPlan(fuiExecutable, fuiArgs, workDir, UseShellExecute: true);
    }

    internal static string? ResolveFuiExecutable(string? processPath, string? baseDirectory)
    {
        if (SelfUpdateInstaller.ResolveInstallRoot(baseDirectory) is { } root &&
            SelfUpdateInstaller.ResolveFuiLauncherPath(root) is { } resolved)
            return resolved;

        if (!string.IsNullOrWhiteSpace(processPath))
        {
            var appDir = Path.GetDirectoryName(Path.GetFullPath(processPath));
            var parentDir = string.IsNullOrWhiteSpace(appDir) ? null : Path.GetDirectoryName(appDir);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                var sibling = Path.Combine(parentDir, "fui", OperatingSystem.IsWindows() ? "fui.exe" : "fui");
                if (File.Exists(sibling)) return sibling;
            }
            if (!string.IsNullOrWhiteSpace(appDir))
            {
                var direct = Path.Combine(appDir, "fui", OperatingSystem.IsWindows() ? "fui.exe" : "fui");
                if (File.Exists(direct)) return direct;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            var exeName = OperatingSystem.IsWindows() ? "fui.exe" : "fui";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir, exeName);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        }

        return null;
    }

    private static string? ResolveWindowsTerminalExecutable()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var candidate = Path.Combine(localAppData, "Microsoft", "WindowsApps", "wt.exe");
            if (File.Exists(candidate)) return candidate;
        }
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir, "wt.exe");
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { }
            }
        }
        return null;
    }

    private static string EscapeWt(string value) =>
        value.Contains(';', StringComparison.Ordinal)
            ? value.Replace(";", "\\;", StringComparison.Ordinal)
            : value;

    private static string ResolveFolderIconPath() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.SystemDirectory, "shell32.dll")
            : string.Empty;

    [SupportedOSPlatform("windows")]
    private static bool IsSystemLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int value)
                return value != 0;
        }
        catch (Exception) { }
        return false;
    }

    // ═════════════════════════ Windows Shell COM 互操作 ═════════════════════════

    private static readonly Guid ClsidDestinationList = new("77f10cf0-3db5-4966-b520-b7c54fd35ed6");
    private static readonly Guid ClsidEnumerableObjectCollection = new("2d3468c1-36a7-43b6-ac24-d3f02fd9607a");
    private static readonly Guid ClsidShellLink = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid IidObjectArray = new("92ca9dcd-5622-4bba-a805-5e9f541bd8c9");
    private static readonly Guid IidShellLinkW = new("000214F9-0000-0000-C000-000000000046");
    private static readonly PropertyKey PkeyTitle = new(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2);

    [SupportedOSPlatform("windows")]
    private static bool ApplyToWindowsTaskbar(
        Func<uint, HashSet<string>, JumpListSnapshot> buildSnapshot,
        Func<JumpListSnapshot, bool> shouldCommit,
        out JumpListSnapshot? committedSnapshot)
    {
        committedSnapshot = null;
        ICustomDestinationList? list = null;
        object? removedObj = null;
        var began = false;
        try
        {
            var destType = Type.GetTypeFromCLSID(ClsidDestinationList, throwOnError: true)!;
            list = (ICustomDestinationList)Activator.CreateInstance(destType)!;

            var iidArray = IidObjectArray;
            list.BeginList(out var minSlots, ref iidArray, out removedObj);
            began = true;

            var removedArgs = ExtractRemovedArguments(removedObj as IObjectArray);
            var snapshot = buildSnapshot(minSlots, removedArgs);
            if (!shouldCommit(snapshot))
            {
                list.AbortList();
                began = false;
                return false;
            }

            // 1) 自定义分组：最近使用的文件夹（已按系统槽位预算过滤用户移除项）
            if (snapshot.RecentFolders.Count > 0)
            {
                var folderCollection = CreateObjectCollection(snapshot.RecentFolders);
                try
                {
                    list.AppendCategory(snapshot.RecentCategoryTitle, (IObjectArray)folderCollection);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(folderCollection);
                }
            }

            // 2) 任务分组：继续最近会话 / 新建对话 / 在终端打开 FUI / 新建窗口
            if (snapshot.Tasks.Count > 0)
            {
                var taskCollection = CreateObjectCollection(snapshot.Tasks);
                try
                {
                    list.AddUserTasks((IObjectArray)taskCollection);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(taskCollection);
                }
            }

            list.CommitList();
            began = false;
            committedSnapshot = snapshot;
            return true;
        }
        catch (Exception ex)
        {
            if (began && list is not null)
            {
                try { list.AbortList(); } catch { }
            }
            Trace.TraceWarning("ICustomDestinationList 提交失败：{0}", ex.GetBaseException().Message);
            return false;
        }
        finally
        {
            if (removedObj is not null) Marshal.FinalReleaseComObject(removedObj);
            if (list is not null) Marshal.FinalReleaseComObject(list);
        }
    }

    /// <summary>
    /// 自测专用：在真实 Windows Shell COM 上往返验证 IShellLinkW / IPropertyStore / IObjectCollection
    /// （不调用 ICustomDestinationList.CommitList，对用户真实任务栏零副作用）。
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static (string Path, string Arguments, string IconPath, int IconIndex, string Title) VerifyShellLinkComRoundTripForTesting(JumpListEntry entry)
    {
        var collection = CreateObjectCollection([entry]);
        object? itemObj = null;
        try
        {
            var array = (IObjectArray)collection;
            array.GetCount(out var count);
            if (count != 1) throw new InvalidOperationException($"Expected 1 COM link, got {count}");

            var iidLink = IidShellLinkW;
            array.GetAt(0, ref iidLink, out itemObj);
            var link = (IShellLinkW)itemObj;

            var pathBuf = new StringBuilder(1024);
            link.GetPath(pathBuf, pathBuf.Capacity, IntPtr.Zero, 0);

            var argsBuf = new StringBuilder(1024);
            link.GetArguments(argsBuf, argsBuf.Capacity);

            var iconBuf = new StringBuilder(1024);
            link.GetIconLocation(iconBuf, iconBuf.Capacity, out var iconIndex);

            var store = (IPropertyStore)link;
            var key = PkeyTitle;
            store.GetValue(ref key, out var pv);
            string title;
            try
            {
                title = pv.vt == 31 && pv.p != IntPtr.Zero
                    ? Marshal.PtrToStringUni(pv.p) ?? string.Empty
                    : string.Empty;
            }
            finally
            {
                _ = PropVariantClear(ref pv);
            }

            return (pathBuf.ToString(), argsBuf.ToString(), iconBuf.ToString(), iconIndex, title);
        }
        finally
        {
            if (itemObj is not null) Marshal.FinalReleaseComObject(itemObj);
            Marshal.FinalReleaseComObject(collection);
        }
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<string> ExtractRemovedArguments(IObjectArray? removed)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (removed is null) return result;
        try
        {
            removed.GetCount(out var count);
            var iidLink = IidShellLinkW;
            var buffer = new StringBuilder(1024);
            for (uint i = 0; i < count; i++)
            {
                object? obj = null;
                try
                {
                    removed.GetAt(i, ref iidLink, out obj);
                    if (obj is IShellLinkW link)
                    {
                        buffer.Clear();
                        link.GetArguments(buffer, buffer.Capacity);
                        var args = buffer.ToString();
                        if (!string.IsNullOrWhiteSpace(args)) result.Add(args);
                    }
                }
                catch (COMException) { }
                finally
                {
                    if (obj is not null) Marshal.FinalReleaseComObject(obj);
                }
            }
        }
        catch (COMException) { }
        return result;
    }

    [SupportedOSPlatform("windows")]
    private static IObjectCollection CreateObjectCollection(IReadOnlyList<JumpListEntry> entries)
    {
        var collType = Type.GetTypeFromCLSID(ClsidEnumerableObjectCollection, throwOnError: true)!;
        var collection = (IObjectCollection)Activator.CreateInstance(collType)!;
        try
        {
            foreach (var entry in entries)
            {
                var link = CreateShellLink(entry);
                try
                {
                    collection.AddObject(link);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(link);
                }
            }
            return collection;
        }
        catch
        {
            Marshal.FinalReleaseComObject(collection);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static IShellLinkW CreateShellLink(JumpListEntry entry)
    {
        var linkType = Type.GetTypeFromCLSID(ClsidShellLink, throwOnError: true)!;
        var link = (IShellLinkW)Activator.CreateInstance(linkType)!;
        try
        {
            link.SetPath(entry.ExecutablePath);
            link.SetArguments(entry.Arguments);
            if (!string.IsNullOrWhiteSpace(entry.Description))
                link.SetDescription(entry.Description);
            if (!string.IsNullOrWhiteSpace(entry.WorkingDirectory))
                link.SetWorkingDirectory(entry.WorkingDirectory);
            if (!string.IsNullOrWhiteSpace(entry.IconPath))
                link.SetIconLocation(entry.IconPath, entry.IconIndex);

            var store = (IPropertyStore)link;
            var key = PkeyTitle;
            var pv = new PropVariant
            {
                vt = 31, // VT_LPWSTR
                p = Marshal.StringToCoTaskMemUni(entry.Title),
            };
            try
            {
                store.SetValue(ref key, ref pv);
                store.Commit();
            }
            finally
            {
                _ = PropVariantClear(ref pv);
            }

            return link;
        }
        catch
        {
            Marshal.FinalReleaseComObject(link);
            throw;
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid fmtid = fmtid;
        public readonly uint pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr p;
        public IntPtr p2;
    }

    [ComImport]
    [Guid("92ca9dcd-5622-4bba-a805-5e9f541bd8c9")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint pcObjects);
        void GetAt(uint uiIndex, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
    }

    [ComImport]
    [Guid("5632b1a4-e38a-400a-928a-d4cd63230295")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectCollection
    {
        void GetCount(out uint pcObjects);
        void GetAt(uint uiIndex, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        void AddObject([MarshalAs(UnmanagedType.IUnknown)] object punk);
        void AddFromArray(IObjectArray poaSource);
        void RemoveObjectAt(uint uiIndex);
        void Clear();
    }

    [ComImport]
    [Guid("6332debf-87b5-4670-90c0-5e57b408a49e")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string pszAppID);
        void BeginList(out uint pcMinSlots, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        void AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string pszCategory, IObjectArray poa);
        void AppendKnownCategory(int category);
        void AddUserTasks(IObjectArray poa);
        void CommitList();
        void GetRemovedDestinations(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object ppv);
        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string? pszAppID);
        void AbortList();
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cch);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cch);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cch);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cch, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint cProps);
        void GetAt(uint iProp, out PropertyKey pkey);
        void GetValue(ref PropertyKey key, out PropVariant pv);
        void SetValue(ref PropertyKey key, ref PropVariant pv);
        void Commit();
    }
}
