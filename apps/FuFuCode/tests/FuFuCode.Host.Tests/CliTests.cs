using Fumo;
using Fumo.Kernel;
using Fumo.Security;
using FuFuCode.App.Abstractions;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using Microsoft.Data.Sqlite;
using System.Text.Json;

internal static class CliTests
{
    public static async Task RunAsync(string root, string dotnet)
    {
        await TestDispatchAsync();
        await TestStatusAndRenameAsync(root);
        await TestTeamMcpStdioAsync(root, dotnet);
        await TestNativeSessionDeletionAsync(root);
        await TestSessionSurfaceAsync(root);
        await TestAuditRegressionsAsync(root);
        await TestTopOverviewAsync(root);
        await TestInteractiveAndChineseHelpAsync(root);
        // The headless UI group drives the App; it is skipped when the App cannot render in this environment.
        if (Environment.GetEnvironmentVariable("FUFUCODE_SKIP_UI_GROUP") != "1") await RunUiAsync(root);
        await RunContractsAsync(root);
    }

    public static Task RunUiAsync(string root) => CliUiTests.RunAsync(root);
    public static async Task RunContractsAsync(string root)
    {
        var teamHelp = CliHelp.RenderTopic("team", "en");
        Check(teamHelp.Contains("team propose") && teamHelp.Contains("team approve-proposal") &&
              teamHelp.Contains("none, ro or rw"), "CLI advertises proposal review and access modes");
        Check(CliHelp.RenderTopic("sessions", "zh").Contains("workspace rewind") &&
              CliHelp.RenderTopic("sessions", "en").Contains("workspace try"), "CLI exposes workspace exploration in both languages");
        SessionUsageQueryTests.Run();
        await ReadOnlyReportTests.RunAsync(root);
        await TestSessionGrantRepliesAsync();
    }

    /// <summary>FUMO confirms for an outside command start directory accept "session"; other confirms take no value.</summary>
    private static async Task TestSessionGrantRepliesAsync()
    {
        const string session = Fumo.Security.CommandDirectoryApproval.SessionResponse;
        var grant = new StubApprovals(new { title = "在工作区外启动命令", allowSession = true });
        using var output = new StringWriter();
        await CliApprovalCommands.ExecuteAsync(grant, ["accept", "r1", session], true, output);
        Check(grant.Responses.Single() is { Kind: PiExtensionUiResponseKind.Value, Value: session } &&
              output.ToString().Contains("\"accepted\":true", StringComparison.Ordinal),
            "CLI approve accept <id> session grants an outside command start directory for the session");

        var once = new StubApprovals(new { title = "在工作区外启动命令", allowSession = true });
        await CliApprovalCommands.ExecuteAsync(once, ["accept", "r1"], true, TextWriter.Null);
        await ExpectAsync<ArgumentException>(() => CliApprovalCommands.ExecuteAsync(
            new StubApprovals(new { allowSession = true }), ["accept", "r1", "always"], true, TextWriter.Null));
        Check(once.Responses.Single() is { Kind: PiExtensionUiResponseKind.Confirmation, Confirmed: true },
            "CLI approve accept <id> without a value still approves the outside directory once");

        var plain = new StubApprovals(new { title = "工具执行确认" });
        await ExpectAsync<ArgumentException>(() => CliApprovalCommands.ExecuteAsync(
            plain, ["accept", "r1", session], true, TextWriter.Null));
        Check(plain.Responses.Count == 0, "CLI refuses a session grant on a confirm that does not offer one");
    }

    private static async Task TestDispatchAsync()
    {
        var oldIn = Console.In; var oldOut = Console.Out; var oldError = Console.Error;
        using var output = new StringWriter(); using var errors = new StringWriter();
        try
        {
            Console.SetIn(TextReader.Null); Console.SetOut(output); Console.SetError(errors);
            foreach (var args in new[] { new[] { "approve" }, new[] { "approve", "accept" }, new[] { "sessions", "show" },
                new[] { "models", "set" }, new[] { "chat", "--unknown" }, new[] { "--project" } })
                if (await FuFuCode.Cli.Program.Main(args) != 2) throw new Exception("CLI incomplete command did not return exit 2.");
            if (errors.ToString().Length == 0 || output.ToString().Length != 0)
                throw new Exception("CLI incomplete command diagnostics did not stay on stderr.");
        }
        finally { Console.SetIn(oldIn); Console.SetOut(oldOut); Console.SetError(oldError); }
        Console.WriteLine("PASS CLI incomplete commands return exit 2 with diagnostics only on stderr");
        var literal = CliOptions.Parse(["chat", "--json", "--", "--project", "literal prompt"]);
        Check(literal.LiteralArguments && literal.Arguments.SequenceEqual(["--project", "literal prompt"]),
            "CLI -- preserves option-like prompt content");
        var direct = CliOptions.Parse(["fix", "the", "build"]);
        Check(direct.Command == "chat" && direct.Arguments.SequenceEqual(["fix", "the", "build"]),
            "CLI treats an unknown first positional as a direct chat prompt");
        var flags = CliOptions.Parse(["-c", "-y", "--plan", "-m", "provider/model", "review", "this"]);
        Check(flags.Continue && flags.AutoApprove && flags.PermissionMode == "plan" &&
            flags.ModelOverride == "provider/model" && flags.Command == "chat",
            "CLI parses continue, auto-approve, plan and model override together");
        var resume = CliOptions.Parse(["-r"]);
        Check(resume.Continue && resume.SessionId is null,
            "CLI -r without an id resumes the most recent conversation");
    }

    /// <summary>状态总览只读、会话改名不依赖外部后端运行时。</summary>
    private static async Task TestStatusAndRenameAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(Path.GetTempPath(), "fufucode-cli-status-" + Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        var record = metadata.CreateSession(metadata.GetOrCreateProject(project), "before", BackendId.NativeCSharp);

        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            using var output = new StringWriter();
            Console.SetOut(output);
            var statusCode = await FuFuCode.Cli.Program.Main(["status", "--json", "--project", project,
                "--app-data", layout.Root]);
            Console.SetOut(oldOut);
            var statusJson = output.ToString();
            output.GetStringBuilder().Clear();
            Check(statusCode == 0, "CLI status exits 0");
            using (var status = JsonDocument.Parse(statusJson))
            {
                Check(status.RootElement.GetProperty("sessions").GetProperty("count").GetInt32() == 1,
                    "CLI status reports project sessions without opening one");
            }

            Console.SetOut(output);
            var renameCode = await FuFuCode.Cli.Program.Main(["sessions", "rename", record.Id, "after", "--project", project,
                "--app-data", layout.Root, "--json"]);
            Console.SetOut(oldOut);
            Check(renameCode == 0, "CLI sessions rename succeeds for a closed session");
            Check(metadata.GetSession(record.Id).Name == "after",
                "CLI sessions rename persists the new name without starting the backend");

            output.GetStringBuilder().Clear();
            Console.SetOut(output);
            var commandsCode = await FuFuCode.Cli.Program.Main(["commands", "--project", project,
                "--app-data", layout.Root, "--json"]);
            Console.SetOut(oldOut);
            var commandsJson = output.ToString();
            Check(commandsCode == 0, "CLI commands lists the native tool surface without a model call");
            using (var commands = JsonDocument.Parse(commandsJson))
            {
                var names = commands.RootElement.EnumerateArray()
                    .Select(command => command.GetProperty("name").GetString())
                    .ToArray();
                Check(names.Contains("read_file") && names.Contains("update_plan"),
                    "CLI commands reports builtin tools and the plan tool");
            }
        }
        finally
        {
            Console.SetOut(oldOut); Console.SetError(oldError);
            if (FuFuCode.Core.Hosting.HostEndpointFile.Read(layout) is not null)
            {
                try
                {
                    await FuFuCode.Core.Hosting.RemoteSession.QueryAsync<object>(
                        new FuFuCode.Core.Hosting.RemoteSessionOptions(layout, "cli-test-cleanup") { StartHost = false },
                        FuFuCode.Core.Hosting.HostProtocol.Ops.Shutdown,
                        new FuFuCode.Core.Hosting.HostShutdownArgs(Force: true));
                }
                catch { }
            }
        }
    }

    private static async Task TestTeamMcpStdioAsync(string root, string dotnet)
    {
        var layout = new AppDataLayout(Path.Combine(Path.GetTempPath(), "fufucode-cli-labmem-mcp-" + Guid.NewGuid().ToString("N")));
        var project = Directory.CreateDirectory(Path.Combine(layout.Root, "project")).FullName;

        var cliDll = typeof(FuFuCode.Cli.Program).Assembly.Location;
        var config = new McpServerConfig(
            Name: "labmem",
            Transport: "stdio",
            Command: dotnet,
            Args: [cliDll, "team", "mcp", "--project", project, "--app-data", layout.Root],
            WorkingDirectory: project,
            TimeoutSeconds: 30);
        await using var client = new McpClient(config, new StdioMcpTransport(config));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var tools = await client.ListToolsAsync(cts.Token);
        Check(tools.Any(t => t.Name == "team"), "CLI team mcp exposes collaboration over real stdio");
        using var invalid = JsonDocument.Parse("""{"action":"policy","memberId":"other"}""");
        await ExpectAsync<Fumo.McpException>(() => client.CallToolAsync("team", invalid.RootElement, cts.Token));
    }

    /// <summary>FUMO 会话删除按 fumo/ 租约目录拒绝活会话。</summary>
    private static async Task TestNativeSessionDeletionAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(Path.GetTempPath(), "fufucode-cli-native-delete-" + Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var manager = new PersistentSessionManager(layout);
        string sessionId; string sessionFile;
        await using (var live = await manager.CreateAsync(project))
        {
            sessionId = live.Session.Id;
            sessionFile = live.Session.FilePath!;
            await ExpectAsync<InvalidOperationException>(() =>
                CliSessionCommands.DeleteAsync(layout, project, sessionId, true, TextWriter.Null));
            Check(manager.Metadata.GetSession(sessionId).Id == sessionId,
                "CLI sessions delete refuses a live FUMO session lease");
        }
        // 新会话可能尚未落盘；写入一个合法 JSON 历史后再验证删除确实移除 .json 文件。
        Directory.CreateDirectory(Path.GetDirectoryName(sessionFile)!);
        var journal = new KernelEventLog(); journal.Bind(sessionFile);
        journal.Append(new("selection") { Selection = new(null, "off", "full", ApprovalLevel.Full) });
        await CliSessionCommands.DeleteAsync(layout, project, sessionId, true, TextWriter.Null);
        var projectRecord = manager.Metadata.GetOrCreateProject(project);
        Check(!File.Exists(sessionFile) &&
            manager.Metadata.ListSessions(projectRecord.Id).All(s => s.Id != sessionId),
            "CLI sessions delete removes the FUMO .json history and metadata");
    }

    /// <summary>FUMO 离线报告、离线查看/导出、--new/--backend 与后端选择。</summary>
    private static async Task TestSessionSurfaceAsync(string root)
    {
        var layout = new AppDataLayout(Path.Combine(Path.GetTempPath(), "fufucode-cli-session-surface-" +
            Guid.NewGuid().ToString("N")));
        var project = Path.Combine(layout.Root, "project");
        Directory.CreateDirectory(project);
        var metadata = new DesktopMetadataStore(layout);
        var record = metadata.CreateSession(metadata.GetOrCreateProject(project), "offline",
            BackendId.NativeCSharp);
        var file = NativeSessionFactory.SessionFilePath(layout, record.ProjectId, record.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var messages = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "hello"),
            new(PureAgentRole.Assistant, "world", Usage: new PureUsage(10, 5, 15))
        };
        var journal = new KernelEventLog(); journal.Bind(file);
        foreach (var message in messages) journal.Append(new("message", Message: message));
        journal.Append(new("selection") { Selection = new("test-model", "high", "plan", ApprovalLevel.Human) });
        metadata.UpdateSessionFile(record.Id, file);

        var report = ReadOnlySessionReport.Load(layout, project, record.Id);
        Check(report.History.Entries.Count == 2 && report.ModelId == "test-model" &&
            report.ThinkingLevel == "high" && report.ExecutionMode == "plan",
            "ReadOnlySessionReport parses FUMO .json history and session settings");
        Check(SessionUsageQuery.QueryHistory(report.History).Session.TotalTokens.Value == 15,
            "FUMO offline usage keeps the recorded token total");

        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            async Task<(int Code, string Out)> Run(params string[] args)
            {
                using var writer = new StringWriter();
                Console.SetOut(writer);
                try { return (await FuFuCode.Cli.Program.Main(args), writer.ToString()); }
                finally { Console.SetOut(oldOut); }
            }

            var usage = await Run("usage", "show", "--project", project, "--app-data", layout.Root, "--json");
            Check(usage.Code == 0, "CLI usage show works for the default FUMO backend");
            using (var usageJson = JsonDocument.Parse(usage.Out))
                Check(usageJson.RootElement.GetProperty("report").GetProperty("session")
                    .GetProperty("totalTokens").GetProperty("value").GetInt64() == 15,
                    "CLI usage show reports the FUMO token total");

            var shown = await Run("sessions", "show", record.Id, "--offline", "--project", project,
                "--app-data", layout.Root, "--json");
            Check(shown.Code == 0, "CLI sessions show defaults to offline and does not take a lease");
            using (var shownJson = JsonDocument.Parse(shown.Out))
                Check(shownJson.RootElement.GetProperty("backend").GetString() == "fumo" &&
                    shownJson.RootElement.GetProperty("model").GetString() == "test-model" &&
                    shownJson.RootElement.GetProperty("summary").GetArrayLength() == 2,
                    "CLI sessions show reports offline FUMO entries and model");

            var markdown = await Run("sessions", "export", record.Id, "--format", "md",
                "--project", project, "--app-data", layout.Root);
            Check(markdown.Code == 0 && markdown.Out.Contains("hello") && markdown.Out.Contains("world"),
                "CLI sessions export writes Markdown text to stdout");

            var exportPath = Path.Combine(layout.Root, "session-export.json");
            var exported = await Run("sessions", "export", record.Id, "--format", "json", "-o", exportPath,
                "--project", project, "--app-data", layout.Root, "--json");
            Check(exported.Code == 0 && File.Exists(exportPath),
                "CLI sessions export writes JSON to a new file");
            using (var exportedJson = JsonDocument.Parse(File.ReadAllText(exportPath)))
                Check(exportedJson.RootElement.GetProperty("messages").GetArrayLength() == 2,
                    "CLI sessions JSON export contains the offline branch messages");

            var parsed = CliOptions.Parse(["--new", "hello"]);
            Check(parsed.NewSession && parsed.Command == "chat",
                "CLI parses --new for a fresh conversation");
            await ExpectAsync<ArgumentException>(() =>
            {
                CliOptions.Parse(["--new", "--session", "abc", "hello"]);
                return Task.CompletedTask;
            });
            Console.WriteLine("PASS CLI rejects --new with --session");
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }

    private static async Task TestAuditRegressionsAsync(string root)
    {
        var work = Path.Combine(Path.GetTempPath(), "fufucode-cli-audit-regressions-" + Guid.NewGuid().ToString("N"));
        var layout = new AppDataLayout(work);
        var project = Path.Combine(work, "proj");
        Directory.CreateDirectory(project);

        var oldIn = Console.In;
        var oldOut = Console.Out;
        var oldErr = Console.Error;

        async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
        {
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();
            Console.SetIn(TextReader.Null);
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            try
            {
                var code = await FuFuCode.Cli.Program.Main(args);
                return (code, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                Console.SetIn(oldIn);
                Console.SetOut(oldOut);
                Console.SetError(oldErr);
            }
        }

        // 1. CliOptions strict parsing, case-insensitive commands, and `help`
        Check(CliOptions.Parse(["STATUS", "--json"]).Command == "status", "CliOptions normalizes uppercase command");
        Check(CliOptions.Parse(["--max-iterations=3", "--max-turns", "7", "hi"]).MaxIterations == 7, "CliOptions parses positive max-iterations");
        Check(CliOptions.Parse(["--", "-x"]) is { Command: "chat", LiteralArguments: true } dash &&
              dash.Arguments.SequenceEqual(["-x"]), "CliOptions preserves dashed prompt after '--'");
        foreach (var badArgs in new[]
        {
            new[] { "--max-iterations", "0", "hi" },
            new[] { "--max-iterations=-2", "hi" },
            new[] { "--max-iterations", "abc", "hi" },
            new[] { "--permission-mode", "bogus", "hi" },
            new[] { "--plan", "--permission-mode", "full", "hi" },
            new[] { "-c", "--session", "s1", "hi" },
            new[] { "-x" },
            new[] { "hello", "--bogus" },
            new[] { "chat", "-x" },
            new[] { "--detach" },
            new[] { "--detach", "status" },
            new[] { "help", "unknown-topic" },
            new[] { "open", "a", "b" },
            new[] { "changes", "diff" },
            new[] { "extensions", "status", "extra" },
            new[] { "runtime", "status", "node", "extra" },
            new[] { "host", "log", "--lines", "bad", "--app-data", work },
            new[] { "host", "autostart", "status", "--exe", "C:\\foo.exe", "--app-data", work },
            new[] { "browser-relay", "serve", "--port", "abc", "--app-data", work },
            new[] { "browser-relay", "serve", "--port", "70000", "--app-data", work },
            new[] { "browser-relay", "serve", "--bind", "not-an-ip", "--app-data", work },
            new[] { "browser-relay", "devices", "revoke", "d1", "extra", "--app-data", work },
            new[] { "browser-relay", "native-host", "--bogus", "--app-data", work },
            new[] { "trust", "bogus", "--project", project, "--app-data", work },
            new[] { "team", "bogus-cmd", "--project", project, "--app-data", work },
        })
        {
            var res = await RunAsync(badArgs);
            Check(res.Code == 2 && string.IsNullOrEmpty(res.Out) && res.Err.Length > 0,
                $"CLI rejects invalid invocation '{string.Join(' ', badArgs)}' with exit 2 on stderr");
        }

        var portErr = await RunAsync("browser-relay", "serve", "--port", "abc", "--app-data", work);
        Check(portErr.Err.Contains("端口号", StringComparison.Ordinal), "browser-relay serve --port bad-int reports port error without shifting args");

        CliBrowserRelayCommands.ValidateNativeHostArgs([
            "native-host", "chrome-extension://lpcjnbacienfhnhbkbnjhhnglhedofgm/", "--parent-window=0"
        ]);
        Console.WriteLine("PASS browser-relay native-host accepts Chrome/Edge caller origin and --parent-window arguments");

        var diffMissing = await RunAsync("changes", "diff", "--project", project, "--app-data", work);
        Check(diffMissing.Code == 2 && diffMissing.Err.Contains("changes diff", StringComparison.Ordinal),
            "changes diff without path reports diff usage instead of list usage");

        var helpMain = await RunAsync("help", "host");
        Check(helpMain.Code == 0 && helpMain.Out.Contains("FumoHost 后台宿主", StringComparison.Ordinal),
            "fufucode help host exits 0 with Chinese host usage without starting a chat session");
        var helpHostEn = await RunAsync("help", "host", "--lang", "en");
        Check(helpHostEn.Code == 0 && helpHostEn.Out.Contains("Manage FumoHost daemon", StringComparison.Ordinal),
            "fufucode help host --lang en prints English host usage");


        // 2. Settings: allow-command-timeout-override, bare selectedModel, endpoint round-trip
        var epSet = await RunAsync("settings", "SET", "ENDPOINT",
            """{"providerName":"Magpie","baseUrl":"http://127.0.0.1:3425/v1","modelId":"deepseek-chat","apiKeyEnvironmentVariable":"MAGPIE_API_KEY","models":["deepseek-chat","gpt-5"],"api":null,"effectiveApi":"openai-completions","availableModels":["deepseek-chat","gpt-5"]}""",
            "--app-data", work, "--json");
        Check(epSet.Code == 0, "settings set ENDPOINT accepts round-tripped endpoint JSON with models and computed fields");

        var modelSet = await RunAsync("settings", "set", "SELECTEDMODEL", "deepseek-chat", "--app-data", work, "--json");
        Check(modelSet.Code == 0, "settings set selectedModel accepts bare model IDs without slash");
        var modelBad = await RunAsync("settings", "set", "selectedModel", "   ", "--app-data", work);
        Check(modelBad.Code == 2, "settings set selectedModel rejects whitespace-only values");

        var settingsAll = await RunAsync("settings", "get", "--app-data", work, "--json");
        Check(settingsAll.Code == 0, "settings get exits 0");
        using (var settingsDoc = JsonDocument.Parse(settingsAll.Out))
        {
            var rootElem = settingsDoc.RootElement;
            Check(rootElem.TryGetProperty("fumo.allow-command-timeout-override", out _),
                "settings get includes fumo.allow-command-timeout-override");
            Check(rootElem.GetProperty("selectedModel").GetString() == "deepseek-chat",
                "settings get reflects saved bare selectedModel");
            Check(rootElem.GetProperty("endpoint").GetProperty("models").GetArrayLength() == 2,
                "settings endpoint round-trip preserves models array");
        }

        // 2b. Settings lock controls across SecuritySettings, FumoSettings, and TeamReportSettings
        var secLockSet = await RunAsync("settings", "set", "SECURITY.ENABLED.LOCKED", "true", "--app-data", work, "--json");
        Check(secLockSet.Code == 0, "settings set security.enabled.locked exits 0");
        var secLockGet = await RunAsync("settings", "get", "security.enabled.locked", "--app-data", work, "--json");
        using (var secLockDoc = JsonDocument.Parse(secLockGet.Out))
            Check(secLockDoc.RootElement.GetProperty("security.enabled.locked").GetBoolean(),
                "settings get security.enabled.locked reflects persisted lock");
        var fumoLockSet = await RunAsync("settings", "set", "fumo.shell.locked", "true", "--app-data", work, "--json");
        var teamLockSet = await RunAsync("settings", "set", "team.completion-delivery.locked", "true", "--app-data", work, "--json");
        Check(fumoLockSet.Code == 0 && teamLockSet.Code == 0,
            "settings set fumo.*.locked and team.*.locked succeed");
        var fumoLockGet = await RunAsync("settings", "get", "fumo.shell.locked", "--app-data", work, "--json");
        var teamLockGet = await RunAsync("settings", "get", "team.completion-delivery.locked", "--app-data", work, "--json");
        using (var fumoLockDoc = JsonDocument.Parse(fumoLockGet.Out))
        using (var teamLockDoc = JsonDocument.Parse(teamLockGet.Out))
            Check(fumoLockDoc.RootElement.GetProperty("fumo.shell.locked").GetBoolean() &&
                  teamLockDoc.RootElement.GetProperty("team.completion-delivery.locked").GetBoolean(),
                "settings get fumo.*.locked and team.*.locked reflect persisted locks");

        // 3. Empty sessions import JSON consistency & host log --json with open writer lock
        var emptyClaude = Path.Combine(work, "empty-claude");
        Directory.CreateDirectory(emptyClaude);
        var importEmpty = await RunAsync("sessions", "import", "--source", "claude", "--from", emptyClaude, "--project", project, "--app-data", work, "--json");
        Check(importEmpty.Code == 0, "sessions import empty exits 0");
        using (var impDoc = JsonDocument.Parse(importEmpty.Out))
            Check(impDoc.RootElement.TryGetProperty("imported", out var impProp) && impProp.GetInt32() == 0 &&
                  impDoc.RootElement.TryGetProperty("updated", out _) &&
                  impDoc.RootElement.TryGetProperty("skipped", out _) &&
                  impDoc.RootElement.TryGetProperty("failed", out _) &&
                  impDoc.RootElement.GetProperty("entries").GetArrayLength() == 0,
                "sessions import empty --json matches populated schema");

        var hostLogDir = HostEndpointFile.DirectoryOf(layout);
        Directory.CreateDirectory(hostLogDir);
        var hostLogPath = Path.Combine(hostLogDir, "host.log");
        using (var lockedWriter = new StreamWriter(new FileStream(hostLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete)))
        {
            await lockedWriter.WriteLineAsync("line1");
            await lockedWriter.WriteLineAsync("line2");
            await lockedWriter.WriteLineAsync("line3");
            await lockedWriter.FlushAsync();
            var logRes = await RunAsync("host", "log", "--lines", "2", "--app-data", work, "--json");
            Check(logRes.Code == 0, "host log --json succeeds while host.log has active shared writer");
            using var logDoc = JsonDocument.Parse(logRes.Out);
            var logLines = logDoc.RootElement.GetProperty("lines").EnumerateArray().Select(e => e.GetString()).ToArray();
            Check(logLines.SequenceEqual(["line2", "line3"]), "host log --lines 2 --json returns trailing 2 lines");
        }

        // 4. Child source_id workspace sessions + changes list --scope session with write_file/edit_file + files[]
        var metadata = new DesktopMetadataStore(layout);
        var rootProj = metadata.GetOrCreateProject(project);
        var childWorkspace = Path.Combine(work, "child-ws");
        Directory.CreateDirectory(childWorkspace);
        var childProj = metadata.GetOrCreateProject(childWorkspace);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = layout.DatabasePath, Pooling = false }.ToString()))
        {
            db.Open();
            using var bindCmd = db.CreateCommand();
            bindCmd.CommandText = "UPDATE projects SET source_id=$s WHERE id=$c";
            bindCmd.Parameters.AddWithValue("$s", rootProj.Id);
            bindCmd.Parameters.AddWithValue("$c", childProj.Id);
            bindCmd.ExecuteNonQuery();
        }
        var childSess = metadata.CreateSession(childProj, "child-chat", BackendId.NativeCSharp);
        var childFile = NativeSessionFactory.SessionFilePath(layout, childProj.Id, childSess.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(childFile)!);

        File.WriteAllText(Path.Combine(project, "a.cs"), "a\n");
        File.WriteAllText(Path.Combine(project, "b.cs"), "b\n");
        File.WriteAllText(Path.Combine(project, "c.cs"), "c\n");
        var fumoMsgs = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "edit files"),
            new(PureAgentRole.Assistant, "", ToolCalls:
            [
                new PureToolCall("tc1", "write_file", """{"path":"a.cs","content":"a"}"""),
                new PureToolCall("tc2", "edit_file", """{"files":[{"path":"b.cs","old_string":"b","new_string":"b2"},{"path":"c.cs","old_string":"c","new_string":"c2"}]}"""),
                new PureToolCall("tc3", "write_file", """{"path":"fail.cs","content":"x"}""")
            ], Usage: new PureUsage(10, 5, 15)),
            new(PureAgentRole.Tool, "ok", ToolCallId: "tc1") { ToolIsError = false },
            new(PureAgentRole.Tool, "ok", ToolCallId: "tc2") { ToolIsError = false },
            new(PureAgentRole.Tool, "err", ToolCallId: "tc3") { ToolIsError = true },
        };
        var childJournal = new KernelEventLog();
        childJournal.Bind(childFile);
        foreach (var m in fumoMsgs) childJournal.Append(new("message", Message: m));
        metadata.UpdateSessionFile(childSess.Id, childFile);

        var childShow = await RunAsync("sessions", "show", childSess.Id, "--offline", "--project", project, "--app-data", work, "--json");
        Check(childShow.Code == 0, "sessions show --offline accepts child source_id session from parent project");
        var childUsage = await RunAsync("usage", "show", "--session", childSess.Id, "--project", project, "--app-data", work, "--json");
        Check(childUsage.Code == 0, "usage show accepts child source_id session from parent project");

        var unrelated = Path.Combine(work, "other-proj");
        Directory.CreateDirectory(unrelated);
        var unrelatedShow = await RunAsync("sessions", "show", childSess.Id, "--offline", "--project", unrelated, "--app-data", work);
        Check(unrelatedShow.Code == 3, "sessions show still rejects unrelated project");

        var changesSess = await RunAsync("CHANGES", "LIST", "--SCOPE", "SESSION", "--session", childSess.Id, "--project", project, "--app-data", work, "--json");
        Check(changesSess.Code == 0, "CHANGES LIST --SCOPE SESSION exits 0");
        using (var chDoc = JsonDocument.Parse(changesSess.Out))
        {
            var changedPaths = chDoc.RootElement.GetProperty("report").GetProperty("files")
                .EnumerateArray().Select(f => f.GetProperty("path").GetString()).Order(StringComparer.Ordinal).ToArray();
            Check(changedPaths.SequenceEqual(["a.cs", "b.cs", "c.cs"]),
                "changes list --scope session matches write_file/edit_file including batch files[] and skips errors");
        }

        var childDel = await RunAsync("sessions", "delete", childSess.Id, "--project", project, "--app-data", work, "--json");
        Check(childDel.Code == 0 && !File.Exists(childFile),
            "sessions delete succeeds for child source_id session from parent project");

        // 5. ask_user approvals & CliChatRunner
        var askPayload = new
        {
            title = "选择方案",
            questions = new[]
            {
                new
                {
                    id = "mode",
                    header = "模式",
                    question = "选择执行模式？",
                    multiSelect = false,
                    allowCustom = true,
                    options = new[]
                    {
                        new { label = "Alpha", description = "first", recommended = true },
                        new { label = "Beta", description = "second", recommended = false }
                    }
                }
            }
        };
        var askGrant = new StubApprovals(new[]
        {
            new ExtensionUiRequest(Guid.NewGuid(), "gen123:d1", "ask_user", JsonSerializer.SerializeToElement(askPayload),
                DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
        });
        using (var approveOut = new StringWriter())
            await CliApprovalCommands.ExecuteAsync(askGrant, ["ACCEPT", "d1", "1"], true, approveOut);
        using (var ansDoc = JsonDocument.Parse(askGrant.Responses.Single().Value!))
            Check(!ansDoc.RootElement.GetProperty("cancelled").GetBoolean() &&
                  ansDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString() == "Alpha",
                "CliApprovalCommands supports ask_user option resolution, short suffix id, and case-insensitive verb");

        var runnerChat = new StubAskUserChatSession(askPayload);
        using (var runnerOut = new StringWriter())
        using (var runnerDiag = new StringWriter())
        using (var runnerIn = new StringReader("2\n"))
        {
            var res = await CliChatRunner.RunAsync(runnerChat, runnerChat, "ask", false, runnerOut, runnerIn,
                CancellationToken.None, runnerDiag, autoApprove: false);
            Check(res.Outcome == SessionOutcome.Completed && res.Error is null,
                $"CliChatRunner completes interactive ask_user turn cleanly (outcome={res.Outcome}, error={res.Error})");
            using var respDoc = JsonDocument.Parse(runnerChat.LastResponse!.Value!);
            Check(respDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString() == "Beta",
                "CliChatRunner maps ask_user option index reply to structured answer JSON");
        }

        var jsonAskChat = new StubAskUserChatSession(askPayload);
        using (var runnerOut = new StringWriter())
        using (var runnerDiag = new StringWriter())
        using (var runnerIn = new StringReader("""{"id":"dlg1","value":"1"}""" + "\n"))
        {
            var res = await CliChatRunner.RunAsync(jsonAskChat, jsonAskChat, "ask", true, runnerOut, runnerIn,
                CancellationToken.None, runnerDiag, autoApprove: false);
            Check(res.Outcome == SessionOutcome.Completed && res.Error is null,
                $"CliChatRunner completes JSON ask_user turn cleanly (outcome={res.Outcome}, error={res.Error})");
            using var respDoc = JsonDocument.Parse(jsonAskChat.LastResponse!.Value!);
            Check(respDoc.RootElement.GetProperty("answers")[0].GetProperty("selected")[0].GetString() == "Alpha",
                "CliChatRunner --json accepts ask_user JSON reply cleanly");
        }

        var autoChat = new StubAskUserChatSession(askPayload);
        using (var runnerOut = new StringWriter())
        using (var runnerDiag = new StringWriter())
        using (var runnerIn = new StringReader(""))
        {
            var res = await CliChatRunner.RunAsync(autoChat, autoChat, "ask", true, runnerOut, runnerIn,
                CancellationToken.None, runnerDiag, autoApprove: true);
            Check(res.Outcome == SessionOutcome.Failed &&
                  autoChat.LastResponse?.Kind == PiExtensionUiResponseKind.Cancelled,
                "CliChatRunner --yes cancels ask_user instead of forging Confirm(true)");
        }

        // 6. CliUiCommands versioned app/current.txt payload resolution
        var versionedRoot = Path.Combine(work, "ui-install");
        var appRoot = Path.Combine(versionedRoot, "app");
        var payloadDir = Path.Combine(appRoot, "versions", "2.0.0");
        Directory.CreateDirectory(payloadDir);
        File.WriteAllText(Path.Combine(payloadDir, "FuFuCode.App.dll"), "");
        File.WriteAllText(Path.Combine(appRoot, "current.txt"), "versions/2.0.0/FuFuCode.App.dll\n");
        var resolvedAppDir = CliUiCommands.ResolveVersionedAppDirectory(appRoot);
        Check(string.Equals(resolvedAppDir, Path.GetFullPath(payloadDir), StringComparison.OrdinalIgnoreCase),
            "CliUiCommands resolves current.txt versioned App payload directory");
    }

    private sealed class StubAskUserChatSession(object payload) : IChatSession, IExtensionUiSession
    {
        private readonly ExtensionUiRequest _request = new(
            Guid.NewGuid(), "dlg1", "ask_user", JsonSerializer.SerializeToElement(payload),
            DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        private readonly List<ExtensionUiRequest> _pending = [];

        public PiExtensionUiResponse? LastResponse { get; private set; }
        public SessionConnection Connection => SessionConnection.Connected;
        public SessionActivity Activity => SessionActivity.Idle;
        public SessionOutcome? LastOutcome => SessionOutcome.Completed;
        public string? CurrentModel => "stub-model";
        public bool CanSend => true;
        public bool CanStop => false;
        public int QueuedCount => 0;
        public event EventHandler<SessionEvent>? Event;
        public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests => _pending;
        public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Verified;
        public string? ApprovalDiagnostic => null;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed;
        public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
        public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }

        public Task SendAsync(string text, CancellationToken cancellationToken = default)
        {
            _pending.Add(_request);
            ExtensionUiRequestReceived?.Invoke(_request);
            return Task.CompletedTask;
        }

        public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
            CancellationToken cancellationToken = default)
        {
            LastResponse = response;
            _pending.Remove(request);
            ExtensionUiRequestClosed?.Invoke(request);
            Event?.Invoke(this, new SessionEvent.TurnSettled(SessionOutcome.Completed, null));
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private static async Task TestTopOverviewAsync(string root)
    {
        var work = Path.Combine(Path.GetTempPath(), "fufucode-cli-top-" + Guid.NewGuid().ToString("N"));
        var layout = new AppDataLayout(work);
        var projA = Path.Combine(work, "projA");
        var projB = Path.Combine(work, "projB");
        Directory.CreateDirectory(projA);
        Directory.CreateDirectory(projB);

        var oldIn = Console.In;
        var oldOut = Console.Out;
        var oldErr = Console.Error;

        async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
        {
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();
            Console.SetIn(TextReader.Null);
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            try
            {
                var code = await FuFuCode.Cli.Program.Main(args);
                return (code, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                Console.SetIn(oldIn);
                Console.SetOut(oldOut);
                Console.SetError(oldErr);
            }
        }

        // 1. Help & invalid option checks
        var help = await RunAsync("help", "top");
        Check(help.Code == 0 && help.Out.Contains("超级总控", StringComparison.Ordinal),
            "fufucode help top prints Chinese top usage");
        var helpEn = await RunAsync("help", "top", "--lang", "en");
        Check(helpEn.Code == 0 && helpEn.Out.Contains("super-commander", StringComparison.OrdinalIgnoreCase),
            "fufucode help top --lang en prints English top usage");

        foreach (var bad in new[]
        {
            new[] { "top", "--interval", "0", "--app-data", work },
            new[] { "top", "--watch", "0.05", "--app-data", work },
            new[] { "top", "--watch", "-1", "--app-data", work },
            new[] { "top", "--count", "0", "--app-data", work },
            new[] { "top", "--client" },
            new[] { "top", "--bogus", "--app-data", work },
        })
        {
            var res = await RunAsync(bad);
            Check(res.Code == 2 && res.Out.Length == 0 && res.Err.Length > 0,
                $"fufucode top rejects '{string.Join(' ', bad)}' with exit 2 on stderr");
        }

        // 2. Offline host returns running=false cleanly without spawning FumoHost
        var offlineJson = await RunAsync("top", "--app-data", work, "--json");
        Check(offlineJson.Code == 0, "fufucode top exits 0 when FumoHost is offline");
        using (var doc = JsonDocument.Parse(offlineJson.Out))
            Check(!doc.RootElement.GetProperty("running").GetBoolean(),
                "fufucode top --json reports running=false without starting host");

        var offlineText = await RunAsync("top", "--app-data", work);
        Check(offlineText.Code == 0 && offlineText.Out.Contains("未运行", StringComparison.Ordinal) &&
              HostEndpointFile.Read(layout) is null,
            "fufucode top reports host stopped and leaves no endpoint file");

        // 3. Live in-process FumoHost with distinct clients (fui + app on projA, cli on projB)
        await using var runtime = await FuFuCode.Daemon.HostRuntime.StartAsync(new FuFuCode.Daemon.HostRuntimeOptions(layout)
        {
            ExtensionRoots = [],
            SchedulePollInterval = TimeSpan.Zero,
            BrowserRelayEnabled = false,
            IdleGrace = TimeSpan.FromMinutes(2),
        });
        try
        {
            var fuiOpts = new RemoteSessionOptions(layout, "fui") { StartHost = false };
            var appOpts = new RemoteSessionOptions(layout, "app") { StartHost = false };
            var cliOpts = new RemoteSessionOptions(layout, "cli") { StartHost = false };

            await using var sessA_fui = await RemoteSession.CreateAsync(fuiOpts, new HostCreateArgs(projA, Name: "fui-task", Trust: true));
            await using var sessA_app = await RemoteSession.OpenAsync(appOpts, sessA_fui.Id);
            await using var sessB_cli = await RemoteSession.CreateAsync(cliOpts, new HostCreateArgs(projB, Name: "cli-task", Trust: true));

            // All-projects snapshot (no --project passed)
            var allRes = await RunAsync("top", "--app-data", work, "--json");
            Check(allRes.Code == 0, "fufucode top --json succeeds against live FumoHost");
            using (var doc = JsonDocument.Parse(allRes.Out))
            {
                var rootEl = doc.RootElement;
                Check(rootEl.GetProperty("running").GetBoolean() && !rootEl.GetProperty("legacyFallback").GetBoolean(),
                    "fufucode top uses live host.overview RPC when supported");

                var ov = rootEl.GetProperty("overview");
                var connected = ov.GetProperty("connectedClients").EnumerateArray()
                    .Select(c => c.GetProperty("client").GetString() ?? "").ToArray();
                Check(connected.Any(c => c == "fui" || c.StartsWith("fui:", StringComparison.Ordinal)) &&
                      connected.Any(c => c == "app" || c.StartsWith("app:", StringComparison.Ordinal)) &&
                      connected.Any(c => c == "cli" || c.StartsWith("cli:", StringComparison.Ordinal)) &&
                      !connected.Any(c => c == "cli-top" || c.StartsWith("cli-top:", StringComparison.Ordinal)),
                    "fufucode top lists online fui/app/cli clients and hides transient cli-top");

                var sessions = ov.GetProperty("sessions").EnumerateArray().ToArray();
                Check(sessions.Length == 2, "fufucode top without --project shows sessions from all projects");

                var rowA = sessions.Single(s => s.GetProperty("id").GetString() == sessA_fui.Id);
                var clientsA = rowA.GetProperty("clients").EnumerateArray()
                    .Select(c => (c.GetString() ?? "").Split(':')[0]).Order(StringComparer.Ordinal).ToArray();
                Check(clientsA.SequenceEqual(["app", "fui"]),
                    "host.overview attributes shared session to both app and fui clients");
                Check(rowA.GetProperty("title").GetString() == "fui-task",
                    "host.overview exposes session title");
            }

            // --client filter
            var fuiOnly = await RunAsync("top", "--app-data", work, "--client", "fui", "--json");
            using (var doc = JsonDocument.Parse(fuiOnly.Out))
            {
                var ids = doc.RootElement.GetProperty("overview").GetProperty("sessions").EnumerateArray()
                    .Select(s => s.GetProperty("id").GetString()).ToArray();
                Check(ids.SequenceEqual([sessA_fui.Id]),
                    "fufucode top --client fui filters to FUI-attached sessions only");
            }

            // --project filter
            var projBOnly = await RunAsync("top", "--app-data", work, "--project", projB, "--json");
            using (var doc = JsonDocument.Parse(projBOnly.Out))
            {
                var ids = doc.RootElement.GetProperty("overview").GetProperty("sessions").EnumerateArray()
                    .Select(s => s.GetProperty("id").GetString()).ToArray();
                Check(ids.SequenceEqual([sessB_cli.Id]),
                    "fufucode top --project scopes sessions to the specified project");
            }

            // --session zoom
            var zoomRes = await RunAsync("top", "--app-data", work, "--session", sessA_fui.Id, "--json");
            using (var doc = JsonDocument.Parse(zoomRes.Out))
            {
                var zoom = doc.RootElement.GetProperty("zoom");
                Check(zoom.ValueKind == JsonValueKind.Object &&
                      zoom.TryGetProperty("kernelTimeline", out _) &&
                      zoom.TryGetProperty("runSummary", out _),
                    "fufucode top --session zooms in with kernelTimeline and runSummary");
            }

            // --active excludes idle sessions
            var activeRes = await RunAsync("top", "--app-data", work, "--active", "--json");
            using (var doc = JsonDocument.Parse(activeRes.Out))
                Check(doc.RootElement.GetProperty("overview").GetProperty("sessions").GetArrayLength() == 0,
                    "fufucode top --active hides idle sessions with no pending work");

            // --watch --count --json emits compact NDJSON and deduplicates unchanged ticks
            var watchRes = await RunAsync("top", "--app-data", work, "--watch", "0.2", "--count", "2", "--json");
            Check(watchRes.Code == 0, "fufucode top --watch 0.2 --count 2 --json exits 0");
            var lines = watchRes.Out.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            Check(lines.Length == 1, "fufucode top --watch --json deduplicates semantically unchanged ticks");
            using (var doc = JsonDocument.Parse(lines[0]))
                Check(doc.RootElement.GetProperty("overview").GetProperty("sessions").GetArrayLength() == 2,
                    "fufucode top --watch --json emits valid compact NDJSON snapshot");

            // Plain text mode (redirected stdout has no ANSI escapes)
            var textRes = await RunAsync("top", "--app-data", work);
            Check(textRes.Code == 0 &&
                  !textRes.Out.Contains("\x1b[", StringComparison.Ordinal) &&
                  textRes.Out.Contains("app,fui", StringComparison.Ordinal) &&
                  textRes.Out.Contains("projA", StringComparison.Ordinal) &&
                  textRes.Out.Contains("projB", StringComparison.Ordinal),
                "fufucode top renders readable cross-client overview without ANSI when redirected");
        }
        finally
        {
            await runtime.DisposeAsync();
        }
    }

    private static async Task TestInteractiveAndChineseHelpAsync(string root)
    {
        var oldIn = Console.In;
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        var oldLang = Environment.GetEnvironmentVariable("FUFUCODE_LANG");

        async Task<(int Code, string Out, string Err)> RunAsync(string stdin, params string[] args)
        {
            using var inReader = new StringReader(stdin);
            using var outWriter = new StringWriter();
            using var errWriter = new StringWriter();
            Console.SetIn(inReader);
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            try
            {
                var code = await FuFuCode.Cli.Program.Main(args);
                return (code, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                Console.SetIn(oldIn);
                Console.SetOut(oldOut);
                Console.SetError(oldErr);
            }
        }

        try
        {
            Environment.SetEnvironmentVariable("FUFUCODE_LANG", null);

            // 1. Default Chinese overview when redirected (no ANSI, non-interactive)
            var overview = await RunAsync("", "help");
            Check(overview.Code == 0 &&
                  !overview.Out.Contains("\x1b[", StringComparison.Ordinal) &&
                  overview.Out.Contains("超级总控", StringComparison.Ordinal) &&
                  overview.Out.Contains("总控与监控", StringComparison.Ordinal) &&
                  overview.Out.Contains("对话与会话", StringComparison.Ordinal) &&
                  overview.Out.Contains("多智能体与审批", StringComparison.Ordinal),
                "fufucode help defaults to readable Chinese overview without ANSI when redirected");

            // 2. --help / --lang en / FUFUCODE_LANG=en
            var enFlag = await RunAsync("", "help", "--lang", "en");
            Check(enFlag.Code == 0 && enFlag.Out.Contains("Overview & Control", StringComparison.Ordinal) &&
                  enFlag.Out.Contains("Quick Start", StringComparison.Ordinal),
                "fufucode help --lang en prints English overview");

            Environment.SetEnvironmentVariable("FUFUCODE_LANG", "en");
            var enEnv = await RunAsync("", "--help");
            Check(enEnv.Code == 0 && enEnv.Out.Contains("Super-Commander", StringComparison.Ordinal),
                "FUFUCODE_LANG=en switches --help output to English");
            Environment.SetEnvironmentVariable("FUFUCODE_LANG", null);

            var zhOverride = await RunAsync("", "help", "--lang=zh", "approve");
            Check(zhOverride.Code == 0 && zhOverride.Out.Contains("审批", StringComparison.Ordinal),
                "fufucode help --lang=zh approve renders Chinese topic help");

            // 3. Every registered command renders clean Chinese help (including ext alias)
            foreach (var topic in new[]
            {
                "top", "status", "commands", "chat", "dirs", "sessions", "team", "approve",
                "host", "update", "runtime", "diag", "models", "settings", "trust",
                "changes", "usage", "extensions", "ext", "browser-relay", "open", "ui", "help"
            })
            {
                var topicRes = await RunAsync("", "help", topic);
                Check(topicRes.Code == 0 && topicRes.Out.Contains("fufucode ", StringComparison.Ordinal),
                    $"fufucode help {topic} exits 0 with topic details");
            }

            // 4. Structured --json metadata
            var jsonAll = await RunAsync("", "help", "--json");
            Check(jsonAll.Code == 0, "fufucode help --json exits 0");
            using (var doc = JsonDocument.Parse(jsonAll.Out))
            {
                var names = doc.RootElement.GetProperty("commands").EnumerateArray()
                    .Select(c => c.GetProperty("name").GetString()).ToArray();
                Check(doc.RootElement.GetProperty("language").GetString() == "zh" && names.Length == 24 &&
                      names.Distinct(StringComparer.Ordinal).Count() == 24 && names.Contains("projects") && names.Contains("shells"),
                    "fufucode help --json returns zh language and all 24 distinct commands including projects and shells");
            }

            // 5. Validation errors remain exit 2 on stderr
            foreach (var bad in new[]
            {
                new[] { "help", "a", "b" },
                new[] { "help", "--bogus" },
                new[] { "help", "--lang", "fr" },
                new[] { "help", "--lang=" },
            })
            {
                var badRes = await RunAsync("", bad);
                Check(badRes.Code == 2 && badRes.Out.Length == 0 && badRes.Err.Length > 0,
                    $"fufucode rejects invalid help invocation '{string.Join(' ', bad)}' with exit 2");
            }

            // 6. Interactive help via Program.Main (category -> command -> quit)
            var mainInteractive = await RunAsync("1\n1\nq\n", "help", "-i");
            Check(mainInteractive.Code == 0 &&
                  mainInteractive.Out.Contains("FuFuCode 交互式帮助", StringComparison.Ordinal) &&
                  mainInteractive.Out.Contains("[总控与监控]", StringComparison.Ordinal) &&
                  mainInteractive.Out.Contains("fufucode top", StringComparison.Ordinal) &&
                  mainInteractive.Out.Contains("常用示例", StringComparison.Ordinal),
                "fufucode help -i navigates categories into topic details and exits 0");

            // 7. Interactive Chinese keyword search, live language toggle, and safe example runner guard
            var ranArgs = new List<string[]>();
            using var scriptIn = new StringReader("审批\n1\nl\nr 1\nb\nb\ntop\nr 3\nq\n");
            using var scriptOut = new StringWriter();
            var exit = await CliHelp.RunInteractiveAsync(
                _ => ValueTask.FromResult(scriptIn.ReadLine()),
                scriptOut,
                initialTopic: null,
                initialLang: "zh",
                useAnsi: false,
                runSafeExample: (args, writer, _) =>
                {
                    ranArgs.Add([.. args]);
                    writer.WriteLine("SIMULATED_OK");
                    return Task.FromResult(0);
                });
            var text = scriptOut.ToString();
            Check(exit == 0 &&
                  text.Contains("搜索「审批」", StringComparison.Ordinal) &&
                  text.Contains("SIMULATED_OK", StringComparison.Ordinal) &&
                  text.Contains("mutates state or runs continuously", StringComparison.Ordinal) &&
                  ranArgs.Count == 1 && ranArgs[0].SequenceEqual(["approve", "list"]),
                "CliHelp interactive mode searches Chinese keywords, toggles English, runs safe read-only example, and blocks continuous/mutating example");
        }
        finally
        {
            Environment.SetEnvironmentVariable("FUFUCODE_LANG", oldLang);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
        Console.WriteLine("PASS " + message);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    private sealed class GateReader : TextReader
    {
        private readonly ManualResetEventSlim _release = new(false);
        public override string? ReadLine() { _release.Wait(); return null; }
        public void Release() => _release.Set();
        protected override void Dispose(bool disposing) { if (disposing) Release(); base.Dispose(disposing); }
    }

    /// <summary>One pending confirm "r1" with the given payload, or custom requests; records every reply.</summary>
    private sealed class StubApprovals : IExtensionUiSession
    {
        private readonly ExtensionUiRequest[] _pending;
        public StubApprovals(object payload) =>
            _pending = [new(Guid.NewGuid(), "r1", "confirm", JsonSerializer.SerializeToElement(payload), DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))];
        public StubApprovals(ExtensionUiRequest[] pending) => _pending = pending;
        public List<PiExtensionUiResponse> Responses { get; } = [];
        public IReadOnlyList<ExtensionUiRequest> PendingExtensionUiRequests => _pending;
        public ApprovalAvailability ApprovalAvailability => ApprovalAvailability.Verified;
        public string? ApprovalDiagnostic => null;
        public event Action<ExtensionUiRequest>? ExtensionUiRequestReceived { add { } remove { } }
        public event Action<ExtensionUiRequest>? ExtensionUiRequestClosed { add { } remove { } }
        public event Action<PiExtensionUiRequestEvent>? ExtensionUiNotification { add { } remove { } }
        public event Action<PiExtensionErrorEvent>? ExtensionError { add { } remove { } }

        public Task RespondToExtensionUiAsync(ExtensionUiRequest request, PiExtensionUiResponse response,
            CancellationToken cancellationToken = default)
        {
            Responses.Add(response);
            return Task.CompletedTask;
        }
    }
}
