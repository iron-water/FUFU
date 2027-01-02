using Fumo.Coding;
using Fumo.Kernel;
using Fumo.Kernel.Services;
using Fumo.Security;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Fumo.Kernel.Diagnostics;
using Fumo.Shell;
namespace Fumo;

public sealed partial class ProductionToolDispatcher
{
    private const int CommandOutputTotalChars = 40 * 1024;
    private const int CommandStdoutBaseChars = 30 * 1024;
    private const int CommandStderrBaseChars = 10 * 1024;

    internal override FumoSettings CommandSettings => FumoSettingsProvider?.Invoke() ?? FumoRuntimeSettings.Current;

    internal static TimeSpan? ResolveDefaultCommandTimeout(PureToolCall call, FumoSettings? settings) =>
        CommandTimeout(call, settings ?? FumoRuntimeSettings.Current);

    internal override PureToolResult? ResolveCommandDirectory(PureToolCall call, string? relativeCwd, out string workingDirectory)
    {
        if (_execution.Value is { } slot)
        {
            workingDirectory = slot.Root;
            if (relativeCwd == null) return null;
            if (Path.IsPathRooted(relativeCwd)) return new(call.Id, false, "请使用相对路径指定命令工作目录。");
            var resolved = Security.CommandDirectoryGrants.AuthorizeStart(null, call, slot.Root, relativeCwd, out var error);
            if (resolved == null) return new(call.Id, false, error);
            WorkspaceFiles.NoLinksBelow(slot.Root, resolved);
            workingDirectory = resolved;
            return null;
        }
        workingDirectory = _workspaceRoot;
        var route = CommandExecutionRoute;
        if (route?.RequiresProvider == true && relativeCwd is not null && OperatingSystem.IsWindows() &&
            ((Path.IsPathRooted(relativeCwd) && !Path.IsPathFullyQualified(relativeCwd)) ||
             relativeCwd.StartsWith('/') || relativeCwd.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
             relativeCwd.StartsWith("\\\\.\\", StringComparison.Ordinal)))
            return ProviderFailure(call, "cwdOutsideMapping", "The working directory must be a canonical host path in the bound view.");
        if (relativeCwd is not null)
        {
            // 工作区外的起始目录须已授权到本会话或由审批绑定到这次调用；此处是启动前的最后复核。
            var resolved = Security.CommandDirectoryGrants.AuthorizeStart(SecurityEvaluator?.CommandDirectories, call,
                _workspaceRoot, relativeCwd, out var cwdError);
            if (resolved is null) return route?.RequiresProvider == true
                ? ProviderFailure(call, "cwdOutsideMapping", cwdError)
                : new PureToolResult(call.Id, false, cwdError);
            workingDirectory = resolved;
        }
        return null;
    }

    internal override async Task<PureToolResult> RunValidatedCommandAsync(PureToolCall call, CodingCommand request,
        string? relativeCwd, FumoSettings fumo, JsonElement arguments, CancellationToken ct)
    {
        var (_, cmd, workingDirectory, timeoutSeconds, requestedShell) = request;
        var route = CommandExecutionRoute;
        var commandTarget = CommandTarget;
        if (commandTarget is { ConfigurationError: not null })
            return ProviderFailure(call, "targetInvalid", commandTarget.ConfigurationError);
        // 面向人类的意图描述：审批弹窗与审计展示它，而不是原始命令。缺席不影响执行。
        string? description = null;
        if (arguments.TryGetProperty("description", out var descElem) && descElem.ValueKind == JsonValueKind.String)
            description = descElem.GetString();

        var escalate = Security.CommandPrefixGrants.IsEscalateRequested(arguments);
        string? justification = null;
        if (arguments.TryGetProperty("justification", out var justElem) && justElem.ValueKind == JsonValueKind.String)
            justification = justElem.GetString();

        var explicitTimeout = arguments.TryGetProperty("timeout_seconds", out var timeoutElem) &&
                              timeoutElem.ValueKind == JsonValueKind.Number;
        var configuredDefaultTimeout = Math.Clamp(fumo.CommandTimeoutSeconds, 1, FumoSettings.MaxCommandTimeoutSeconds);

        if (route?.RequiresProvider == true && commandTarget?.IsChrixLinux == true)
            return ProviderFailure(call, "targetConflict", "The bound provider and the host Linux target require different workspaces.");
        if (route?.RequiresProvider == true)
            return await RunSessionCommandAsync(route, call, cmd, requestedShell, relativeCwd, workingDirectory,
                timeoutSeconds, explicitTimeout, configuredDefaultTimeout, ct).ConfigureAwait(false);
        try { route?.VerifyLocal(); }
        catch (SessionExecutionException error) { return ProviderFailure(call, error.Reason, error.Message); }

        if (commandTarget?.IsChrixLinux == true)
            return await RunChrixTaskCommandAsync(commandTarget, call, cmd, requestedShell, relativeCwd,
                timeoutSeconds, ct).ConfigureAwait(false);
        var shell = CommandShells.Resolve(requestedShell ?? fumo.Shell, out var shellError, fumo.CustomShells);
        if (shell is null) return new PureToolResult(call.Id, false, $"无法启动命令解释器：{shellError}");

        string? tempScript;
        ProcessStartInfo psi;
        try
        {
            var slot = _execution.Value;
            (psi, tempScript) = CommandShells.CreateStartInfo(shell, slot?.MapInput(cmd) ?? cmd, workingDirectory,
                new CommandShellLaunchOptions(fumo.LoadShellProfile, slot?.EnvironmentWithPorts(ProcessEnvironment) ?? ProcessEnvironment));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PureToolResult(call.Id, false, $"无法准备命令脚本：{ex.Message}");
        }
        try
        {
            return await RunShellProcessAsync(call, psi, cmd, shell, workingDirectory, timeoutSeconds,
                explicitTimeout, configuredDefaultTimeout, description, escalate, justification, ct).ConfigureAwait(false);
        }
        finally
        {
            if (tempScript is not null)
            {
                try { File.Delete(tempScript); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public Fumo.Kernel.Services.KernelServices? CommandServices { get; init; }
    public Func<PureToolCall, ISandboxExecutionService?>? WriteIsolation { get; init; }
    public WorkspaceService.WorkspaceExecutionRoute? CommandExecutionRoute { get; init; }
    /// <summary>Host-owned explicit command target; null or host keeps the original host path unchanged.</summary>
    public CommandTargetRoute? CommandTarget { get; init; }
    public string? CommandExecutionSessionId { get; init; }
    public Func<PureToolCall, bool>? RequiresWriteIsolation { get; init; }
    public Func<PureToolCall, Action>? CaptureExecutionPolicy { get; init; }
    public Action<PureToolCall, SessionExecutionAudit>? SessionExecutionAudit { get; init; }
    /// <summary>覆写命令超大输出溢出目录；null 时使用系统私有临时目录。</summary>
    public string? CommandOutputSpillDirectory { get; init; }
    /// <summary>覆写单流溢出磁盘上限字节数；null 时使用默认 16 MiB。</summary>
    public long? CommandOutputMaxSpillBytes { get; init; }

    private async Task<PureToolResult> RunChrixTaskCommandAsync(CommandTargetRoute target, PureToolCall call, string command,
        string? requestedShell, string? relativeCwd, int timeoutSeconds, CancellationToken ct)
    {
        if (WorkspacePowerShellBatch.OwnsExecution(call, _workspaceRoot))
            return ProviderFailure(call, "hostBatchUnsupported", "This batch requires a real host Windows Job.");
        if (RequiresWriteIsolation?.Invoke(call) == true || RequiresWriteIsolation is null && WriteIsolation is not null)
            return ProviderFailure(call, "isolationUnsupported", "This provider cannot attest host write isolation.");
        Action? verifyPolicy = null;
        try
        {
            verifyPolicy = CaptureExecutionPolicy?.Invoke(call);
            verifyPolicy?.Invoke();
        }
        catch (SessionExecutionException error) { return ProviderFailure(call, error.Reason, error.Message); }
        var invocation = new CommandTargetInvocation
        {
            WorkspaceRoot = _execution.Value?.Root ?? _workspaceRoot,
            RelativeCwd = relativeCwd,
            Command = command,
            RequestedShell = requestedShell,
            TimeoutSeconds = timeoutSeconds,
            Environment = ProcessEnvironment,
        };
        CommandTargetOutcome outcome;
        try { outcome = await target.ExecuteAsync(invocation, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        { return ProviderFailure(call, "providerUnavailable", "The Chrix task target failed."); }
        if (!outcome.Success)
            return new PureToolResult(call.Id, false, $"[{outcome.ErrorCode ?? "taskFailed"}] {Head(outcome.ErrorMessage ?? "Chrix task execution failed.", 512)}");
        try { verifyPolicy?.Invoke(); }
        catch (SessionExecutionException error) { return ProviderFailure(call, error.Reason, error.Message); }
        var content = new StringBuilder();
        content.Append("ExitCode: ").Append(outcome.ExitCode).Append("\nSTDOUT:\n").Append(outcome.Output).Append("\nSTDERR:\n");
        if (outcome.Truncated) content.Append("\n... [Chrix task.exec output truncated] ...\n");
        content.Append("[chrix-linux executionId=").Append(outcome.ExecutionId).Append(" inputDigest=").Append(outcome.InputDigest)
            .Append(" taskId=").Append(outcome.TaskId).Append(" runtime=").Append(outcome.Runtime).Append("]");
        return new PureToolResult(call.Id, true, content.ToString()) { ExitCode = outcome.ExitCode };
    }

    private Task<PureToolResult> RunShellProcessAsync(PureToolCall call, ProcessStartInfo psi, string cmd,
        ResolvedCommandShell shell, string workingDirectory, int timeoutSeconds,
        bool explicitTimeout, int configuredDefaultTimeout,
        string? description, bool escalate, string? justification, CancellationToken ct)
    {
        ISandboxExecutionService? isolated;
        try
        {
            CommandExecutionRoute?.VerifyLocal();
            isolated = WriteIsolation?.Invoke(call);
            if (OperatingSystem.IsWindows() && isolated is WindowsWriteSandbox sandbox && _execution.Value is { } execution)
                isolated = sandbox.ForSlot(execution);
        }
        catch (SessionExecutionException error)
        {
            return Task.FromResult(ProviderFailure(call, error.Reason, error.Message));
        }
        catch (PlatformNotSupportedException) when (!OperatingSystem.IsWindows())
        {
            return Task.FromResult(new PureToolResult(
                call.Id,
                false,
                "错误：Linux 3.0 暂不支持写入隔离（fumo.write-isolation 仅支持 Windows）。" +
                "为防止静默跳过沙箱保护，本次未执行命令；请先运行 `fufucode settings set fumo.write-isolation false` 关闭写入隔离后再重试。"));
        }
        if (isolated is not null)
            return Isolated();
        if (CommandServices is { } registry && registry.Get<ISandboxExecutionService>() is not null)
            return registry.Call<ISandboxExecutionService, PureToolResult>((provider, token) => new(
                RunProcessAsync(provider.StartAsync, call, psi, cmd, shell, workingDirectory, timeoutSeconds,
                    explicitTimeout, configuredDefaultTimeout, description, escalate, justification, token)), ct).AsTask();
        return RunProcessAsync(LocalCommandProcess.Start, call, psi, cmd, shell, workingDirectory, timeoutSeconds,
            explicitTimeout, configuredDefaultTimeout, description, escalate, justification, ct);

        async Task<PureToolResult> Isolated()
        {
            var result = await RunProcessAsync(isolated.StartAsync, call, psi, cmd, shell, workingDirectory, timeoutSeconds,
                explicitTimeout, configuredDefaultTimeout, description, escalate, justification, ct).ConfigureAwait(false);
            return result with { Content = "[此命令在写入隔离下执行]\n" + result.Content };
        }
    }

    private async Task<PureToolResult> RunProcessAsync(Func<ProcessStartInfo, CancellationToken, ValueTask<ICommandProcess>> launch,
        PureToolCall call, ProcessStartInfo psi, string cmd,
        ResolvedCommandShell shell, string workingDirectory, int timeoutSeconds,
        bool explicitTimeout, int configuredDefaultTimeout,
        string? description, bool escalate, string? justification, CancellationToken ct)
    {
        var scheduledDeadline = InvocationDeadline.Active;
        scheduledDeadline?.SetDefault(TimeSpan.FromSeconds(timeoutSeconds));
        using var timeoutCts = scheduledDeadline is null ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        using var span = PerfTracer.Step("tool.process", "tool", "run_command");
        span.Tag("command", cmd);
        if (Head(description ?? string.Empty, 120) is { Length: > 0 } intent) span.Tag("description", intent);
        if (escalate) span.Tag("escalate", true);
        if (Head(justification ?? string.Empty, 120) is { Length: > 0 } why) span.Tag("justification", why);
        span.Tag("shell", shell.Kind.Id);
        span.Tag("cwd", _execution.Value?.Redact(workingDirectory) ?? workingDirectory);
        span.Tag("timeoutSeconds", timeoutSeconds);

        var startedAt = Stopwatch.GetTimestamp();
        ICommandProcess process;
        try
        {
            process = await launch(psi, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (scheduledDeadline?.IsTimedOut == true || timeoutCts.IsCancellationRequested)
        {
            span.Tag("exitCode", -1);
            span.Tag("timedOut", true);
            span.Fail("timeout");
            var reason = scheduledDeadline?.WasOverridden == true
                ? "命令在启动阶段超时，已中止。"
                : $"命令在启动阶段超时（超过 {timeoutSeconds} 秒），已中止。" + FormatShortTimeoutHint(explicitTimeout, timeoutSeconds, configuredDefaultTimeout);
            return new PureToolResult(call.Id, false, reason + "\nExitCode: aborted\nSTDOUT:\n\nSTDERR:");
        }
        catch (OperationCanceledException) { span.Cancel(); throw; }
        catch (Exception ex)
        {
            span.Fail(ex.GetType().Name);
            return new PureToolResult(call.Id, false, $"进程启动失败：{ex.Message}");
        }
        using var owned = process;
        try
        {
            HostExecutionAudit?.Invoke(call, "process-started", process.Id);
            WorkspacePowerShellBatch.OnProcessStarted(call, process, workingDirectory, linkedCts.Token);
        }
        catch
        {
            if (!process.HasExited) process.Kill();
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        span.Tag("startMs", (long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);

        // 有界读取：入口剥离 ANSI 并保留头尾各 32KB；一旦超限则在丢弃前惰性镜像到私有临时文件，避免丢失中间关键报错。
        var maxSpillBytes = CommandOutputMaxSpillBytes ?? CommandOutputSpillStore.DefaultMaxSpillBytes;
        using var stdoutCapture = new CommandStreamCapture(CommandOutputHeadChars, CommandOutputTailChars, "stdout", CommandOutputSpillDirectory, maxSpillBytes);
        using var stderrCapture = new CommandStreamCapture(CommandOutputHeadChars, CommandOutputTailChars, "stderr", CommandOutputSpillDirectory, maxSpillBytes);
        var stdoutTask = PumpStreamAsync(process.StandardOutput, stdoutCapture, linkedCts.Token);
        var stderrTask = PumpStreamAsync(process.StandardError, stderrCapture, linkedCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill();
                    await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception terminationError)
                {
                    throw new IOException("MANAGED_PROCESS_TERMINATION_UNKNOWN: process tree termination was not confirmed.", terminationError);
                }
                timedOut = true;
            }
        }

        // 根进程退出后不能让仍持有 stdout 的后代把排空管道卡住；先终止 Job 中剩余进程。
        if (process.HasExited && process is IJobProcess or LocalCommandProcess) process.Kill();
        if (process.HasExited) HostExecutionAudit?.Invoke(call, "process-exited", process.Id);

        // 区分"调度器 InvocationDeadline 超时"与"父回合/用户取消"：
        // 在 KernelScheduler 下 ct 链接了 deadline.Token，若直接看 ct.IsCancellationRequested
        // 会抛出 OperationCanceledException 并丢弃已捕获的部分输出与索引失效。
        var deadlineTimedOut = scheduledDeadline?.IsTimedOut == true;
        if (ct.IsCancellationRequested && !deadlineTimedOut) { span.Cancel(); throw new OperationCanceledException(ct); }
        if (deadlineTimedOut || timeoutCts.IsCancellationRequested) timedOut = true;

        await SafeAwaitAsync(stdoutTask).ConfigureAwait(false);
        await SafeAwaitAsync(stderrTask).ConfigureAwait(false);
        var stdout = stdoutCapture.Finish(keepSpill: true);
        var stderr = stderrCapture.Finish(keepSpill: true);

        span.Tag("exitCode", timedOut ? -1 : process.ExitCode);
        span.Tag("timedOut", timedOut);
        span.Tag("stdoutBytes", stdout.TotalChars);
        span.Tag("stderrBytes", stderr.TotalChars);
        span.Tag("dropped", stdout.Dropped || stderr.Dropped);
        // 性能页只带一个有界头部（tag 上限 256 字符），完整输出仍在工具结果里。
        if (Head(stdout.Head, 220) is { Length: > 0 } stdoutHead) span.Tag("stdoutHead", stdoutHead);
        if (Head(stderr.Head, 220) is { Length: > 0 } stderrHead) span.Tag("stderrHead", stderrHead);
        if (timedOut) span.Fail("timeout");
        else if (process.ExitCode != 0) span.Tag("ok", false);

        if (timedOut)
        {
            var partial = BuildCapturedCommandOutput(-1, stdout, stderr, timedOut: true,
                CommandOutputSpillDirectory, maxSpillBytes, out var timeoutSpills);
            RegisterAllowedSpills(timeoutSpills);
            var headline = scheduledDeadline?.WasOverridden == true
                ? "命令执行超时已被强行终止。"
                : $"命令执行超时（超过 {timeoutSeconds} 秒）已被强行终止。" + FormatShortTimeoutHint(explicitTimeout, timeoutSeconds, configuredDefaultTimeout);
            return new PureToolResult(call.Id, false, headline + "\n" + partial);
        }

        // 进程已启动并运行到退出：非零退出码属于命令自身返回语义，不把 run_command 标记为工具失败。
        var output = BuildCapturedCommandOutput(process.ExitCode, stdout, stderr, timedOut: false,
            CommandOutputSpillDirectory, maxSpillBytes, out var spillPaths);
        RegisterAllowedSpills(spillPaths);
        output = AppendShellDiagnosticIfNeeded(output, shell.Kind, cmd, stdout, stderr, process.ExitCode);
        return new PureToolResult(call.Id, true, output) { ExitCode = process.ExitCode };
    }

    private const int CommandOutputHeadChars = 32 * 1024;
    private const int CommandOutputTailChars = 32 * 1024;

    private void RegisterAllowedSpills(IReadOnlyList<string> spillPaths)
    {
        if (SecurityEvaluator is not { } evaluator || spillPaths.Count == 0) return;
        foreach (var path in spillPaths)
            evaluator.AllowReadOnlySpillFile(path);
    }

    private static string AppendShellDiagnosticIfNeeded(
        string output,
        CommandShellKind? shellKind,
        string command,
        CommandCapturedStream stdout,
        CommandCapturedStream stderr,
        int exitCode)
    {
        if (exitCode == 0 || shellKind is null) return output;
        var stdoutSample = stdout.Head.Length > 0 && stdout.Tail.Length > 0
            ? stdout.Head + "\n" + stdout.Tail
            : stdout.Head.Length > 0 ? stdout.Head : stdout.Tail;
        var stderrSample = stderr.Head.Length > 0 && stderr.Tail.Length > 0
            ? stderr.Head + "\n" + stderr.Tail
            : stderr.Head.Length > 0 ? stderr.Head : stderr.Tail;
        var hint = CommandShellDiagnostics.Diagnose(shellKind, command, stdoutSample, stderrSample, exitCode);
        return string.IsNullOrWhiteSpace(hint) ? output : output + "\n[Shell 提示] " + hint;
    }

    private static string FormatShortTimeoutHint(bool explicitTimeout, int timeoutSeconds, int configuredDefaultTimeout) =>
        explicitTimeout && timeoutSeconds < configuredDefaultTimeout
            ? $"（提示：本次显式指定了较短超时 {timeoutSeconds} 秒；省略 timeout_seconds 时默认即为 {configuredDefaultTimeout} 秒，普通或构建/测试命令请直接省略）"
            : string.Empty;

    private static string Head(string value, int limit) =>
        value.Length <= limit ? value : value[..SafeSliceLength(value, limit)];

    internal readonly record struct CapturedOutput(string Head, string Tail, bool Dropped, long TotalChars);

    private async Task PumpStreamAsync(StreamReader reader, CommandStreamCapture capture, CancellationToken ct)
    {
        var buffer = new char[8192];
        var execution = _execution.Value;
        string pending = "";
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0) break;
                if (execution == null) { capture.Append(buffer.AsSpan(0, read)); continue; }
                // A physical path can straddle two pipe reads. Redact before writing to a spill file or trace.
                pending = execution.Redact(string.Concat(pending.AsSpan(), buffer.AsSpan(0, read)));
                if (pending.Length <= execution.PathOverlap) continue;
                var count = SafeSliceLength(pending, pending.Length - execution.PathOverlap);
                capture.Append(pending.AsSpan(0, count));
                pending = pending[count..];
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        finally { if (pending.Length != 0) capture.Append(pending); }
    }

    private static async Task SafeAwaitAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch { }
    }

    private static readonly System.Text.RegularExpressions.Regex AnsiEscapeRegex = new(
        @"\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B\[[0-?]*[ -/]*[@-~]|\x1B[@-Z\\-_]|\x9B[0-?]*[ -/]*[@-~]",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static string StripAnsi(string text) =>
        string.IsNullOrEmpty(text) ? text : AnsiEscapeRegex.Replace(text, string.Empty);

    internal static string BuildCommandOutput(int exitCode, CapturedOutput stdout, CapturedOutput stderr) =>
        BuildCapturedCommandOutput(exitCode,
            new CommandCapturedStream(stdout.Head, stdout.Tail, stdout.Dropped, stdout.TotalChars, null),
            new CommandCapturedStream(stderr.Head, stderr.Tail, stderr.Dropped, stderr.TotalChars, null),
            timedOut: false,
            spillDirectory: null,
            maxSpillBytes: 0,
            out _);

    internal static string BuildTimedOutCommandOutput(CapturedOutput stdout, CapturedOutput stderr) =>
        BuildCapturedCommandOutput(-1,
            new CommandCapturedStream(stdout.Head, stdout.Tail, stdout.Dropped, stdout.TotalChars, null),
            new CommandCapturedStream(stderr.Head, stderr.Tail, stderr.Dropped, stderr.TotalChars, null),
            timedOut: true,
            spillDirectory: null,
            maxSpillBytes: 0,
            out _);

    private static CommandCapturedStream StripCapturedAnsi(CommandCapturedStream raw)
    {
        var cleanHead = StripAnsi(raw.Head);
        var cleanTail = StripAnsi(raw.Tail);
        if (ReferenceEquals(cleanHead, raw.Head) && ReferenceEquals(cleanTail, raw.Tail))
            return raw;
        var removed = (raw.Head.Length - cleanHead.Length) + (raw.Tail.Length - cleanTail.Length);
        var total = raw.Dropped
            ? Math.Max((long)cleanHead.Length + cleanTail.Length + 1, raw.TotalChars - removed)
            : (long)cleanHead.Length + cleanTail.Length;
        return new CommandCapturedStream(cleanHead, cleanTail, raw.Dropped, total, raw.Spill);
    }

    private static string BuildCapturedCommandOutput(
        int exitCode,
        CommandCapturedStream stdout,
        CommandCapturedStream stderr,
        bool timedOut,
        string? spillDirectory,
        long maxSpillBytes,
        out IReadOnlyList<string> spillPaths)
    {
        // 先剥离 ANSI 转义序列再分配 40KB 输出预算与裁剪，避免彩色日志的转义码吞掉有效字符额度。
        stdout = StripCapturedAnsi(stdout);
        stderr = StripCapturedAnsi(stderr);

        // 动态共享 40KB 输出池：另一条流为空或很短时，把富余预算让给真正有输出的流（如 stderr 编译报错）。
        var stdOutNeed = (int)Math.Min(stdout.TotalChars, CommandOutputTotalChars);
        var stdErrNeed = (int)Math.Min(stderr.TotalChars, CommandOutputTotalChars);
        int outBudget;
        int errBudget;
        if (stdOutNeed + stdErrNeed <= CommandOutputTotalChars)
        {
            outBudget = CommandOutputTotalChars;
            errBudget = CommandOutputTotalChars;
        }
        else if (stdErrNeed <= CommandStderrBaseChars)
        {
            errBudget = stdErrNeed;
            outBudget = CommandOutputTotalChars - errBudget;
        }
        else if (stdOutNeed <= CommandStdoutBaseChars)
        {
            outBudget = stdOutNeed;
            errBudget = CommandOutputTotalChars - outBudget;
        }
        else
        {
            outBudget = CommandStdoutBaseChars;
            errBudget = CommandStderrBaseChars;
        }

        var collectedSpills = new List<string>(2);
        var outSpill = EnsureSpillIfFolded(stdout, outBudget, "stdout", spillDirectory, maxSpillBytes);
        if (outSpill is { } os) collectedSpills.Add(os.Path);
        var errSpill = EnsureSpillIfFolded(stderr, errBudget, "stderr", spillDirectory, maxSpillBytes);
        if (errSpill is { } es) collectedSpills.Add(es.Path);
        spillPaths = collectedSpills;

        var outText = FormatStreamOutput(stdout with { Spill = outSpill }, outBudget);
        var errText = FormatStreamOutput(stderr with { Spill = errSpill }, errBudget);
        var code = timedOut
            ? "aborted"
            : exitCode < 0
                ? $"{exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture)} (0x{unchecked((uint)exitCode):X8})"
                : exitCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return $"ExitCode: {code}\nSTDOUT:\n{outText}\nSTDERR:\n{errText}".Trim();
    }

    private static CommandOutputSpillInfo? EnsureSpillIfFolded(
        CommandCapturedStream stream,
        int budget,
        string streamLabel,
        string? spillDirectory,
        long maxSpillBytes)
    {
        if (stream.Spill is { } existing) return existing;
        // maxSpillBytes <= 0 用于纯内存格式化调用（如静态 BuildCommandOutput 单测），不触碰磁盘。
        if (maxSpillBytes <= 0) return null;
        if (stream.TotalChars <= budget) return null;
        // 40KB–64KB 区间：流式阶段未丢弃，完整文本仍在 Head + Tail 中，折叠时二阶惰性落盘。
        var fullText = stream.Head + stream.Tail;
        if (fullText.Length <= budget) return null;
        return CommandOutputSpillStore.TryWriteCompleteSpill(fullText, streamLabel, spillDirectory, maxSpillBytes);
    }

    /// <summary>把“头部 + 尾部”的有界快照格式化成与 <see cref="TruncateOutput"/> 相同形状的显示文本（头 1/3、尾 2/3，完全按字符预算填满而非按固定行数截断）。</summary>
    internal static string FormatCapturedOutput(CapturedOutput captured, int maxChars) =>
        FormatStreamOutput(new CommandCapturedStream(captured.Head, captured.Tail, captured.Dropped, captured.TotalChars, null), maxChars);

    private static string FormatStreamOutput(CommandCapturedStream captured, int maxChars)
    {
        // 未超出 head+tail 容量时，两段拼起来就是完整输出。
        if (captured.TotalChars <= captured.Head.Length + captured.Tail.Length)
            return TruncateStreamOutput(captured.Head + captured.Tail, maxChars, captured.Spill);

        var headBudget = Math.Max(1, maxChars / 3);
        var tailBudget = Math.Max(1, maxChars - headBudget);

        var head = new StringBuilder();
        var used = 0;
        var pos = 0;
        while (pos < captured.Head.Length)
        {
            var nl = captured.Head.IndexOf('\n', pos);
            var end = nl < 0 ? captured.Head.Length : nl;
            var lineLen = end - pos;
            if (used + lineLen + 1 > headBudget) break;
            head.Append(captured.Head, pos, lineLen).Append('\n');
            used += lineLen + 1;
            if (nl < 0) break;
            pos = nl + 1;
        }
        // 单行超长导致 0 行入选时退回安全字符切片，避免返回空白头。
        if (head.Length == 0 && captured.Head.Length > 0)
            head.Append(captured.Head, 0, SafeSliceLength(captured.Head, headBudget)).Append('\n');

        var tailSegments = new List<(int Start, int Length)>();
        used = 0;
        var tailEnd = captured.Tail.Length;
        if (tailEnd > 0 && captured.Tail[^1] == '\n') tailEnd--;
        var scanEnd = tailEnd;
        while (scanEnd > 0)
        {
            var prevNl = captured.Tail.LastIndexOf('\n', scanEnd - 1);
            var lineStart = prevNl < 0 ? 0 : prevNl + 1;
            var lineLen = scanEnd - lineStart;
            if (used + lineLen + 1 > tailBudget) break;
            tailSegments.Add((lineStart, lineLen));
            used += lineLen + 1;
            if (prevNl < 0) break;
            scanEnd = prevNl;
        }
        var tail = new StringBuilder(used);
        if (tailSegments.Count > 0)
        {
            for (var i = tailSegments.Count - 1; i >= 0; i--)
                tail.Append(captured.Tail, tailSegments[i].Start, tailSegments[i].Length).Append('\n');
        }
        else if (captured.Tail.Length > 0)
        {
            var start = SafeTailSliceStart(captured.Tail, Math.Max(0, captured.Tail.Length - tailBudget));
            tail.Append(captured.Tail, start, captured.Tail.Length - start).Append('\n');
        }

        // 统计实际未展示的全部字符数（含环形缓冲丢弃与头尾二次裁剪部分）。
        var shownChars = (long)head.Length + tail.Length;
        var omitted = Math.Max(0, captured.TotalChars - shownChars);
        var spillSuffix = CommandOutputSpillStore.BuildFoldSuffix(captured.Spill);
        return head + $"\n... [中间内容已折叠截断（总输出 {captured.TotalChars} 字符，折叠 {omitted} 字符）{spillSuffix}] ...\n\n" + tail;
    }

    internal static string TruncateOutput(string text, int maxChars) =>
        TruncateStreamOutput(text, maxChars, spill: null);

    private static string TruncateStreamOutput(string text, int maxChars, CommandOutputSpillInfo? spill)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars) return text;

        var headBudget = Math.Max(1, maxChars / 3);
        var tailBudget = Math.Max(1, maxChars - headBudget);
        var spillSuffix = CommandOutputSpillStore.BuildFoldSuffix(spill);

        // 纯字符预算驱动（头 1/3、尾 2/3，沿行边界贪心填满，不设固定行数上限）。
        var head = new StringBuilder();
        var used = 0;
        var headKept = 0;
        var headEndOffset = 0;
        var pos = 0;
        while (pos < text.Length)
        {
            var newline = text.IndexOf('\n', pos);
            var end = newline < 0 ? text.Length : newline;
            var lineLength = end - pos;
            if (used + lineLength + 1 > headBudget) break;
            head.Append(text, pos, lineLength).Append('\n');
            used += lineLength + 1;
            headKept++;
            headEndOffset = newline < 0 ? text.Length : newline + 1;
            if (newline < 0) break;
            pos = newline + 1;
        }

        var tailSegments = new List<(int Start, int Length)>();
        used = 0;
        var tailStartOffset = text.Length;
        var scanEnd = text.Length;
        if (scanEnd > headEndOffset && text[scanEnd - 1] == '\n') scanEnd--;
        while (scanEnd > headEndOffset)
        {
            var prevNl = scanEnd > 0 ? text.LastIndexOf('\n', scanEnd - 1) : -1;
            var lineStart = prevNl < 0 ? 0 : prevNl + 1;
            if (lineStart < headEndOffset) break;
            var lineLength = scanEnd - lineStart;
            if (used + lineLength + 1 > tailBudget) break;
            tailSegments.Add((lineStart, lineLength));
            used += lineLength + 1;
            tailStartOffset = lineStart;
            if (prevNl < 0 || prevNl < headEndOffset) break;
            scanEnd = prevNl;
        }

        // 单行超长导致头或尾都无法按整行切分时，退回代理对安全的字符头尾切片。
        if (headKept == 0 && tailSegments.Count == 0)
        {
            var headSlice = SafeSliceLength(text, headBudget);
            var tailSliceStart = SafeTailSliceStart(text, Math.Max(headSlice, text.Length - tailBudget));
            if (tailSliceStart <= headSlice)
                return text[..SafeSliceLength(text, maxChars)] + $"\n... [已截断，总长度 {text.Length} 字符{spillSuffix}] ...";
            var omittedChars = text.Length - headSlice - (text.Length - tailSliceStart);
            return text[..headSlice] +
                   $"\n... [中间 {omittedChars} 字符已折叠截断（总长度 {text.Length} 字符）{spillSuffix}] ...\n" +
                   text[tailSliceStart..];
        }

        if (head.Length == 0)
        {
            var headSlice = SafeSliceLength(text, Math.Min(headBudget, tailStartOffset));
            head.Append(text, 0, headSlice).Append('\n');
            headEndOffset = headSlice;
        }

        var tail = new StringBuilder(used);
        if (tailSegments.Count > 0)
        {
            for (var i = tailSegments.Count - 1; i >= 0; i--)
                tail.Append(text, tailSegments[i].Start, tailSegments[i].Length).Append('\n');
        }
        else
        {
            var start = SafeTailSliceStart(text, Math.Max(headEndOffset, text.Length - tailBudget));
            tailStartOffset = start;
            tail.Append(text, start, text.Length - start).Append('\n');
        }

        var omittedLines = 0;
        if (tailStartOffset > headEndOffset)
        {
            var mid = text.AsSpan(headEndOffset, tailStartOffset - headEndOffset);
            for (var i = 0; i < mid.Length; i++)
                if (mid[i] == '\n') omittedLines++;
            if (mid.Length > 0 && mid[^1] != '\n') omittedLines++;
        }
        if (omittedLines == 0 && tailStartOffset > headEndOffset)
            return head + $"\n... [中间 {tailStartOffset - headEndOffset} 字符已折叠截断（总输出 {text.Length} 字符）{spillSuffix}] ...\n\n" + tail;
        return head + $"\n... [中间 {omittedLines} 行已折叠截断（总输出 {text.Length} 字符）{spillSuffix}] ...\n\n" + tail;
    }

    private static int SafeTailSliceStart(string text, int start)
    {
        if (start <= 0) return 0;
        if (start >= text.Length) return text.Length;
        return char.IsLowSurrogate(text[start]) ? start + 1 : start;
    }
}
