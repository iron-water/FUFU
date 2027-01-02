using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using FuFuCode.App.Features.Imports;
using FuFuCode.App.Features.SettingsExperience;
using FuFuCode.App.Features.Storage;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.App.Tests;

/// <summary>
/// 桌面端设置 → 储存 → 会话导入回归测试：
/// CapabilityRegistry 子页路由/搜索/固定、StoragePage 入口、Mock 不可用态、
/// 扫描/筛选/选择/缓存预览/执行导入/打开会话、无头 Avalonia 视图渲染。
/// </summary>
internal static class SessionImportsAppTests
{
    internal static async Task RunAsync(Checks checks)
    {
        TestRegistryAndSettingsNavigation(checks);
        TestStoragePageImportChevron(checks);
        TestUnavailableMockState(checks);
        await TestInteractiveImportFlowAsync(checks);
        await TestHeadlessViewRenderingAsync(checks);
    }

    private static void TestRegistryAndSettingsNavigation(Checks checks)
    {
        checks.Check(CapabilityRegistry.GetNavSubPages().Any(p => p.Ref == "storage.imports"),
            "CapabilityRegistry registers storage.imports subpage");

        var sub = SettingsNavCatalog.FindSubPage("storage.imports");
        checks.Check(sub is { Title: "会话导入" },
            "SettingsNavCatalog projects storage.imports subpage");

        var storage = SettingsNavCatalog.Find("storage");
        checks.Check(storage is not null &&
                     SettingsNavLayout.Matches(storage, "导入") &&
                     SettingsNavLayout.Matches(storage, "claude") &&
                     SettingsNavLayout.Matches(storage, "codex") &&
                     SettingsNavLayout.Matches(storage, "kimi"),
            "Settings search matches storage page for import and external agent terms");

        var root = Directory.CreateTempSubdirectory("app-imports-nav-").FullName;
        try
        {
            var vm = new SettingsPageViewModel();
            vm.AttachNavPreference(root);
            vm.NavigateTo("storage.imports");
            checks.Check(vm.SelectedCategory?.Id == "storage" &&
                         vm.CurrentPageId == "storage.imports" &&
                         !vm.ShowStorage &&
                         vm.ShowStorageImports &&
                         vm.PageTitle == "会话导入" &&
                         vm.CanPinCurrentPage,
                "SettingsPageViewModel navigates cleanly to storage.imports and supports pinning");

            vm.ToggleCurrentPinCommand.Execute(null);
            checks.Check(vm.IsCurrentPagePinned &&
                         vm.FilteredCategories.Any(c => c.Id == "storage.imports"),
                "Pinning storage.imports adds it directly to the Settings sidebar");

            vm.GoBack();
            checks.Check(vm.ShowStorage && !vm.ShowStorageImports,
                "GoBack returns from storage.imports to storage root");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void TestStoragePageImportChevron(Checks checks)
    {
        var root = Directory.CreateTempSubdirectory("app-imports-storage-").FullName;
        try
        {
            var catalog = new StorageCatalog(new AppDataLayout(root), Path.Combine(root, "webview"));
            using var storageVm = new StorageManagerViewModel(catalog);
            var opened = false;
            var page = new StoragePage(storageVm, () => opened = true);
            Dispatcher.UIThread.RunJobs();
            var chevron = FindByAutomationId<Border>(page, "storage-open-imports");
            checks.Check(chevron is not null, "StoragePage renders storage-open-imports chevron row when callback wired");
            // Simulate keyboard Enter activation on the chevron row
            chevron!.RaiseEvent(new Avalonia.Input.KeyEventArgs
            {
                RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent,
                Key = Avalonia.Input.Key.Enter,
                Source = chevron,
            });
            checks.Check(opened, "Activating storage-open-imports chevron invokes navigation callback");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static void TestUnavailableMockState(Checks checks)
    {
        using var vm = new SessionImportSettingsViewModel();
        vm.Attach(null, () => @"C:\Projects\Demo");
        checks.Check(!vm.IsAvailable && !vm.CanScan && !vm.CanImport &&
                     vm.StatusText.Contains("FumoHost", StringComparison.Ordinal),
            "Mock/detached SessionImportSettingsViewModel honestly reports FumoHost unavailable");
    }

    private static async Task TestInteractiveImportFlowAsync(Checks checks)
    {
        var stub = new StubSessionImportClient();
        string? openedSessionId = null;
        var notifiedImported = 0;

        using var vm = new SessionImportSettingsViewModel();
        vm.Attach(
            stub,
            () => @"C:\Projects\Fufu",
            sessionId => { openedSessionId = sessionId; return Task.CompletedTask; },
            () => notifiedImported++);

        checks.Check(vm.IsAvailable && vm.CanScan && !vm.CanImport,
            "Attached VM starts available and scan-ready with zero selection");

        await vm.ScanAsync();
        checks.Check(stub.ScanCalls == 1 &&
                     vm.Sources.Count == 2 &&
                     vm.AllCandidates.Count == 4 &&
                     vm.FilteredCandidates.Count == 4 &&
                     stub.LastScanArgs is { AllProjects: false, ScopePath: @"C:\Projects\Fufu" },
            "Initial scan scopes to active project and populates sources & candidates");

        // Local search filtering without hitting host RPC
        vm.SearchText = "Codex";
        checks.Check(vm.FilteredCandidates.Count == 1 &&
                     vm.FilteredCandidates[0].Candidate.SourceId == "codex" &&
                     stub.ScanCalls == 1,
            "SearchText filters candidates locally without redundant RPC");
        vm.SearchText = string.Empty;

        // SelectAllImportable selects only new & updatable (not unchanged/diverged)
        vm.SelectAllImportable();
        checks.Check(vm.SelectedCount == 2 &&
                     vm.CanImport &&
                     vm.AllCandidates.Where(c => c.IsSelected).Select(c => c.Candidate.ExternalId)
                         .OrderBy(x => x, StringComparer.Ordinal)
                         .SequenceEqual(new[] { "cc-1", "cx-2" }),
            "SelectAllImportable checks only new and updatable items");

        // Lazy preview + cache reuse
        var first = vm.AllCandidates[0];
        await vm.LoadPreviewAsync(first);
        checks.Check(vm.Preview is { TotalMessages: 4, ToolCalls: 1 } && stub.PreviewCalls == 1,
            "LoadPreviewAsync loads preview metadata and excerpts");
        await vm.LoadPreviewAsync(first);
        checks.Check(stub.PreviewCalls == 1,
            "Repeated LoadPreviewAsync reuses cached preview");

        // Configure options and run import
        vm.Mode = "transcript-only";
        vm.OnConflict = "update";
        vm.ForceCurrentProject = true;
        await vm.RunImportAsync();

        checks.Check(stub.RunCalls == 1 &&
                     stub.LastRunArgs is { Mode: "transcript-only", OnConflict: "update", ProjectPath: @"C:\Projects\Fufu" } &&
                     stub.LastRunArgs.SelectedIds is { Count: 2 } &&
                     vm.LastResult is { Imported: 1, Updated: 1, Failed: 0 } &&
                     notifiedImported == 1 &&
                     vm.SelectedCount == 0 &&
                     stub.ScanCalls == 2,
            "RunImportAsync sends selected IDs/options, refreshes sync statuses, clears selection, and notifies sidebar");

        await vm.OpenImportedSessionAsync("sess-imported-1");
        checks.Check(openedSessionId == "sess-imported-1",
            "OpenImportedSessionAsync delegates to host session switcher");

        // Error reporting
        stub.ThrowOnScan = true;
        await vm.ScanAsync();
        checks.Check(!string.IsNullOrWhiteSpace(vm.ErrorText) && vm.StatusText == "扫描失败",
            "Scan failure surfaces honest error text");
    }

    private static async Task TestHeadlessViewRenderingAsync(Checks checks)
    {
        var stub = new StubSessionImportClient();
        using var vm = new SessionImportSettingsViewModel();
        vm.Attach(stub, () => @"C:\Projects\Fufu");
        await vm.ScanAsync();
        await vm.LoadPreviewAsync(vm.AllCandidates[0]);

        var view = new SessionImportSettingsView { DataContext = vm };
        var host = new Border { Width = 860, Height = 700, Child = view };
        host.Measure(new Size(860, 700));
        host.Arrange(new Rect(0, 0, 860, 700));
        Dispatcher.UIThread.RunJobs();

        var search = FindByAutomationId<TextBox>(view, "imports-search");
        var runBtn = FindByAutomationId<Button>(view, "imports-run");
        var selectAllBtn = FindByAutomationId<Button>(view, "imports-select-all");
        checks.Check(search is not null && runBtn is not null && selectAllBtn is not null,
            "SessionImportSettingsView renders search box, select-all, and run buttons cleanly");
        checks.Check(!runBtn!.IsEnabled && selectAllBtn!.IsEnabled,
            "Import button stays disabled until selection; select-all is enabled when importable rows exist");
    }

    private static T? FindByAutomationId<T>(Control root, string automationId) where T : Control
    {
        if (root is T match &&
            string.Equals(AutomationProperties.GetAutomationId(match), automationId, StringComparison.Ordinal))
            return match;
        switch (root)
        {
            case ContentControl { Content: Control c }:
                return FindByAutomationId<T>(c, automationId);
            case Decorator { Child: Control c }:
                return FindByAutomationId<T>(c, automationId);
            case Panel p:
                foreach (var child in p.Children)
                {
                    if (child is Control cc && FindByAutomationId<T>(cc, automationId) is { } found)
                        return found;
                }
                break;
        }
        return null;
    }

    private sealed class StubSessionImportClient : ISessionImportClient
    {
        private bool _importedOnce;
        public int ScanCalls { get; private set; }
        public int PreviewCalls { get; private set; }
        public int RunCalls { get; private set; }
        public bool ThrowOnScan { get; set; }
        public HostImportScanArgs? LastScanArgs { get; private set; }
        public HostImportRunArgs? LastRunArgs { get; private set; }

        private static readonly HostImportSourceInfo[] SourceList =
        [
            new("claude", "Claude Code", "CC", true, [@"C:\Users\demo\.claude\projects"], 2, "Claude Code"),
            new("codex", "OpenAI Codex", "Codex", true, [@"C:\Users\demo\.codex\sessions"], 2, "Codex CLI"),
        ];

        public Task<IReadOnlyList<HostImportSourceInfo>> ListSourcesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<HostImportSourceInfo>>(SourceList);

        public Task<HostImportScanResult> ScanAsync(HostImportScanArgs args, CancellationToken ct = default)
        {
            ScanCalls++;
            LastScanArgs = args;
            if (ThrowOnScan) throw new IOException("模拟扫描异常");
            var now = DateTimeOffset.UtcNow;
            var candidates = new HostImportCandidate[]
            {
                new("claude", "Claude Code", "CC", "cc-1", "", @"C:\ext\cc-1.jsonl", "重构协议解析", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "claude-opus", now.AddHours(-2), now.AddMinutes(-30), 12, 4096, false, _importedOnce ? "unchanged" : "new", _importedOnce ? "sess-imported-1" : null, _importedOnce ? "重构协议解析" : null, "fp1"),
                new("codex", "OpenAI Codex", "Codex", "cx-2", "", @"C:\ext\cx-2.jsonl", "Codex 增量任务", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "gpt-5", now.AddDays(-1), now.AddHours(-3), 8, 2048, false, _importedOnce ? "unchanged" : "updatable", "sess-upd-2", "Codex 增量任务", "fp2"),
                new("kimicode", "Kimi Code", "Kimi", "km-3", "", @"C:\ext\km-3\wire.jsonl", "已同步会话", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "kimi-k2", now.AddDays(-2), now.AddDays(-1), 6, 1024, false, "unchanged", "sess-same-3", "已同步会话", "fp3"),
                new("fufucode", "FuFuCode 老会话", "FuFu", "ff-4", "", @"C:\ext\ff-4.json", "已续聊老会话", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "gpt-4", now.AddDays(-5), now.AddDays(-4), 10, 3072, false, "diverged", "sess-div-4", "已续聊老会话", "fp4"),
            };
            return Task.FromResult(new HostImportScanResult(candidates, SourceList, []));
        }

        public Task<HostImportPreviewResult> PreviewAsync(HostImportPreviewArgs args, CancellationToken ct = default)
        {
            PreviewCalls++;
            var now = DateTimeOffset.UtcNow;
            var cand = new HostImportCandidate(args.SourceId, "Claude Code", "CC", args.ExternalId ?? "cc-1", "", args.SourcePath,
                "重构协议解析", @"C:\Projects\Fufu", @"C:\Projects\Fufu", null, "claude-opus", now.AddHours(-2), now.AddMinutes(-30), 4, 4096, false, "new", null, null, "fp1");
            return Task.FromResult(new HostImportPreviewResult(
                cand,
                TotalMessages: 4,
                UserMessages: 2,
                AssistantMessages: 2,
                ToolCalls: 1,
                Images: 1,
                ThinkingBlocks: 1,
                SourceModel: "claude-opus",
                HeadMessages:
                [
                    new("user", "请帮忙检查流式解析边界", 0, 0, false, now.AddHours(-2)),
                    new("assistant", "我先读取解析器代码。", 1, 0, true, now.AddHours(-2)),
                ],
                TailMessages:
                [
                    new("assistant", "已修复并验证全部测试通过。", 0, 1, false, now.AddMinutes(-30)),
                ],
                Warnings: []));
        }

        public Task<HostImportRunResult> RunAsync(HostImportRunArgs args, CancellationToken ct = default)
        {
            RunCalls++;
            LastRunArgs = args;
            _importedOnce = true;
            return Task.FromResult(new HostImportRunResult(
                DryRun: args.DryRun,
                Mode: args.Mode,
                OnConflict: args.OnConflict,
                Imported: 1,
                Updated: 1,
                Skipped: 0,
                Failed: 0,
                TotalBytes: 6144,
                Entries:
                [
                    new("claude", "CC", @"C:\ext\cc-1.jsonl", "cc-1", "", "sess-imported-1", "重构协议解析", @"C:\Projects\Fufu", @"C:\Projects\Fufu", 12, 2, 1, 4096, "imported", null),
                    new("codex", "Codex", @"C:\ext\cx-2.jsonl", "cx-2", "", "sess-upd-2", "Codex 增量任务", @"C:\Projects\Fufu", @"C:\Projects\Fufu", 8, 1, 0, 2048, "updated", null),
                ]));
        }
    }
}
