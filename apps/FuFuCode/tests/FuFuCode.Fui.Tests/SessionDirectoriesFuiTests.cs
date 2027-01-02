using Fumo.Kernel;
using System.Threading.Channels;
using FuFuCode.Core;

namespace FuFuCode.Fui.Tests;

/// <summary>
/// FUI 多目录绑定回归测试：--add-dir 解析、ProjectFiles 跨目录补全/读取、
/// FuiFileLinks & MarkdownInline 附加目录解析、/dir 交互命令与顶栏 (+N) 徽标渲染。
/// </summary>
internal static class SessionDirectoriesFuiTests
{
    public static async Task RunAsync()
    {
        TestOptionsParsing();
        await TestProjectFilesAndLinksAsync();
        await TestControllerAndLayoutAsync();
    }

    private static void Expect(bool ok, string what)
    {
        if (!ok) throw new InvalidDataException("SessionDirectoriesFuiTests failed: " + what);
    }

    private static void TestOptionsParsing()
    {
        var opts = TuiOptions.Parse(["--project", "C:\\p", "--add-dir", "C:\\repoB", "--add-dir=ro:docs=C:\\docs"]);
        Expect(opts.AddDirs is { Count: 2 } &&
               opts.AddDirs[0] == "C:\\repoB" &&
               opts.AddDirs[1] == "ro:docs=C:\\docs",
            "TuiOptions.Parse collects repeatable --add-dir");

        foreach (var bad in new[] { new[] { "--add-dir" }, new[] { "--add-dir=" } })
        {
            try
            {
                TuiOptions.Parse(bad);
                throw new InvalidDataException("TuiOptions.Parse accepted invalid args: " + string.Join(' ', bad));
            }
            catch (ArgumentException) { }
        }
    }

    private static async Task TestProjectFilesAndLinksAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-sdir-").FullName;
        try
        {
            var data = Directory.CreateDirectory(Path.Combine(root, "data")).FullName;
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName;
            File.WriteAllText(Path.Combine(primary, "main.txt"), "primary-body");
            Directory.CreateDirectory(Path.Combine(extra, "sub"));
            var extraFile = Path.Combine(extra, "sub", "guide.md");
            File.WriteAllText(extraFile, "extra-guide-body");

            var binding = new SessionDirectoryBinding(extra, SessionDirectoryAccess.ReadOnly, "refdir");
            var files = new ProjectFiles(primary, data, [binding]);

            var paths = files.CompletionPaths(CancellationToken.None);
            Expect(paths.Contains("main.txt") && paths.Contains("refdir/sub/guide.md"),
                "ProjectFiles.CompletionPaths emits primary and <DisplayName>/<rel> paths");

            var attachment = await files.ReadAttachmentAsync("refdir/sub/guide.md", CancellationToken.None);
            Expect(attachment.Text.Contains("extra-guide-body", StringComparison.Ordinal),
                "ProjectFiles.ReadAttachmentAsync resolves and reads <DisplayName>/<rel>");

            // FuiFileLinks & MarkdownInline with AdditionalRoots
            Expect(FuiFileLinks.TryResolveExisting("sub/guide.md", primary, out var uri, [extra]) &&
                   uri.StartsWith("file:///", StringComparison.OrdinalIgnoreCase),
                "FuiFileLinks.TryResolveExisting resolves relative path in additionalRoots");
            Expect(!FuiFileLinks.TryResolveExisting("sub/missing.md", primary, out _, [extra]),
                "FuiFileLinks.TryResolveExisting rejects missing path");

            var md = new MarkdownLines();
            md.Project("参考 `sub/guide.md` 了解详情。", 80, MarkdownRenderOptions.Default, primary, [extra]);
            Expect(md.Count > 0 && md[0].Spans is { Count: > 0 } spans &&
                   spans.Any(s => s.Link is not null && s.Link.Contains("guide.md", StringComparison.OrdinalIgnoreCase)),
                "MarkdownLines threads AdditionalRoots into inline code file hyperlinks");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private static async Task TestControllerAndLayoutAsync()
    {
        var root = Directory.CreateTempSubdirectory("fui-sdir-ctl-").FullName;
        try
        {
            var primary = Directory.CreateDirectory(Path.Combine(root, "primary")).FullName;
            var extra = Directory.CreateDirectory(Path.Combine(root, "extra")).FullName;
            var session = new FakeDirSession(primary);
            var ui = new TuiController(session, CancellationToken.None);

            void Type(string text) { foreach (var c in text) ui.Key(new(c, (ConsoleKey)0, false, false, false), 10, 40); }
            void Submit() => ui.Key(new('\0', ConsoleKey.Enter, false, false, true), 10, 40);

            async Task WaitIdleAsync()
            {
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (DateTime.UtcNow < deadline)
                {
                    ui.Update();
                    if (session.AdditionalDirectories.Count > 0 || ui.View().Status.Contains("已", StringComparison.Ordinal))
                    {
                        await Task.Delay(25);
                        ui.Update();
                        return;
                    }
                    await Task.Delay(15);
                }
            }

            // /dir add --ro --alias docs <extra>
            Type($"/dir add --ro --alias docs {extra}");
            Submit();
            await WaitIdleAsync();
            Expect(session.AdditionalDirectories.Count == 1 &&
                   session.AdditionalDirectories[0] is { Alias: "docs", IsReadOnly: true },
                "/dir add binds ro directory with alias");
            Expect(ui.View().AdditionalDirectories is { Count: 1 },
                "TuiView reflects bound AdditionalDirectories");

            // Header badge (+1) renders in TerminalLayout.
            var layout = new TerminalLayout();
            var frame = layout.Arrange(ui.View(), 120, 24);
            Expect(frame.Rows[0].Text.Contains("(+1)", StringComparison.Ordinal),
                "TerminalLayout header renders (+1) badge for additional directories");

            // /dir toggle docs -> flips ro to rw
            Type("/dir toggle docs");
            Submit();
            for (var i = 0; i < 40 && session.AdditionalDirectories[0].IsReadOnly; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(!session.AdditionalDirectories[0].IsReadOnly,
                "/dir toggle flips ro to rw");

            // /dir picker opens with bound directory listed
            Type("/dir");
            Submit();
            ui.Update();
            Expect(ui.View().Overlay is { Title: "会话绑定目录" } ov &&
                   ov.Items.Any(i => i.Label.Contains("docs", StringComparison.Ordinal)),
                "/dir opens interactive directory picker with bound entry");
            ui.Key(new('\0', ConsoleKey.Escape, false, false, false), 10, 40);

            // /dir rm docs
            Type("/dir rm docs");
            Submit();
            for (var i = 0; i < 40 && session.AdditionalDirectories.Count > 0; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(session.AdditionalDirectories.Count == 0 && ui.View().AdditionalDirectories is not { Count: > 0 },
                "/dir rm removes bound directory");

            // /dir switch --keep-old <extra> switches primary workspace live without restarting FUI!
            File.WriteAllText(Path.Combine(extra, "switched_marker.txt"), "hello-switched");
            Type($"/dir switch --keep-old {extra}");
            Submit();
            for (var i = 0; i < 80 && !string.Equals(ui.View().Project, extra, PlatformFs.PathComparison); i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(string.Equals(ui.View().Project, extra, PlatformFs.PathComparison),
                "/dir switch updates active session Project live");
            Expect(session.AdditionalDirectories.Count == 1 &&
                   string.Equals(session.AdditionalDirectories[0].Path, primary, PlatformFs.PathComparison),
                "/dir switch --keep-old keeps old primary as additional directory");
            var frameAfterSwitch = layout.Arrange(ui.View(), 120, 24);
            Expect(frameAfterSwitch.Rows[0].Text.Contains("extra", StringComparison.Ordinal),
                "TerminalLayout header renders switched primary project name live");

            // /dir picker exposes switch entry and promote-to-primary on bound additional dir.
            Type("/dir");
            Submit();
            ui.Update();
            Expect(ui.View().Overlay is { Title: "会话绑定目录" } ov2 &&
                   ov2.Items.Any(i => i.Value == "switch"),
                "/dir picker offers hot-switch primary directory entry");
            ui.Key(new('\0', ConsoleKey.Escape, false, false, false), 10, 40);

            // Trust gate: when target requires project trust decision, /dir switch opens interactive trust picker!
            var gated = Directory.CreateDirectory(Path.Combine(root, "gated")).FullName;
            session.RequireTrustFor = gated;
            Type($"/dir switch {gated}");
            Submit();
            for (var i = 0; i < 80 && ui.View().Overlay is null; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(ui.View().Overlay is { } trustOv &&
                   trustOv.Title.Contains("信任确认", StringComparison.Ordinal) &&
                   trustOv.Items.Any(i => i.Value == "trust"),
                "/dir switch opens interactive trust confirmation picker when target requires decision");
            // Accept first choice ("trust") -> saves trust and completes switch!
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 10, 40);
            for (var i = 0; i < 80 && !string.Equals(ui.View().Project, gated, PlatformFs.PathComparison); i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(string.Equals(ui.View().Project, gated, PlatformFs.PathComparison) &&
                   session.SavedTrustDecision == ProjectTrustDecision.Trust,
                "confirming trust picker saves trust decision and completes /dir switch");

            // /handover command registration, docs, picker item, flag parsing, trust gate, and leave-archive semantics
            var handoverCmd = FuiCommands.Get("handover");
            Expect(handoverCmd is not null &&
                   FuiCommandDocs.BuildDetail(handoverCmd!).Contains("留档交接", StringComparison.Ordinal),
                "/handover is registered in FuiCommands with full FuiCommandDocs documentation");

            Type("/dir");
            Submit();
            ui.Update();
            Expect(ui.View().Overlay is { Title: "会话绑定目录" } ov3 &&
                   ov3.Items.Any(i => i.Value == "handover"),
                "/dir picker exposes cross-project handover entry");
            ui.Key(new('\0', ConsoleKey.Escape, false, false, false), 10, 40);

            var handoverTarget = Directory.CreateDirectory(Path.Combine(root, "handover-dst")).FullName;
            var projectBeforeHandover = ui.View().Project;
            Type($"/handover --goal 联调测试 --name 交接测试 --stay {handoverTarget}");
            Submit();
            for (var i = 0; i < 80 && session.HandoverCalls.Count == 0; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(session.HandoverCalls.Count == 1 &&
                   string.Equals(session.HandoverCalls[0].TargetPath, handoverTarget, PlatformFs.PathComparison) &&
                   session.HandoverCalls[0].Goal == "联调测试" &&
                   session.HandoverCalls[0].Name == "交接测试" &&
                   string.Equals(ui.View().Project, projectBeforeHandover, PlatformFs.PathComparison),
                "/handover parses flags, dispatches HandoverSessionAsync, and leaves source project untouched");

            // /dir handover alias + trust gate picker
            var gatedHandover = Directory.CreateDirectory(Path.Combine(root, "gated-handover")).FullName;
            session.RequireTrustFor = gatedHandover;
            session.ResetSavedTrust();
            Type($"/dir handover --stay {gatedHandover}");
            Submit();
            for (var i = 0; i < 80 && ui.View().Overlay is null; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(ui.View().Overlay is { } handoverTrustOv &&
                   handoverTrustOv.Title.Contains("信任确认", StringComparison.Ordinal) &&
                   handoverTrustOv.Items.Any(i => i.Value == "trust"),
                "/dir handover opens interactive trust confirmation picker when target requires decision");
            ui.Key(new('\r', ConsoleKey.Enter, false, false, false), 10, 40);
            for (var i = 0; i < 80 && session.HandoverCalls.Count < 2; i++)
            {
                await Task.Delay(15);
                ui.Update();
            }
            Expect(session.HandoverCalls.Count == 2 &&
                   string.Equals(session.HandoverCalls[1].TargetPath, gatedHandover, PlatformFs.PathComparison) &&
                   session.SavedTrustDecision == ProjectTrustDecision.Trust,
                "confirming trust picker saves trust decision and completes /dir handover");

            // Auto-open target session in a new tab when IFuiTabSession is supported and --stay is omitted
            var tabSession = new FakeHandoverTabSession(primary);
            var tabUi = new TuiController(tabSession, CancellationToken.None);
            foreach (var c in $"/handover {handoverTarget}") tabUi.Key(new(c, (ConsoleKey)0, false, false, false), 10, 40);
            tabUi.Key(new('\0', ConsoleKey.Enter, false, false, true), 10, 40);
            for (var i = 0; i < 80 && tabUi.TabCount < 2; i++)
            {
                await Task.Delay(15);
                tabUi.Update();
            }
            Expect(tabUi.TabCount == 2 &&
                   tabUi.ActiveTabIndex == 1 &&
                   string.Equals(tabUi.View().Project, handoverTarget, PlatformFs.PathComparison) &&
                   tabSession.OpenedTargetSessionId == "handover-target-1",
                "/handover opens handed-over target session in a new tab while preserving source tab");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    private sealed record HandoverCall(string TargetPath, string? TargetSessionId, string? Name, string? Goal, bool Trust);

    private class FakeDirSession(string project) : ITuiSession, IFuiDirectoriesSession
    {
        private string _project = project;
        private SessionDirectorySet _dirs = new(project);
        public string? RequireTrustFor { get; set; }
        public ProjectTrustDecision? SavedTrustDecision { get; private set; }
        public List<HandoverCall> HandoverCalls { get; } = [];
        public void ResetSavedTrust() => SavedTrustDecision = null;
        public string Project => _project;
        public string Id => "fui-sdir-session";
        public string Model => "loopback";
        public IReadOnlyList<TuiLine> History => [];
        public Channel<TuiEvent> Channel { get; } = System.Threading.Channels.Channel.CreateUnbounded<TuiEvent>();
        public ChannelReader<TuiEvent> Events => Channel.Reader;
        public IReadOnlyList<SessionDirectoryBinding> AdditionalDirectories => _dirs.Snapshot();

        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;

        public Task<IReadOnlyList<SessionDirectoryBinding>> AddDirectoryAsync(string path, SessionDirectoryAccess access, string? alias, CancellationToken ct)
        {
            _dirs.AddOrUpdate(path, access, alias);
            var snap = _dirs.Snapshot();
            Channel.Writer.TryWrite(new TuiEvent.DirectoriesChanged(snap));
            return Task.FromResult(snap);
        }

        public Task<IReadOnlyList<SessionDirectoryBinding>> RemoveDirectoryAsync(string pathOrAlias, CancellationToken ct)
        {
            _dirs.Remove(pathOrAlias, out _);
            var snap = _dirs.Snapshot();
            Channel.Writer.TryWrite(new TuiEvent.DirectoriesChanged(snap));
            return Task.FromResult(snap);
        }

        public Task<IReadOnlyList<SessionDirectoryBinding>> SetDirectoriesAsync(IReadOnlyList<SessionDirectoryBinding> directories, CancellationToken ct)
        {
            _dirs.ReplaceAll(directories);
            var snap = _dirs.Snapshot();
            Channel.Writer.TryWrite(new TuiEvent.DirectoriesChanged(snap));
            return Task.FromResult(snap);
        }

        public Task<FuFuCode.Core.Hosting.HostSwitchDirectoryResult> SwitchDirectoryAsync(
            string pathOrAlias, bool keepOldAsAdditional, bool trust, CancellationToken ct)
        {
            var target = Path.GetFullPath(pathOrAlias);
            if (!trust && RequireTrustFor is not null &&
                string.Equals(target, RequireTrustFor, PlatformFs.PathComparison) &&
                SavedTrustDecision is null)
            {
                throw new ProjectTrustDecisionRequiredException(
                    new ProjectTrustStatus(target, null, [Path.Combine(target, ".fumo", "mcp.json")]));
            }
            var prev = _project;
            var kept = _dirs.Snapshot().Where(d => !string.Equals(d.Path, target, PlatformFs.PathComparison)).ToList();
            if (keepOldAsAdditional) kept.Add(new SessionDirectoryBinding(prev, SessionDirectoryAccess.ReadWrite));
            _project = target;
            _dirs = new SessionDirectorySet(target, kept);
            var snap = _dirs.Snapshot();
            Channel.Writer.TryWrite(new TuiEvent.ProjectChanged(target, snap));
            var info = new FuFuCode.Core.Hosting.HostSessionInfo(Id, "p2", target, null, "fumo", AdditionalDirectories: snap);
            var state = new FuFuCode.Core.Hosting.HostSessionState(
                FuFuCode.App.Abstractions.SessionConnection.Connected,
                FuFuCode.App.Abstractions.SessionActivity.Idle,
                null, false, true, false, Model, null, "full", null, [], [], null, [], false, false, null, null,
                AdditionalDirectories: snap);
            return Task.FromResult(new FuFuCode.Core.Hosting.HostSwitchDirectoryResult(
                true, info, state, prev, target, true, "refs"));
        }

        public Task<ProjectTrustStatus> SaveProjectTrustAsync(string projectPath, ProjectTrustDecision decision, CancellationToken ct)
        {
            SavedTrustDecision = decision;
            return Task.FromResult(new ProjectTrustStatus(projectPath, decision, []));
        }

        public Task<FuFuCode.Core.Hosting.HostHandoverSessionResult> HandoverSessionAsync(
            string targetProjectPath, string? targetSessionId, string? name, string? goal, bool trust, CancellationToken ct)
        {
            var target = Path.GetFullPath(targetProjectPath);
            if (!trust && RequireTrustFor is not null &&
                string.Equals(target, RequireTrustFor, PlatformFs.PathComparison) &&
                SavedTrustDecision is null)
            {
                throw new ProjectTrustDecisionRequiredException(
                    new ProjectTrustStatus(target, null, [Path.Combine(target, ".fumo", "mcp.json")]));
            }
            HandoverCalls.Add(new(target, targetSessionId, name, goal, trust));
            var targetId = targetSessionId ?? $"handover-target-{HandoverCalls.Count}";
            var info = new FuFuCode.Core.Hosting.HostSessionInfo(targetId, "p-dst", target, name, "fumo");
            return Task.FromResult(new FuFuCode.Core.Hosting.HostHandoverSessionResult(
                Id, _project, info, ApprovalLevel.Rules, false, targetSessionId is null));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeHandoverTabSession(string project) : FakeDirSession(project), IFuiTabSession
    {
        public string? OpenedTargetSessionId { get; private set; }
        public Task<ITuiSession> CloneTabAsync(string tabId, CancellationToken ct) =>
            Task.FromResult<ITuiSession>(new FakeDirSession(Project));
        public Task<ITuiSession> OpenTabAsync(string tabId, string? sessionId, CancellationToken ct)
        {
            OpenedTargetSessionId = sessionId;
            var targetProject = HandoverCalls.LastOrDefault()?.TargetPath ?? Project;
            return Task.FromResult<ITuiSession>(new FakeDirSession(targetProject));
        }
    }
}
