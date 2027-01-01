using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Fumo.Coding;
using Fumo.Kernel;

namespace Amadeus.Host.Hands;

/// <summary>外部 fufucode 子进程调用结果。</summary>
public sealed record FuFuCodeInvocationResult(int ExitCode, string Stdout, string Stderr);

/// <summary>
/// 宿主给「手」装配的工具箱：
/// - 小事：Fumo.Coding 的 CodingToolDispatcher，仅开放 %LOCALAPPDATA%\Amadeus\workspace，不传 runCommand（禁用 shell）；
/// - 重活：fufucode 工具（project, task），仅允许配置里登记的项目，默认 permissionMode="plan"，
///   参数严格走 ProcessStartInfo.ArgumentList，任务前加 "--" 防止被当作选项。
/// </summary>
public sealed class HostHandToolkit : IPureToolDispatcher
{
    public const string FuFuCodeToolName = "fufucode";

    private readonly CodingToolDispatcher _workspaceTools;
    private readonly Dictionary<string, ProjectHandConfig> _projects;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<FuFuCodeInvocationResult>> _runner;
    private readonly string _fufucodeExecutable;

    public HostHandToolkit(
        string workspaceDir,
        IReadOnlyDictionary<string, ProjectHandConfig>? projects = null,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<FuFuCodeInvocationResult>>? runner = null,
        string fufucodeExecutable = "fufucode",
        bool allowWorkspaceShell = false,
        Func<CodingCommand, CancellationToken, Task<PureToolResult>>? shellRunner = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workspaceDir);
        Directory.CreateDirectory(workspaceDir);

        Func<CodingCommand, CancellationToken, Task<PureToolResult>>? effectiveShell = allowWorkspaceShell
            ? (shellRunner ?? RunWorkspaceShellAsync)
            : null;
        _workspaceTools = new CodingToolDispatcher(workspaceDir, runCommand: effectiveShell);
        _projects = new Dictionary<string, ProjectHandConfig>(StringComparer.OrdinalIgnoreCase);
        if (projects is not null)
        {
            foreach (var (name, cfg) in projects)
            {
                if (!string.IsNullOrWhiteSpace(name) && cfg is not null)
                    _projects[name.Trim()] = cfg;
            }
        }
        _fufucodeExecutable = string.IsNullOrWhiteSpace(fufucodeExecutable) ? "fufucode" : fufucodeExecutable.Trim();
        _runner = runner ?? RunProcessViaArgumentListAsync;
    }

    public static PureToolDefinition FuFuCodeToolDefinition { get; } = new(
        FuFuCodeToolName,
        "把重活交给指定项目里的 fufucode 处理。project 必须来自配置里允许的项目清单。",
        """{"type":"object","properties":{"project":{"type":"string","description":"配置中已登记的项目名"},"task":{"type":"string","description":"交给 fufucode 的完整任务说明"}},"required":["project","task"]}""");

    public IReadOnlyList<PureToolDefinition> GetToolDefinitions() =>
        [.. CodingToolDispatcher.GetBuiltinToolDefinitions(), FuFuCodeToolDefinition];

    public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        if (string.Equals(call.Name, FuFuCodeToolName, StringComparison.Ordinal))
            return DispatchFuFuCodeAsync(call, cancellationToken);

        return _workspaceTools.DispatchAsync(call, cancellationToken);
    }

    /// <summary>构造严格的参数数组（绝不拼字符串；任务前固定加 "--"）。</summary>
    public static IReadOnlyList<string> BuildFuFuCodeArguments(string projectPath, string permissionMode, string task)
    {
        var mode = string.IsNullOrWhiteSpace(permissionMode) ? "plan" : permissionMode.Trim();
        return
        [
            "--project",
            Path.GetFullPath(projectPath),
            "--permission-mode",
            mode,
            "--json",
            "--",
            task,
        ];
    }

    private async Task<PureToolResult> DispatchFuFuCodeAsync(PureToolCall call, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? projectName;
        string? task;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new PureToolResult(call.Id, false, "参数必须是 JSON 对象。");
            projectName = root.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()?.Trim() : null;
            task = root.TryGetProperty("task", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException ex)
        {
            return new PureToolResult(call.Id, false, $"参数 JSON 无效：{ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(projectName))
            return new PureToolResult(call.Id, false, "缺少必需参数 'project'。");
        if (string.IsNullOrWhiteSpace(task))
            return new PureToolResult(call.Id, false, "缺少必需参数 'task'。");

        if (!_projects.TryGetValue(projectName, out var projCfg))
        {
            var available = _projects.Count == 0
                ? "当前配置里没有开放任何项目。"
                : $"允许的项目：{string.Join("、", _projects.Keys.Order(StringComparer.OrdinalIgnoreCase))}。";
            return new PureToolResult(call.Id, false, $"项目「{projectName}」不在配置清单里，拒绝执行。{available}");
        }

        if (string.IsNullOrWhiteSpace(projCfg.Path))
            return new PureToolResult(call.Id, false, $"项目「{projectName}」未配置路径。");

        var args = BuildFuFuCodeArguments(projCfg.Path, projCfg.PermissionMode, task);
        try
        {
            var run = await _runner(_fufucodeExecutable, args, ct).ConfigureAwait(false);
            var output = !string.IsNullOrWhiteSpace(run.Stdout) ? run.Stdout.Trim() : run.Stderr.Trim();
            if (run.ExitCode == 0)
                return new PureToolResult(call.Id, true, string.IsNullOrEmpty(output) ? "（已完成，无输出）" : output) { ExitCode = 0 };

            return new PureToolResult(call.Id, false, $"fufucode 退出码 {run.ExitCode}：\n{output}") { ExitCode = run.ExitCode };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new PureToolResult(call.Id, false, $"调用 fufucode 失败：{ex.GetType().Name}: {ex.Message}");
        }
    }

    private static async Task<FuFuCodeInvocationResult> RunProcessViaArgumentListAsync(
        string executable,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动进程：{executable}");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return new FuFuCodeInvocationResult(proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static async Task<PureToolResult> RunWorkspaceShellAsync(CodingCommand cmd, CancellationToken ct)
    {
        var isWindows = OperatingSystem.IsWindows();
        var shellExe = !string.IsNullOrWhiteSpace(cmd.Shell)
            ? cmd.Shell.Trim()
            : (isWindows ? "pwsh" : "/bin/sh");
        var psi = new ProcessStartInfo(shellExe)
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(cmd.Cwd) ? Environment.CurrentDirectory : cmd.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (shellExe.EndsWith("cmd", StringComparison.OrdinalIgnoreCase) || shellExe.EndsWith("cmd.exe", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(cmd.Command);
        }
        else if (shellExe.Contains("pwsh", StringComparison.OrdinalIgnoreCase) || shellExe.Contains("powershell", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(cmd.Command);
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(cmd.Command);
        }

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 shell 进程：{shellExe}");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        var output = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : $"{stdout}\n[stderr]\n{stderr}".Trim();
        return new PureToolResult(cmd.Id, proc.ExitCode == 0, string.IsNullOrEmpty(output) ? "（无输出）" : output) { ExitCode = proc.ExitCode };
    }
}
