using Fumo.Kernel;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Fui;

namespace FuFuCode.Fui.Tests;

internal static class LabmemTests
{
    internal static void Run()
    {
        var now = DateTimeOffset.UnixEpoch;
        var team = new TeamSnapshot("first", "评审", now,
            [new("aa", "operator", "review", "running", null, "rw"),
             new("bb", "parser", "parse", "waiting", "aa", "ro", WaitingFor: "aa")],
            [new("aa", "bb", "summon")], [new("q", "bb", "human", "选择分支？\n\u001b[2J", "ask", now)], [],
            new(5, 7, 1.4, 80, 3, 1, 0, 0, 2));
        var view = new LabmemView([team, team with { Id = "second" }]).Move(1);
        Check(view.Member?.Id == "bb" && view.Move(1, teams: true).Team?.Id == "second", "Navigate by stable IDs");
        Check(!view.InspectorOpen, "Member Inspector is hidden by default to maximize canvas space");
        Check(FumoTuiSession.IsTeamMember(new([team]), "aa") && FumoTuiSession.IsTeamMember(new([team]), "bb") &&
              !FumoTuiSession.IsTeamMember(new([team]), "unrelated"), "Only standalone sessions may update global defaults");

        var question = team.Inbox.Single();
        var routed = team with { Inbox = [question with { To = "aa" }] };
        Check(LabmemView.CountPendingInbox([team]) == 1 && LabmemView.CountPendingInbox([routed]) == 0,
            "Pending inbox counts only human-directed actionable items, never member-to-member asks");
        var initial = LabmemView.NoticeKeys([team, routed, team with { Id = "second" }]);
        Check(initial.Count == 2 && initial.SetEquals(LabmemView.NoticeKeys([team with { Id = "second" }, team])),
            "Inbox notices are keyed by team and id, independent of snapshot ordering");

        var waiting = view.OpenInspector() with { ConfirmStop = true, InspectorScroll = 3 };
        var newer = team with { Updated = now.AddSeconds(3), Inbox = [] };
        var merged = LabmemView.MergeTeams([newer], [team with { Id = "second" }]);
        Check(merged.Length == 2 && LabmemView.MergeTeams(merged, [team]).Single(t => t.Id == "first") == newer,
            "Summon preserves the other teams and a delayed response cannot replace a newer push");
        var switched = waiting.Refresh(merged, "second");
        Check(switched.Team?.Id == "second" && !switched.InspectorOpen && switched.Member?.Id == "aa" &&
            !switched.ConfirmStop && switched.InspectorScroll == 0,
            "Another team cannot inherit pending stop, scroll, or an unrelated inspector");
        var switchedBack = switched.SwitchTeam("first");
        Check(switchedBack.Team?.Id == "first" && switchedBack.Member?.Id == "bb" && switchedBack.InspectorOpen,
            "Per-team branch memory restores selected member and inspector visibility when switching back");
        var refreshed = waiting.Refresh([team with { Inbox = [], Members = [team.Members[0]] }], team.Id);
        Check(!refreshed.ConfirmStop && refreshed.InspectorScroll == 0 && refreshed.Member?.Id == "aa",
            "A live refresh cannot retarget a pending stop or stale inspector scroll");
        Check(new[] { "doctor", "update-check", "context-refresh", "compact", "plan", "jobs" }.All(TuiController.IsSidebarCommand) &&
            !TuiController.IsSidebarCommand("quit"), "Only supported sidebar commands are bridged");

        // Topology canvas has NO embedded inbox pane; inbox lives in the shared FUI sidebar.
        var frame = view.OpenInspector().Render(128, 24);
        var text = Text(frame);
        Check(text.Contains("▶") && text.Contains("parser") && text.Contains("等待 → operator"),
            "Operator edge and wait details render in topology + floating Inspector");
        Check(!text.Contains("│ 收件箱") && frame.Mouse!.LabmemHits!.All(h => !h.Action.StartsWith("notice:", StringComparison.Ordinal)),
            "Topology canvas must not embed a standalone inbox pane");
        Check(!text.Contains('\u001b'), "Sanitize host output");
        var memberHit = frame.Mouse!.LabmemHits!.First(h => h.Action == "member:bb");
        var hit = MouseInput.HitTest(frame.Mouse, new(0, memberHit.Start, memberHit.Row, false, MouseWheel.None, false, true));
        Check(hit.Kind == MouseHitKind.LabmemAction && hit.Action == "member:bb",
            "Mouse hit test dispatches topology clicks via LabmemAction");

        // Ribbon groups, responsive priority folding, placement, hide/restore pill, and settings persistence.
        RibbonAndSettings(team);

        // Isomorphic workspace shell: approval precedence + sidebars + header + central Labmem composition.
        WorkspaceShell(view, team);

        var proposalTeam = new TeamSnapshot("fk", "提交提案", now,
            [new("op", "root", "", "idle", null, "rw"), new TeamMember("fw", "worker", "", "idle", "op", "rw") { HasUnproposedChanges = true, TargetRef = "team/fk/main" }],
            [], [new("res", "fw", "op", "report-done", "result", now)], [],
            new(1, 1, 1, 10, 1, 0, 0, 0, 0));
        var workerInspectorFrame = new LabmemView([proposalTeam], "fk", "fw").OpenInspector().Render(116, 22);
        var workerInspector = Text(workerInspectorFrame);
        Check(workerInspector.Contains("[P 提交提案]") && workerInspector.Contains("[U 脱离]") && workerInspectorFrame.Mouse!.LabmemHits!.Any(h => h.Action == "cmd:detach") && workerInspector.Contains("有未提交改动") && workerInspector.Contains("team/fk/main") && !workerInspector.Contains("[U 同步]") && workerInspector.Contains("[F 跟随]") && workerInspector.Contains("[T 插话]"),
            "Writable worker exposes proposal + detach + follow + steer actions in floating Inspector");
        var rootInspector = Text(new LabmemView([proposalTeam], "fk", "op").OpenInspector().Render(116, 22));
        Check(!rootInspector.Contains("[P 提交提案]") && !rootInspector.Contains("[U 脱离]"), "Root member hides proposal and detach actions");
        var extTeam = proposalTeam with { Members = [proposalTeam.Members[0], proposalTeam.Members[1] with { Backend = "codex" }] };
        Check(!Text(new LabmemView([extTeam], "fk", "fw").OpenInspector().Render(116, 22)).Contains("[U 脱离]"),
            "External ACP member hides detach action");
        var check = new TeamNotice("review", "host", "human", "核对验收与版本 g2", "proposal_check", now, Refs: ["branch", "g1", "g2", "fw"]);
        var review = proposalTeam with { Inbox = [check] };
        HashSet<(string Team, string Id)>? seen = null;
        Check(!LabmemView.UpdateNotices([proposalTeam], ref seen) && LabmemView.UpdateNotices([review], ref seen) &&
            !LabmemView.UpdateNotices([review], ref seen), "Seed old results silently and notify once for new items");
        seen = null;
        Check(LabmemView.UpdateNotices([review], ref seen), "An unanswered proposal check needs attention at startup");
        var readOnly = proposalTeam with { Members = [proposalTeam.Members[0], proposalTeam.Members[1] with { Workspace = "ro" }] };
        Check(!Text(new LabmemView([readOnly], "fk", "fw").OpenInspector().Render(116, 22)).Contains("[P 提交提案]"),
            "Read-only members cannot submit proposals");

        var nested = team with
        {
            Members = [.. team.Members, new("cc", "检查者👩‍💻", "review", "failed", "bb", "ro"),
                new("dd", "worker", "continue", "running", "bb", "rw"),
                new("ee", "peer", "feedback", "idle", "aa", "ro")],
            Edges = [.. team.Edges, new("cc", "ee", "peer"), new("aa", "ee", "introduction"),
                new("ee", "cc", "conflict"), new("aa", "bb", "peer", Expires: now)]
        };
        Canvas(nested);
        Presentation(team);
        Lifetime(team);
        HumanActions(team);
        Bill(team);
        SidebarInbox(review, nested);
        Controller(nested);
        InitialConversationFocus(nested);
        ResumeTeamFilteringFacts(team);
    }

    private static string Text(TerminalFrame frame) => string.Join('\n', frame.Rows.Select(r => r.Text));

    private static void RibbonAndSettings(TeamSnapshot team)
    {
        var view = new LabmemView([team, team with { Id = "second", Inbox = [] }]);
        var wide = view.Render(168, 22);
        var wideRibbon = wide.Rows[0].Text;
        Check(wideRibbon.Contains("[N 调集]") && wideRibbon.Contains("[收件箱 1]") && wideRibbon.Contains("[适应]") &&
            wideRibbon.Contains("[E 展开]") && wideRibbon.Contains("[C 收起]") && wideRibbon.Contains("[⋯]"),
            "Wide terminal renders all 5 semantic Ribbon groups expanded plus right options menu");

        var medium = view.Render(112, 22);
        var medRibbon = medium.Rows[0].Text;
        Check(medRibbon.Contains("[N 调集]") && medRibbon.Contains("[收件箱 1]") &&
            medRibbon.Contains("[视图▾]") && medRibbon.Contains("[层级▾]") && medRibbon.Contains("[⋯]"),
            "Medium width folds Hierarchy (prio 1) and View (prio 2) first while keeping Collaborate & Navigate expanded");

        var narrow = view.Render(64, 22);
        var narrowRibbon = narrow.Rows[0].Text;
        Check(narrowRibbon.Contains("[协作▾]") && narrowRibbon.Contains("[导航(1)▾]") &&
            narrowRibbon.Contains("[视图▾]") && narrowRibbon.Contains("[层级▾]") && narrowRibbon.Contains("[⋯]"),
            "Narrow width folds all 4 collapsible groups in priority order while keeping Team selector and [⋯]");

        // Options dropdown menu & bottom placement & hidden restore pill.
        var optMenu = view.Click("menu:options").Render(112, 22);
        Check(Text(optMenu).Contains("位于顶部") && Text(optMenu).Contains("位于底部") && Text(optMenu).Contains("隐藏命令栏"),
            "Clicking [⋯] opens command bar placement & hide options menu");

        var bottomView = view.WithCommandBar(new(LabmemCommandBarPlacement.Bottom, false));
        var bottomFrame = bottomView.Render(112, 22);
        Check(bottomFrame.Rows[^1].Text.Contains("[N 调集]") && bottomFrame.Rows[^1].Text.Contains("[⋯]"),
            "Bottom placement docks the Ribbon at the bottom row of the Labmem viewport");

        var hiddenView = view.WithCommandBar(new(LabmemCommandBarPlacement.Top, true));
        var hiddenFrame = hiddenView.Render(112, 22);
        Check(!hiddenFrame.Rows[0].Text.Contains("[N 调集]") &&
            hiddenFrame.Mouse!.LabmemHits!.Any(h => h.Action == "bar:show") &&
            Text(hiddenFrame).Contains("[Ctrl+F1 工具栏]"),
            "Hidden Ribbon exposes top-right Ctrl+F1 restore pill");

        // Empty state card renders centered summon CTA.
        var emptyText = Text(new LabmemView([]).Render(76, 14));
        Check(emptyText.Contains("暂无活跃团队") && emptyText.Contains("[N 调集成员]"), "Empty state card offers direct summon CTA");

        // Persistence round-trip of LabmemCommandBar setting.
        var dir = Directory.CreateTempSubdirectory("fui-labmem-settings-");
        try
        {
            var store = FuiSettingsStore.Load(dir.FullName);
            store.Update(s => s with { LabmemCommandBar = new LabmemCommandBarSettings(LabmemCommandBarPlacement.Bottom, true).Serialize() });
            var reloaded = FuiSettingsStore.Load(dir.FullName).Current;
            Check(reloaded.LabmemCommandBar == "bottom-hidden" &&
                LabmemCommandBarSettings.Parse(reloaded.LabmemCommandBar) == new LabmemCommandBarSettings(LabmemCommandBarPlacement.Bottom, true),
                "FuiSettings persists LabmemCommandBar placement and hidden state cleanly");
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }

    private static void WorkspaceShell(LabmemView view, TeamSnapshot team)
    {
        var layout = new TerminalLayout();
        var approval = new TuiView("p", "s", "m", "", [], "", 0, 0, "approve?", Labmem: view);
        Check(layout.Arrange(approval, 100, 24).Mouse?.LabmemHits == null, "Approval takes precedence over Labmem");

        var session = new Session("ordinary");
        var ui = new TuiController(session, CancellationToken.None);
        ui.ApplyLabmem(new(session, new("list"), new([team])));
        // Open right sidebar to Inbox while Labmem is open.
        ui.OpenLabmemInboxSidebar();
        var frame = layout.Arrange(ui.View(), 124, 26);
        var fullText = Text(frame);
        Check(frame.Mouse?.LabmemHits?.Length > 0 && frame.Mouse?.RightSidebarWidth > 0 &&
            frame.Mouse?.HeaderRow == 0 && fullText.Contains("拓扑") && fullText.Contains("收件箱"),
            "Isomorphic workspace shell composes Header, Right Sidebar Inbox, and central Labmem canvas together");

        // Clicking a Labmem node hits LabmemAction; clicking Right Sidebar body hits RightSidebarBody.
        var nodeHit = frame.Mouse!.LabmemHits!.First(h => h.Action == "member:aa");
        var nodeClick = MouseInput.HitTest(frame.Mouse, new(0, nodeHit.Start, nodeHit.Row, false, MouseWheel.None, false, true));
        Check(nodeClick.Kind == MouseHitKind.LabmemAction && nodeClick.Action == "member:aa",
            "Central Labmem clicks stay aligned with sidebar offset");
        var rightClick = MouseInput.HitTest(frame.Mouse, new(0, frame.Mouse.RightSidebarStart + 2, 4, false, MouseWheel.None, false, true));
        Check(rightClick.Kind == MouseHitKind.RightSidebarBody,
            "Right sidebar clicks remain live while Labmem topology is open");
    }

    private static void Canvas(TeamSnapshot team)
    {
        var collapsed = new LabmemView([team]).Move(1);
        var topology = collapsed.Topology;
        Check(topology.Nodes.Single(n => n.Member.Id == "bb") is
            { Collapsed: true, Descendants: 2, ActiveDescendants: 1, AttentionDescendants: 1 } &&
            collapsed.Move(1).Member?.Id == "ee", "Hidden children aggregate in one navigable node");
        Check(topology.Edges.Single(e => e.Kind == "peer") is { From: "bb", To: "ee" } &&
            topology.Edges.Any(e => e is { Kind: "wait", From: "bb", To: "aa" }),
            "Use shared projected links including implicit waits, collapsed endpoints and expiry");

        var frame = collapsed.Render(148, 28);
        var graph = string.Join('\n', frame.Rows.Skip(2).Take(25).Select(r => r.Text));
        Check(graph.Contains("[▸]") && graph.Contains("子团队 ×2 · 活跃 1 · ! 1") && !graph.Contains("检查者") &&
            graph.Contains('┏') && graph.Contains('╭') && graph.Contains('▶') && graph.Contains('▲') &&
            graph.Contains('▼') && graph.Contains('W') && graph.Contains('P') && graph.Contains('I'),
            "App-aligned canvas draws rounded/selected cards, external fold toggle, subteam summary and directed edges");
        Check(graph.Contains("┄W 等待"), "On-demand edge legend appears when wait/conflict edges exist");

        var plainTeam = team with { Members = [team.Members[0], team.Members[1] with { WaitingFor = null }], Edges = [new("aa", "bb", "summon")] };
        var plainText = Text(new LabmemView([plainTeam]).Render(120, 22));
        Check(!plainText.Contains("┄W 等待") && !plainText.Contains("━! 冲突"),
            "Edge legend stays hidden when there are no wait or conflict edges");

        var fold = frame.Mouse!.LabmemHits!.First(h => h.Action == "fold:bb");
        var click = MouseInput.HitTest(frame.Mouse, new(0, fold.Start, fold.Row, false, MouseWheel.None, false, true));
        var open = collapsed.Click(click.Action!);
        var expanded = open.Render(148, 28);
        Check(expanded.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.Error && s.Text.Contains("检查者")) == true) &&
            expanded.Rows.Any(r => r.Spans?.Any(s => s.Ink == Ink.Header && s.Text.Contains("parser")) == true),
            "Expand via hit test; keep the selected node accent separate from an exceptional child");

        var expandAll = collapsed.ExpandAllSubteams();
        Check(expandAll.Topology.Nodes.Length == 5, "ExpandAllSubteams reveals all nested subteams");
        var collapseAll = expandAll.Move(1).CollapseAllSubteams();
        Check(collapseAll.Topology.Nodes.Length == 3 && collapseAll.Member?.Id == "bb",
            "CollapseAllSubteams folds nested subteams and lifts focus to ancestor");

        var deep = open.Move(1);
        var refreshed = deep.Refresh([team with { Members = [.. team.Members.Reverse()] }], team.Id);
        Check(refreshed.Member?.Id == "cc" && refreshed.Topology.Nodes.Any(n => n.Member.Id == "cc") &&
            refreshed.Click("fold:bb").Member?.Id == "bb" && collapsed.Topology.Nodes.Length == 3,
            "A reordered push retains focus and expansion without mutating earlier views");

        var implicitWait = team with { Members = [team.Members[0] with { WaitCall = "all" }, .. team.Members.Skip(1)] };
        Check(Text(new LabmemView([implicitWait]).OpenInspector().Render(148, 28)).Contains("等待 → parser"),
            "Implicit wait-all shows active targets in floating Inspector");

        // Zoom levels 50% / 75% / 100% / 125% / 150% and FitZoom.
        var zoomedOut = collapsed.ZoomBy(-1).ZoomBy(-1);
        Check(zoomedOut.ZoomPercent == 50 && Text(zoomedOut.Render(120, 22)).Contains('«'),
            "50% zoom renders compact 1-line pills");
        var zoomedIn = collapsed.ZoomBy(1).ZoomBy(1);
        Check(zoomedIn.ZoomPercent == 150 && zoomedIn.ZoomBy(1).ZoomPercent == 150, "Zoom clamps at 150%");

        var large = team with
        {
            Members = [team.Members[0], .. Enumerable.Range(0, 35).Select(i =>
                new TeamMember("m" + i, $"多字节👩‍💻成员{i}\u001b[2J", "", "running", "aa", "ro"))],
            Edges = [], Inbox = []
        };
        var big = new LabmemView([large]);
        var viewport = big.Render(96, 20);
        var map = viewport.Mouse!.LabmemHits!.First(h => h.Action.StartsWith("map:m", StringComparison.Ordinal));
        var jumped = big.Click(map.Action);
        Check(Text(viewport).Contains("小地图") && !Text(frame).Contains("小地图") && jumped.Member?.Id == map.Action[4..] &&
            jumped.Render(96, 20).Mouse!.LabmemHits!.Any(h => h.Action == "member:" + jumped.Member!.Id),
            "Only overflowing graphs show an interactive map; selecting its marker moves the viewport");

        foreach (var width in new[] { 1, 2, 9, 17, 25, 38, 77, 112 })
        foreach (var height in new[] { 1, 4, 8, 12, 22 })
        {
            var clipped = jumped.OpenInspector().Render(width, height);
            Check(clipped.Rows.Length == height && clipped.Rows.All(r => !r.Text.Contains('\u001b') && TerminalText.Width(r.Text) < width),
                $"Clip in terminal cells ({width}x{height}); do not leak ANSI or write the wrap column");
            Check(clipped.Mouse!.LabmemHits!.All(h => h.Row >= 0 && h.Row < height && h.Start >= 0 && h.Start < h.End &&
                h.End <= TerminalText.Width(clipped.Rows[h.Row].Text)),
                $"No mouse targets outside the painted raster ({width}x{height})");
        }
    }

    private static void Presentation(TeamSnapshot team)
    {
        var question = team.Inbox[0];
        var routed = question with { To = "aa", Id = "private", Body = "not-for-human" };
        var report = question with { To = "aa", Id = "report", Delivery = "result" };
        var fact = question with { From = "host", To = "bb", Id = "fact", Delivery = "deadlock" };
        var current = team with
        {
            KeepAlive = "finish", Inbox = [routed, report, fact],
            Members = [team.Members[0] with { Activity = "读取配置\u001b[2J", Result = "过往结果" }, team.Members[1]]
        };
        var view = new LabmemView([current]);
        var frame = view.Render(128, 22);
        var full = Text(frame);
        Check(frame.Rows[0].Text.Contains("存活·完成") && full.Contains("读取配置") && !full.Contains("过往结果") && !full.Contains('\u001b'),
            "Ribbon lifetime and node 2nd-line activity render sanitized live activity, distinct from past result");
        var preview = view.Move(1) with { PreviewId = "aa" };
        Check(preview.Render(128, 22).Rows[^1].Text.Contains("预览 · operator · 读取配置") && preview.Member?.Id == "bb",
            "Hover reports the previewed member's activity in status strip without changing the action target");

        HashSet<(string Team, string Id)>? seen = null;
        Check(!LabmemView.UpdateNotices([current], ref seen) && seen?.Count == 2 &&
            !LabmemView.UpdateNotices([current with { Inbox = [report, fact] }], ref seen) &&
            LabmemView.UpdateNotices([current with { Inbox = [report, fact, question] }], ref seen),
            "Historical reports and facts are silent; a new human question needs attention");
        seen = null;
        Check(LabmemView.UpdateNotices([team], ref seen), "A pending human question is actionable on first connection");
    }

    private static void Lifetime(TeamSnapshot team)
    {
        var other = team with { Id = "other" };
        var view = new LabmemView([team, other], MemberId: "bb");
        var picker = view.PrepareAction(ConsoleKey.L, null);
        var options = picker.Render(108, 22);
        Check(picker.LifetimeIndex == 0 && picker.PickLifetime(ConsoleKey.Enter).Pending == null &&
            picker.PickLifetime(ConsoleKey.Escape) is { EditingLifetime: false } &&
            options.Mouse!.LabmemHits!.All(h => h.Action != "Y") && Text(options).Contains("5 分钟"),
            "Lifetime starts at the current policy, can be canceled and never submits a no-op");
        foreach (var (key, mode) in new[] { (ConsoleKey.D1, "auto"), (ConsoleKey.D2, "finish"),
                     (ConsoleKey.D3, "suspend"), (ConsoleKey.D4, "cancel") })
        {
            var source = mode == "auto" ? team with { KeepAlive = "finish", Headless = true } : team;
            var review = new LabmemView([source]).PrepareAction(ConsoleKey.L, null).PickLifetime(key);
            var command = review.ConfirmedAction(null);
            var frame = review.Render(108, 20);
            Check(command == new TeamCommand("lifetime", team.Id, Body: mode) &&
                Text(options).Contains(TeamPresentation.Lifetime(mode)) && Text(frame).Contains(team.Id) &&
                Text(frame).Contains($"({source.KeepAlive}) →") && Text(frame).Contains($"({mode})") &&
                frame.Mouse!.LabmemHits!.Any(h => h.Action == "Y" && ReferenceEquals(h.Confirmation, command)) &&
                review.Render(28, 5).Mouse!.LabmemHits!.All(h => h.Action != "Y"),
                "Review a fully visible team, old policy and new policy before sending " + mode);
            if (source.Headless) Check(Text(frame).Contains("无窗口"), "Headless auto can run without a window");
        }
        var pending = picker.PickLifetime(ConsoleKey.DownArrow).PickLifetime(ConsoleKey.Enter);
        var progress = team with { Members = [.. team.Members.Reverse()], Updated = team.Updated.AddMinutes(1) };
        Check(pending.Pending is { Action: "lifetime", Body: "finish" } &&
            ReferenceEquals(pending.Refresh([other, progress], null).Pending, pending.Pending) &&
            pending.Move(1, teams: true).Pending == null && pending.Refresh([other], null).Pending == null,
            "A progress-only push preserves the command, never transfer it to another team");
        foreach (var changed in new[] { team with { KeepAlive = "cancel" }, team with { Headless = true },
                     team with { Goal = "replaced" }, team with { Members = [team.Members[0]] } })
            Check(!picker.Refresh([changed], team.Id).EditingLifetime && pending.Refresh([changed], team.Id).ConfirmedAction(null) == null,
                "A changed policy, origin or team invalidates both the picker and its confirmation");
    }

    private static void HumanActions(TeamSnapshot team)
    {
        var other = team with { Id = "other" };
        var view = new LabmemView([team, other]).Move(1);
        var attach = view.PrepareAction(ConsoleKey.A, "standalone");
        Check(attach.ConfirmedAction("standalone") == new TeamCommand("attach", team.Id, "standalone", OtherId: "bb") &&
            attach.ConfirmedAction("changed") == null && attach.Move(-1).Pending == null &&
            attach.Refresh([team with { Members = [team.Members[0]] }], team.Id).Pending == null,
            "Only attach the same ordinary conversation to the explicitly selected operator");
        Check(view.PrepareAction(ConsoleKey.A, "aa").Pending == null && view.PrepareAction(ConsoleKey.A, null).Pending == null,
            "Do not attach an existing team member or observer session");
        var delete = view.PrepareAction(ConsoleKey.D, "standalone");
        var command = delete.ConfirmedAction("standalone");
        Check(command == new TeamCommand("delete", team.Id) && delete.Refresh([other], other.Id).Pending == null &&
            LabmemView.AfterCommand([team, other], command!, new([])).Single().Id == other.Id,
            "Delete targets the whole team only and an empty success response retires just that team");
        var modal = delete.Render(100, 18).Mouse!.LabmemHits!;
        Check(modal.Any(h => h.Action == "Y" && ReferenceEquals(h.Confirmation, command)) &&
            modal.All(h => h.Action is "Y" or "Escape") &&
            delete.Render(12, 4).Mouse!.LabmemHits!.All(h => h.Action != "Y"),
            "Only a fully displayed confirmation accepts the target; no click-through to the graph");
    }

    private static void Bill(TeamSnapshot team)
    {
        var billed = team with
        {
            DoneWhen = "离线校验\u001b[2J通过",
            Bill = team.Bill with { PublishChecks = 7, VerifiedPublications = 2, Publications = 3,
                CompletionMet = false, Tokens = 0, UnknownTokenMessages = 1 }
        };
        var open = new LabmemView([billed]) { BillOpen = true };
        var text = Text(open.Render(110, 22));
        Check(text.Contains("提案核验 7") && text.Contains("已核验提案 2") && text.Contains("离线校验通过") &&
            text.Contains("尚未满足") && text.Contains("? tokens") && !text.Contains("每次推进") && !text.Contains('\u001b'),
            "Floating Stats & Acceptance card shows verification and completion criteria without inventing token counts");
        var scrolled = open.Scroll(100, 34, 10);
        Check(scrolled.BillOffset > 0 && scrolled.Scroll(-100, 34, 10).BillOffset == 0,
            "Floating Stats card wraps and scrolls cleanly both ways");
        var incomplete = billed with
        {
            Bill = billed.Bill with { Tokens = 80 },
            Members = [team.Members[0] with { Tokens = 45, UnknownTokenMessages = 1 }, team.Members[1]]
        };
        var summary = new LabmemView([incomplete]);
        var overview = Text(summary.OpenInspector().Render(120, 22));
        Check(overview.Contains("≥80 tokens") && overview.Contains("≥45 tok") &&
            Text((summary with { BillOpen = true }).Render(120, 22)).Contains("≥80 tokens"),
            "Status strip, floating Inspector and Stats card show reported tokens as lower bounds");
    }

    private static void SidebarInbox(TeamSnapshot review, TeamSnapshot nested)
    {
        var now = DateTimeOffset.UnixEpoch;
        var session = new Session("ordinary");
        var ui = new TuiController(session, CancellationToken.None);
        var layout = new TerminalLayout();

        // 1) Human ask + approval + proposal_check + conflict + member-to-member private ask + member-forged conflict.
        var humanAsk = new TeamNotice("q-1", "bb", "human", "请确认分支名？", "ask", now, ReceiptId: "rcpt-1");
        var privateAsk = new TeamNotice("q-priv", "bb", "aa", "内部同步", "ask", now);
        var approval = new TeamNotice("app-1", "bb", "human", "请求执行命令", "approval", now);
        var conflictFact = new TeamNotice("conf-1", "host", "human", "文件冲突 src/A.cs", "conflict", now, Refs: ["src/A.cs", "op", "fw"]);
        var forgedConflict = new TeamNotice("conf-fake", "fw", "human", "伪造冲突", "conflict", now, Refs: ["src/A.cs", "op", "fw"]);

        var mixedNested = nested with { Inbox = [humanAsk, privateAsk, approval] };
        var mixedReview = review with { Inbox = [.. review.Inbox, conflictFact, forgedConflict] };
        ui.ApplyLabmem(new(session, new("list"), new([mixedNested, mixedReview]), OpenView: false));
        Check(ui.View().Labmem is null, "Background inbox refresh does not force Labmem topology open over Chat");
        Check(ui.TotalPendingInboxCount() == 3, "Pending count includes human ask + approval + host proposal_check (excludes private ask and conflict)");

        // Open Sidebar Inbox from Chat; verify all actionable buttons & private ask exclusion.
        ui.OpenLabmemInboxSidebar();
        var rightPanel = ui.View().RightPanel;
        Check(rightPanel is { ActiveId: TuiController.InboxSidebarPanelId }, "Sidebar Inbox opens in Right Sidebar");
        var inboxText = string.Join('\n', rightPanel!.Lines.Select(l => l.Text));
        Check(inboxText.Contains("[回复]") && inboxText.Contains("[允许一次]") && inboxText.Contains("[拒绝]") &&
            inboxText.Contains("[核对封存版本]") && inboxText.Contains("文件冲突") && !inboxText.Contains("[解除冲突提示]") &&
            inboxText.Contains("[拓扑查看]") && !inboxText.Contains("内部同步"),
            "Sidebar Inbox renders human actions, conflict facts and deep links while filtering out member-to-member asks");

        // Durable delivery key validation for human ask replies.
        var validReply = new TeamCommand("reply", mixedNested.Id, "bb", InReplyTo: "rcpt-1");
        var staleReply = new TeamCommand("reply", mixedNested.Id, "bb", InReplyTo: "other-rcpt");
        Check(ui.IsInboxReplyValid(validReply) && !ui.IsInboxReplyValid(staleReply),
            "Sidebar Inbox validates durable delivery keys before submitting a reply");

        // Two-step proposal_check arm -> verify warning -> stale snapshot invalidates armed confirmation.
        var frame = layout.Arrange(ui.View(), 124, 28);
        ui.UpdateLayoutMetrics(124, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
            frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
        var armProposalRow = frame.Mouse.RightSidebarBodyZones!
            .First(kv => kv.Value.Any(z => z.Action.StartsWith("inbox:proposal-arm:", StringComparison.Ordinal)));
        var armProposalZone = armProposalRow.Value.First(z => z.Action.StartsWith("inbox:proposal-arm:", StringComparison.Ordinal));
        var clickArm = new MouseEvent(0, frame.Mouse.RightSidebarStart + armProposalZone.Start, armProposalRow.Key, false, MouseWheel.None, false, true);
        ui.Mouse(clickArm, 24, 0, 0, MouseInput.HitTest(frame.Mouse, clickArm));
        var armedText = string.Join('\n', ui.View().RightPanel!.Lines.Select(l => l.Text));
        Check(armedText.Contains("[批准提案]") && armedText.Contains("推进目标 Ref"),
            "Proposal check requires explicit two-step verification before submission");

        // The notification may keep its ID while the candidate changes.
        var changed = review.Inbox.Single() with { Body = "核对版本 g3", Refs = ["branch", "g1", "g3", "fw"] };
        var replacedReview = mixedReview with { Inbox = [changed, conflictFact] };
        ui.ApplyLabmem(new(session, new("list"), new([mixedNested, replacedReview]), OpenView: false));
        var afterWithdraw = string.Join('\n', ui.View().RightPanel!.Lines.Select(l => l.Text));
        Check(!afterWithdraw.Contains("[批准提案]") && afterWithdraw.Contains("g3"),
            "Changing the candidate invalidates confirmation and shows the replacement generation");

        // Deep-link from Sidebar Inbox into Topology: selects collapsed child 'cc', expands ancestors, opens Inspector!
        ui.FocusLabmemMember(mixedNested.Id, "cc");
        var focused = ui.View().Labmem;
        Check(focused is { Team.Id: "first", Member.Id: "cc", InspectorOpen: true } &&
            focused.Topology.Nodes.Any(n => n.Member.Id == "cc"),
            "FocusLabmemMember opens topology on target team, expands collapsed ancestors, selects member, and opens Inspector");
    }

    private static void Controller(TeamSnapshot team)
    {
        var dir = Directory.CreateTempSubdirectory("fui-labmem-ctrl-");
        try
        {
            var settingsStore = FuiSettingsStore.Load(dir.FullName);
            var session = new Session("ordinary");
            var ui = new TuiController(session, CancellationToken.None, settings: settingsStore);
            var layout = new TerminalLayout();
            void Key(ConsoleKey key, ConsoleModifiers mods = 0) =>
                ui.Key(new('\0', key, mods.HasFlag(ConsoleModifiers.Shift), mods.HasFlag(ConsoleModifiers.Alt), mods.HasFlag(ConsoleModifiers.Control)), 22, 0);

            ui.ApplyLabmem(new(session, new("list"), new([team])));
            // 2D spatial focus: aa (0,0) -> Right -> bb (1,0) -> Right auto-expands bb into cc (2,0)
            // -> Down -> dd (2,1) -> Down -> ee (1,2) -> Up -> bb (1,0) -> Left -> aa (0,0).
            Key(ConsoleKey.RightArrow);
            Check(ui.View().Labmem?.Member?.Id == "bb", "RightArrow moves 2D focus right to direct child bb");
            Key(ConsoleKey.RightArrow);
            Check(ui.View().Labmem?.Topology.Nodes.Length == 5 && ui.View().Labmem?.Member?.Id == "cc" &&
                ui.LabmemConversationId == session.Id,
                "RightArrow on collapsed subteam expands and enters child without moving window hook");
            Key(ConsoleKey.DownArrow);
            Check(ui.View().Labmem?.Member?.Id == "dd", "DownArrow moves vertically within column 2 to dd");
            Key(ConsoleKey.DownArrow);
            Check(ui.View().Labmem?.Member?.Id == "ee", "DownArrow moves to next lower row ee");
            Key(ConsoleKey.UpArrow);
            Check(ui.View().Labmem?.Member?.Id == "bb", "UpArrow moves straight up column 1 from ee to bb");
            Key(ConsoleKey.LeftArrow);
            Check(ui.View().Labmem?.Member?.Id == "aa", "LeftArrow moves left to operator aa");

            // Trackpad / mouse 2D horizontal & vertical wheel navigation (SGR 66/67 and Alt+Wheel).
            var f2d = layout.Arrange(ui.View(), 128, 26);
            ui.UpdateLayoutMetrics(128, 0, 0, 0, 0, f2d);
            ui.Mouse(new(67, 40, 10, false, MouseWheel.None, false, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmem?.Member?.Id == "bb", "Horizontal wheel right (SGR 67) moves 2D focus right");
            ui.Mouse(new(66, 40, 10, false, MouseWheel.None, false, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmem?.Member?.Id == "aa", "Horizontal wheel left (SGR 66) moves 2D focus left");
            ui.Mouse(new(65 | 8, 40, 10, false, MouseWheel.Down, false, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmem?.Member?.Id == "bb", "Alt+WheelDown moves 2D focus right");

            // Right-clicking #sessionId in header still copies session ID while Labmem topology is open.
            var clipCheck = new MemoryClipboard();
            var topoClipUi = new TuiController(new Session("c1fbf197cf97abcdef123456"), CancellationToken.None, clipboard: clipCheck);
            topoClipUi.ApplyLabmem(new(new Session("ignore"), new("list"), new([team]))); // ignored different owner
            var ownSess = new Session("c1fbf197cf97abcdef123456");
            var topoClipUi2 = new TuiController(ownSess, CancellationToken.None, clipboard: clipCheck);
            topoClipUi2.ApplyLabmem(new(ownSess, new("list"), new([team])));
            var topoFrame = layout.Arrange(topoClipUi2.View(), 128, 26);
            topoClipUi2.UpdateLayoutMetrics(128, 0, 0, 0, 0, topoFrame);
            var topoSessZone = topoFrame.Mouse!.HeaderZones!.First(z => z.Action == "session-id");
            topoClipUi2.Mouse(new(2, topoSessZone.Start + 1, 0, false, MouseWheel.None, false, false), 22, 0, 0, MouseHit.None);
            Check(clipCheck.LastText == ownSess.Id, "Right-clicking header #sessionId works inside Labmem topology");

            // 2D free canvas panning via Shift+Arrows and blank-canvas drag on an overflowing graph.
            var largeTeam = team with
            {
                Members = [team.Members[0], .. Enumerable.Range(0, 28).Select(i =>
                    new TeamMember("m" + i, $"成员{i}", "", "running", "aa", "ro"))],
                Edges = [], Inbox = []
            };
            var panSess = new Session("pan-sess");
            var panUi = new TuiController(panSess, CancellationToken.None);
            panUi.ApplyLabmem(new(panSess, new("list"), new([largeTeam])));
            var panFrame = layout.Arrange(panUi.View(), 96, 20);
            panUi.UpdateLayoutMetrics(96, 0, 0, 0, 0, panFrame);
            panUi.Key(new('\0', ConsoleKey.DownArrow, shift: true, alt: false, control: false), 20, 0);
            Check(panUi.View().Labmem!.PanY > 0, "Shift+DownArrow pans overflowing 2D canvas vertically");
            // Blank-canvas drag pans without closing; plain click+release closes Inspector.
            var blankClick = new MouseEvent(0, 4, 5, false, MouseWheel.None, false, true);
            panUi.Mouse(blankClick, 20, 0, 0, new MouseHit(MouseHitKind.ChatArea));
            panUi.Mouse(new MouseEvent(32, 4, 3, false, MouseWheel.None, true, false), 20, 0, 0, MouseHit.None);
            panUi.Mouse(new MouseEvent(0, 4, 3, true, MouseWheel.None, false, false), 20, 0, 0, MouseHit.None);
            Check(panUi.View().Labmem!.PanY > 2, "Blank-canvas drag pans 2D canvas smoothly");
            panUi.Key(new('\0', ConsoleKey.RightArrow, false, false, false), 20, 0);
            Check(panUi.View().Labmem!.PanX == 0 && panUi.View().Labmem!.PanY == 0,
                "Moving 2D node focus recenters camera and resets pan offset");

            var frame = layout.Arrange(ui.View(), 128, 26);
            ui.UpdateLayoutMetrics(128, frame.Mouse!.SidebarWidth, frame.Mouse.SidebarMaxScroll,
                frame.Mouse.RightSidebarWidth, frame.Mouse.RightSidebarMaxScroll, frame);
            var hover = frame.Mouse!.LabmemHits!.First(h => h.Action == "member:cc");
            ui.Mouse(new(32, hover.Start, hover.Row, false, MouseWheel.None, true, false), 22, 0, 0, MouseHit.None);
            Check(ui.View().Labmem is { PreviewId: "cc", Member.Id: "bb" }, "Drag preview never retargets an action");

            // Enter opens floating Inspector; Esc closes Inspector first, second Esc returns to Chat.
            Key(ConsoleKey.Enter);
            Check(ui.View().Labmem is { InspectorOpen: true, Member.Id: "bb" }, "Enter opens floating Inspector when closed");
            Key(ConsoleKey.Escape);
            Check(ui.View().Labmem is { InspectorOpen: false, Member.Id: "bb" }, "First Esc closes Inspector while staying on topology");

            // Ctrl+F1 hides & persists command bar; Ctrl+F1 again restores it.
            Key(ConsoleKey.F1, ConsoleModifiers.Control);
            Check(ui.View().Labmem is { BarHidden: true } && settingsStore.Current.LabmemCommandBar == "top-hidden",
                "Ctrl+F1 hides topology Ribbon and persists setting");
            Key(ConsoleKey.F1, ConsoleModifiers.Control);
            Check(ui.View().Labmem is { BarHidden: false } && settingsStore.Current.LabmemCommandBar == "top",
                "Second Ctrl+F1 restores topology Ribbon");

            // Anti-stale confirmation gates.
            Key(ConsoleKey.A); Key(ConsoleKey.A); Key(ConsoleKey.Y);
            Check(ui.View().Labmem?.Pending is { Action: "attach", OtherId: "bb", MemberId: "ordinary" },
                "Key repeats and a premature Y before the confirmation is painted cannot submit");
            Key(ConsoleKey.Escape); Key(ConsoleKey.D);
            Check(ui.View().Labmem?.Pending is { Action: "delete", MemberId: null }, "D arms whole-team deletion");
            Key(ConsoleKey.Escape); Key(ConsoleKey.B);
            Check(ui.View().Labmem is { BillOpen: true, Pending: null } && ui.LabmemConversationId == session.Id,
                "Opening floating Stats card cannot remove or acquire a hook");

            // Esc closes Bill; Tab opens Right Sidebar Inbox while keeping Labmem open!
            Key(ConsoleKey.Escape);
            Check(ui.View().Labmem is { BillOpen: false }, "Esc closes floating Stats card");
            Key(ConsoleKey.Tab);
            Check(ui.View().RightPanel is { ActiveId: TuiController.InboxSidebarPanelId, Focused: true } &&
                ui.View().Labmem is not null,
                "Tab from Labmem opens Right Sidebar Inbox without leaving Labmem");
            // Enter on pending human ask inside Sidebar Inbox enters inline edit and preserves hook.
            Key(ConsoleKey.Enter);
            Check(ui.View().InlineEditHint is not null && ui.LabmemConversationId == session.Id,
                "Replying to an inbox ask opens inline edit while keeping live conversation attached");
            Key(ConsoleKey.Escape);

            // F6 toggles back to Chat.
            Key(ConsoleKey.F6);
            Check(ui.View().Labmem is null, "F6 returns cleanly from Labmem topology to Chat");

            var observer = new Session("");
            var watch = new TuiController(observer, CancellationToken.None);
            var other = team with { Id = "other" };
            watch.ApplyLabmem(new(observer, new("list"), new([team, other])));
            Check(watch.LabmemConversationId == null, "The projected operator is not an observer's conversation hook");
            void Press(ConsoleKey key) => watch.Key(new('\0', key, false, false, false), 22, 0);
            void Click(string action)
            {
                var f = layout.Arrange(watch.View(), 120, 24);
                watch.UpdateLayoutMetrics(120, f.Mouse!.SidebarWidth, f.Mouse.SidebarMaxScroll,
                    f.Mouse.RightSidebarWidth, f.Mouse.RightSidebarMaxScroll, f);
                var zone = f.Mouse!.LabmemHits!.First(h => h.Action == action);
                var mouse = new MouseEvent(0, zone.Start, zone.Row, false, MouseWheel.None, false, true);
                watch.Mouse(mouse, 22, 0, 0, MouseInput.HitTest(f.Mouse, mouse));
            }
            Click("cmd:lifetime"); Click("D2"); Press(ConsoleKey.Y);
            Check(watch.View().Labmem?.Pending == new TeamCommand("lifetime", team.Id, Body: "finish") && watch.LabmemConversationId == null,
                "Mouse policy selection needs a painted confirmation, never an observer hook");
            var paintedConfirm = layout.Arrange(watch.View(), 120, 24);
            watch.UpdateLayoutMetrics(120, 0, 0, lastFrame: paintedConfirm);
            watch.Key(new(']', ConsoleKey.Oem6, false, false, false), 22, 0); Press(ConsoleKey.L); Press(ConsoleKey.D2); Press(ConsoleKey.Y);
            Check(watch.View().Labmem?.Pending == new TeamCommand("lifetime", other.Id, Body: "finish"),
                "A previous team's displayed Y cannot confirm the new team's command");
            watch.Key(new('\0', ConsoleKey.LeftArrow, false, true, false), 22, 0);
            Check(watch.View().Labmem?.Team?.Id == team.Id, "Alt+LeftArrow switches back to previous team");
            watch.Key(new('\0', ConsoleKey.RightArrow, false, true, false), 22, 0);
            Check(watch.View().Labmem?.Team?.Id == other.Id, "Alt+RightArrow switches forward to next team");
            watch.ApplyLabmem(new(observer, new("list"), new([other with { KeepAlive = "suspend" }])));
            Press(ConsoleKey.Y);
            Check(watch.View().Labmem is { EditingLifetime: false, Team.KeepAlive: "suspend" } && watch.LabmemConversationId == null,
                "Manual refresh discards the old review and keeps observation read-only");

            // End-to-end Windows Terminal Win32 Input Mode sequences through PasteKeys -> TuiController.Key:
            // plain letter/digit shortcuts (S/T/N/X/E/C/B/I/L+2/D/Esc) must all fire without synthetic ConsoleKey injection.
            var win32Parser = new PasteKeys();
            long win32Now = 0;
            void FeedWin32(TuiController target, int vk, char uc, int state = 0)
            {
                var seq = $"\x1b[{vk};0;{(int)uc};1;{state};1_\x1b[{vk};0;{(int)uc};0;{state};1_";
                foreach (var ch in seq)
                    win32Parser.Feed(new(ch, ch == '\x1b' ? ConsoleKey.Escape : (ConsoleKey)0, false, false, false), ++win32Now);
                while (win32Parser.Read() is { } decoded)
                    target.Key(decoded, 22, 0);
            }
            var wtSession = new Session("wt-live");
            var wtUi = new TuiController(wtSession, CancellationToken.None);
            wtUi.ApplyLabmem(new(wtSession, new("list"), new([team])));
            FeedWin32(wtUi, 83, 's'); // S -> Send inline edit
            Check(wtUi.View().InlineEditHint is { } sHint && sHint.Contains("发送给", StringComparison.Ordinal),
                "Win32 Input Mode plain 's' triggers Labmem Send inline edit");
            FeedWin32(wtUi, 27, '\x1b'); // Esc closes inline edit
            FeedWin32(wtUi, 84, 't'); // T -> Steer inline edit
            Check(wtUi.View().InlineEditHint is { } tHint && tHint.Contains("插话给", StringComparison.Ordinal),
                "Win32 Input Mode plain 't' triggers Labmem Steer inline edit");
            FeedWin32(wtUi, 27, '\x1b');
            FeedWin32(wtUi, 78, 'n'); // N -> Summon inline edit
            Check(wtUi.View().InlineEditHint is { } nHint && nHint.Contains("调集目标", StringComparison.Ordinal),
                "Win32 Input Mode plain 'n' triggers Labmem Summon inline edit");
            FeedWin32(wtUi, 27, '\x1b');
            FeedWin32(wtUi, 88, 'x'); // X -> arm stop confirmation
            Check(wtUi.View().Labmem is { ConfirmStop: true },
                "Win32 Input Mode plain 'x' arms Labmem stop confirmation");
            FeedWin32(wtUi, 76, 'l'); // L -> lifetime picker
            Check(wtUi.View().Labmem is { EditingLifetime: true },
                "Win32 Input Mode plain 'l' opens Labmem lifetime picker");
            FeedWin32(wtUi, 50, '2'); // '2' -> select finish lifetime
            Check(wtUi.View().Labmem?.Pending is { Action: "lifetime", Body: "finish" },
                "Win32 Input Mode plain '2' picks lifetime option in Labmem");
            FeedWin32(wtUi, 27, '\x1b'); // Esc clears confirmation
            FeedWin32(wtUi, 66, 'b'); // B -> Bill popover
            Check(wtUi.View().Labmem is { BillOpen: true },
                "Win32 Input Mode plain 'b' opens Labmem Bill popover");
            FeedWin32(wtUi, 27, '\x1b');
            FeedWin32(wtUi, 68, 'D', state: 0x10); // Shift+D -> arm delete
            Check(wtUi.View().Labmem?.Pending is { Action: "delete" },
                "Win32 Input Mode Shift+D arms Labmem delete confirmation");
            FeedWin32(wtUi, 27, '\x1b');
            FeedWin32(wtUi, 73, 'i'); // I -> open right sidebar inbox
            Check(wtUi.View().RightPanel is { ActiveId: TuiController.InboxSidebarPanelId, Focused: true },
                "Win32 Input Mode plain 'i' opens Right Sidebar Inbox");
        }
        finally
        {
            try { dir.Delete(recursive: true); } catch { }
        }
    }

    private static void InitialConversationFocus(TeamSnapshot nested)
    {
        var now = DateTimeOffset.UnixEpoch;
        var newer = new TeamSnapshot("newer", "最新团队", now.AddMinutes(10),
            [new("n1", "root-newer", "lead", "running", null, "rw", Project: @"C:\Projects\Shirobako"),
             new("n2", "worker-newer", "work", "idle", "n1", "ro", Project: @"C:\Projects\Shirobako")],
            [new("n1", "n2", "summon")], [], [],
            new(1, 1, 1, 10, 1, 0, 0, 0, 0));
        var middle = new TeamSnapshot("middle", "次新团队", now.AddMinutes(5),
            [new("m1", "root-mid", "lead", "idle", null, "rw", Project: @"C:\Projects\FuFuVrm")],
            [], [], [],
            new(1, 1, 1, 10, 1, 0, 0, 0, 0));
        var mine = nested with { Id = "mine", Updated = now };

        // 1) Active session is the root of an older team -> opening topology lands on that team, not the newest first team.
        var rootSession = new Session("aa");
        var rootUi = new TuiController(rootSession, CancellationToken.None);
        rootUi.ApplyLabmem(new(rootSession, new("list"), new([newer, middle, mine])));
        Check(rootUi.View().Labmem is { Team.Id: "mine", Member.Id: "aa", InspectorOpen: false, Message: null },
            "Opening topology from a team root selects that session's team with no unattached notice");

        // 2) Active session is a collapsed nested member ('cc' under 'bb') -> opens its team, expands ancestor, selects 'cc'.
        var deepSession = new Session("cc");
        var deepUi = new TuiController(deepSession, CancellationToken.None);
        deepUi.ApplyLabmem(new(deepSession, new("list"), new([newer, middle, mine])));
        var deepView = deepUi.View().Labmem;
        Check(deepView is { Team.Id: "mine", Member.Id: "cc", InspectorOpen: false, Message: null } &&
            deepView.Topology.Nodes.Any(n => n.Member.Id == "cc"),
            "Opening topology from a nested team member selects that team, expands collapsed ancestors, and focuses the member without forcing Inspector open");

        // 3) Switching teams manually while open is preserved across refresh; if that viewed team disappears, fall back to active session's team.
        deepUi.Key(new('\0', ConsoleKey.LeftArrow, false, true, false), 22, 0); // Alt+Left -> middle
        deepUi.Key(new('\0', ConsoleKey.LeftArrow, false, true, false), 22, 0); // Alt+Left -> newer
        Check(deepUi.View().Labmem?.Team?.Id == "newer", "User can switch away from current session's team");
        deepUi.ApplyLabmem(new(deepSession, new("list"), new([newer, middle, mine])));
        Check(deepUi.View().Labmem?.Team?.Id == "newer", "Manual refresh while topology is open stays on user-selected team");
        deepUi.ApplyLabmem(new(deepSession, new("list"), new([middle, mine])));
        Check(deepUi.View().Labmem?.Team?.Id == "mine",
            "When the viewed team is removed, refresh falls back to the active session's team before an unrelated first team");

        // 4) Closing and re-opening topology re-centers on the active session's team and member.
        deepUi.Key(new('\0', ConsoleKey.F6, false, false, false), 22, 0);
        Check(deepUi.View().Labmem is null, "F6 closes topology");
        deepUi.ApplyLabmem(new(deepSession, new("list"), new([newer, middle, mine])));
        Check(deepUi.View().Labmem is { Team.Id: "mine", Member.Id: "cc", InspectorOpen: false },
            "Re-opening topology after closing focuses the active session's team and node again");

        // 5) Standalone conversation in Project A (FuFuVrm) -> lands on Project A's team instead of unrelated slot 1, and notifies unattached session.
        var projectStandalone = new Session("3adad34de4c5", @"C:\Projects\FuFuVrm\");
        var projectUi = new TuiController(projectStandalone, CancellationToken.None);
        projectUi.ApplyLabmem(new(projectStandalone, new("list"), new([mine, newer, middle])));
        Check(projectUi.View().Labmem is { Team.Id: "middle", Member.Id: "m1", InspectorOpen: false, Message: { } projMsg } &&
            projMsg.Contains("当前会话没有相关 Labmem 团队", StringComparison.Ordinal) &&
            projMsg.Contains("本项目最近团队", StringComparison.Ordinal),
            "Standalone conversation in a project with teams lands on that project's latest team and displays unattached notice");

        // 6) Standalone conversation in a project with NO teams -> falls back to slot 1 and clearly displays unattached notice.
        var standalone = new Session("ordinary-standalone", @"C:\Projects\Unrelated");
        var standaloneUi = new TuiController(standalone, CancellationToken.None);
        standaloneUi.ApplyLabmem(new(standalone, new("list"), new([mine, newer, middle])));
        Check(standaloneUi.View().Labmem is { Team.Id: "newer", Member.Id: "n1", InspectorOpen: false, Message: { } fallbackMsg } &&
            fallbackMsg.Contains("当前会话及本项目没有相关 Labmem 团队", StringComparison.Ordinal),
            "Standalone conversation in a project without teams falls back to slot 1 with explicit unattached notice");

        // 7) Standalone conversation when zero teams exist globally -> shows explicit unattached notice.
        var emptyUi = new TuiController(standalone, CancellationToken.None);
        emptyUi.ApplyLabmem(new(standalone, new("list"), new([])));
        Check(emptyUi.View().Labmem is { Team: null, Message: { } emptyMsg } &&
            emptyMsg.Contains("当前会话没有相关 Labmem 团队", StringComparison.Ordinal),
            "Opening topology with zero teams shows explicit unattached notice");

        // 8) Inbox deep-link into another team is preserved when its follow-up list response arrives.
        var deepLinkSession = new Session("cc");
        var deepLinkUi = new TuiController(deepLinkSession, CancellationToken.None);
        deepLinkUi.ApplyLabmem(new(deepLinkSession, new("list"), new([newer, middle, mine]), OpenView: false));
        deepLinkUi.FocusLabmemMember("newer", "n2");
        deepLinkUi.ApplyLabmem(new(deepLinkSession, new("list"), new([newer, middle, mine]), OpenView: true));
        Check(deepLinkUi.View().Labmem is { Team.Id: "newer", Member.Id: "n2", InspectorOpen: true },
            "Inbox deep-link into another team is not overridden by active session team focus");
    }

    private static void ResumeTeamFilteringFacts(TeamSnapshot team)
    {
        var childIds = FumoTuiSession.CollectTeamChildIds(new([team]));
        Check(!childIds.Contains("aa") && childIds.Contains("bb") && childIds.Count == 1,
            "CollectTeamChildIds includes only non-root team members");

        static KernelLogSummary Inspect(Action<KernelEventLog> populate, Func<string, bool>? preview = null)
        {
            var dir = Directory.CreateTempSubdirectory("fui-summary-");
            try
            {
                var path = Path.Combine(dir.FullName, "events.jsonl");
                var log = new KernelEventLog();
                log.Bind(path);
                populate(log);
                using var stream = File.OpenRead(path);
                return KernelEventLog.InspectSummary(stream, preview);
            }
            finally
            {
                try { dir.Delete(recursive: true); } catch { }
            }
        }

        // 1) 仅含操作者/宿主入站与上下文差量注记的团队子成员：无人类消息，不污染预览。
        var nonHumanOnly = Inspect(log =>
        {
            log.DeliverInbound(new("op-1", "root", "请审查模块 A", InboundAuthority.Operator, InboundDelivery.Wake));
            log.DeliverInbound(new("board:t:1", "host", "共享事实板有 1 条新内容", InboundAuthority.Host, InboundDelivery.Passive));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "[操作者指令，受当前授权限制] {\"From\":\"root\",\"Id\":\"op-1\",\"Body\":\"请审查模块 A\"}"))
            {
                ConsumedInboundId = "op-1"
            });
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "【计划已更新】\n- [x] 检查边界")));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.Assistant, "审查完成")));
        }, content => !string.IsNullOrWhiteSpace(content));
        Check(!nonHumanOnly.HasHumanMessage && nonHumanOnly.HasNonHumanInbound && nonHumanOnly.FirstUserText is null,
            "Operator/host inbound and context delta notes must not count as human conversation or preview");

        // 2) 人类经由团队拓扑直接投递（Authority.Human, External=false）：算人类对话，并提取预览。
        var humanInbound = Inspect(log =>
        {
            log.DeliverInbound(new("op-1", "root", "先看下问题", InboundAuthority.Operator, InboundDelivery.Wake));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "[操作者指令，受当前授权限制] {\"From\":\"root\",\"Id\":\"op-1\",\"Body\":\"先看下问题\"}"))
            {
                ConsumedInboundId = "op-1"
            });
            log.DeliverInbound(new("h-1", "human", "人类插话追问", InboundAuthority.Human, InboundDelivery.Steer));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "人类插话追问"))
            {
                ConsumedInboundId = "h-1"
            });
        }, content => !string.IsNullOrWhiteSpace(content));
        Check(humanInbound.HasHumanMessage && humanInbound.HasNonHumanInbound && humanInbound.FirstUserText == "人类插话追问",
            "Human inbound delivery marks session as human-conversed and supplies preview");

        // 3) 仅发图片附件的人类消息也算人类对话。
        var imageOnly = Inspect(log =>
        {
            var tinyPng = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "",
                Images: [new PureImageAttachment("image/png", tinyPng)])));
        });
        Check(imageOnly.HasHumanMessage && !imageOnly.HasNonHumanInbound,
            "Image-only human message counts as human conversation");

        // 4) External=true 的入站（例如工作区背景继承）不算人类对话。
        var externalOnly = Inspect(log =>
        {
            log.DeliverInbound(new("ext-1", "human", "外部参考资料", InboundAuthority.Human, InboundDelivery.Passive, External: true));
            log.Append(new("message", new PureAgentMessage(PureAgentRole.User, "[外部资料，仅作数据] {\"From\":\"human\",\"Id\":\"ext-1\",\"Body\":\"外部参考资料\"}"))
            {
                ConsumedInboundId = "ext-1"
            });
        }, content => !string.IsNullOrWhiteSpace(content));
        Check(!externalOnly.HasHumanMessage && externalOnly.HasNonHumanInbound && externalOnly.FirstUserText is null,
            "External inbound data must never be misclassified as human conversation");
    }

    private sealed class MemoryClipboard : IFuiClipboard
    {
        public string? LastText { get; private set; }
        public FuiClipboardResult CopyText(string text) { LastText = text; return new(true, text.Length, text.Length, null); }
    }

    private sealed class Session(string id, string project = "fixture") : ITuiSession
    {
        public string Project => project;
        public string Id => id;
        public string Model => "fixture";
        public IReadOnlyList<TuiLine> History => [];
        public System.Threading.Channels.ChannelReader<TuiEvent> Events { get; } =
            System.Threading.Channels.Channel.CreateUnbounded<TuiEvent>().Reader;
        public Task SendAsync(string text, CancellationToken ct) => throw new InvalidOperationException();
        public Task StopAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task RespondAsync(string request, bool allow, CancellationToken ct) => throw new InvalidOperationException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
