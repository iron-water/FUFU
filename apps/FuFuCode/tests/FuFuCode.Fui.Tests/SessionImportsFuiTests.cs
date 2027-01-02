using System.Threading.Channels;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui.Tests;

internal static class SessionImportsFuiTests
{
    public static async Task RunAsync()
    {
        CheckCommandRegistrationAndDocs();
        CheckArgumentParsing();
        CheckUnavailableSessionBehavior();
        await CheckInteractiveImportPanelFlowAsync();
    }

    private static void CheckCommandRegistrationAndDocs()
    {
        var cmd = FuiCommands.Get("import");
        Check(cmd is not null && cmd.Id == "import" && cmd.Group == "会话与内核",
            "/import 已注册到 FuiCommands");
        var doc = FuiCommandDocs.BuildDetail(cmd!);
        Check(doc.Contains("/import", StringComparison.Ordinal) &&
              doc.Contains("Space", StringComparison.Ordinal) &&
              doc.Contains("Tab", StringComparison.Ordinal) &&
              doc.Contains("--from", StringComparison.Ordinal),
            "/import 在 FuiCommandDocs 中具备完整交互与参数文档");
    }

    private static void CheckArgumentParsing()
    {
        var bare = FuiImportWorkbench.ParseArgs("");
        Check(bare is { Action: "panel", SourceFilter: "auto", AllProjects: false, Mode: "standard", OnConflict: "skip" },
            "无参 /import 打开默认交互面板");

        var sources = FuiImportWorkbench.ParseArgs("sources");
        Check(sources.Action == "sources", "/import sources 解析正确");

        var full = FuiImportWorkbench.ParseArgs(
            "claude --all --mode transcript-only --on-conflict update --from \"C:\\My Backups\\s.zip\" --include-subagents --current-project");
        Check(full is
        {
            Action: "panel",
            SourceFilter: "claude",
            AllProjects: true,
            Mode: "transcript-only",
            OnConflict: "update",
            FromPath: "C:\\My Backups\\s.zip",
            IncludeSubagents: true,
            ForceCurrentProject: true,
        }, "/import 全量标志与带空格路径解析正确");

        var threw = false;
        try { FuiImportWorkbench.ParseArgs("--unknown-flag"); }
        catch (ArgumentException) { threw = true; }
        Check(threw, "未知参数抛出 ArgumentException");
    }

    private static void CheckUnavailableSessionBehavior()
    {
        var session = new PlainSession(@"C:\Projects\Demo");
        var ui = new TuiController(session, CancellationToken.None, dataRoot: null);
        Submit(ui, "/import");
        var overlay = ui.View().Overlay;
        Check(overlay is { Kind: FuiOverlayKind.Imports } &&
              overlay.Message?.Contains("FumoHost", StringComparison.Ordinal) == true,
            "无 FumoHost 连接时 /import 如实展示不可用提示");

        ui.Key(new('\x1b', ConsoleKey.Escape, false, false, false), 20, 100);
        Submit(ui, "/import sources");
        Check(ui.View().Lines.Any(l => l.Kind == "error" && l.Text.Contains("FumoHost", StringComparison.Ordinal)),
            "无 FumoHost 连接时 /import sources 报明确错误");
    }

    private static async Task CheckInteractiveImportPanelFlowAsync()
    {
        var fakeService = new FakeFuiImportService();
        var session = new FakeImportSession(@"C:\Projects\Fufu", fakeService);
        var ui = new TuiController(session, CancellationToken.None, dataRoot: null);

        // 1. /import sources prints detected sources cleanly
        Submit(ui, "/import sources");
        await WaitUntilAsync(ui, () => ui.View().Lines.Any(l => l.Text.Contains("Claude Code", StringComparison.Ordinal)));

        // 2. /import opens interactive split overlay and lazily loads preview for focused candidate
        Submit(ui, "/import");
        await WaitUntilAsync(ui, () =>
            ui.View().Overlay is { Kind: FuiOverlayKind.Imports, Items.Count: 3 } &&
            ui.View().Overlay!.Items[0].Detail?.Contains("已修复并验证", StringComparison.Ordinal) == true);
        Check(fakeService.ScanCalls == 1 && fakeService.PreviewCalls == 1,
            "/import 打开面板并自动异步加载首条预览");

        // 3. Render in both wide (split-pane) and narrow (compact) viewports
        var layout = new TerminalLayout();
        var wideFrame = layout.Arrange(ui.View(), 120, 34);
        var wideText = string.Join('\n', wideFrame.Rows.Select(r => r.Text));
        Check(wideText.Contains("会话导入", StringComparison.Ordinal) &&
              wideText.Contains("会话导入 · 预览", StringComparison.Ordinal) &&
              wideText.Contains("修复流式解析", StringComparison.Ordinal) &&
              wideText.Contains("已修复并验证", StringComparison.Ordinal),
            "宽屏分栏渲染标题、候选列表与右侧预览面板");

        var narrowFrame = layout.Arrange(ui.View(), 64, 20);
        var narrowText = string.Join('\n', narrowFrame.Rows.Select(r => r.Text));
        Check(narrowText.Contains("会话导入", StringComparison.Ordinal) &&
              narrowText.Contains("修复流式解析", StringComparison.Ordinal),
            "窄屏单栏回退正常渲染不崩溃");

        // 4. Space checks item 0, Tab cycles source filter, F3/F4/F7 toggle options, F2 toggles scope & rescans
        ui.Key(new(' ', ConsoleKey.Spacebar, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("已选 1", StringComparison.Ordinal) &&
              ui.View().Overlay!.Items[0].Label.StartsWith("[✓]", StringComparison.Ordinal),
            "Space 勾选当前候选并在标题与行首反映勾选状态");

        ui.Key(new('\t', ConsoleKey.Tab, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("CC", StringComparison.Ordinal) &&
              ui.View().Overlay!.Items.Count == 1,
            "Tab 切换来源筛选只显示该来源候选");

        // Cycle back to all sources (3 sources + auto -> 3 more Tabs)
        ui.Key(new('\t', ConsoleKey.Tab, false, false, false), 20, 120);
        ui.Key(new('\t', ConsoleKey.Tab, false, false, false), 20, 120);
        ui.Key(new('\t', ConsoleKey.Tab, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("全部来源", StringComparison.Ordinal) &&
              ui.View().Overlay!.Items.Count == 3,
            "连续 Tab 回到全部来源");

        ui.Key(new('\0', ConsoleKey.F3, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("仅纪要", StringComparison.Ordinal), "F3 切换保真模式");

        ui.Key(new('\0', ConsoleKey.F4, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("更新", StringComparison.Ordinal), "F4 切换冲突策略");

        ui.Key(new('\0', ConsoleKey.F7, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("归入本项目", StringComparison.Ordinal), "F7 切换统一归入当前项目");

        ui.Key(new('\0', ConsoleKey.F6, false, false, false), 20, 120);
        Check(ui.View().Overlay!.Title.Contains("已选 2", StringComparison.Ordinal), "F6 全选当前可导入会话");

        ui.Key(new('\0', ConsoleKey.F2, false, false, false), 20, 120);
        await WaitUntilAsync(ui, () => fakeService.ScanCalls == 2 &&
                                       ui.View().Overlay is { Kind: FuiOverlayKind.Imports } ov &&
                                       ov.Title.Contains("全部项目", StringComparison.Ordinal));
        Check(fakeService.LastScanArgs is { AllProjects: true }, "F2 切换到全部项目并重新扫描");

        // 5. Enter runs import and opens result overlay; pressing Enter on imported entry invokes resume
        ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 120);
        await WaitUntilAsync(ui, () =>
            fakeService.RunCalls == 1 &&
            ui.View().Overlay is { Kind: FuiOverlayKind.Imports, Title: "会话导入 · 结果" });
        Check(fakeService.LastRunArgs is { Mode: "transcript-only", OnConflict: "update", ProjectPath: @"C:\Projects\Fufu" } &&
              fakeService.LastRunArgs.SelectedIds is { Count: 2 },
            "Enter 携带多选 ID 与选项执行导入并打开结果面板");

        ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 20, 120);
        await WaitUntilAsync(ui, () => session.ExecutedCommands.Any(c => c.Action == "resume" && c.Argument == "sess-imp-1"));
        Check(true, "结果面板按 Enter 直接调用 resume 打开导入后的会话");
    }

    private static void Submit(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 120);
        ui.Key(new('\0', ConsoleKey.Enter, false, false, true), 20, 120);
    }

    private static async Task WaitUntilAsync(TuiController ui, Func<bool> predicate)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            ui.Update();
            if (predicate()) return;
            await Task.Delay(15);
        }
        throw new TimeoutException("SessionImportsFuiTests timed out.");
    }

    private static void Check(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException("SessionImportsFuiTests failed: " + message);
    }

    private sealed class PlainSession(string project) : ITuiSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Id => "plain-sess";
        public string Project { get; } = project;
        public string? Model => "fake";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { _events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class FakeImportSession(string project, IFuiImportService importService)
        : ITuiSession, IFuiImportSession, IFuiWorkbenchSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public List<(string Action, string Argument)> ExecutedCommands { get; } = [];
        public IFuiImportService ImportService { get; } = importService;
        public string Id => "fui-import-test-sess";
        public string Project { get; } = project;
        public string? Model => "fake";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<FuiChoice>> ChoicesAsync(string action, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FuiChoice>>([]);
        public Task<FuiActionResult> ExecuteAsync(string action, string argument, CancellationToken ct)
        {
            ExecutedCommands.Add((action, argument));
            return Task.FromResult(new FuiActionResult($"已切换至 {argument}"));
        }
        public ValueTask DisposeAsync() { _events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    private sealed class FakeFuiImportService : IFuiImportService
    {
        public int ScanCalls { get; private set; }
        public int PreviewCalls { get; private set; }
        public int RunCalls { get; private set; }
        public HostImportScanArgs? LastScanArgs { get; private set; }
        public HostImportRunArgs? LastRunArgs { get; private set; }

        private static readonly HostImportSourceInfo[] Sources =
        [
            new("claude", "Claude Code", "CC", true, [@"C:\ext\cc"], 1, "Claude Code"),
            new("codex", "OpenAI Codex", "Codex", true, [@"C:\ext\codex"], 1, "Codex"),
            new("kimicode", "Kimi Code", "Kimi", true, [@"C:\ext\kimi"], 1, "Kimi"),
        ];

        public Task<IReadOnlyList<HostImportSourceInfo>> ListSourcesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<HostImportSourceInfo>>(Sources);

        public Task<HostImportScanResult> ScanAsync(HostImportScanArgs args, CancellationToken ct = default)
        {
            ScanCalls++;
            LastScanArgs = args;
            var now = DateTimeOffset.UtcNow;
            HostImportCandidate[] items =
            [
                new("claude", "Claude Code", "CC", "cc-1", "", @"C:\ext\cc\1.jsonl", "修复流式解析", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "claude-opus", now.AddHours(-1), now.AddMinutes(-15), 10, 4096, false, "new", null, null, "fp1"),
                new("codex", "OpenAI Codex", "Codex", "cx-2", "", @"C:\ext\codex\2.jsonl", "Codex 重构", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "gpt-5", now.AddHours(-5), now.AddHours(-2), 8, 2048, false, "updatable", "sess-upd-2", "Codex 重构", "fp2"),
                new("kimicode", "Kimi Code", "Kimi", "km-3", "", @"C:\ext\kimi\wire.jsonl", "架构记录", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "kimi-k2", now.AddDays(-1), now.AddDays(-1), 6, 1024, false, "unchanged", "sess-same-3", "架构记录", "fp3"),
            ];
            return Task.FromResult(new HostImportScanResult(items, Sources, []));
        }

        public Task<HostImportPreviewResult> PreviewAsync(HostImportPreviewArgs args, CancellationToken ct = default)
        {
            PreviewCalls++;
            var now = DateTimeOffset.UtcNow;
            var cand = new HostImportCandidate(args.SourceId, "Claude Code", "CC", args.ExternalId ?? "cc-1", "", args.SourcePath,
                "修复流式解析", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "claude-opus", now.AddHours(-1), now.AddMinutes(-15), 4, 4096, false, "new", null, null, "fp1");
            return Task.FromResult(new HostImportPreviewResult(
                cand, 4, 2, 2, 1, 0, 1, "claude-opus",
                [new("user", "帮忙修复流式解析边界", 0, 0, false, now.AddHours(-1))],
                [new("assistant", "已修复并验证全部用例通过。", 1, 0, true, now.AddMinutes(-15))],
                []));
        }

        public Task<HostImportRunResult> RunAsync(HostImportRunArgs args, CancellationToken ct = default)
        {
            RunCalls++;
            LastRunArgs = args;
            return Task.FromResult(new HostImportRunResult(
                args.DryRun, args.Mode, args.OnConflict,
                Imported: 1, Updated: 1, Skipped: 0, Failed: 0, TotalBytes: 6144,
                Entries:
                [
                    new("claude", "CC", @"C:\ext\cc\1.jsonl", "cc-1", "", "sess-imp-1", "修复流式解析", @"C:\Projects\Fufu", @"C:\Projects\Fufu", 10, 1, 0, 4096, "imported", null),
                    new("codex", "Codex", @"C:\ext\codex\2.jsonl", "cx-2", "", "sess-upd-2", "Codex 重构", @"C:\Projects\Fufu", @"C:\Projects\Fufu", 8, 0, 0, 2048, "updated", null),
                ]));
        }
    }
}
