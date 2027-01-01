using global::Fumo;
using global::Fumo.Kernel;
using global::Fumo.Security;
using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Fumo.Shell;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// run_command 多解释器：默认 PowerShell 7、显式选择严格生效、退出码与 UTF-8 输出在各解释器中一致。
/// 本机没有的解释器显式 SKIP，不以“没装”冒充通过。
/// </summary>
internal static class CommandShellTests
{
    public static async Task RunAsync(Checks checks)
    {
        var workspace = Path.Combine(Path.GetTempPath(), "fufucode-shell-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            CatalogAndDefaults(checks);
            SettingsRoundTrip(checks, workspace);
            PromptGuidance(checks);

            var outputLock = new Lock();
            Checks MakeSubChecks() => new(line => { lock (outputLock) Console.WriteLine(line); });
            var perShellChecks = MakeSubChecks();
            var dispatcherChecks = MakeSubChecks();
            var spillChecks = MakeSubChecks();
            var diagChecks = MakeSubChecks();
            var customChecks = MakeSubChecks();

            await Task.WhenAll(
                PerShellBehaviour(perShellChecks, workspace),
                DispatcherSettings(dispatcherChecks, workspace),
                OutputSpillBehaviorAsync(spillChecks, workspace),
                ShellFailureDiagnosticsAsync(diagChecks, workspace),
                CustomShellBackendsAsync(customChecks, workspace));

            checks.Merge(perShellChecks);
            checks.Merge(dispatcherChecks);
            checks.Merge(spillChecks);
            checks.Merge(diagChecks);
            checks.Merge(customChecks);
        }
        finally
        {
            try { Directory.Delete(workspace, recursive: true); } catch (IOException) { }
        }
    }

    private static void CatalogAndDefaults(Checks checks)
    {
        if (OperatingSystem.IsWindows())
        {
            checks.Equal(CommandShells.Pwsh, CommandShells.DefaultId, "Windows 默认解释器是 PowerShell 7");
            checks.Check(CommandShells.All.Select(kind => kind.Id).SequenceEqual(
                    [CommandShells.Pwsh, CommandShells.WindowsPowerShell, CommandShells.Cmd, CommandShells.GitBash]),
                "Windows 支持 pwsh / Windows PowerShell / cmd / Git Bash");
            var resolved = CommandShells.Resolve(null, out _);
            var expected = CommandShells.FindExecutable(CommandShells.Pwsh) is not null ? CommandShells.Pwsh
                : CommandShells.FindExecutable(CommandShells.WindowsPowerShell) is not null ? CommandShells.WindowsPowerShell
                : CommandShells.Cmd;
            checks.Equal(expected, resolved?.Kind.Id, "未设置时按 pwsh → Windows PowerShell → cmd 取第一个存在的");
            checks.Equal(expected != CommandShells.Pwsh, resolved?.IsFallback, "只有顺延到后备解释器时才标记 IsFallback");
        }

        checks.Check(CommandShells.Resolve("no-such-shell", out var unknown) is null && unknown!.Contains("不支持"),
            "未知 shell 如实报错，不回退");
        var missing = CommandShells.All.FirstOrDefault(kind => CommandShells.FindExecutable(kind.Id) is null);
        if (missing is null) Console.WriteLine("SKIP 本机所有解释器都已安装，无法验证“显式选择缺失解释器”");
        else checks.Check(CommandShells.Resolve(missing.Id, out var missingError) is null && missingError!.Contains("未找到"),
            $"显式选择未安装的 {missing.Id} 时报告未找到，不悄悄换成别的");
    }

    private static void SettingsRoundTrip(Checks checks, string workspace)
    {
        var layout = new AppDataLayout(Path.Combine(workspace, "data"));
        var store = new AppSettingsStore(layout);
        checks.Check(store.Current.Fumo is null, "旧设置没有 fumo 字段时按默认处理");
        checks.Check(new FumoSettings().NativeWebSearch && new FumoSettings().AllowCommandTimeoutOverride,
            "FUMO 默认允许模型原生联网搜索且默认向模型开放 run_command.timeout_seconds");
        store.Update(current => current with { Fumo = new FumoSettings(CommandShells.Cmd, true, 42, NativeWebSearch: false) });
        var reloaded = new AppSettingsStore(layout).Current.Fumo;
        checks.Equal(new FumoSettings(CommandShells.Cmd, true, 42, NativeWebSearch: false), reloaded, "FUMO 高级设置（含原生联网搜索）写盘后可原样读回");
        var legacyFumo = JsonSerializer.Deserialize<FumoSettings>("""{"CommandTimeoutSeconds":120}""");
        checks.Check(legacyFumo is { CommandTimeoutSeconds: 120, AllowCommandTimeoutOverride: true, NativeWebSearch: true },
            "缺少新开关字段的旧 FumoSettings JSON 反序列化仍默认开放 AllowCommandTimeoutOverride 与 NativeWebSearch");
        checks.Throws<ArgumentException>(() => store.Update(current => current with { Fumo = new FumoSettings(CommandTimeoutSeconds: 0) }),
            "命令超时必须在 1–3600 秒内");
        checks.Throws<ArgumentException>(() => store.Update(current => current with { Fumo = new FumoSettings(Shell: "cmd & calc") }),
            "shell id 拒绝脏值");
    }

    private static async Task PerShellBehaviour(Checks checks, string workspace)
    {
        // Only the long-script temp .ps1 file-count check touches the shared temp dir across PowerShell shells.
        using var longScriptGate = new SemaphoreSlim(1, 1);

        async Task RunShellAsync(CommandShellKind kind, Checks target)
        {
            if (CommandShells.FindExecutable(kind.Id) is null)
            {
                Console.WriteLine($"SKIP {kind.Id}：本机未安装");
                return;
            }
            var shellDir = Directory.CreateDirectory(Path.Combine(workspace, kind.Id)).FullName;
            Task<PureToolResult> Run(string tag, string command, int timeout = 60)
            {
                var dispatcher = new ProductionToolDispatcher(shellDir) { FumoSettingsProvider = () => new FumoSettings(Shell: kind.Id) };
                return dispatcher.DispatchAsync(new PureToolCall(
                    $"s-{kind.Id}-{tag}", "run_command", JsonSerializer.Serialize(new { command, timeout_seconds = timeout })));
            }

            var (echo, failNative, failExplicit, quoted) = kind.Family switch
            {
                CommandShellFamily.PowerShell => ("Write-Output '中文输出✓'",
                    OperatingSystem.IsWindows() ? "cmd.exe /c exit 7" : "sh -c 'exit 7'",
                    "exit 5", "Write-Output \"a  b\"; Write-Output 'c\"d'"),
                CommandShellFamily.Cmd => ("echo 中文输出✓", "cmd.exe /c exit 7", "exit /b 5", "echo \"a  b\" c\"d"),
                _ => ("echo '中文输出✓'", "sh -c 'exit 7'", "exit 5", "echo \"a  b\" 'c\"d'"),
            };

            var okTask = Run("echo", echo);
            var nativeTask = Run("native", failNative);
            var explicitExitTask = Run("exit", failExplicit);
            var quotesTask = Run("quotes", quoted);

            if (kind.Family == CommandShellFamily.PowerShell)
            {
                var cmdletTask = Run("cmdlet", "Get-Item -LiteralPath './definitely-missing-file'");
                var recoveredCmd = OperatingSystem.IsWindows()
                    ? "cmd.exe /c exit 3; Write-Output after"
                    : "/bin/sh -c 'exit 3'; Write-Output after";
                var recoveredTask = Run("recovered", recoveredCmd);
                var profileTask = Run("profile", "Write-Output ([Environment]::CommandLine)");
                var chainTask = kind.Id == CommandShells.Pwsh
                    ? Run("chain", "Write-Output one && Write-Output two")
                    : null;

                var longScript = "$x = 0\n" + string.Concat(Enumerable.Repeat("$x++\n", 3000)) + "Write-Output \"count=$x 长脚本\"";
                target.Check(longScript.Length > 10_000, "长脚本超过 EncodedCommand 阈值");
                var userTag = string.Concat((Environment.UserName ?? "user").Where(char.IsAsciiLetterOrDigit));
                if (userTag.Length == 0) userTag = "user";
                var tempDir = Path.Combine(Path.GetTempPath(), OperatingSystem.IsWindows() ? "fufucode-shell" : "fufucode-shell-" + userTag);
                var longTask = Task.Run(async () =>
                {
                    await longScriptGate.WaitAsync();
                    try
                    {
                        var before = Directory.Exists(tempDir) ? Directory.GetFiles(tempDir).Length : 0;
                        var longRun = await Run("long", longScript);
                        var after = Directory.Exists(tempDir) ? Directory.GetFiles(tempDir).Length : 0;
                        return (longRun, before, after);
                    }
                    finally
                    {
                        longScriptGate.Release();
                    }
                });

                await Task.WhenAll(
                    okTask, nativeTask, explicitExitTask, quotesTask,
                    cmdletTask, recoveredTask, profileTask, longTask,
                    chainTask ?? Task.CompletedTask);

                var ok = await okTask;
                target.Check(ok.Success && ok.ExitCode == 0 && ok.Content.StartsWith("ExitCode: 0", StringComparison.Ordinal) && ok.Content.Contains("中文输出✓"),
                    $"{kind.Id}：UTF-8 中文输出不乱码且退出码 0");
                var native = await nativeTask;
                target.Check(native.Success && native.ExitCode == 7 && native.Content.StartsWith("ExitCode: 7", StringComparison.Ordinal),
                    $"{kind.Id}：外部程序非零退出时透传退出码且不误报工具失败");
                var explicitExit = await explicitExitTask;
                target.Check(explicitExit.Success && explicitExit.ExitCode == 5 && explicitExit.Content.StartsWith("ExitCode: 5", StringComparison.Ordinal),
                    $"{kind.Id}：显式 exit 生效且保留退出码");
                var quotes = await quotesTask;
                target.Check(quotes.Success && quotes.Content.Contains("a  b") && quotes.Content.Contains("c\"d"),
                    $"{kind.Id}：命令中的引号与连续空格原样传递");
                var cmdlet = await cmdletTask;
                target.Check(cmdlet.Success && cmdlet.ExitCode == 1 && cmdlet.Content.StartsWith("ExitCode: 1", StringComparison.Ordinal) &&
                             cmdlet.Content.Contains("definitely-missing-file"),
                    $"{kind.Id}：cmdlet 出错时退出码 1、错误进入输出且不标为工具失败");
                var recovered = await recoveredTask;
                target.Check(recovered.Success && recovered.Content.Contains("after"),
                    $"{kind.Id}：退出码取最后一条语句");
                var profile = await profileTask;
                target.Check(profile.Content.Contains("-NoProfile", StringComparison.OrdinalIgnoreCase),
                    $"{kind.Id}：默认不加载用户配置文件");
                var (longRun, before, after) = await longTask;
                target.Check(longRun.Success && longRun.Content.Contains("count=3000 长脚本"),
                    $"{kind.Id}：超长脚本经临时 .ps1 执行，中文不乱码");
                target.Check(after <= before, $"{kind.Id}：临时脚本执行后被删除");
                if (chainTask is not null)
                {
                    var chain = await chainTask;
                    target.Check(chain.Success && chain.Content.Contains("one") && chain.Content.Contains("two"),
                        "pwsh：支持 && 串联");
                }
            }
            else
            {
                await Task.WhenAll(okTask, nativeTask, explicitExitTask, quotesTask);
                var ok = await okTask;
                target.Check(ok.Success && ok.ExitCode == 0 && ok.Content.StartsWith("ExitCode: 0", StringComparison.Ordinal) && ok.Content.Contains("中文输出✓"),
                    $"{kind.Id}：UTF-8 中文输出不乱码且退出码 0");
                var native = await nativeTask;
                target.Check(native.Success && native.ExitCode == 7 && native.Content.StartsWith("ExitCode: 7", StringComparison.Ordinal),
                    $"{kind.Id}：外部程序非零退出时透传退出码且不误报工具失败");
                var explicitExit = await explicitExitTask;
                target.Check(explicitExit.Success && explicitExit.ExitCode == 5 && explicitExit.Content.StartsWith("ExitCode: 5", StringComparison.Ordinal),
                    $"{kind.Id}：显式 exit 生效且保留退出码");
                var quotes = await quotesTask;
                target.Check(quotes.Success && quotes.Content.Contains("a  b") && quotes.Content.Contains("c\"d"),
                    $"{kind.Id}：命令中的引号与连续空格原样传递");
            }
        }

        var allShells = CommandShells.All.ToArray();
        var outputLock = new Lock();
        var perShellChecks = allShells.Select(_ => new Checks(line => { lock (outputLock) Console.WriteLine(line); })).ToArray();
        var tasks = allShells.Select((kind, idx) => RunShellAsync(kind, perShellChecks[idx])).ToArray();
        await Task.WhenAll(tasks);
        foreach (var c in perShellChecks) checks.Merge(c);
    }

    private static async Task DispatcherSettings(Checks checks, string workspace)
    {
        var dispatcher = new ProductionToolDispatcher(workspace) { FumoSettingsProvider = () => new FumoSettings(CommandTimeoutSeconds: 1) };
        var sleep = OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Cmd) is not null
            ? JsonSerializer.Serialize(new { command = "ping -n 6 127.0.0.1 >nul", shell = CommandShells.Cmd })
            : JsonSerializer.Serialize(new { command = "sleep 5", shell = CommandShells.Sh });
        var timedOut = await dispatcher.DispatchAsync(new PureToolCall("t1", "run_command", sleep));
        checks.Check(!timedOut.Success && timedOut.Content.Contains("超过 1 秒"), "未指定 timeout_seconds 时使用设置中的默认超时");

        var bad = await dispatcher.DispatchAsync(new PureToolCall("t2", "run_command",
            JsonSerializer.Serialize(new { command = "echo x", shell = "no-such-shell" })));
        checks.Check(!bad.Success && bad.Content.Contains("不支持的 shell"), "run_command 的 shell 参数不认识时如实报错");

        var schema = ProductionToolDispatcher.GetBuiltinToolDefinitions().Single(d => d.Name == "run_command").ParametersJsonSchema;
        checks.Check(schema.Contains("\"shell\"", StringComparison.Ordinal) &&
                     schema.Contains("普通命令请直接省略", StringComparison.Ordinal),
            "run_command 声明可选 shell 参数并在 timeout_seconds 上明确引导常规命令省略");

        var lockedDispatcher = new ProductionToolDispatcher(workspace)
        {
            FumoSettingsProvider = () => new FumoSettings(CommandTimeoutSeconds: 30, AllowCommandTimeoutOverride: false)
        };
        var lockedRunCmdDesc = lockedDispatcher.DescribeTool("run_command");
        checks.Check(lockedRunCmdDesc is not null &&
                     !lockedRunCmdDesc.Definition.ParametersJsonSchema.Contains("\"timeout_seconds\"", StringComparison.Ordinal),
            "AllowCommandTimeoutOverride=false 时从 run_command Schema 隐藏 timeout_seconds");
        var blockedOverride = await lockedDispatcher.DispatchAsync(new PureToolCall("t3", "run_command",
            JsonSerializer.Serialize(new { command = "echo x", timeout_seconds = 5 })));
        checks.Check(!blockedOverride.Success && blockedOverride.Content.Contains("timeout_seconds", StringComparison.Ordinal),
            "AllowCommandTimeoutOverride=false 时拒绝传入 timeout_seconds");
        var overMax = await dispatcher.DispatchAsync(new PureToolCall("t4", "run_command",
            JsonSerializer.Serialize(new { command = "echo x", timeout_seconds = FumoSettings.MaxCommandTimeoutSeconds + 1 })));
        checks.Check(!overMax.Success && overMax.Content.Contains("1–3600", StringComparison.Ordinal),
            "run_command 拒绝超过 3600 秒的 timeout_seconds 而非静默截断");
    }

    private static void PromptGuidance(Checks checks)
    {
        if (!OperatingSystem.IsWindows()) return;
        var pwsh = CommandShells.Resolve(CommandShells.Pwsh, out _);
        if (pwsh is null) { Console.WriteLine("SKIP pwsh 提示：本机未安装"); }
        else
        {
            var text = CommandShellPrompt.BuildGuidance(pwsh);
            checks.Check(text.Contains("PowerShell 7") && text.Contains("$env:NAME") && !text.Contains("不要使用 ';'"),
                "pwsh 提示给出 PowerShell 语法，而非 cmd 规则");
        }
        var cmd = CommandShells.Resolve(CommandShells.Cmd, out _)!;
        checks.Check(CommandShellPrompt.BuildGuidance(cmd).Contains("'&&' 或 '&'"), "cmd 提示保留 cmd 串联规则");
        checks.Check(CommandShellPrompt.BuildGuidance(null).Contains("没有可用的命令解释器"), "无解释器时提示如实说明");
    }

    private static async Task OutputSpillBehaviorAsync(Checks checks, string workspace)
    {
        var spillDir = Directory.CreateDirectory(Path.Combine(workspace, "spills")).FullName;

        // 1) StreamingAnsiStripper + CommandStreamCapture 单元测试：跨分块 ANSI、跨分块代理对、超限惰性落盘与取消清理
        using (var capture = new CommandStreamCapture(headLimit: 64, tailLimit: 64, "stdout", spillDir, maxSpillBytes: 4096))
        {
            // 故意把 CSI 序列 \x1B[31m 和 OSC 序列 \x1B]0;title\x07 以及代理对 😀 劈开在两次 Append 之间（含流式溢出后）
            capture.Append("HEAD_\x1B[3");
            capture.Append("1mRED\x1B[0m\x1B]0;tit");
            capture.Append("le\x07_\uD83D");
            capture.Append("\uDE00_");
            capture.Append(new string('A', 60));
            capture.Append("MIDDLE_NEEDLE_777_\uD83D");
            capture.Append("\uDE80_");
            capture.Append(new string('Z', 80));
            var stream = capture.Finish(keepSpill: true);
            checks.Check(stream.Dropped && stream.Spill is { } spillInfo && File.Exists(spillInfo.Path),
                "CommandStreamCapture 超出 Head+Tail 时惰性落盘");
            var disk = await File.ReadAllTextAsync(stream.Spill!.Value.Path, Encoding.UTF8);
            checks.Check(!disk.Contains('\x1B') && !disk.Contains('\uFFFD') &&
                         disk.Contains("HEAD_RED_😀_", StringComparison.Ordinal) &&
                         disk.Contains("MIDDLE_NEEDLE_777_🚀_", StringComparison.Ordinal),
                "流式暂存文件干净剥离跨块 ANSI、无损编码跨块代理对并保留中间全文");
            checks.Check(!stream.Head.Contains('\x1B') && !stream.Tail.Contains('\x1B'),
                "Head/Tail 内存快照入口即剥离 ANSI");
        }

        // 未调用 Finish(keepSpill: true) 即释放时（模拟用户取消），自动删除临时暂存文件
        var beforeCancelFiles = Directory.GetFiles(spillDir).Length;
        using (var cancelled = new CommandStreamCapture(headLimit: 32, tailLimit: 32, "stdout", spillDir))
        {
            cancelled.Append(new string('X', 200));
            checks.Check(Directory.GetFiles(spillDir).Length > beforeCancelFiles, "超限时在运行中已打开暂存文件");
        }
        checks.Equal(beforeCancelFiles, Directory.GetFiles(spillDir).Length, "取消/释放未保留的采集器会自动删除孤儿暂存文件");

        // 2) TTL 清理：25h 旧 cmd-*.log 被删，新鲜 cmd-*.log 与无关文件保留
        var pruneDir = Directory.CreateDirectory(Path.Combine(workspace, "prune-spills")).FullName;
        var oldSpill = Path.Combine(pruneDir, "cmd-20260101-000000-aaaaaaaa-stdout.log");
        var freshSpill = Path.Combine(pruneDir, "cmd-20261228-000000-bbbbbbbb-stdout.log");
        var unrelated = Path.Combine(pruneDir, "keep-me.txt");
        await File.WriteAllTextAsync(oldSpill, "old");
        await File.WriteAllTextAsync(freshSpill, "fresh");
        await File.WriteAllTextAsync(unrelated, "keep");
        var nowUtc = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(oldSpill, nowUtc.AddHours(-25));
        File.SetLastWriteTimeUtc(freshSpill, nowUtc.AddMinutes(-5));
        File.SetLastWriteTimeUtc(unrelated, nowUtc.AddHours(-48));
        CommandOutputSpillStore.PruneDirectory(pruneDir, nowUtc);
        checks.Check(!File.Exists(oldSpill) && File.Exists(freshSpill) && File.Exists(unrelated),
            "PruneDirectory 只清理超时 cmd-*.log，保留新鲜暂存与无关文件");

        // 3) 端到端 run_command：小输出零落盘、50KB 二阶落盘、>90KB 流式落盘 + grep_search/read_file 联动 + ManagedWorkspaceRoot 只读放行 + 磁盘上限截断
        var e2eShell = CommandShells.Resolve(null, out _);
        if (e2eShell is null)
        {
            Console.WriteLine("SKIP 端到端 run_command 溢出落盘验证：无可用解释器");
            return;
        }

        var ws = Directory.CreateDirectory(Path.Combine(workspace, "spill-ws")).FullName;
        var smallSpillDir = Directory.CreateDirectory(Path.Combine(workspace, "e2e-spills-small")).FullName;
        var medSpillDir = Directory.CreateDirectory(Path.Combine(workspace, "e2e-spills-med")).FullName;
        var bigSpillDir = Directory.CreateDirectory(Path.Combine(workspace, "e2e-spills-big")).FullName;
        var capSpillDir = Directory.CreateDirectory(Path.Combine(workspace, "cap-spills")).FullName;
        var secData = Directory.CreateDirectory(Path.Combine(workspace, "sec-data")).FullName;
        var secStore = new SecurityPolicyStore(secData);
        secStore.Update(_ => new SecuritySettings
        {
            Enabled = true,
            FileRules = [new FileSecurityRule("**", Read: SecurityAction.Deny, Write: SecurityAction.Deny, Delete: SecurityAction.Deny)],
        });
        var evaluator = new SecurityPolicyEvaluator(secStore, ws) { ManagedWorkspaceRoot = ws };

        var smallDispatcher = new ProductionToolDispatcher(ws)
        {
            FumoSettingsProvider = () => new FumoSettings(Shell: e2eShell.Kind.Id),
            CommandOutputSpillDirectory = smallSpillDir,
            SecurityEvaluator = evaluator,
        };
        var medDispatcher = new ProductionToolDispatcher(ws)
        {
            FumoSettingsProvider = () => new FumoSettings(Shell: e2eShell.Kind.Id),
            CommandOutputSpillDirectory = medSpillDir,
            SecurityEvaluator = evaluator,
        };
        var bigDispatcher = new ProductionToolDispatcher(ws)
        {
            FumoSettingsProvider = () => new FumoSettings(Shell: e2eShell.Kind.Id),
            CommandOutputSpillDirectory = bigSpillDir,
            SecurityEvaluator = evaluator,
        };
        var cappedDispatcher = new ProductionToolDispatcher(ws)
        {
            FumoSettingsProvider = () => new FumoSettings(Shell: e2eShell.Kind.Id),
            CommandOutputSpillDirectory = capSpillDir,
            CommandOutputMaxSpillBytes = 4096,
        };

        string BuildEmitCommand(int prefixLines, string needle, int suffixLines, bool withAnsi)
        {
            if (e2eShell.Kind.Family == CommandShellFamily.PowerShell)
            {
                var ansi = withAnsi ? "$([char]27)[31m" : "";
                var reset = withAnsi ? "$([char]27)[0m" : "";
                return $"1..{prefixLines} | ForEach-Object {{ \"PRE-$_-0123456789abcdefghijklmnopqrstuvwxyz0123456789\" }}; " +
                       $"Write-Output \"{ansi}{needle}{reset}\"; " +
                       $"1..{suffixLines} | ForEach-Object {{ \"SUF-$_-0123456789abcdefghijklmnopqrstuvwxyz0123456789\" }}";
            }
            if (e2eShell.Kind.Family == CommandShellFamily.Cmd)
            {
                return $"for /L %i in (1,1,{prefixLines}) do @echo PRE-%i-0123456789abcdefghijklmnopqrstuvwxyz0123456789 & " +
                       $"echo {needle} & " +
                       $"for /L %i in (1,1,{suffixLines}) do @echo SUF-%i-0123456789abcdefghijklmnopqrstuvwxyz0123456789";
            }
            return $"i=1; while [ $i -le {prefixLines} ]; do echo \"PRE-$i-0123456789abcdefghijklmnopqrstuvwxyz0123456789\"; i=$((i+1)); done; " +
                   $"echo \"{needle}\"; " +
                   $"i=1; while [ $i -le {suffixLines} ]; do echo \"SUF-$i-0123456789abcdefghijklmnopqrstuvwxyz0123456789\"; i=$((i+1)); done";
        }

        // Launch all 4 independent e2e shell commands concurrently.
        var smallCmd = e2eShell.Kind.Family == CommandShellFamily.PowerShell ? "Write-Output 'tiny-ok'" : "echo tiny-ok";
        var smallTask = smallDispatcher.DispatchAsync(new PureToolCall("sp-small", "run_command", JsonSerializer.Serialize(new { command = smallCmd })));
        var medTask = medDispatcher.DispatchAsync(new PureToolCall("sp-med", "run_command",
            JsonSerializer.Serialize(new { command = BuildEmitCommand(320, "MID_52KB_SECRET_NEEDLE", 620, withAnsi: false) })));
        var bigTask = bigDispatcher.DispatchAsync(new PureToolCall("sp-big", "run_command",
            JsonSerializer.Serialize(new { command = BuildEmitCommand(820, "DEEP_90KB_ANSI_ERROR_42", 820, withAnsi: true) })));
        var capTask = cappedDispatcher.DispatchAsync(new PureToolCall("sp-cap", "run_command",
            JsonSerializer.Serialize(new { command = BuildEmitCommand(800, "中文日志边界测试", 800, withAnsi: false) })));
        await Task.WhenAll(smallTask, medTask, bigTask, capTask);

        // 3a. 小输出：不创建任何暂存文件
        var smallRes = await smallTask;
        checks.Check(smallRes.Success && smallRes.Content.Contains("tiny-ok") && Directory.GetFiles(smallSpillDir).Length == 0,
            "小输出 run_command 零磁盘写入、不产生暂存文件");

        // 3b. 中等超限（~52KB，40KB < size <= 64KB；头保留 1/3 约 13.6KB、尾保留 2/3 约 27.3KB，故将针放在约 18KB 处确保落入折叠区）
        var medRes = await medTask;
        var medPathMatch = Regex.Match(medRes.Content, @"完整输出已暂存至\s+(?<path>[^\s，\]]+\.log)");
        checks.Check(medRes.Success && medPathMatch.Success && !medRes.Content.Contains("MID_52KB_SECRET_NEEDLE", StringComparison.Ordinal),
            "52KB 中等超限输出触发二阶折叠落盘并在折叠行附暂存路径");
        if (medPathMatch.Success)
        {
            var medPath = medPathMatch.Groups["path"].Value;
            checks.Check(File.Exists(medPath), "52KB 暂存文件真实落盘");
            checks.Equal(SecurityAction.Allow, evaluator.FileAction(medPath, "read"),
                "受管工作树 + 严格读拒规则下仍放行本会话自身暂存日志的只读访问");
            checks.Equal(SecurityAction.Deny, evaluator.FileAction(medPath, "write"),
                "暂存日志绝不放行写入权限");

            // 同目录下非本会话登记的无关文件仍被严格拒绝
            var foreign = Path.Combine(medSpillDir, "foreign-other-session.log");
            await File.WriteAllTextAsync(foreign, "secret");
            checks.Equal(SecurityAction.Deny, evaluator.FileAction(foreign, "read"),
                "非本会话登记的同目录无关文件仍受受管工作树拦截");

            var grepRes = await medDispatcher.DispatchAsync(new PureToolCall("sp-grep-med", "grep_search",
                JsonSerializer.Serialize(new { path = medPath, pattern = "MID_52KB_SECRET_NEEDLE" })));
            checks.Check(grepRes.Success && grepRes.Content.Contains("MID_52KB_SECRET_NEEDLE", StringComparison.Ordinal),
                "grep_search 可直接检索暂存日志找回被折叠的中间报错：" + grepRes.Content);

            var readRes = await medDispatcher.DispatchAsync(new PureToolCall("sp-read-med", "read_file",
                JsonSerializer.Serialize(new { path = medPath, offset = 315, limit = 15 })));
            checks.Check(readRes.Success && readRes.Content.Contains("MID_52KB_SECRET_NEEDLE", StringComparison.Ordinal),
                "read_file 可直接按行分页读取暂存日志：" + readRes.Content);

            var writeDenied = await medDispatcher.DispatchAsync(new PureToolCall("sp-write-med", "write_file",
                JsonSerializer.Serialize(new { path = medPath, content = "tamper" })));
            checks.Check(!writeDenied.Success, "write_file 篡改暂存日志被安全策略拒绝");
        }

        // 3c. 超大流式溢出（>90KB + ANSI）：流式落盘剥离 ANSI + grep_search 命中
        var bigRes = await bigTask;
        var bigPathMatch = Regex.Match(bigRes.Content, @"完整输出已暂存至\s+(?<path>[^\s，\]]+\.log)");
        checks.Check(bigRes.Success && bigPathMatch.Success &&
                     !bigRes.Content.Contains("DEEP_90KB_ANSI_ERROR_42", StringComparison.Ordinal) &&
                     !bigRes.Content.Contains('\x1B'),
            "90KB+ 含 ANSI 超大输出触发流式落盘且干净剥离 ANSI");
        if (bigPathMatch.Success)
        {
            var bigPath = bigPathMatch.Groups["path"].Value;
            var grepBig = await bigDispatcher.DispatchAsync(new PureToolCall("sp-grep-big", "grep_search",
                JsonSerializer.Serialize(new { path = bigPath, pattern = "DEEP_90KB_ANSI_ERROR_42" })));
            checks.Check(grepBig.Success && grepBig.Content.Contains("DEEP_90KB_ANSI_ERROR_42", StringComparison.Ordinal),
                "grep_search 直接命中流式暂存日志中原本带 ANSI 颜色的中间行");
        }

        // 3d. 单流磁盘上限硬截断：UTF-8 边界不撕裂 + 提示已达上限
        var capRes = await capTask;
        var capPathMatch = Regex.Match(capRes.Content, @"已暂存至\s+(?<path>[^\s（，\]]+\.log)");
        checks.Check(capRes.Success && capPathMatch.Success && capRes.Content.Contains("超出磁盘上限部分已丢弃", StringComparison.Ordinal),
            "超出单流暂存上限时明确提示截断且不拖垮命令：" + capRes.Content);
        if (capPathMatch.Success)
        {
            var capPath = capPathMatch.Groups["path"].Value;
            var capBytes = await File.ReadAllBytesAsync(capPath);
            checks.Check(capBytes.Length <= 4096, $"暂存文件大小严守 4096 字节上限（实际 {capBytes.Length}）");
            var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            var decoded = strictUtf8.GetString(capBytes);
            checks.Check(decoded.Length > 0, "磁盘上限截断不撕裂多字节 UTF-8 字符");
        }
    }

    private static async Task ShellFailureDiagnosticsAsync(Checks checks, string workspace)
    {
        var pwshKind = new CommandShellKind(CommandShells.Pwsh, "PowerShell 7", CommandShellFamily.PowerShell);
        var ps51Kind = new CommandShellKind(CommandShells.WindowsPowerShell, "Windows PowerShell 5.1", CommandShellFamily.PowerShell);
        var cmdKind = new CommandShellKind(CommandShells.Cmd, "命令提示符 (cmd.exe)", CommandShellFamily.Cmd);
        var bashKind = new CommandShellKind(CommandShells.Bash, "bash", CommandShellFamily.Posix);
        string[] winShells = [CommandShells.Pwsh, CommandShells.Cmd, CommandShells.GitBash];
        string[] noGitBash = [CommandShells.Pwsh, CommandShells.Cmd];

        // 0. 零误报护栏：退出码 0 永远返回 null；普通构建/测试失败（哪怕命令含 head/grep 字样）返回 null
        checks.Check(CommandShellDiagnostics.Diagnose(pwshKind, "grep foo", "", "The term 'grep' is not recognized", 0, winShells) is null,
            "ExitCode=0 时绝不输出诊断提示（成功 0 Token 税）");
        checks.Check(CommandShellDiagnostics.Diagnose(pwshKind, "dotnet test --filter head", "", "Failed! - Failed: 1, Passed: 10", 1, winShells) is null,
            "普通业务失败命令即便含 head/grep 关键字也不误报");

        // 1. PowerShell：Unix 命令未识别（中英文）+ 行内环境变量 + < 重定向 / <<EOF + 5.1 && + 别名参数冲突 + 缺 & 调用符
        var psGrep = CommandShellDiagnostics.Diagnose(pwshKind, "grep -rn foo .", "",
            "grep: The term 'grep' is not recognized as a name of a cmdlet, function, script file, or executable program.", 1, winShells);
        checks.Check(psGrep is not null && psGrep.Contains("grep_search") && psGrep.Contains("git-bash"),
            "pwsh 识别英文 grep 未找到并按本机可用 Shell 推荐 git-bash");

        var psHeadCn = CommandShellDiagnostics.Diagnose(pwshKind, "head -n 20 a.txt", "",
            "head : 无法将“head”项识别为 cmdlet、函数、脚本文件或可运行程序的名称。", 1, noGitBash);
        checks.Check(psHeadCn is not null && psHeadCn.Contains("Select-Object -First") && !psHeadCn.Contains("git-bash"),
            "pwsh 识别中文 head 未找到，且本机无 git-bash 时不瞎推");

        var psEnv = CommandShellDiagnostics.Diagnose(pwshKind, "NODE_ENV=production npm test", "",
            "NODE_ENV=production: The term 'NODE_ENV=production' is not recognized as a name of a cmdlet.", 1, winShells);
        checks.Check(psEnv is not null && psEnv.Contains("$env:NAME='VALUE'"),
            "pwsh 识别 Bash 行内环境变量赋值错误");

        var psHeredoc = CommandShellDiagnostics.Diagnose(pwshKind, "cat << 'EOF'\nhi\nEOF", "",
            "ParserError: The '<' operator is reserved for future use.", 1, winShells);
        checks.Check(psHeredoc is not null && psHeredoc.Contains("heredoc") && psHeredoc.Contains("@'"),
            "pwsh 识别 <<EOF heredoc 报错");

        var ps51Chain = CommandShellDiagnostics.Diagnose(ps51Kind, "echo a && echo b", "",
            "标记“&&”不是此版本中的有效语句分隔符。", 1, winShells);
        checks.Check(ps51Chain is not null && ps51Chain.Contains("5.1") && ps51Chain.Contains("pwsh"),
            "Windows PowerShell 5.1 识别中文 && 分隔符报错并提示切 pwsh");

        var psRmAlias = CommandShellDiagnostics.Diagnose(pwshKind, "rm -rf ./tmp", "",
            "Remove-Item: A parameter cannot be found that matches parameter name 'rf'.", 1, winShells);
        checks.Check(psRmAlias is not null && psRmAlias.Contains("Remove-Item -Recurse -Force"),
            "pwsh 识别 rm -rf 别名参数冲突");

        var psLsAlias = CommandShellDiagnostics.Diagnose(pwshKind, "ls -la", "",
            "Get-ChildItem : 找不到与参数名称“la”匹配的参数。", 1, winShells);
        checks.Check(psLsAlias is not null && psLsAlias.Contains("list_dir"),
            "pwsh 识别中文 ls -la 别名参数冲突");

        var psQuoteCall = CommandShellDiagnostics.Diagnose(pwshKind, "\"C:\\Program Files\\Tool\\app.exe\" --version", "",
            "ParserError: Unexpected token '--version' in expression or statement.", 1, winShells);
        checks.Check(psQuoteCall is not null && psQuoteCall.Contains("& "),
            "pwsh 识别带引号路径漏写 & 调用运算符");

        // 2. cmd.exe：Unix 命令（中英文）+ 行内环境变量 + 分号串联
        var cmdLs = CommandShellDiagnostics.Diagnose(cmdKind, "ls", "",
            "'ls' 不是内部或外部命令，也不是可运行的程序或批处理文件。", 1, winShells);
        checks.Check(cmdLs is not null && cmdLs.Contains("dir") && cmdLs.Contains("list_dir"),
            "cmd 识别中文 ls 未找到");

        var cmdEnv = CommandShellDiagnostics.Diagnose(cmdKind, "FOO=1 echo hi", "",
            "'FOO=1' is not recognized as an internal or external command,", 1, winShells);
        checks.Check(cmdEnv is not null && cmdEnv.Contains("set \"NAME=VALUE\""),
            "cmd 识别行内环境变量赋值错误");

        var cmdSemi = CommandShellDiagnostics.Diagnose(cmdKind, "echo a; echo b", "",
            "'echo a;' is not recognized as an internal or external command", 1, winShells);
        checks.Check(cmdSemi is not null && cmdSemi.Contains("&&"),
            "cmd 识别分号串联错误");

        // 3. POSIX：PowerShell cmdlet / $env: 错配
        var posixCmdlet = CommandShellDiagnostics.Diagnose(bashKind, "Get-ChildItem -Force", "",
            "bash: line 1: Get-ChildItem: command not found", 127, [CommandShells.Bash, CommandShells.Pwsh]);
        checks.Check(posixCmdlet is not null && posixCmdlet.Contains("POSIX") && posixCmdlet.Contains("pwsh"),
            "POSIX 识别 PowerShell cmdlet 错配");

        var posixEnv = CommandShellDiagnostics.Diagnose(bashKind, "$env:FOO=1", "",
            "bash: line 1: :FOO=1: command not found", 127, [CommandShells.Bash]);
        checks.Check(posixEnv is not null && posixEnv.Contains("$NAME"),
            "POSIX 识别 PowerShell $env: 语法错配");

        // 4. 真实端到端 run_command 验证（pwsh / cmd）并行触发
        var ws = Directory.CreateDirectory(Path.Combine(workspace, "diag-ws")).FullName;
        var hasPwsh = CommandShells.FindExecutable(CommandShells.Pwsh) is not null;
        var hasWinCmd = OperatingSystem.IsWindows() && CommandShells.FindExecutable(CommandShells.Cmd) is not null;

        ProductionToolDispatcher MakeDiagDispatcher(string shellId) =>
            new(ws) { FumoSettingsProvider = () => new FumoSettings(Shell: shellId) };

        var badEnvTask = hasPwsh
            ? MakeDiagDispatcher(CommandShells.Pwsh).DispatchAsync(new PureToolCall("diag-ps-env", "run_command",
                JsonSerializer.Serialize(new { command = "FUMO_TEST_ENV=1 echo hi" })))
            : null;
        var badRmTask = hasPwsh && OperatingSystem.IsWindows()
            ? MakeDiagDispatcher(CommandShells.Pwsh).DispatchAsync(new PureToolCall("diag-ps-rm", "run_command",
                JsonSerializer.Serialize(new { command = "rm -rf definitely_not_here_xyz" })))
            : null;
        var cleanOkTask = hasPwsh
            ? MakeDiagDispatcher(CommandShells.Pwsh).DispatchAsync(new PureToolCall("diag-ps-ok", "run_command",
                JsonSerializer.Serialize(new { command = "Write-Output 'grep head ok'" })))
            : null;
        var badCmdEnvTask = hasWinCmd
            ? MakeDiagDispatcher(CommandShells.Cmd).DispatchAsync(new PureToolCall("diag-cmd-env", "run_command",
                JsonSerializer.Serialize(new { command = "FUMO_TEST_ENV=1 echo hi" })))
            : null;

        await Task.WhenAll(
            badEnvTask ?? Task.CompletedTask,
            badRmTask ?? Task.CompletedTask,
            cleanOkTask ?? Task.CompletedTask,
            badCmdEnvTask ?? Task.CompletedTask);

        if (badEnvTask is not null)
        {
            var badEnv = await badEnvTask;
            checks.Check(badEnv.Success && badEnv.ExitCode != 0 && badEnv.Content.Contains("[Shell 提示]") &&
                         badEnv.Content.Contains("$env:NAME='VALUE'"),
                "端到端 pwsh 跑 NAME=VALUE 失败时自动附带 1 行 [Shell 提示]：" + badEnv.Content);
        }
        if (badRmTask is not null)
        {
            // 仅 Windows pwsh 将 rm 设为 Remove-Item 别名；Linux/macOS pwsh 会直接调用 /bin/rm 并返回 0。
            var badRm = await badRmTask;
            checks.Check(badRm.Success && badRm.ExitCode != 0 && badRm.Content.Contains("[Shell 提示]") &&
                         badRm.Content.Contains("Remove-Item -Recurse -Force"),
                "端到端 pwsh 跑 rm -rf 失败时自动附带 Remove-Item 提示：" + badRm.Content);
        }
        if (cleanOkTask is not null)
        {
            var cleanOk = await cleanOkTask;
            checks.Check(cleanOk.Success && cleanOk.ExitCode == 0 && !cleanOk.Content.Contains("[Shell 提示]"),
                "端到端 pwsh 成功执行不附带任何 [Shell 提示]");
        }
        if (badCmdEnvTask is not null)
        {
            var badCmdEnv = await badCmdEnvTask;
            checks.Check(badCmdEnv.Success && badCmdEnv.ExitCode != 0 && badCmdEnv.Content.Contains("[Shell 提示]") &&
                         badCmdEnv.Content.Contains("set \"NAME=VALUE\""),
                "端到端 cmd 跑 NAME=VALUE 失败时自动附带 [Shell 提示]：" + badCmdEnv.Content);
        }
    }

    private static async Task CustomShellBackendsAsync(Checks checks, string workspace)
    {
        var customDir = Directory.CreateDirectory(Path.Combine(workspace, "custom-shell")).FullName;

        // 1. 规格校验：阻止与内建/auto 冲突、非法别名、缺少占位符、非法扩展名等脏配置
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("pwsh", "srbk")], CommandShells.ReservedIds),
            "自定义 shell ID 不可与内建 pwsh 冲突");
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("auto", "srbk")], CommandShells.ReservedIds),
            "自定义 shell ID 不可使用保留词 auto");
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("shirobako", "srbk", Aliases: ["cmd"])], CommandShells.ReservedIds),
            "自定义 shell 别名不可与内建 shell 冲突");
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("shirobako", "srbk", Aliases: ["srbk"]), new CustomShellSpec("other", "other", Aliases: ["srbk"])], CommandShells.ReservedIds),
            "不同自定义 shell 之间不可别名冲突");
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("shirobako", "srbk", CommandArgs: ["-c", "no-placeholder"])], CommandShells.ReservedIds),
            "commandArgs 缺少 {command} 占位符时拒绝");
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("shirobako", "srbk", AlwaysUseTempFile: true)], CommandShells.ReservedIds),
            "alwaysUseTempFile=true 但未配 fileArgs 时拒绝");
        checks.Throws<ArgumentException>(() => CustomShellSpec.ValidateAndNormalize(
            [new CustomShellSpec("shirobako", "srbk", ScriptExtension: "../evil")], CommandShells.ReservedIds),
            "非法脚本扩展名被拒绝");

        // 2. 构造可真实运行的伪 Shirobako 后端（Windows 用 pwsh/cmd，Unix 用 sh）
        string wrapperExe;
        string[] inlineArgs;
        string[] fileArgs;
        string[] profileArgs;
        string[] noProfileArgs;
        if (OperatingSystem.IsWindows())
        {
            // 用 .cmd 批处理包装器同时验证 Windows .cmd shim 的自动转发与退出码/UTF-8/环境变量透传
            wrapperExe = Path.Combine(customDir, "srbk.cmd");
            File.WriteAllText(wrapperExe, """
                @echo off
                setlocal enabledelayedexpansion
                set MODE=none
                set PROFILE_TAG=unset
                :loop
                if "%~1"=="" goto done
                if "%~1"=="--login" (set PROFILE_TAG=profile& shift & goto loop)
                if "%~1"=="--no-profile" (set PROFILE_TAG=noprofile& shift & goto loop)
                if "%~1"=="-c" (set MODE=inline& set PAYLOAD=%~2& shift & shift & goto loop)
                if "%~1"=="-f" (set MODE=file& set SCRIPT_PATH=%~2& shift & shift & goto loop)
                shift
                goto loop
                :done
                if "%MODE%"=="file" (
                    for %%F in ("%SCRIPT_PATH%") do echo SRBK_FILE:%PROFILE_TAG%:%%~xF:!SRBK_TAG!
                    type "%SCRIPT_PATH%"
                    exit /b 0
                )
                if "%PAYLOAD%"=="fail-9" (
                    echo SRBK_ERR:%PROFILE_TAG% 1>&2
                    exit /b 9
                )
                echo SRBK_INLINE:%PROFILE_TAG%:!SRBK_TAG!:%PAYLOAD%
                exit /b 0
                """, new UTF8Encoding(false));
            inlineArgs = ["-c", "{command}"];
            fileArgs = ["-f", "{script}"];
            profileArgs = ["--login"];
            noProfileArgs = ["--no-profile"];
        }
        else
        {
            wrapperExe = Path.Combine(customDir, "srbk.sh");
            File.WriteAllText(wrapperExe, """
                #!/bin/sh
                PROFILE_TAG=unset
                MODE=none
                while [ $# -gt 0 ]; do
                  case "$1" in
                    --login) PROFILE_TAG=profile; shift ;;
                    --no-profile) PROFILE_TAG=noprofile; shift ;;
                    -c) MODE=inline; PAYLOAD="$2"; shift 2 ;;
                    -f) MODE=file; SCRIPT_PATH="$2"; shift 2 ;;
                    *) shift ;;
                  esac
                done
                if [ "$MODE" = "file" ]; then
                  EXT=".${SCRIPT_PATH##*.}"
                  echo "SRBK_FILE:${PROFILE_TAG}:${EXT}:${SRBK_TAG}"
                  cat "$SCRIPT_PATH"
                  exit 0
                fi
                if [ "$PAYLOAD" = "fail-9" ]; then
                  echo "SRBK_ERR:${PROFILE_TAG}" >&2
                  exit 9
                fi
                echo "SRBK_INLINE:${PROFILE_TAG}:${SRBK_TAG}:${PAYLOAD}"
                exit 0
                """, new UTF8Encoding(false));
            File.SetUnixFileMode(wrapperExe,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            inlineArgs = ["-c", "{command}"];
            fileArgs = ["-f", "{script}"];
            profileArgs = ["--login"];
            noProfileArgs = ["--no-profile"];
        }

        var shirobako = new CustomShellSpec(
            Id: "shirobako",
            Executable: wrapperExe,
            DisplayName: "Shirobako",
            Aliases: ["srbk", "sb"],
            Family: CustomShellSpec.FamilyPowerShell,
            CommandArgs: inlineArgs,
            FileArgs: fileArgs,
            ProfileArgs: profileArgs,
            NoProfileArgs: noProfileArgs,
            ScriptExtension: ".sb",
            MaxInlineChars: 64,
            PromptHint: "Shirobako 为 pwsh 风味语言：管道传结构化对象，变量以 $name 表示。",
            Environment: new Dictionary<string, string> { ["SRBK_TAG"] = "srbk-v1" });

        // 3. AppSettingsStore 写盘与结构等价性往返
        var dataLayout = new AppDataLayout(Path.Combine(customDir, "data"));
        var settingsStore = new AppSettingsStore(dataLayout);
        var expectedFumo = new FumoSettings(Shell: "shirobako", CustomShells: [shirobako]);
        settingsStore.Update(s => s with { Fumo = expectedFumo });
        var reloadedFumo = new AppSettingsStore(dataLayout).Current.Fumo;
        checks.Equal(expectedFumo, reloadedFumo, "含 CustomShells 的 FumoSettings 落盘往返与结构相等成立");

        // 4. 别名查找、动态 Schema 枚举与按需手册提示
        IReadOnlyList<CustomShellSpec> customList = [shirobako];
        checks.Equal("shirobako", CommandShells.Find("sb", customList)?.Id, "别名 sb 解析到规范 ID shirobako");
        checks.Equal("shirobako", CommandShells.Find("SRBK", customList)?.Id, "别名大小写不敏感解析到 shirobako");
        var resolvedAlias = CommandShells.Resolve("sb", out var resolveErr, customList);
        checks.Check(resolvedAlias is not null && resolveErr is null && resolvedAlias.CustomSpec?.Id == "shirobako",
            "Resolve(sb) 返回带 CustomSpec 的 ResolvedCommandShell");

        var dispatcher = new ProductionToolDispatcher(customDir)
        {
            FumoSettingsProvider = () => new FumoSettings(Shell: "shirobako", LoadShellProfile: false, CustomShells: customList)
        };
        var rcDesc = dispatcher.DescribeTool("run_command")!;
        var rcContract = ToolContractRuntime.ParseContract(rcDesc.Definition.ParametersJsonSchema);
        checks.Check(rcContract.Properties["shell"].EnumValues is { } enums &&
                     enums.Contains("shirobako") && enums.Contains("srbk") && enums.Contains("sb"),
            "run_command Schema 的 shell 枚举动态包含自定义 shell 规范 ID 与全部别名");

        var guide = rcDesc.Prompt?.BuildGuide?.Invoke(new PromptGuideContext("run_command", customDir, false, new HashSet<string>(), ModelGrant.Defaults, ApprovalLevel.Full, false)) ?? "";
        checks.Check(guide.Contains("Shirobako") && guide.Contains("管道传结构化对象"),
            "run_command 按需手册自动渲染自定义 shell 的 PromptHint");

        // 5. 端到端通过别名 sb 执行内联命令、退出码透传、profile 切换、超长自动落盘 .sb 临时脚本与清理
        var inlineRes = await dispatcher.DispatchAsync(new PureToolCall("sb-inline", "run_command",
            JsonSerializer.Serialize(new { command = "hello_shirobako", shell = "sb" })));
        checks.Check(inlineRes.Success && inlineRes.ExitCode == 0 &&
                     inlineRes.Content.Contains("SRBK_INLINE:noprofile:srbk-v1:hello_shirobako", StringComparison.Ordinal),
            "经由别名 sb 成功执行内联命令并透传 NoProfileArgs 与自定义环境变量：" + inlineRes.Content);

        var failRes = await dispatcher.DispatchAsync(new PureToolCall("sb-fail", "run_command",
            JsonSerializer.Serialize(new { command = "fail-9", shell = "srbk" })));
        checks.Check(failRes.Success && failRes.ExitCode == 9 &&
                     failRes.Content.Contains("SRBK_ERR:noprofile", StringComparison.Ordinal) &&
                     !failRes.Content.Contains("[Shell 提示]", StringComparison.Ordinal),
            "自定义 shell 非零退出码精准透传且不产生微软 PowerShell 误报诊断：" + failRes.Content);

        var profileDispatcher = new ProductionToolDispatcher(customDir)
        {
            FumoSettingsProvider = () => new FumoSettings(Shell: "shirobako", LoadShellProfile: true, CustomShells: customList)
        };
        var profRes = await profileDispatcher.DispatchAsync(new PureToolCall("sb-prof", "run_command",
            JsonSerializer.Serialize(new { command = "with_prof" })));
        checks.Check(profRes.Success && profRes.ExitCode == 0 &&
                     profRes.Content.Contains("SRBK_INLINE:profile:srbk-v1:with_prof", StringComparison.Ordinal),
            "LoadShellProfile=true 时改传 ProfileArgs：" + profRes.Content);

        // 超过 MaxInlineChars(64) 自动切换为临时 .sb 脚本执行并在结束后清理临时文件
        var longScript = "LINE_ONE_" + new string('X', 80) + "_END";
        var tempRes = await dispatcher.DispatchAsync(new PureToolCall("sb-long", "run_command",
            JsonSerializer.Serialize(new { command = longScript, shell = "shirobako" })));
        checks.Check(tempRes.Success && tempRes.ExitCode == 0 &&
                     tempRes.Content.Contains("SRBK_FILE:noprofile:.sb:srbk-v1", StringComparison.Ordinal) &&
                     tempRes.Content.Contains(longScript, StringComparison.Ordinal),
            "超过 MaxInlineChars 自动落盘 .sb 临时脚本并通过 FileArgs 执行：" + tempRes.Content);

        // 6. 并行调度器隔离：未配置自定义 shell 的调度器绝不可见其他调度器的私有自定义后端
        var isolatedDispatcher = new ProductionToolDispatcher(customDir)
        {
            FumoSettingsProvider = () => new FumoSettings()
        };
        var isolatedRes = await isolatedDispatcher.DispatchAsync(new PureToolCall("sb-isolated", "run_command",
            JsonSerializer.Serialize(new { command = "hi", shell = "shirobako" })));
        checks.Check(!isolatedRes.Success && isolatedRes.Content.Contains("不支持的 shell", StringComparison.Ordinal),
            "不同 FumoSettingsProvider 的调度器之间自定义 shell 完全隔离");
    }
}
