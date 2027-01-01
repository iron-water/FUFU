using Fumo.Kernel;
using System.Diagnostics;
using System.Text;

namespace Fumo.Shell;

/// <summary>命令解释器的语法家族：决定参数构造、退出码收集与给模型的语法提示。</summary>
public enum CommandShellFamily
{
    PowerShell,
    Cmd,
    Posix,
    Custom,
}

/// <summary>一种受支持的命令解释器（含内建与用户声明的自定义后端）。</summary>
public sealed record CommandShellKind(
    string Id,
    string DisplayName,
    CommandShellFamily Family,
    IReadOnlyList<string>? Aliases = null,
    bool IsCustom = false,
    string? PromptHint = null);

/// <summary>解析到真实可执行文件的解释器。<see cref="IsFallback"/> 表示默认解释器不可用而顺延到了后备项。</summary>
public sealed record ResolvedCommandShell(
    CommandShellKind Kind,
    string Executable,
    bool IsFallback,
    CustomShellSpec? CustomSpec = null);

/// <summary>
/// 启动一次非交互命令时的选项。<see cref="Environment"/> 非 null 时整份取代继承的进程环境
/// （会话宿主按会话固定打开它的客户端环境）；null 沿用当前进程环境。
/// </summary>
public sealed record CommandShellLaunchOptions(bool LoadProfile = false,
    IReadOnlyDictionary<string, string>? Environment = null);

/// <summary>
/// 非交互命令解释器（FUMO run_command 与终端插件共用）的唯一目录：
/// 内建预设 + 用户声明的自定义 Shell 后端（<c>fumo.customShells</c>），统一负责发现、解析可执行文件与构造进程参数。
/// </summary>
public static class CommandShells
{
    public const string Pwsh = "pwsh";
    public const string WindowsPowerShell = "powershell";
    public const string Cmd = "cmd";
    public const string GitBash = "git-bash";
    public const string Sh = "sh";
    public const string Bash = "bash";

    private static readonly CommandShellKind[] WindowsKinds =
    [
        new(Pwsh, "PowerShell 7", CommandShellFamily.PowerShell),
        new(WindowsPowerShell, "Windows PowerShell 5.1", CommandShellFamily.PowerShell),
        new(Cmd, "命令提示符 (cmd.exe)", CommandShellFamily.Cmd),
        new(GitBash, "Git Bash", CommandShellFamily.Posix),
    ];

    private static readonly CommandShellKind[] UnixKinds =
    [
        new(Sh, "sh", CommandShellFamily.Posix),
        new(Bash, "bash", CommandShellFamily.Posix),
        new(Pwsh, "PowerShell 7", CommandShellFamily.PowerShell),
    ];

    /// <summary>跨平台内建保留 ID 集合（自定义 Shell 不得与内建 ID 或 auto 同名）。</summary>
    public static IReadOnlySet<string> ReservedIds { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "auto", Pwsh, WindowsPowerShell, Cmd, GitBash, Sh, Bash
    };

    /// <summary>跨平台内建 Shell ID 顺序（供 run_command 工具 Schema 基线使用）。</summary>
    public static IReadOnlyList<string> BuiltInSchemaIds { get; } =
        [Pwsh, WindowsPowerShell, Cmd, GitBash, Sh, Bash];

    /// <summary>当前平台内建支持的解释器，按展示顺序排列。</summary>
    public static IReadOnlyList<CommandShellKind> BuiltInAll => OperatingSystem.IsWindows() ? WindowsKinds : UnixKinds;

    /// <summary>当前平台支持的全部解释器（内建 + 当前生效的自定义后端），按展示顺序排列。</summary>
    public static IReadOnlyList<CommandShellKind> All => GetAll(null);

    /// <summary>返回内建 + 指定自定义后端清單合并后的全部解释器；<paramref name="customShells"/> 为 null 时自动读取 <see cref="FumoRuntimeSettings.Current"/>。</summary>
    public static IReadOnlyList<CommandShellKind> GetAll(IReadOnlyList<CustomShellSpec>? customShells = null)
    {
        var specs = EffectiveCustomShells(customShells);
        if (specs is not { Count: > 0 }) return BuiltInAll;

        var builtIns = BuiltInAll;
        var list = new List<CommandShellKind>(builtIns.Count + specs.Count);
        list.AddRange(builtIns);
        var seen = new HashSet<string>(ReservedIds, StringComparer.OrdinalIgnoreCase);
        foreach (var spec in specs)
        {
            if (spec is null || !CustomShellSpec.IsValidShellToken(spec.Id) || !seen.Add(spec.Id)) continue;
            list.Add(ToKind(spec));
        }
        return list;
    }

    /// <summary>返回全部可用于 <c>run_command(shell=...)</c> Schema 枚举的标识（含跨平台内建与自定义后端的规范 ID 和别名）。</summary>
    public static IReadOnlyList<string> AllSelectableTokens(IReadOnlyList<CustomShellSpec>? customShells = null)
    {
        var specs = EffectiveCustomShells(customShells);
        if (specs is not { Count: > 0 }) return BuiltInSchemaIds;

        var result = new List<string>(BuiltInSchemaIds.Count + specs.Count * 2);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in BuiltInSchemaIds)
        {
            if (seen.Add(id)) result.Add(id);
        }
        foreach (var spec in specs)
        {
            if (spec is null || !CustomShellSpec.IsValidShellToken(spec.Id)) continue;
            if (seen.Add(spec.Id)) result.Add(spec.Id);
            if (spec.Aliases is { Count: > 0 })
            {
                foreach (var alias in spec.Aliases)
                {
                    if (CustomShellSpec.IsValidShellToken(alias) && seen.Add(alias))
                        result.Add(alias);
                }
            }
        }
        return result;
    }

    /// <summary>未显式设置时使用的解释器：Windows 为 PowerShell 7，Unix 优先 bash（缺失时回退 sh）。</summary>
    public static string DefaultId => OperatingSystem.IsWindows() ? Pwsh : Bash;

    /// <summary>默认解释器不存在时依次尝试的顺序（只用于“未显式设置”）。</summary>
    private static IEnumerable<string> DefaultChain =>
        OperatingSystem.IsWindows() ? [Pwsh, WindowsPowerShell, Cmd] : [Bash, Sh];

    public static CommandShellKind? Find(string? id, IReadOnlyList<CustomShellSpec>? customShells = null) =>
        TryFindInternal(id, customShells, out var kind, out _) ? kind : null;

    public static CustomShellSpec? FindCustomSpec(string? idOrAlias, IReadOnlyList<CustomShellSpec>? customShells = null) =>
        TryFindInternal(idOrAlias, customShells, out _, out var spec) ? spec : null;

    /// <summary>
    /// 解析要使用的解释器。<paramref name="preferredId"/> 为空时走默认链（pwsh → Windows PowerShell → cmd）；
    /// 显式指定时（支持自定义 Shell 的规范 ID 或任意别名）只用该解释器，不存在就返回 null 与原因，不悄悄换成别的。
    /// </summary>
    public static ResolvedCommandShell? Resolve(string? preferredId, out string? error,
        IReadOnlyList<CustomShellSpec>? customShells = null)
    {
        error = null;
        var specs = EffectiveCustomShells(customShells);
        if (!string.IsNullOrWhiteSpace(preferredId))
        {
            if (!TryFindInternal(preferredId, specs, out var explicitKind, out var customSpec))
            {
                error = $"不支持的 shell '{preferredId}'。可用：{string.Join("、", GetAll(specs).Select(FormatKindToken))}。";
                return null;
            }
            var explicitPath = customSpec is not null
                ? FindCustomExecutable(customSpec.Executable)
                : FindBuiltInExecutable(explicitKind!.Id);
            if (explicitPath is not null)
                return new ResolvedCommandShell(explicitKind!, explicitPath, IsFallback: false, CustomSpec: customSpec);
            error = customSpec is not null
                ? $"未找到自定义 shell {explicitKind!.DisplayName}（{explicitKind.Id}）的可执行文件：{customSpec.Executable}。"
                : $"未找到 {explicitKind!.DisplayName}（{explicitKind.Id}）。";
            return null;
        }

        foreach (var id in DefaultChain)
        {
            if (TryFindInternal(id, specs, out var kind, out _) && FindBuiltInExecutable(id) is { } path)
                return new ResolvedCommandShell(kind!, path, IsFallback: id != DefaultId);
        }
        error = "未找到任何可用的命令解释器。";
        return null;
    }

    /// <summary>当前机器上真实存在的解释器（设置页与 run_command 参数说明使用）。</summary>
    public static IReadOnlyList<ResolvedCommandShell> Available(IReadOnlyList<CustomShellSpec>? customShells = null)
    {
        var specs = EffectiveCustomShells(customShells);
        var result = new List<ResolvedCommandShell>();
        foreach (var kind in BuiltInAll)
        {
            if (FindBuiltInExecutable(kind.Id) is { } path)
                result.Add(new ResolvedCommandShell(kind, path, IsFallback: false));
        }
        if (specs is { Count: > 0 })
        {
            var seen = new HashSet<string>(ReservedIds, StringComparer.OrdinalIgnoreCase);
            foreach (var spec in specs)
            {
                if (spec is null || !CustomShellSpec.IsValidShellToken(spec.Id) || !seen.Add(spec.Id)) continue;
                if (FindCustomExecutable(spec.Executable) is { } path)
                    result.Add(new ResolvedCommandShell(ToKind(spec), path, IsFallback: false, CustomSpec: spec));
            }
        }
        return result;
    }

    /// <summary>该解释器可执行文件的绝对路径；不存在时返回 null（支持自定义 Shell ID 与别名）。</summary>
    public static string? FindExecutable(string id, IReadOnlyList<CustomShellSpec>? customShells = null)
    {
        if (!TryFindInternal(id, customShells, out var kind, out var customSpec)) return null;
        return customSpec is not null
            ? FindCustomExecutable(customSpec.Executable)
            : FindBuiltInExecutable(kind!.Id);
    }

    /// <summary>按自定义规格的 Executable 解析实际可执行文件路径（支持 ~、%VAR%、绝对路径与 PATH 查找）。</summary>
    public static string? FindCustomExecutable(string? rawExecutable)
    {
        if (string.IsNullOrWhiteSpace(rawExecutable)) return null;
        var expanded = ExpandExecutablePath(rawExecutable.Trim());
        if (string.IsNullOrWhiteSpace(expanded) || (OperatingSystem.IsWindows() && expanded.Contains('%')))
            return null;

        var hasSeparator = Path.IsPathRooted(expanded) ||
                           expanded.Contains(Path.DirectorySeparatorChar) ||
                           expanded.Contains(Path.AltDirectorySeparatorChar);
        if (hasSeparator)
        {
            return ProbeCandidateWithExtensions(expanded);
        }

        return SearchPathWithExtensions(expanded);
    }

    private static IReadOnlyList<CustomShellSpec>? EffectiveCustomShells(IReadOnlyList<CustomShellSpec>? explicitSpecs) =>
        explicitSpecs ?? FumoRuntimeSettings.Current.CustomShells;

    private static bool TryFindInternal(
        string? rawId,
        IReadOnlyList<CustomShellSpec>? customShells,
        out CommandShellKind? kind,
        out CustomShellSpec? customSpec)
    {
        kind = null;
        customSpec = null;
        if (string.IsNullOrWhiteSpace(rawId)) return false;
        var trimmed = rawId.Trim();

        foreach (var builtIn in BuiltInAll)
        {
            if (string.Equals(builtIn.Id, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                kind = builtIn;
                return true;
            }
        }

        var specs = EffectiveCustomShells(customShells);
        if (specs is not { Count: > 0 }) return false;

        foreach (var spec in specs)
        {
            if (spec is null || !CustomShellSpec.IsValidShellToken(spec.Id)) continue;
            if (ReservedIds.Contains(spec.Id)) continue;
            if (string.Equals(spec.Id, trimmed, StringComparison.OrdinalIgnoreCase) ||
                (spec.Aliases is { Count: > 0 } && spec.Aliases.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase))))
            {
                kind = ToKind(spec);
                customSpec = spec;
                return true;
            }
        }
        return false;
    }

    private static CommandShellKind ToKind(CustomShellSpec spec)
    {
        var family = spec.EffectiveFamily switch
        {
            CustomShellSpec.FamilyPowerShell => CommandShellFamily.PowerShell,
            CustomShellSpec.FamilyCmd => CommandShellFamily.Cmd,
            CustomShellSpec.FamilyPosix => CommandShellFamily.Posix,
            _ => CommandShellFamily.Custom,
        };
        return new CommandShellKind(
            spec.Id,
            spec.EffectiveDisplayName,
            family,
            Aliases: spec.Aliases,
            IsCustom: true,
            PromptHint: spec.PromptHint);
    }

    public static string FormatKindToken(CommandShellKind kind) =>
        kind.Aliases is { Count: > 0 }
            ? $"{kind.Id}({string.Join('/', kind.Aliases)})"
            : kind.Id;

    private static string? FindBuiltInExecutable(string id) =>
        OperatingSystem.IsWindows() ? FindWindowsExecutable(id) : FindUnixExecutable(id);

    private static string? FindWindowsExecutable(string id)
    {
        var system = Environment.SystemDirectory;
        switch (id)
        {
            case Cmd:
                return FirstExisting(Path.Combine(system, "cmd.exe"));
            case WindowsPowerShell:
                return FirstExisting(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"))
                       ?? SearchPath("powershell.exe");
            case Pwsh:
                return FirstExisting(
                           Expand(@"%ProgramFiles%\PowerShell\7\pwsh.exe"),
                           Expand(@"%LOCALAPPDATA%\Microsoft\PowerShell\7\pwsh.exe"),
                           Expand(@"%LOCALAPPDATA%\Programs\PowerShell\7\pwsh.exe"),
                           Expand(@"%ProgramFiles%\PowerShell\7-preview\pwsh.exe"))
                       ?? SearchPath("pwsh.exe");
            case GitBash:
                return FirstExisting(
                    Expand(@"%ProgramFiles%\Git\bin\bash.exe"),
                    Expand(@"%ProgramFiles(x86)%\Git\bin\bash.exe"),
                    Expand(@"%LOCALAPPDATA%\Programs\Git\bin\bash.exe"),
                    Expand(@"%USERPROFILE%\scoop\apps\git\current\bin\bash.exe"));
            default:
                return null;
        }
    }

    private static string? FindUnixExecutable(string id) => id switch
    {
        Sh => FirstExisting("/bin/sh") ?? SearchPath("sh"),
        Bash => FirstExisting("/bin/bash", "/usr/bin/bash") ?? SearchPath("bash"),
        Pwsh => SearchPath("pwsh") ?? FirstExisting("/usr/local/bin/pwsh", "/opt/microsoft/powershell/7/pwsh"),
        _ => null,
    };

    private static string Expand(string value) => Environment.ExpandEnvironmentVariables(value);

    private static string ExpandExecutablePath(string value)
    {
        var expanded = Expand(value);
        if (expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
                expanded = expanded.Length == 1 ? home : Path.Combine(home, expanded[2..]);
        }
        return expanded;
    }

    private static string? ProbeCandidateWithExtensions(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            if (PlatformFs.IsExecutableFile(full)) return full;
            if (OperatingSystem.IsWindows() && string.IsNullOrEmpty(Path.GetExtension(full)))
            {
                foreach (var ext in WindowsExecutableExtensions())
                {
                    var candidate = full + ext;
                    if (PlatformFs.IsExecutableFile(candidate)) return candidate;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        return null;
    }

    private static string? SearchPathWithExtensions(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        var hasExt = !string.IsNullOrEmpty(Path.GetExtension(fileName));
        var exts = OperatingSystem.IsWindows() && !hasExt ? WindowsExecutableExtensions() : null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var baseDir = Environment.ExpandEnvironmentVariables(directory.Trim('"'));
                var exact = Path.Combine(baseDir, fileName);
                if (PlatformFs.IsExecutableFile(exact)) return exact;
                if (exts is not null)
                {
                    foreach (var ext in exts)
                    {
                        var candidate = exact + ext;
                        if (PlatformFs.IsExecutableFile(candidate)) return candidate;
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return null;
    }

    private static string[] WindowsExecutableExtensions() => [".exe", ".cmd", ".bat", ".com"];

    private static string? FirstExisting(params string[] candidates)
    {
        foreach (var candidate in candidates)
        {
            // 未展开的环境变量（变量不存在）不是有效路径。
            if (string.IsNullOrWhiteSpace(candidate) || candidate.Contains('%')) continue;
            if (PlatformFs.IsExecutableFile(candidate)) return candidate;
        }
        return null;
    }

    private static string? SearchPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var candidate = Path.Combine(Environment.ExpandEnvironmentVariables(directory.Trim('"')), fileName);
                if (PlatformFs.IsExecutableFile(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>超过此长度的 PowerShell 脚本改走临时 .ps1 文件，避免 -EncodedCommand 撞上 32K 命令行上限。</summary>
    internal const int MaxEncodedScriptChars = 10_000;

    /// <summary>
    /// 构造一次非交互执行的进程参数。返回值中的 <c>TempScript</c> 不为 null 时，调用方在进程结束后负责删除。
    /// 标准输出/错误都按 UTF-8 解码。
    /// </summary>
    public static (ProcessStartInfo StartInfo, string? TempScript) CreateStartInfo(
        ResolvedCommandShell shell, string command, string workingDirectory, CommandShellLaunchOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(command);
        options ??= new CommandShellLaunchOptions();
        var psi = new ProcessStartInfo
        {
            FileName = shell.Executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        if (options.Environment is { } environment)
        {
            psi.Environment.Clear();
            foreach (var (name, value) in environment) psi.Environment[name] = value;
        }

        if (shell.CustomSpec is { } customSpec)
        {
            var customTemp = AddCustomShellArguments(psi, shell.Executable, customSpec, command, options);
            return (psi, customTemp);
        }

        string? tempScript = null;
        switch (shell.Kind.Family)
        {
            case CommandShellFamily.PowerShell:
                tempScript = AddPowerShellArguments(psi, command, options);
                break;
            case CommandShellFamily.Cmd:
                // /d 跳过 AutoRun（等价于不加载配置）；chcp 65001 让 cmd 与多数控制台程序输出 UTF-8。
                psi.Arguments = $"{(options.LoadProfile ? "" : "/d ")}/s /c \"chcp 65001>nul & {command}\"";
                break;
            default:
                // Git Bash 的 MSYS 程序默认按 UTF-8 输出；sh 不认识 --noprofile，仅在 LoadProfile 时传 -l。
                if (shell.Kind.Id == Sh)
                {
                    if (options.LoadProfile) psi.ArgumentList.Add("-l");
                }
                else
                {
                    if (options.LoadProfile) psi.ArgumentList.Add("--login");
                    else
                    {
                        psi.ArgumentList.Add("--noprofile");
                        psi.ArgumentList.Add("--norc");
                    }
                }
                // ArgumentList 避免 .NET 按 Windows 规则重新解析并剥离命令中的内层引号。
                psi.ArgumentList.Add("-c");
                psi.ArgumentList.Add(command);
                if (shell.Kind.Id == GitBash) psi.Environment["CHERE_INVOKING"] = "1";
                break;
        }
        return (psi, tempScript);
    }

    private static string? AddCustomShellArguments(
        ProcessStartInfo psi,
        string resolvedExecutable,
        CustomShellSpec spec,
        string command,
        CommandShellLaunchOptions options)
    {
        if (spec.Environment is { Count: > 0 })
        {
            foreach (var (name, value) in spec.Environment)
                psi.Environment[name] = value;
        }

        var args = new List<string>(8);
        var profilePrefix = options.LoadProfile ? spec.ProfileArgs : spec.NoProfileArgs;
        if (profilePrefix is { Count: > 0 })
            args.AddRange(profilePrefix);

        var hasFileArgs = spec.FileArgs is { Count: > 0 };
        var hasCommandArgs = spec.CommandArgs is { Count: > 0 };
        var maxInline = spec.MaxInlineChars > 0 ? spec.MaxInlineChars : CustomShellSpec.DefaultMaxInlineChars;
        var useTempFile = hasFileArgs &&
                          (spec.AlwaysUseTempFile || !hasCommandArgs || command.Length > maxInline);

        string? tempScript = null;
        if (useTempFile)
        {
            var ext = CustomShellSpec.NormalizeScriptExtension(spec.ScriptExtension) ?? ".txt";
            tempScript = WritePrivateTempScript(command, ext, spec.ScriptBom);
            foreach (var template in spec.FileArgs!)
                args.Add(template.Replace(CustomShellSpec.ScriptPlaceholder, tempScript, StringComparison.Ordinal));
        }
        else
        {
            var templates = hasCommandArgs ? spec.CommandArgs! : ["-c", CustomShellSpec.CommandPlaceholder];
            foreach (var template in templates)
                args.Add(template.Replace(CustomShellSpec.CommandPlaceholder, command, StringComparison.Ordinal));
        }

        // Windows 下 CreateProcessW 无法直接启动 .cmd/.bat 批处理包装脚本，须经由 cmd.exe /d /s /c 转发。
        if (OperatingSystem.IsWindows() && IsWindowsBatchWrapper(resolvedExecutable))
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var chcpCom = Path.Combine(Environment.SystemDirectory, "chcp.com");
            psi.FileName = cmdExe;
            var invocation = new StringBuilder();
            invocation.Append(QuoteWindowsArg(resolvedExecutable));
            foreach (var arg in args)
            {
                invocation.Append(' ');
                invocation.Append(QuoteWindowsArg(arg));
            }
            var chcpPrefix = File.Exists(chcpCom) ? $"{QuoteWindowsArg(chcpCom)} 65001>nul 2>nul & " : "";
            psi.Arguments = $"/d /s /c \"{chcpPrefix}{invocation}\"";
            return tempScript;
        }

        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        return tempScript;
    }

    private static bool IsWindowsBatchWrapper(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase) ||
               ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);
    }

    private static string QuoteWindowsArg(string value)
    {
        if (value.Length == 0) return "\"\"";
        var needsQuotes = value.Any(c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^' or '%' or '(' or ')');
        if (!needsQuotes) return value;
        var sb = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in value)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            if (slashes > 0) { sb.Append('\\', slashes); slashes = 0; }
            sb.Append(c);
        }
        if (slashes > 0) sb.Append('\\', slashes * 2);
        return sb.Append('"').ToString();
    }

    private static string WritePrivateTempScript(string script, string extension, bool emitBom)
    {
        var userTag = string.Concat((Environment.UserName ?? "user").Where(char.IsAsciiLetterOrDigit));
        if (userTag.Length == 0) userTag = "user";
        var directory = OperatingSystem.IsWindows()
            ? Path.Combine(Path.GetTempPath(), "fufucode-shell")
            : Path.Combine(Path.GetTempPath(), "fufucode-shell-" + userTag);
        PlatformFs.EnsurePrivateDirectory(directory);
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + extension);
        PlatformFs.WritePrivateTextAtomic(path, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: emitBom));
        return path;
    }

    private static string? AddPowerShellArguments(ProcessStartInfo psi, string command,
        CommandShellLaunchOptions options)
    {
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NonInteractive");
        if (!options.LoadProfile) psi.ArgumentList.Add("-NoProfile");
        if (OperatingSystem.IsWindows())
        {
            // 进程级策略：只影响这一次执行，不改用户或机器的执行策略；否则 5.1 默认策略会拒绝运行仓库里的 .ps1。
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
        }
        psi.ArgumentList.Add("-OutputFormat");
        psi.ArgumentList.Add("Text");

        var script = BuildPowerShellScript(command);
        if (script.Length <= MaxEncodedScriptChars)
        {
            psi.ArgumentList.Add("-EncodedCommand");
            psi.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
            return null;
        }

        // 带 BOM：Windows PowerShell 5.1 只有看到 BOM 才按 UTF-8 读取脚本；非 Windows 以 0600 落盘。
        var path = WritePrivateTempScript(script, ".ps1", emitBom: true);
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(path);
        return path;
    }

    /// <summary>
    /// 包装用户命令：前导行统一 UTF-8 输出并关闭进度条；结尾按最后一条语句的成败给出退出码——
    /// 成功为 0，外部程序失败时取其退出码，cmdlet 失败为 1。显式 <c>exit N</c> 直接生效。
    /// 只用 Windows PowerShell 5.1 也支持的语法。
    /// </summary>
    internal static string BuildPowerShellScript(string command)
    {
        const string prelude =
            "$ProgressPreference='SilentlyContinue';" +
            "try{$__fu=[System.Text.UTF8Encoding]::new($false);[Console]::OutputEncoding=$__fu;[Console]::InputEncoding=$__fu;$OutputEncoding=$__fu}catch{};" +
            "Remove-Variable __fu -ErrorAction SilentlyContinue;$global:LASTEXITCODE=0";
        const string epilogue =
            "if($?){exit 0}elseif(($LASTEXITCODE -is [int]) -and ($LASTEXITCODE -ne 0)){exit $LASTEXITCODE}else{exit 1}";
        return prelude + "\n" + command + "\n" + epilogue;
    }
}
