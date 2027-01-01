using System.Text.RegularExpressions;

namespace Fumo.Shell;

/// <summary>
/// 命令非零退出时的零前置税瞬时诊断：
/// 仅在 ExitCode != 0 且 stderr 命中明确跨 Shell 错配签名时产出 1 行定向纠偏，
/// 成功执行 0 Token 开销，避免把所有兼容规则堆进常驻系统提示词。
/// </summary>
public static class CommandShellDiagnostics
{
    private static readonly Regex PowerShellTermNotFoundRegex = new(
        @"(?:The term\s+'(?<term>[^'\r\n]+)'\s+is not recognized|无法将[“""'](?<term>[^”""'\r\n]+)[”""']项识别为)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex PowerShellInvalidSeparatorRegex = new(
        @"(?:The token\s+'(?<tok>&&|\|\|)'\s+is not a valid statement separator|标记[“""'](?<tok>&&|\|\|)[”""']不是此版本中的有效语句分隔符)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex PowerShellReservedRedirectRegex = new(
        @"(?:The '<' operator is reserved for future use|[“""']<[”""']运算符保留供将来使用)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex PowerShellParameterErrorRegex = new(
        @"(?:A parameter cannot be found that matches parameter name|找不到与参数名称|A positional parameter cannot be found that accepts argument|找不到接受实际参数|Cannot bind parameter|无法绑定参数)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex PowerShellUnexpectedTokenRegex = new(
        @"(?:Unexpected token\s+'[^'\r\n]+'\s+in expression or statement|表达式或语句中包含意外的标记)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex CmdNotRecognizedRegex = new(
        @"(?:'(?<term>[^'\r\n]+)'\s+is not recognized as an internal or external command|'(?<term>[^'\r\n]+)'\s*不是内部或外部命令)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex PosixCommandNotFoundRegex = new(
        @"(?:^|\n)[^\r\n]*?:\s+(?<term>[^\s\r\n]+?)\s*:\s*(?:command not found|not found)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromMilliseconds(100));

    private static readonly Regex InlineEnvAssignRegex = new(
        @"^[A-Za-z_][A-Za-z0-9_]*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PowerShellCmdletNameRegex = new(
        @"^(?:Get|Set|New|Remove|Add|Clear|Copy|Move|Rename|Select|Where|ForEach|Write|Out|Format|Measure|Test|Start|Stop|Invoke|Import|Export|ConvertTo|ConvertFrom|Resolve|Join|Split|Push|Pop)-[A-Za-z][A-Za-z0-9]+$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Lazy<IReadOnlyList<string>> CachedAvailableShellIds = new(static () =>
        CommandShells.Available().Select(s => s.Kind.Id).ToArray());

    private static readonly Dictionary<string, string> PowerShellUnixReplacements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["grep"] = "检索文件请优先用内置 grep_search，或在 PowerShell 中用 Select-String",
        ["egrep"] = "检索文件请优先用内置 grep_search，或在 PowerShell 中用 Select-String",
        ["fgrep"] = "检索文件请优先用内置 grep_search（literal: true），或在 PowerShell 中用 Select-String -SimpleMatch",
        ["head"] = "PowerShell 不含 head；管道截断请用 Select-Object -First N，读文件请直接用内置 read_file",
        ["tail"] = "PowerShell 不含 tail；管道截断请用 Select-Object -Last N，读文件请直接用内置 read_file（支持 :-N）",
        ["wc"] = "PowerShell 不含 wc；统计行列请用 Measure-Object -Line -Word -Character",
        ["sed"] = "PowerShell 不含 sed；文本替换可用 -replace（编辑文件请直接用内置 edit_file）",
        ["awk"] = "PowerShell 不含 awk；列处理可用 ForEach-Object / -split",
        ["which"] = "PowerShell 不含 which；查找可执行文件请用 Get-Command <name> 或 where.exe <name>",
        ["export"] = "PowerShell 设置环境变量请用 $env:NAME = 'VALUE'，而非 export",
        ["unset"] = "PowerShell 清除环境变量请用 Remove-Item Env:NAME -ErrorAction SilentlyContinue",
        ["touch"] = "PowerShell 不含 touch；创建文件请用 New-Item -ItemType File -Force（写文件优先用内置 write_file）",
        ["xargs"] = "PowerShell 管道传参请用 ForEach-Object { ... }，而非 xargs",
        ["env"] = "PowerShell 查看环境变量请用 Get-ChildItem Env:，临时赋值请写 $env:NAME='VALUE'; cmd",
    };

    private static readonly (string Cmdlet, string AliasPattern, string Hint)[] PowerShellAliasRules =
    [
        ("Get-ChildItem", @"(?i)(?:^|[;&|\r\n]\s*)ls(?:\s|$)",
            "PowerShell 中 ls 是 Get-ChildItem 别名，不支持 Unix 参数（如 -la）；请改用 Get-ChildItem -Force 或内置 list_dir。"),
        ("Remove-Item", @"(?i)(?:^|[;&|\r\n]\s*)rm(?:\s|$)",
            "PowerShell 中 rm 是 Remove-Item 别名，不支持 -rf；删除目录请改用 Remove-Item -Recurse -Force。"),
        ("Get-Content", @"(?i)(?:^|[;&|\r\n]\s*)cat(?:\s|$)",
            "PowerShell 中 cat 是 Get-Content 别名，不支持 Unix 参数（如 -n）；读文件请直接用内置 read_file。"),
        ("Invoke-WebRequest", @"(?i)(?:^|[;&|\r\n]\s*)(?:curl|wget)(?:\s|$)",
            "PowerShell 中 curl/wget 可能是 Invoke-WebRequest 别名；调用原生 curl 请显式写 curl.exe。"),
        ("Copy-Item", @"(?i)(?:^|[;&|\r\n]\s*)cp(?:\s|$)",
            "PowerShell 中 cp 是 Copy-Item 别名，不支持 Unix 参数（如 -rf）；递归复制请用 Copy-Item -Recurse -Force。"),
        ("Move-Item", @"(?i)(?:^|[;&|\r\n]\s*)mv(?:\s|$)",
            "PowerShell 中 mv 是 Move-Item 别名，强制覆盖请用 Move-Item -Force。"),
        ("Get-Process", @"(?i)(?:^|[;&|\r\n]\s*)ps(?:\s|$)",
            "PowerShell 中 ps 是 Get-Process 别名，不支持 Unix 参数（如 aux / -ef）；请直接用 Get-Process。"),
        ("Sort-Object", @"(?i)(?:^|[;&|\r\n]\s*)sort(?:\s|$)",
            "PowerShell 中 sort 是 Sort-Object 别名，去重请用 Sort-Object -Unique，倒序用 -Descending。"),
        ("Compare-Object", @"(?i)(?:^|[;&|\r\n]\s*)diff(?:\s|$)",
            "PowerShell 中 diff 是 Compare-Object 别名，不支持 -u；代码比对请用 git diff。"),
        ("Tee-Object", @"(?i)(?:^|[;&|\r\n]\s*)tee(?:\s|$)",
            "PowerShell 中 tee 是 Tee-Object 别名，追加请用 Tee-Object -Append -FilePath <file>。"),
    ];

    private static readonly Dictionary<string, string> CmdUnixReplacements = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ls"] = "cmd.exe 不含 ls；列目录请用 dir 或内置 list_dir",
        ["cat"] = "cmd.exe 不含 cat；读文件请用内置 read_file 或 type",
        ["grep"] = "cmd.exe 不含 grep；检索请用内置 grep_search 或 findstr",
        ["head"] = "cmd.exe 不含 head；读文件请直接用内置 read_file",
        ["tail"] = "cmd.exe 不含 tail；读文件请直接用内置 read_file（支持 :-N）",
        ["rm"] = "cmd.exe 不含 rm；删文件用 del，删目录用 rmdir /s /q",
        ["cp"] = "cmd.exe 不含 cp；复制请用 copy / xcopy / robocopy",
        ["mv"] = "cmd.exe 不含 mv；移动请用 move",
        ["which"] = "cmd.exe 不含 which；请用 where <name>",
        ["pwd"] = "cmd.exe 不含 pwd；打印当前目录请用 cd",
        ["export"] = "cmd.exe 设置环境变量请用 set \"NAME=VALUE\"",
        ["touch"] = "cmd.exe 不含 touch；写文件请用内置 write_file",
        ["sed"] = "cmd.exe 不含 sed；改文件请直接用内置 edit_file",
        ["awk"] = "cmd.exe 不含 awk",
        ["wc"] = "cmd.exe 不含 wc；统计行数可用 find /c /v \"\"",
    };

    /// <summary>
    /// 依据实际解释器、命令原文与 stderr 诊断跨 Shell 错配。无明确命中时返回 null。
    /// </summary>
    public static string? Diagnose(
        CommandShellKind? shell,
        string command,
        string stdout,
        string stderr,
        int exitCode,
        IReadOnlyList<string>? availableShells = null)
    {
        if (exitCode == 0 || shell is null || shell.IsCustom || string.IsNullOrWhiteSpace(command)) return null;
        var err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        if (string.IsNullOrWhiteSpace(err)) return null;

        var shells = availableShells ?? CachedAvailableShellIds.Value;
        try
        {
            return shell.Family switch
            {
                CommandShellFamily.PowerShell => DiagnosePowerShell(shell, command, err, shells),
                CommandShellFamily.Cmd => DiagnoseCmd(command, err, shells),
                CommandShellFamily.Posix => DiagnosePosix(shell, command, err, shells),
                _ => null,
            };
        }
        catch (RegexMatchTimeoutException)
        {
            return null;
        }
    }

    private static string? DiagnosePowerShell(CommandShellKind shell, string command, string err, IReadOnlyList<string> shells)
    {
        // 1. '<' 输入重定向 / '<<EOF' heredoc
        if (PowerShellReservedRedirectRegex.IsMatch(err))
        {
            var isHeredoc = command.Contains("<<", StringComparison.Ordinal);
            return isHeredoc
                ? "PowerShell 不支持 Bash 的 `<<EOF` heredoc；多行文本请用 here-string `@' ... '@`（结束标记须独占顶格行）" + FormatAltShell(shells, CommandShells.GitBash, CommandShells.Bash) + "。"
                : "PowerShell 不支持 `<` 输入重定向；请改用 `Get-Content <file> | <cmd>`" + FormatAltShell(shells, CommandShells.GitBash, CommandShells.Bash) + "。";
        }

        // 2. Windows PowerShell 5.1 不支持 && / ||
        if (shell.Id == CommandShells.WindowsPowerShell && PowerShellInvalidSeparatorRegex.IsMatch(err))
        {
            return "Windows PowerShell 5.1 不支持 `&&` / `||`；请改用 `;` 与 `if ($LASTEXITCODE -eq 0) { ... }`" +
                   FormatAltShell(shells, CommandShells.Pwsh, CommandShells.GitBash) + "。";
        }

        // 3. CommandNotFoundException：行内环境变量赋值 or Unix 常见命令
        var termMatch = PowerShellTermNotFoundRegex.Match(err);
        if (termMatch.Success)
        {
            var term = termMatch.Groups["term"].Value.Trim();
            if (InlineEnvAssignRegex.IsMatch(term))
            {
                return "PowerShell 不支持 Bash 风格的 `NAME=VALUE cmd` 行内环境变量；请改写为 `$env:NAME='VALUE'; cmd`" +
                       FormatAltShell(shells, CommandShells.GitBash, CommandShells.Bash) + "。";
            }

            if (PowerShellUnixReplacements.TryGetValue(term, out var replacement))
            {
                return replacement + FormatAltShell(shells, CommandShells.GitBash, CommandShells.Bash) + "。";
            }
        }

        // 4. PowerShell 内置别名撞上 Unix 参数（如 ls -la / rm -rf / curl -sSL / cat -n）
        if (PowerShellParameterErrorRegex.IsMatch(err))
        {
            foreach (var (cmdlet, aliasPattern, hint) in PowerShellAliasRules)
            {
                if (err.Contains(cmdlet, StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(command, aliasPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))
                {
                    return hint;
                }
            }
        }

        // 5. 带引号可执行路径漏写 '&' 调用运算符
        if (PowerShellUnexpectedTokenRegex.IsMatch(err) && StartsWithQuotedExecutableWithoutCallOp(command))
        {
            return "PowerShell 执行带引号的路径须在前面加 `&` 调用运算符，例如 `& \"C:\\path\\app.exe\" arg`。";
        }

        return null;
    }

    private static string? DiagnoseCmd(string command, string err, IReadOnlyList<string> shells)
    {
        var termMatch = CmdNotRecognizedRegex.Match(err);
        if (termMatch.Success)
        {
            var term = termMatch.Groups["term"].Value.Trim();
            // cmd.exe 把 '=' 视为分隔符，运行 `FOO=1 cmd` 时 stderr 只报 `'FOO' is not recognized`，需结合命令原文核对 `FOO=`。
            if (InlineEnvAssignRegex.IsMatch(term) || IsCmdInlineEnvAssignment(command, term))
            {
                return "cmd.exe 不支持行内 `NAME=VALUE cmd`；请改写为 `set \"NAME=VALUE\" && cmd`" +
                       FormatAltShell(shells, CommandShells.Pwsh, CommandShells.GitBash) + "。";
            }

            if (CmdUnixReplacements.TryGetValue(term, out var replacement))
            {
                return replacement + FormatAltShell(shells, CommandShells.Pwsh, CommandShells.GitBash) + "。";
            }

            if (term.Contains(';', StringComparison.Ordinal) || HasUnquotedSemicolon(command))
            {
                return "cmd.exe 不以 `;` 分隔命令；请改用 `&&` 或 `&` 串联命令。";
            }
        }
        else if (HasUnquotedSemicolon(command) &&
                 (err.Contains("was unexpected at this time", StringComparison.OrdinalIgnoreCase) ||
                  err.Contains("此时不应有", StringComparison.Ordinal)))
        {
            return "cmd.exe 不以 `;` 分隔命令；请改用 `&&` 或 `&` 串联命令。";
        }

        return null;
    }

    private static string? DiagnosePosix(CommandShellKind shell, string command, string err, IReadOnlyList<string> shells)
    {
        var match = PosixCommandNotFoundRegex.Match(err);
        if (match.Success)
        {
            var term = match.Groups["term"].Value.Trim();
            if (PowerShellCmdletNameRegex.IsMatch(term))
            {
                return $"当前解释器为 {shell.DisplayName}（POSIX），不支持 PowerShell cmdlet `{term}`；请改用 POSIX 命令" +
                       FormatAltShell(shells, CommandShells.Pwsh) + "。";
            }

            if (term.StartsWith(':') && command.Contains("$env:", StringComparison.OrdinalIgnoreCase))
            {
                return $"当前解释器为 {shell.DisplayName}（POSIX），访问环境变量请用 `$NAME` 或 `export NAME=VALUE`，而非 PowerShell 的 `$env:NAME`。";
            }
        }

        return null;
    }

    private static string FormatAltShell(IReadOnlyList<string> availableShells, params string[] preferred)
    {
        foreach (var candidate in preferred)
        {
            if (availableShells.Any(s => string.Equals(s, candidate, StringComparison.OrdinalIgnoreCase)))
                return $"（或显式传 `shell: \"{candidate}\"`）";
        }
        return string.Empty;
    }

    private static bool StartsWithQuotedExecutableWithoutCallOp(string command)
    {
        var trimmed = command.TrimStart();
        if (trimmed.Length < 4 || (trimmed[0] != '"' && trimmed[0] != '\'')) return false;
        var quote = trimmed[0];
        var close = trimmed.IndexOf(quote, 1);
        if (close <= 1 || close + 1 >= trimmed.Length) return false;
        return char.IsWhiteSpace(trimmed[close + 1]);
    }

    private static bool IsCmdInlineEnvAssignment(string command, string term)
    {
        if (string.IsNullOrEmpty(term) || !Regex.IsMatch(term, @"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant))
            return false;
        return Regex.IsMatch(command, $@"(?:^|[&|\r\n]\s*){Regex.Escape(term)}=",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
    }

    private static bool HasUnquotedSemicolon(string command)
    {
        var inDouble = false;
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (c == '"') inDouble = !inDouble;
            else if (c == ';' && !inDouble) return true;
        }
        return false;
    }
}
