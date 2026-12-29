using System.Threading.Channels;
using FuFuCode.Core;

namespace FuFuCode.Fui.Tests;

internal static class ProjectRelocationFuiTests
{
    public static async Task RunAsync()
    {
        CheckCommandRegistrationAndDocs();
        CheckArgumentParsing();
        await CheckSlashCommandExecutionAsync();
    }

    private static void CheckCommandRegistrationAndDocs()
    {
        var cmd = FuiCommands.Get("projects");
        Check(cmd is not null && cmd.Id == "projects", "/projects 命令已注册到 FuiCommands");
        var alias = FuiCommands.Get("project");
        Check(alias is not null && alias.Id == "projects", "/project 别名正确映射到 /projects");
        var doc = FuiCommandDocs.BuildDetail(cmd!);
        Check(doc.Contains("/projects", StringComparison.Ordinal) &&
              doc.Contains("relocate", StringComparison.Ordinal) &&
              doc.Contains("--dry-run", StringComparison.Ordinal),
            "/projects 在 FuiCommandDocs 中具备完整帮助文档");
    }

    private static void CheckArgumentParsing()
    {
        var listDefault = TuiController.ParseProjectsCommandArgs("");
        Check(listDefault is { Action: "list", OnlyMissing: false }, "无参 /projects 默认为 list");

        var missing = TuiController.ParseProjectsCommandArgs("missing");
        Check(missing is { Action: "list", OnlyMissing: true }, "/projects missing 解析正确");

        var listMissing = TuiController.ParseProjectsCommandArgs("list --missing");
        Check(listMissing is { Action: "list", OnlyMissing: true }, "/projects list --missing 解析正确");

        var reloc = TuiController.ParseProjectsCommandArgs("relocate \"C:\\My Old\" \"C:\\My New\" --dry-run --merge");
        Check(reloc is
        {
            Action: "relocate",
            OldPathOrId: "C:\\My Old",
            NewPath: "C:\\My New",
            DryRun: true,
            Merge: true
        }, "/projects relocate 支持带空格引号路径与标志参数");

        var mvAlias = TuiController.ParseProjectsCommandArgs("mv a b");
        Check(mvAlias is { Action: "relocate", OldPathOrId: "a", NewPath: "b", DryRun: false, Merge: false },
            "/projects mv 别名解析正确");

        var bad = false;
        try { TuiController.ParseProjectsCommandArgs("relocate only-one-arg"); }
        catch (ArgumentException) { bad = true; }
        Check(bad, "缺少目标路径时抛出 ArgumentException");
    }

    private static async Task CheckSlashCommandExecutionAsync()
    {
        var tempRoot = Directory.CreateTempSubdirectory("fui-proj-reloc-").FullName;
        try
        {
            var dataRoot = Path.Combine(tempRoot, "data");
            var oldDir = Directory.CreateDirectory(Path.Combine(tempRoot, "OldRepo")).FullName;
            var newDir = Path.Combine(tempRoot, "NewRepo");

            var layout = new AppDataLayout(dataRoot);
            layout.EnsureCreated();
            var store = new DesktopMetadataStore(layout);
            var proj = store.GetOrCreateProject(oldDir);
            store.CreateSession(proj, "FUI 测试会话");
            SessionAdoption.WriteMarker(layout, proj.Id, oldDir, required: true);
            Directory.Move(oldDir, newDir);

            var session = new FakeProjectsSession(Path.Combine(tempRoot, "other-open"));
            var ui = new TuiController(session, CancellationToken.None, dataRoot: dataRoot);

            Submit(ui, "/projects missing");
            await WaitUntilAsync(ui, () => ui.View().Lines.Any(l => l.Text.Contains("[缺失]", StringComparison.Ordinal)));

            Submit(ui, $"/projects relocate \"{oldDir}\" \"{newDir}\" --dry-run");
            await WaitUntilAsync(ui, () => ui.View().Lines.Any(l => l.Text.Contains("[预演 Dry-Run]", StringComparison.Ordinal)));
            Check(store.TryGetProjectByPathWithoutExistence(oldDir) is not null, "FUI --dry-run 不修改数据库");

            Submit(ui, $"/projects relocate \"{oldDir}\" \"{newDir}\"");
            await WaitUntilAsync(ui, () => ui.View().Lines.Any(l => l.Text.Contains("[迁移完成]", StringComparison.Ordinal)));
            Check(store.TryGetProjectByPathWithoutExistence(newDir)?.Id == proj.Id &&
                  store.TryGetProjectByPathWithoutExistence(oldDir) is null,
                "FUI /projects relocate 完成真实迁移并保留原项目 ID");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void Submit(TuiController ui, string text)
    {
        foreach (var ch in text) ui.Key(new(ch, (ConsoleKey)0, false, false, false), 20, 80);
        ui.Key(new('\0', ConsoleKey.Enter, false, false, true), 20, 80);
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
        throw new TimeoutException("ProjectRelocationFuiTests timed out waiting for /projects command.");
    }

    private static void Check(bool cond, string message)
    {
        if (!cond) throw new InvalidOperationException("ProjectRelocationFuiTests failed: " + message);
    }

    private sealed class FakeProjectsSession(string project) : ITuiSession
    {
        private readonly Channel<TuiEvent> _events = Channel.CreateUnbounded<TuiEvent>();
        public string Id => "fui-proj-test-session";
        public string Project { get; } = project;
        public string? Model => "fake";
        public IReadOnlyList<TuiLine> History => [];
        public ChannelReader<TuiEvent> Events => _events.Reader;
        public Task SendAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RespondAsync(string id, bool allow, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { _events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
