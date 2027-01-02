using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fumo;

namespace ChrixTaskTarget.Tests;

internal static class Program
{
    private const string FakeToken = "test-secret-token-value-1234567890";
    private static int passed;
    private static int failed;
    private static string tempRoot = "";

    private static int Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "task" && args[1] == "rpc") return FakeCli();
        tempRoot = Path.Combine(Path.GetTempPath(), "chrix-target-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            RunAll();
            Console.WriteLine($"chrix-task-target: passed={passed} failed={failed}");
            return failed == 0 ? 0 : 1;
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static void RunAll()
    {
        const string token = FakeToken;
        const string tokenEnv = "FUFU_TEST_TASK_TOKEN";
        Environment.SetEnvironmentVariable(tokenEnv, token);
        try
        {
            TestLoadAndConfig();
            TestArgv();
            TestFiles();
            TestExecuteSuccess();
            TestExplicitEnvironment();
            TestExitCodeAndTruncated();
            TestStatusAndErrorReceipts();
            TestMalformedReceipts();
            TestNonZeroCliExit();
            TestAuthMissing();
            TestContractAndCliMissing();
            TestInputLimits();
            TestCancellation();
            TestInsertedHostGuards();
        }
        finally { Environment.SetEnvironmentVariable(tokenEnv, null); }
    }

    private static void TestLoadAndConfig()
    {
        string root = NewDir("cfg");
        CommandTargetRoute missing = CommandTargetRoute.Load(root);
        Check(missing.IsHost && missing.IsValid && !missing.IsChrixLinux, "missing config keeps host default");

        string hostRoot = NewDir("cfg-host");
        WriteConfig(hostRoot, new { version = 1, runtime = "host" });
        CommandTargetRoute host = CommandTargetRoute.Load(hostRoot);
        Check(host.IsHost && host.IsValid && !host.IsChrixLinux, "explicit host runtime keeps host default");

        var invalidConfigs = new (string Name, string Json)[]
        {
            ("bad json", "{not json"),
            ("wrong version", "{\"version\":2,\"runtime\":\"host\"}"),
            ("unknown runtime", "{\"version\":1,\"runtime\":\"docker\"}"),
            ("host with chrix fields", "{\"version\":1,\"runtime\":\"host\",\"cli\":\"C:\\\\x.exe\",\"contract\":\"C:\\\\c.json\"}"),
            ("missing cli", "{\"version\":1,\"runtime\":\"chrix-linux\",\"contract\":\"C:\\\\c.json\"}"),
            ("relative cli", "{\"version\":1,\"runtime\":\"chrix-linux\",\"cli\":\"chrix-tasks.exe\",\"contract\":\"C:\\\\c.json\"}"),
            ("relative contract", "{\"version\":1,\"runtime\":\"chrix-linux\",\"cli\":\"C:\\\\x.exe\",\"contract\":\"c.json\"}"),
            ("unknown field", "{\"version\":1,\"runtime\":\"host\",\"extra\":1}"),
            ("host fallback", "{\"version\":1,\"runtime\":\"chrix-linux\",\"cli\":\"C:\\\\x.exe\",\"contract\":\"C:\\\\c.json\",\"allowHostFallback\":true}"),
            ("bad input", "{\"version\":1,\"runtime\":\"chrix-linux\",\"cli\":\"C:\\\\x.exe\",\"contract\":\"C:\\\\c.json\",\"inputs\":[\"../x\"]}"),
            ("sensitive input", "{\"version\":1,\"runtime\":\"chrix-linux\",\"cli\":\"C:\\\\x.exe\",\"contract\":\"C:\\\\c.json\",\"inputs\":[\".env\"]}"),
        };
        foreach (var (name, json) in invalidConfigs)
        {
            string dir = NewDir("cfg-bad");
            File.WriteAllText(Path.Combine(dir, CommandTargetRoute.ConfigFileName), json, new UTF8Encoding(false));
            CommandTargetRoute route = CommandTargetRoute.Load(dir);
            Check(!route.IsValid && route.ConfigurationError is not null && route.IsChrixLinux, "invalid config fails closed: " + name);
        }
    }

    private static void TestArgv()
    {
        Check(CommandTargetRoute.TryBuildArgv("echo hi", null, null, out var a, out _, out _) &&
            a.SequenceEqual(new[] { "/bin/sh", "-c", "echo hi" }), "default shell is /bin/sh for chrix-linux");
        Check(CommandTargetRoute.TryBuildArgv("echo hi", "bash", null, out a, out _, out _) &&
            a.SequenceEqual(new[] { "/bin/bash", "-c", "echo hi" }), "bash maps to /bin/bash");
        Check(CommandTargetRoute.TryBuildArgv("echo hi", "sh", "sub dir", out a, out _, out _) &&
            a.SequenceEqual(new[] { "/bin/sh", "-c", "cd -- 'sub dir' && echo hi" }), "relative cwd is safely prefixed");
        Check(CommandTargetRoute.TryBuildArgv("echo hi", "sh", "a'b", out a, out _, out _) &&
            a[2] == "cd -- 'a'\\''b' && echo hi", "single quote in cwd is escaped");
        Check(CommandTargetRoute.TryBuildArgv("echo hi", "sh", "./sub/", out a, out _, out _) &&
            a[2] == "cd -- 'sub' && echo hi", "dot-relative cwd is normalized");
        foreach (string shell in new[] { "pwsh", "powershell", "cmd", "git-bash" })
        {
            Check(!CommandTargetRoute.TryBuildArgv("echo hi", shell, null, out _, out string code, out _) && code == "unsupportedShell",
                "unsupported shell fails closed: " + shell);
        }
        foreach (string cwd in new[] { "../x", "/abs", "a/../b", "C:rel" })
        {
            Check(!CommandTargetRoute.TryBuildArgv("echo hi", "sh", cwd, out _, out string code, out _) && code == "cwdOutsideMapping",
                "invalid cwd rejected: " + cwd);
        }
        Check(!CommandTargetRoute.TryBuildArgv("echo hi\0", "sh", null, out _, out string nulCode, out _) && nulCode == "invalidValue",
            "NUL command rejected");
    }

    private static void TestFiles()
    {
        string root = NewDir("files");
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        Directory.CreateDirectory(Path.Combine(root, "node_modules", "pkg"));
        File.WriteAllText(Path.Combine(root, "hello.txt"), "hello world", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "empty.txt"), "", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "sub", "note.txt"), "amo", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, ".git", "config"), "secret", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, ".env"), "TOKEN=abc", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, ".env.local"), "TOKEN=abc", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "index.js"), "x", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "server.log"), "log", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "data.sqlite"), "db", new UTF8Encoding(false));

        Check(CommandTargetRoute.TryCollectFiles(root, null, out var files, out _, out _), "collect files succeeds");
        Check(files.Keys.SequenceEqual(new[] { "empty.txt", "hello.txt", "sub/note.txt" }),
            "collect files skips vcs/env/deps/log/db: " + string.Join(",", files.Keys));
        Check(Encoding.UTF8.GetString(Convert.FromBase64String(files["hello.txt"])) == "hello world" &&
            Encoding.UTF8.GetString(Convert.FromBase64String(files["sub/note.txt"])) == "amo" &&
            Convert.FromBase64String(files["empty.txt"]).Length == 0, "base64 file content matches");

        Check(CommandTargetRoute.TryCollectFiles(root, new[] { "hello.txt" }, out var only, out _, out _) &&
            only.Keys.SequenceEqual(new[] { "hello.txt" }), "explicit input list selects only named files");
        Check(CommandTargetRoute.TryCollectFiles(root, Array.Empty<string>(), out var none, out _, out _) && none.Count == 0,
            "explicit empty input list selects no files");
        Check(!CommandTargetRoute.TryCollectFiles(root, new[] { ".env" }, out _, out string sensitiveCode, out _) && sensitiveCode == "sensitiveInput",
            "explicit sensitive input is rejected");
        Check(!CommandTargetRoute.TryCollectFiles(root, new[] { "missing.txt" }, out _, out string missingCode, out _) && missingCode == "invalidPath",
            "missing explicit input is rejected");

        string huge = NewDir("files-huge");
        File.WriteAllBytes(Path.Combine(huge, "big.bin"), new byte[160 * 1024 + 1]);
        Check(!CommandTargetRoute.TryCollectFiles(huge, null, out _, out string limitCode, out _) && limitCode == "inputLimit",
            "oversized input fails closed with inputLimit");
    }

    private static void TestExecuteSuccess()
    {
        string data = NewDir("data-ok");
        string workspace = NewDir("ws-ok");
        WriteWorkspace(workspace);
        string record = Path.Combine(data, "request.json");
        string meta = Path.Combine(data, "meta.json");
        ConfigureRoute(data, workspace, record, meta, "success");
        CommandTargetRoute route = CommandTargetRoute.Load(data);
        Check(route.IsChrixLinux && route.IsValid, "valid chrix config loads");

        var invocation = new CommandTargetInvocation
        {
            WorkspaceRoot = workspace,
            RelativeCwd = "sub",
            Command = "printf hi",
            RequestedShell = "bash",
            TimeoutSeconds = 30,
        };
        CommandTargetOutcome first = route.ExecuteAsync(invocation).GetAwaiter().GetResult();
        Check(first.Success && first.Completed && first.ExitCode == 0 && first.Output == "hello" &&
            first.ExecutionId == "exec-123" && first.InputDigest.Length == 64 && first.TaskId.StartsWith("fufu-", StringComparison.Ordinal) &&
            first.Runtime == "chrix-linux" && !first.Truncated, "success receipt maps all fields");

        Check(File.Exists(record) && File.Exists(meta), "fake CLI was invoked");
        string requestText = File.ReadAllText(record, Encoding.UTF8);
        Check(!requestText.Contains("test-secret-token-value-1234567890", StringComparison.Ordinal) &&
            !requestText.Contains("FUFU_TEST_TASK_TOKEN", StringComparison.Ordinal), "request never contains the credential or its variable name");
        Check(!first.Output.Contains("test-secret-token-value-1234567890", StringComparison.Ordinal), "output never contains the credential");
        string taskId = "";
        using (JsonDocument doc = JsonDocument.Parse(requestText))
        {
            JsonElement root = doc.RootElement;
            Check(root.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "method", "params" }), "envelope has method/params only");
            JsonElement p = root.GetProperty("params");
            Check(root.GetProperty("method").GetString() == "task.exec", "method is task.exec");
            Check(p.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[]
                { "argv", "files", "requestId", "runtime", "taskId", "timeoutSeconds" }), "params shape matches spec");
            Check(p.GetProperty("runtime").GetString() == "chrix-linux", "runtime is chrix-linux");
            taskId = p.GetProperty("taskId").GetString() ?? "";
            Check(taskId.StartsWith("fufu-", StringComparison.Ordinal) && taskId.Length == 37 && taskId[5..].All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'),
                "taskId is a fresh valid id");
            Check(p.GetProperty("requestId").GetString() == "start", "requestId is start");
            Check(p.GetProperty("argv").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "/bin/bash", "-c", "cd -- 'sub' && printf hi" }),
                "argv contains safe shell and cwd prefix");
            Check(p.GetProperty("timeoutSeconds").GetInt32() == 30, "timeoutSeconds passes through");
            JsonElement files = p.GetProperty("files");
            Check(files.EnumerateObject().Select(x => x.Name).Order().SequenceEqual(new[] { "hello.txt", "sub/note.txt" }),
                "files map carries selected workspace files");
            Check(Encoding.UTF8.GetString(Convert.FromBase64String(files.GetProperty("hello.txt").GetString() ?? "")) == "hello world",
                "file content is base64");
        }
        using (JsonDocument metaDoc = JsonDocument.Parse(File.ReadAllText(meta, Encoding.UTF8)))
        {
            Check(metaDoc.RootElement.GetProperty("args").EnumerateArray().Select(x => x.GetString()).SequenceEqual(new[] { "task", "rpc" }),
                "contract transport.argv is used");
            Check(metaDoc.RootElement.GetProperty("tokenPresent").GetBoolean(), "trusted credential env is inherited by CLI");
        }

        CommandTargetOutcome second = route.ExecuteAsync(invocation).GetAwaiter().GetResult();
        Check(second.Success, "second call succeeds");
        using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(record, Encoding.UTF8)))
            Check(doc.RootElement.GetProperty("params").GetProperty("taskId").GetString() != taskId, "each exec uses a fresh taskId");
    }

    private static void TestExplicitEnvironment()
    {
        const string tokenEnv = "FUFU_TEST_TASK_TOKEN";
        string data = NewDir("data-env");
        string workspace = NewDir("ws-env");
        WriteWorkspace(workspace);
        string record = Path.Combine(data, "req.json");
        ConfigureRoute(data, workspace, record, Path.Combine(data, "meta.json"), "success");
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            if (entry.Key is string key && entry.Value is string value && !string.Equals(key, tokenEnv, StringComparison.OrdinalIgnoreCase))
                env[key] = value;
        CommandTargetOutcome missing = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5, Environment = env,
        }).GetAwaiter().GetResult();
        Check(!missing.Success && missing.ErrorCode == "accessDenied" && !File.Exists(record),
            "explicit environment without credential fails before spawn");
        env[tokenEnv] = FakeToken;
        CommandTargetOutcome ok = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5, Environment = env,
        }).GetAwaiter().GetResult();
        Check(ok.Success && File.Exists(record), "explicit environment with credential reaches CLI");
        using JsonDocument meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "meta.json"), Encoding.UTF8));
        Check(meta.RootElement.GetProperty("tokenPresent").GetBoolean(), "CLI receives credential through explicit environment");
        Check(!File.ReadAllText(record, Encoding.UTF8).Contains(FakeToken, StringComparison.Ordinal),
            "explicit environment credential never enters request");
    }
    private static void TestExitCodeAndTruncated()
    {
        string data = NewDir("data-exit");
        string workspace = NewDir("ws-exit");
        WriteWorkspace(workspace);
        ConfigureRoute(data, workspace, Path.Combine(data, "req.json"), Path.Combine(data, "meta.json"), "exit7");
        CommandTargetOutcome outcome = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "false", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(outcome.Success && outcome.Completed && outcome.ExitCode == 7 && outcome.Truncated && outcome.Output == "failed out",
            "non-zero guest exit is a completed command result with truncation flag");
    }

    private static void TestStatusAndErrorReceipts()
    {
        foreach (var (mode, expected) in new[] { ("timeout", "timedOut"), ("unknown", "executionUnknown"), ("cancelled", "cancelled") })
        {
            string data = NewDir("data-" + mode);
            string workspace = NewDir("ws-" + mode);
            WriteWorkspace(workspace);
            ConfigureRoute(data, workspace, Path.Combine(data, "req.json"), Path.Combine(data, "meta.json"), mode);
            CommandTargetOutcome outcome = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
            {
                WorkspaceRoot = workspace, Command = "sleep 1", RequestedShell = "sh", TimeoutSeconds = 5,
            }).GetAwaiter().GetResult();
            Check(!outcome.Success && outcome.ErrorCode == expected, $"status {mode} fails as {expected}");
        }
        string errData = NewDir("data-err");
        string errWs = NewDir("ws-err");
        WriteWorkspace(errWs);
        ConfigureRoute(errData, errWs, Path.Combine(errData, "req.json"), Path.Combine(errData, "meta.json"), "error");
        CommandTargetOutcome error = CommandTargetRoute.Load(errData).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = errWs, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!error.Success && error.ErrorCode == "sensitiveInput" && error.ErrorMessage == "sensitiveInput",
            "ok:false error receipt is surfaced without fallback");
    }

    private static void TestMalformedReceipts()
    {
        foreach (string mode in new[] { "badjson", "badruntime", "baddigest", "noexit", "notrunc", "malformedresult", "wronginput", "wrongtask", "wrongcommand" })
        {
            string data = NewDir("data-" + mode);
            string workspace = NewDir("ws-" + mode);
            WriteWorkspace(workspace);
            ConfigureRoute(data, workspace, Path.Combine(data, "req.json"), Path.Combine(data, "meta.json"), mode);
            CommandTargetOutcome outcome = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
            {
                WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
            }).GetAwaiter().GetResult();
            Check(!outcome.Success && outcome.ErrorCode == "invalidReceipt", "malformed receipt rejected: " + mode);
        }
    }

    private static void TestNonZeroCliExit()
    {
        string data = NewDir("data-cli-exit");
        string workspace = NewDir("ws-cli-exit");
        WriteWorkspace(workspace);
        ConfigureRoute(data, workspace, Path.Combine(data, "req.json"), Path.Combine(data, "meta.json"), "success");
        Environment.SetEnvironmentVariable("FUFU_TEST_CLI_EXIT", "3");
        try
        {
            CommandTargetOutcome outcome = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
            {
                WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
            }).GetAwaiter().GetResult();
            Check(!outcome.Success && outcome.ErrorCode == "invalidReceipt", "ok:true with non-zero CLI exit is rejected");
        }
        finally { Environment.SetEnvironmentVariable("FUFU_TEST_CLI_EXIT", null); }
    }

    private static void TestAuthMissing()
    {
        string data = NewDir("data-noauth");
        string workspace = NewDir("ws-noauth");
        WriteWorkspace(workspace);
        string record = Path.Combine(data, "req.json");
        ConfigureRoute(data, workspace, record, Path.Combine(data, "meta.json"), "success");
        const string tokenEnv = "FUFU_TEST_TASK_TOKEN";
        Environment.SetEnvironmentVariable(tokenEnv, null);
        try
        {
            CommandTargetOutcome outcome = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
            {
                WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
            }).GetAwaiter().GetResult();
            Check(!outcome.Success && outcome.ErrorCode == "accessDenied" && !File.Exists(record),
                "missing credential fails before spawning the CLI");
        }
        finally { Environment.SetEnvironmentVariable(tokenEnv, FakeToken); }
    }

    private static void TestContractAndCliMissing()
    {
        string data = NewDir("data-nocontract");
        string workspace = NewDir("ws-nocontract");
        WriteWorkspace(workspace);
        string record = Path.Combine(data, "req.json");
        ConfigureRoute(data, workspace, record, Path.Combine(data, "meta.json"), "success", contractOverride: Path.Combine(data, "missing-contract.json"));
        CommandTargetOutcome noContract = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!noContract.Success && noContract.ErrorCode == "providerUnavailable" && !File.Exists(record),
            "missing contract fails before spawning");

        string data2 = NewDir("data-badcontract");
        string contract2 = Path.Combine(data2, "contract.json");
        File.WriteAllText(contract2, "{\"protocol\":\"other\",\"transport\":{\"argv\":[\"task\",\"rpc\"],\"authEnv\":\"FUFU_TEST_TASK_TOKEN\"}}", new UTF8Encoding(false));
        ConfigureRoute(data2, workspace, Path.Combine(data2, "req.json"), Path.Combine(data2, "meta.json"), "success", contractOverride: contract2);
        CommandTargetOutcome badContract = CommandTargetRoute.Load(data2).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!badContract.Success && badContract.ErrorCode == "providerUnavailable", "wrong contract protocol fails closed");

        string data3 = NewDir("data-nocli");
        string contract3 = Path.Combine(data3, "contract.json");
        WriteContract(contract3);
        File.WriteAllText(Path.Combine(data3, CommandTargetRoute.ConfigFileName), JsonSerializer.Serialize(new
        {
            version = 1, runtime = "chrix-linux", cli = Path.Combine(data3, "missing-cli.exe"), contract = contract3, inputs = new[] { "hello.txt" }
        }), new UTF8Encoding(false));
        CommandTargetOutcome noCli = CommandTargetRoute.Load(data3).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!noCli.Success && noCli.ErrorCode == "providerUnavailable", "missing CLI fails closed");
    }

    private static void TestInputLimits()
    {
        string data = NewDir("data-limit");
        string workspace = NewDir("ws-limit");
        WriteWorkspace(workspace);
        string record = Path.Combine(data, "req.json");
        // Contract maxBytes minimum is 1024; a 1000-byte file becomes >1024 base64 in the request.
        ConfigureRoute(data, workspace, record, Path.Combine(data, "meta.json"), "success", maxBytes: 1024, inputs: new[] { "big.txt" });
        File.WriteAllBytes(Path.Combine(workspace, "big.txt"), new byte[1000]);
        CommandTargetOutcome outcome = CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = workspace, Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!outcome.Success && outcome.ErrorCode == "inputLimit" && !File.Exists(record),
            "request larger than contract maxBytes fails before spawning");
    }

    private static void TestCancellation()
    {
        string data = NewDir("data-cancel");
        string workspace = NewDir("ws-cancel");
        WriteWorkspace(workspace);
        ConfigureRoute(data, workspace, Path.Combine(data, "req.json"), Path.Combine(data, "meta.json"), "sleep");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        var watch = Stopwatch.StartNew();
        bool cancelled = false;
        try
        {
            CommandTargetRoute.Load(data).ExecuteAsync(new CommandTargetInvocation
            {
                WorkspaceRoot = workspace, Command = "sleep 30", RequestedShell = "sh", TimeoutSeconds = 5,
            }, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && watch.Elapsed < TimeSpan.FromSeconds(8), "caller cancellation stops the CLI and propagates");
    }

    private static void TestInsertedHostGuards()
    {
        CommandTargetRoute host = CommandTargetRoute.Host;
        CommandTargetOutcome outcome = host.ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = NewDir("ws-host"), Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!outcome.Success && outcome.ErrorCode == "targetInvalid", "host route never constructs a task.exec request");

        string data = NewDir("data-invalid-route");
        File.WriteAllText(Path.Combine(data, CommandTargetRoute.ConfigFileName), "{bad", new UTF8Encoding(false));
        CommandTargetRoute invalid = CommandTargetRoute.Load(data);
        CommandTargetOutcome invalidOutcome = invalid.ExecuteAsync(new CommandTargetInvocation
        {
            WorkspaceRoot = NewDir("ws-invalid"), Command = "true", RequestedShell = "sh", TimeoutSeconds = 5,
        }).GetAwaiter().GetResult();
        Check(!invalidOutcome.Success && invalidOutcome.ErrorCode == "targetInvalid", "invalid target configuration never falls back");
    }

    private static int FakeCli()
    {
        try
        {
            using var stdin = Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            stdin.CopyTo(buffer);
            byte[] request = buffer.ToArray();
            string? record = Environment.GetEnvironmentVariable("FUFU_TEST_RECORD");
            if (!string.IsNullOrEmpty(record)) File.WriteAllBytes(record, request);
            string? meta = Environment.GetEnvironmentVariable("FUFU_TEST_META");
            if (!string.IsNullOrEmpty(meta))
            {
                bool tokenPresent = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("FUFU_TEST_TASK_TOKEN"));
                File.WriteAllText(meta, JsonSerializer.Serialize(new { args = new[] { "task", "rpc" }, tokenPresent }), new UTF8Encoding(false));
            }
            string mode = Environment.GetEnvironmentVariable("FUFU_TEST_MODE") ?? "success";
            string? exitOverride = Environment.GetEnvironmentVariable("FUFU_TEST_CLI_EXIT");
            int exit = 0;
            string output;
            switch (mode)
            {
                case "badjson": output = "not-json"; break;
                case "error":
                    output = "{\"ok\":false,\"error\":{\"code\":\"sensitiveInput\",\"message\":\"sensitiveInput\"}}";
                    exit = 1; break;
                case "exit7":
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"exitCode\":7,\"output\":\"failed out\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":true}}";
                    break;
                case "timeout":
                    output = "{\"ok\":true,\"result\":{\"status\":\"timeout\",\"reason\":\"timeout\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
                case "unknown":
                    output = "{\"ok\":true,\"result\":{\"status\":\"unknown\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
                case "cancelled":
                    output = "{\"ok\":true,\"result\":{\"status\":\"cancelled\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
                case "badruntime":
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"exitCode\":0,\"output\":\"x\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"host\",\"truncated\":false}}";
                    break;
                case "baddigest":
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"exitCode\":0,\"output\":\"x\",\"executionId\":\"exec-123\",\"inputDigest\":\"abc\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
                case "noexit":
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"output\":\"x\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
                case "notrunc":
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"exitCode\":0,\"output\":\"x\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\"}}";
                    break;
                case "malformedresult":
                    output = "{\"ok\":true,\"result\":{}}";
                    break;
                case "sleep":
                    Thread.Sleep(30000);
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"exitCode\":0,\"output\":\"late\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
                default:
                    output = "{\"ok\":true,\"result\":{\"status\":\"completed\",\"exitCode\":0,\"output\":\"hello\",\"executionId\":\"exec-123\",\"inputDigest\":\"" + new string('a', 64) + "\",\"runtime\":\"chrix-linux\",\"truncated\":false}}";
                    break;
            }
            if (output.Contains("\"completed\"", StringComparison.Ordinal))
            {
                using var parsed = JsonDocument.Parse(request);
                var p = parsed.RootElement.GetProperty("params");
                var body = System.Text.Json.Nodes.JsonNode.Parse(output)!;
                var result = body["result"]!;
                result["taskId"] = mode == "wrongtask" ? "wrong" : p.GetProperty("taskId").GetString();
                result["commandDigest"] = mode == "wrongcommand" ? new string('0', 64) : CommandTargetRoute.HashArguments(
                    p.GetProperty("argv").Deserialize<string[]>()!);
                if (mode != "baddigest")
                    result["inputDigest"] = mode == "wronginput" ? new string('0', 64) : CommandTargetRoute.HashSelectedInputs(
                        p.GetProperty("files").Deserialize<Dictionary<string,string>>()!);
                output = body.ToJsonString();
            }
            if (!string.IsNullOrEmpty(exitOverride)) exit = int.Parse(exitOverride);
            Console.Out.WriteLine(output);
            return exit;
        }
        catch (Exception)
        {
            return 2;
        }
    }

    private static void ConfigureRoute(string dataRoot, string workspace, string record, string meta, string mode,
        string? contractOverride = null, int maxBytes = 262144, string[]? inputs = null)
    {
        string contract = contractOverride ?? Path.Combine(dataRoot, "contract.json");
        if (contractOverride is null) WriteContract(contract, maxBytes);
        string cli = Environment.ProcessPath ?? throw new InvalidOperationException("No process path");
        var config = new Dictionary<string, object?>
        {
            ["version"] = 1,
            ["runtime"] = "chrix-linux",
            ["cli"] = cli,
            ["contract"] = contract,
        };
        if (inputs is not null) config["inputs"] = inputs;
        File.WriteAllText(Path.Combine(dataRoot, CommandTargetRoute.ConfigFileName),
            JsonSerializer.Serialize(config), new UTF8Encoding(false));
        Environment.SetEnvironmentVariable("FUFU_TEST_RECORD", record);
        Environment.SetEnvironmentVariable("FUFU_TEST_META", meta);
        Environment.SetEnvironmentVariable("FUFU_TEST_MODE", mode);
    }

    private static void WriteContract(string path, int maxBytes = 262144)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(new
        {
            protocol = "chrix-task-v1",
            transport = new { argv = new[] { "task", "rpc" }, encoding = "utf-8", maxBytes, authEnv = "FUFU_TEST_TASK_TOKEN" },
        }), new UTF8Encoding(false));
    }

    private static void WriteWorkspace(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "hello.txt"), "hello world", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "sub", "note.txt"), "amo", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, ".env"), "SECRET=1", new UTF8Encoding(false));
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        File.WriteAllText(Path.Combine(root, ".git", "config"), "repositoryformatversion = 0", new UTF8Encoding(false));
    }

    private static void WriteConfig(string root, object config) =>
        File.WriteAllText(Path.Combine(root, CommandTargetRoute.ConfigFileName), JsonSerializer.Serialize(config), new UTF8Encoding(false));

    private static string NewDir(string label)
    {
        string path = Path.Combine(tempRoot, label + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Check(bool condition, string name)
    {
        if (condition) { passed++; Console.WriteLine("PASS " + name); }
        else { failed++; Console.WriteLine("FAIL " + name); }
    }
}