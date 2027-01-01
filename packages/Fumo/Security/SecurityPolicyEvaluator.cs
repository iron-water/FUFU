using Fumo.Kernel;
using Fumo.Scripting;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fumo.Shell;

namespace Fumo.Security;

public sealed record SecurityDecision(SecurityAction Action, string Category, string Summary)
{
    /// <summary>这次确认同时要授权的工作区外命令起始目录；与命令确认合并为一次审批。</summary>
    public CommandDirectoryApproval? DirectoryApproval { get; init; }
    /// <summary>这次确认同时要授权的写入隔离外执行（可附带 <c>prefix_rule</c> 会话复用前缀）。</summary>
    public CommandEscalationApproval? EscalationApproval { get; init; }
    /// <summary>被拦截时对应的 CapabilityRegistry 权限键（供模型自主决定是否用 ask_user 申请提权）。</summary>
    public string? BlockedKey { get; init; }
    /// <summary>审计用目标摘要（路径、命令或域名；写入日志前脱敏）。</summary>
    public string? AuditTarget { get; init; }
}

public sealed class SecurityPolicyEvaluator(SecurityPolicyStore store, string workspaceRoot)
{
    public SecurityPolicyStore Store => store;
    /// <summary>可选：返回叠加了本会话覆写层的有效安全策略；null 时直接读取 <see cref="SecurityPolicyStore.Current"/>。</summary>
    public Func<SecuritySettings>? EffectiveSettingsProvider { get; init; }
    /// <summary>可选：返回当前会话审批档位（用于判定 Full 下是否豁免写入隔离及只读 Ask 放行）。</summary>
    public Func<ApprovalLevel>? ApprovalLevelProvider { get; init; }
    /// <summary>可选：返回当前会话 ID（用于第一层结构化审计账本）。</summary>
    public Func<string?>? SessionIdProvider { get; init; }
    public SecuritySettings CurrentSettings => EffectiveSettingsProvider?.Invoke() ?? store.Current;
    public string? ManagedWorkspaceRoot { get; init; }
    /// <summary>宿主实时签发给模型的成员授权。独立 SDK 未绑定此回调时维持原行为。</summary>
    public Func<AgentGrants>? AgentGrantsProvider { get; set; }
    /// <summary>本会话授权过的命令起始目录。为 null 时工作区外的起始目录一律拒绝（受管工作树、团队成员工作树）。</summary>
    public CommandDirectoryGrants? CommandDirectories { get; init; }
    /// <summary>当前会话绑定的多目录集合（主目录 + 附加目录）；用于 ro 写拒、附加目录内相对规则匹配与受管只读放行。</summary>
    public SessionDirectorySet? SessionDirectories { get; init; }
    /// <summary>本会话授权过的写入隔离外执行简单命令前缀；为 null 时仅允许逐次人工审批。</summary>
    public CommandPrefixGrants? CommandPrefixes { get; init; }

    private const int MaxAllowedSpillFiles = 256;
    private readonly Lock _spillGate = new();
    private readonly Queue<string> _allowedSpillOrder = new();
    private readonly HashSet<string> _allowedSpillFiles = new(PlatformFs.PathComparer);
    private string? _cachedPrivateDataRoot;
    private string? _cachedPrivateDataPrefix;

    /// <summary>
    /// 登记当前会话自身 run_command 产生的只读溢出暂存文件，使其在受管工作树或严格读规则下也可被 read_file / grep_search 回查；
    /// 写与删绝不放行。
    /// </summary>
    internal void AllowReadOnlySpillFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            var real = RealPath(full);
            if (!string.Equals(full, real, PlatformFs.PathComparison)) return;
            lock (_spillGate)
            {
                if (!_allowedSpillFiles.Add(real)) return;
                _allowedSpillOrder.Enqueue(real);
                while (_allowedSpillOrder.Count > MaxAllowedSpillFiles)
                    _allowedSpillFiles.Remove(_allowedSpillOrder.Dequeue());
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private bool IsAllowedReadOnlySpill(string full, string real)
    {
        if (!string.Equals(full, real, PlatformFs.PathComparison)) return false;
        lock (_spillGate)
            return _allowedSpillFiles.Contains(real);
    }
    public SecurityDecision Evaluate(PureToolCall call)
    {
        try { return Evaluate(call, CurrentSettings); }
        catch (JsonException ex)
        {
            var loc = ex.LineNumber.HasValue
                ? $"（第 {ex.LineNumber.Value + 1} 行第 {(ex.BytePositionInLine ?? 0) + 1} 列附近）"
                : string.Empty;
            return new(SecurityAction.Deny, "arguments",
                $"工具参数 JSON 格式无效{loc}：{ex.Message}。请检查引号转义、括号闭合，或拆分为较小的单次调用后重试。");
        }
        catch (Exception ex) when (ex is SecurityPolicyException or ArgumentException or IOException or UnauthorizedAccessException or RegexMatchTimeoutException or InvalidOperationException)
        { return new(SecurityAction.Deny, "policy", "安全策略或工具参数无效，已拒绝执行。"); }
    }
    private SecurityDecision Evaluate(PureToolCall call, SecuritySettings s)
    {
        // 无 OS 沙箱时在开启安全中心后拦截命令直接引用内核私有数据目录；关闭安全中心时不误伤只读检查与环境变量名。
        if (s.Enabled && Describe(call.Name).Effects.HasFlag(ToolEffect.Execute))
        {
            using var args = JsonDocument.Parse(call.ArgumentsJson);
            if (TryReadCommandArgument(args.RootElement, strictType: false) is { Length: > 0 } cmdText)
            {
                var normalized = cmdText.Replace('\\', '/');
                var data = Path.GetDirectoryName(store.FilePath)!.Replace('\\', '/').TrimEnd('/');
                if (normalized.Contains(data + "/", OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    return new(SecurityAction.Deny, "kernel-data", "命令直接引用内核私有数据目录。");
            }
        }
        // The start directory replaced a hard workspace wall, so it applies even with the security center off.
        var directory = Describe(call.Name).Effects.HasFlag(ToolEffect.Execute) ? EvaluateCommandDirectory(call.ArgumentsJson, s) : null;
        if (directory?.Action == SecurityAction.Deny) return directory;
        var decision = EvaluateTool(call, s);
        if (Describe(call.Name).Effects.HasFlag(ToolEffect.Execute) && decision.Action != SecurityAction.Deny && s.WriteIsolation)
        {
            var currentLevel = ApprovalLevelProvider?.Invoke();
            var isolationActive = !(s.DisableIsolationInFullMode && currentLevel == ApprovalLevel.Full);
            using var request = JsonDocument.Parse(call.ArgumentsJson);
            if (isolationActive && CommandPrefixGrants.IsEscalateRequested(request.RootElement))
            {
                var command = TryReadCommandArgument(request.RootElement, strictType: false) ?? string.Empty;
                if (CommandPrefixes?.Covers(command) != true)
                {
                    if (currentLevel == ApprovalLevel.Full)
                    {
                        return new(SecurityAction.Deny, "sandbox",
                            "写入隔离处于强制生效状态（fumo.write-isolation=true 且未启用完全权限时关闭隔离），禁止直接逃逸沙箱。如需在沙箱外执行，可自主决定改用其他方案，或通过 ask_user(elevations=[{key:\"fumo.write-isolation\", action:\"grant\", value:false, scope:\"session\", reason:\"...\"}]) 向人类申请本会话关闭隔离。")
                        {
                            BlockedKey = "fumo.write-isolation",
                            AuditTarget = command
                        };
                    }
                    CommandPrefixGrants.TryParseProposal(request.RootElement, command,
                        out var prefixRule, out var justification, out var description);
                    var summary = justification is { Length: > 0 }
                        ? $"请求在写入隔离之外执行：{justification}"
                        : "请求在写入隔离之外执行此命令。";
                    decision = new(SecurityAction.Ask, "sandbox", summary)
                    {
                        EscalationApproval = new(command, justification, description, CommandPrefixes is not null ? prefixRule : null),
                        BlockedKey = "fumo.write-isolation",
                        AuditTarget = command
                    };
                }
            }
        }
        if (directory is null || decision.Action == SecurityAction.Deny) return decision;
        return decision.Action == SecurityAction.Ask
            ? decision with { DirectoryApproval = directory.DirectoryApproval }
            : directory with { EscalationApproval = decision.EscalationApproval };
    }
    /// <summary>
    /// run_command 显式 cwd：命中禁止规则或离开受管工作树时拒绝；工作区外且未授权到本会话时要求确认。
    /// 批准只表示允许在那里启动命令，不限制进程启动后的读写。返回 null 表示没有起始目录约束。
    /// </summary>
    private SecurityDecision? EvaluateCommandDirectory(string argumentsJson, SecuritySettings s)
    {
        using var doc = JsonDocument.Parse(argumentsJson);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("cwd", out var cwd) ||
            cwd.ValueKind != JsonValueKind.String || cwd.GetString()?.Trim() is not { Length: > 0 } requested) return null;
        CommandDirectory directory;
        try { directory = CommandDirectoryGrants.Resolve(workspaceRoot, requested); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        { return new(SecurityAction.Deny, "directory", "命令起始目录无法解析。"); }
        if (!directory.InWorkspace && ManagedWorkspaceRoot is not null)
            return new(SecurityAction.Deny, "directory", "受管工作树会话只能在工作树内启动命令。");
        var path = FileAction(directory.Requested, "read", s);
        if (path == SecurityAction.Deny) return new(SecurityAction.Deny, "directory", "命令起始目录命中禁止规则。");
        SecurityDecision? rule = path == SecurityAction.Ask ? new(SecurityAction.Ask, "directory", "命令起始目录命中确认规则。") : null;
        // A missing directory is reported by the dispatcher; its pre-launch recheck still rejects unapproved targets.
        if (directory.InWorkspace || !Directory.Exists(directory.Requested)) return rule;
        if (CommandDirectories is not { } grants) return new(SecurityAction.Deny, "directory", "此会话只能在工作区内启动命令。");
        if (grants.Covers(directory.Target)) return rule;
        var command = TryReadCommandArgument(args, strictType: false) ?? "";
        return new(SecurityAction.Ask, "directory", "命令起始目录在工作区外，需要用户授权。")
        { DirectoryApproval = new(directory.Requested, directory.Target, ShellName(args), command) };
    }
    private static string ShellName(JsonElement args)
    {
        var requested = args.TryGetProperty("shell", out var shell) && shell.ValueKind == JsonValueKind.String &&
            shell.GetString()?.Trim() is { Length: > 0 } id ? id : null;
        var current = FumoRuntimeSettings.Current;
        return CommandShells.Resolve(requested ?? current.Shell, out _, current.CustomShells)?.Kind.DisplayName ?? requested ?? "默认 shell";
    }
    public Func<string, CapabilityDescriptor> Describe { get; set; } = ProductionToolDispatcher.Describe;

    private SecurityDecision EvaluateTool(PureToolCall call, SecuritySettings s)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);
        var args = doc.RootElement;
        if (args.ValueKind != JsonValueKind.Object) return new(SecurityAction.Deny, "arguments", "工具参数必须是对象。");
        var descriptor = Describe(call.Name);
        var actionName = args.TryGetProperty("action", out var actionElem) && actionElem.ValueKind == JsonValueKind.String
            ? actionElem.GetString()?.Trim().ToLowerInvariant() : null;
        var changesMcp = call.Name == McpGatewayDispatcher.ToolName && McpGatewayDispatcher.ChangesDefinition(actionName);
        var changesSkill = call.Name == SkillRegistry.ToolName && SkillRegistry.ChangesDefinition(actionName);
        if ((changesMcp || changesSkill || descriptor.Source == ToolSource.Script ||
             call.Name == ScriptCatalog.ToolName && !ScriptCatalog.IsReadOnlyCall(call)) &&
            AgentGrantsProvider?.Invoke().HasFlag(AgentGrants.DynamicTools) == false)
            return MissingGrant(AgentGrants.DynamicTools);
        if (!s.Enabled && ManagedWorkspaceRoot is null)
        {
            // L0 物理自保底线：即使关闭安全策略，也禁止写入内核私有目录、ro 附加目录、Windows 设备伪文件。
            if (descriptor.PathArgument is { } l0PathKey)
            {
                var l0Op = descriptor.ChangesWorkspace ? "write" : "read";
                foreach (var rawPath in ResolvePolicyPaths(args, l0PathKey, descriptor.LineSelector, checkFilesArray: true))
                {
                    if (IsReservedDevicePath(rawPath))
                        return new(SecurityAction.Deny, "device-path", $"禁止访问系统设备伪文件：{rawPath}") { AuditTarget = rawPath };
                    if (descriptor.ChangesWorkspace && FileAction(rawPath, l0Op, s) == SecurityAction.Deny)
                        return FileDenial(rawPath, l0Op);
                }
            }
            return new(SecurityAction.Allow, "policy", "安全策略未启用。");
        }
        var decisions = new List<SecurityDecision>();
        bool builtin = descriptor.Trust != TrustTier.External;
        if (descriptor.PathArgument is { } pathKey)
        {
            var operation = descriptor.ChangesWorkspace ? "write" : "read";
            foreach (var path in ResolvePolicyPaths(args, pathKey, descriptor.LineSelector, checkFilesArray: true))
            {
                if (IsReservedDevicePath(path))
                {
                    decisions.Add(new(SecurityAction.Deny, "device-path", $"禁止访问系统设备伪文件：{path}") { AuditTarget = path });
                    continue;
                }
                var action = FileAction(path, operation, s);
                decisions.Add(action == SecurityAction.Deny
                    ? FileDenial(path, operation)
                    : new(action, "file", "文件访问规则") { BlockedKey = "security.rules.files", AuditTarget = path });
            }
        }
        if (!s.Enabled)
            return decisions.FirstOrDefault(d => d.Action == SecurityAction.Deny)
                ?? decisions.FirstOrDefault(d => d.Action == SecurityAction.Ask)
                ?? decisions.FirstOrDefault()
                ?? new(SecurityAction.Allow, "policy", "安全策略未启用。");
        if (Describe(call.Name).Effects.HasFlag(ToolEffect.Execute))
        {
            var command = TryReadCommandArgument(args, strictType: true) ?? "";
            decisions.Add(EvaluateCommand(command, s));
        }
        if (!builtin)
        {
            if (changesMcp)
                decisions.Add(new(SecurityAction.Ask, "mcp-config", $"修改 MCP 服务器配置（{actionName}）需要人工确认。") { AuditTarget = call.Name });
            else if (changesSkill)
                decisions.Add(new(SecurityAction.Ask, "skill-config", $"修改技能定义（{actionName}）需要人工确认。") { AuditTarget = call.Name });
            else
                decisions.Add(new(SecurityAction.Ask, "external-tool", "插件、MCP、技能或团队成员能力需要确认；同进程工具不受操作系统沙箱隔离。") { AuditTarget = call.Name });
        }
        var skipUrlScan = call.Name is "write_file" or "edit_file" or "grep_search" or "glob_files" or "update_plan";
        if (!skipUrlScan)
        {
            foreach (var value in StringValues(args))
            {
                foreach (Match m in Regex.Matches(value, @"https?://[^\s\""'<>]+", RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100)))
                    if (Uri.TryCreate(m.Value, UriKind.Absolute, out var uri))
                    {
                        var netAct = NetworkAction(uri, s);
                        decisions.Add(new(netAct, "network",
                            netAct == SecurityAction.Deny
                                ? $"网络规则拒绝访问 {uri.Host}（如需放行，可经 ask_user 申请调整 security.rules.network）。"
                                : "HTTP 目标规则；shell 与插件内部连接不能隔离。")
                        { BlockedKey = "security.rules.network", AuditTarget = uri.ToString() });
                    }
            }
        }
        if (s.SensitiveDataProtectionEnabled && SecurityContentScanner.ContainsSecret(call.ArgumentsJson, s) &&
            (Describe(call.Name).Effects.HasFlag(ToolEffect.Execute) || !builtin))
            decisions.Add(new(SecurityAction.Deny, "secret-egress", "调用参数包含敏感凭据，已阻止向 shell 或外部工具传递。"));
        return decisions.FirstOrDefault(d => d.Action == SecurityAction.Deny)
            ?? decisions.FirstOrDefault(d => d.Action == SecurityAction.Ask)
            ?? new(SecurityAction.Allow, "tool", "安全检查通过。");
    }

    private static List<string> ResolvePolicyPaths(JsonElement args, string pathKey, bool lineSelector, bool checkFilesArray)
    {
        var results = new List<string>();
        var primary = TryReadSinglePolicyPath(args, pathKey);
        if (primary is not null)
            results.Add(StripLineSelectorIfNeeded(primary, lineSelector));

        if (checkFilesArray && string.Equals(pathKey, "path", StringComparison.Ordinal))
        {
            foreach (var arrayProp in (ReadOnlySpan<string>)["files", "paths"])
            {
                if (!args.TryGetProperty(arrayProp, out var filesElem) || filesElem.ValueKind != JsonValueKind.Array ||
                    filesElem.GetArrayLength() == 0)
                    continue;
                foreach (var item in filesElem.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var text = item.GetString()?.Trim();
                        if (!string.IsNullOrEmpty(text))
                            results.Add(StripLineSelectorIfNeeded(text, lineSelector));
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var itemPath = TryReadSinglePolicyPath(item, pathKey) ?? primary ?? ".";
                        results.Add(StripLineSelectorIfNeeded(itemPath, lineSelector));
                    }
                }
            }
        }

        if (results.Count == 0)
            results.Add(".");
        return results;
    }

    private static string? TryReadSinglePolicyPath(JsonElement obj, string pathKey)
    {
        if (obj.TryGetProperty(pathKey, out var p) && p.ValueKind != JsonValueKind.Null)
        {
            if (p.ValueKind != JsonValueKind.String) throw new InvalidOperationException("path must be a string.");
            var text = p.GetString()?.Trim();
            if (!string.IsNullOrEmpty(text)) return text;
        }
        if (string.Equals(pathKey, "path", StringComparison.Ordinal))
        {
            foreach (var alias in (ReadOnlySpan<string>)["file_path", "filePath"])
            {
                if (!obj.TryGetProperty(alias, out var fp) || fp.ValueKind == JsonValueKind.Null) continue;
                if (fp.ValueKind != JsonValueKind.String) throw new InvalidOperationException($"{alias} must be a string.");
                var text = fp.GetString()?.Trim();
                if (!string.IsNullOrEmpty(text)) return text;
            }
        }
        return null;
    }

    private static string? TryReadCommandArgument(JsonElement obj, bool strictType)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in (ReadOnlySpan<string>)["command", "Command", "cmd"])
        {
            if (!obj.TryGetProperty(key, out var elem) || elem.ValueKind == JsonValueKind.Null) continue;
            if (elem.ValueKind != JsonValueKind.String)
            {
                if (strictType) throw new InvalidOperationException($"{key} must be a string.");
                return null;
            }
            return elem.GetString();
        }
        return null;
    }

    private static string StripLineSelectorIfNeeded(string path, bool lineSelector) =>
        lineSelector ? KernelPathResolver.SplitReadSelector(path).Path : path;
    private static IEnumerable<string> StringValues(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String) yield return e.GetString()!;
        else if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject()) foreach (var s in StringValues(p.Value)) yield return s;
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var p in e.EnumerateArray()) foreach (var s in StringValues(p)) yield return s;
    }
    public SecurityAction FileAction(string path, string operation = "read")
    {
        try { return FileAction(path, operation, CurrentSettings); }
        catch { return SecurityAction.Deny; }
    }

    /// <summary>Filter a read-only directory listing against one policy snapshot. Recheck FileAction before opening a file.</summary>
    public Func<string, bool> ReadablePathsForListing()
    {
        var settings = CurrentSettings;
        if (!settings.Enabled && ManagedWorkspaceRoot is null)
            return static _ => true;
        var allowAsk = SecurityToolDispatcher.IsAskReadApproved()
            || ApprovalLevelProvider?.Invoke() == ApprovalLevel.Full;
        return path =>
        {
            try
            {
                var action = FileAction(path, "read", settings);
                return action == SecurityAction.Allow || (allowAsk && action == SecurityAction.Ask);
            }
            catch { return false; }
        };
    }

    private static readonly HashSet<string> WindowsReservedDevices = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static bool IsReservedDevicePath(string rawPath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(rawPath)) return false;
        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\\?\", StringComparison.Ordinal))
            return true;
        var fileName = Path.GetFileName(trimmed.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(fileName)) return false;
        var dot = fileName.IndexOf('.');
        var stem = dot >= 0 ? fileName[..dot] : fileName;
        return WindowsReservedDevices.Contains(stem);
    }
    private SecurityAction FileAction(string path, string operation, SecuritySettings settings)
    {
        // 安全中心关闭、非受管工作树且为只读操作时：私有数据目录仅禁止写/删、只读附加目录允许读、无写权限门控，直接 O(1) 放行。
        if (!settings.Enabled && ManagedWorkspaceRoot is null && string.Equals(operation, "read", StringComparison.Ordinal))
            return SecurityAction.Allow;
        var full = KernelPathResolver.ResolvePath(path, workspaceRoot);
        var real = RealPath(full);
        var isPrivate = IsPrivateDataPath(path, full, real);
        // 内核私有数据目录的写/删始终拒绝（不可关底线，防止篡改策略与会话库）；关闭安全策略时放行读取。
        if (isPrivate && (settings.Enabled || operation is "write" or "delete")) return SecurityAction.Deny;
        // 本会话 run_command 自身溢出的只读暂存日志：只放行精确匹配的只读回查（绝不放行写/删或符号链接跳转）。
        if (operation == "read" && !isPrivate && IsAllowedReadOnlySpill(full, real))
            return SecurityAction.Allow;
        if (ManagedWorkspaceRoot is { } managed)
        {
            bool IsManagedSource(string candidate)
            {
                var relative = Path.GetRelativePath(managed, candidate);
                return !Path.IsPathRooted(relative) && relative != ".." &&
                    !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                    !relative.Split(Path.DirectorySeparatorChar).Contains(".git", PlatformFs.PathComparer);
            }
            var inManaged = IsManagedSource(full) && IsManagedSource(real);
            if (!inManaged)
            {
                // 受管工作树（如 Labmem fork）允许读取显式继承的只读附加目录，但写/删仍严格锁在受管工作树内。
                var allowedReadAdditional = operation == "read" &&
                    SessionDirectories is { } bound &&
                    bound.TryFindContaining(full, out var bf, out var pf) && !pf && bf is not null &&
                    bound.TryFindContaining(real, out var br, out var pr) && !pr && br is not null;
                if (!allowedReadAdditional)
                    return SecurityAction.Deny;
            }
        }
        if (MissingFileGrant(full, real, operation) != AgentGrants.None) return SecurityAction.Deny;
        // 显式以 ro 模式绑定的附加目录：即使关闭安全策略也拒绝 write/delete。
        if (operation is "write" or "delete" &&
            SessionDirectories is { } roDirs &&
            (roDirs.IsExplicitlyReadOnly(full) || roDirs.IsExplicitlyReadOnly(real)))
            return SecurityAction.Deny;
        if (!settings.Enabled) return SecurityAction.Allow;
        // Both aliases and targets must pass; an alias cannot weaken a target rule.
        SecurityAction Match(string candidate)
        {
            var normalized = candidate.Replace('\\', '/');
            var effectiveRoot = workspaceRoot;
            if (SessionDirectories is { } dirs &&
                dirs.TryFindContaining(candidate, out var binding, out var isPrimary) &&
                !isPrimary && binding is not null)
            {
                effectiveRoot = binding.Path;
            }
            var relative = Path.GetRelativePath(effectiveRoot, candidate).Replace('\\', '/');
            // Inside any workspace, not only a managed one, a relative rule judges the part below the
            // root: the folders the workspace lives in (%TEMP% is under AppData) must not deny every file.
            var inside = !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith("../", StringComparison.Ordinal);
            foreach (var rule in settings.FileRules)
                if (Glob(relative, rule.Pattern) ||
                    (!inside || TargetsAbsolutePath(rule.Pattern)) && Glob(normalized, rule.Pattern))
                    return operation switch { "write" => rule.Write, "delete" => rule.Delete, _ => rule.Read };
            return SecurityAction.Allow;
        }
        var literal = Match(full); var target = Match(real);
        if (literal == SecurityAction.Deny || target == SecurityAction.Deny) return SecurityAction.Deny;
        return literal == SecurityAction.Ask || target == SecurityAction.Ask ? SecurityAction.Ask : SecurityAction.Allow;
    }

    private static SecurityDecision MissingGrant(AgentGrants grant) =>
        new(SecurityAction.Deny, "member-grant", grant == AgentGrants.EditTemplates
            ? "当前成员未获 EditTemplates 授权，不能修改角色模板。可调用 ask_user 并携带 elevations（[{\"key\":\"agent.grants\",\"action\":\"grant\",\"value\":\"EditTemplates\",\"scope\":\"session\",\"reason\":\"...\"}]）向人类申请。"
            : "当前成员未获 DynamicTools 授权，不能修改动态工具定义或执行动态脚本。可调用 ask_user 并携带 elevations（[{\"key\":\"agent.grants\",\"action\":\"grant\",\"value\":\"DynamicTools\",\"scope\":\"session\",\"reason\":\"...\"}]）向人类申请。");

    private AgentGrants MissingFileGrant(string full, string real, string operation)
    {
        if (operation is not ("write" or "delete") || AgentGrantsProvider is not { } provider) return AgentGrants.None;
        var grants = provider();
        if (!grants.HasFlag(AgentGrants.EditTemplates) && (AgentRegistry.IsTemplateFile(full) || AgentRegistry.IsTemplateFile(real)))
            return AgentGrants.EditTemplates;
        if (!grants.HasFlag(AgentGrants.DynamicTools) && (IsDynamicDefinition(full) || IsDynamicDefinition(real)))
            return AgentGrants.DynamicTools;
        return AgentGrants.None;
    }

    // 仅限制原生文件工具直接改写会被热加载的定义；不解析命令行，不干预用户管理入口或操作系统。
    private static bool IsDynamicDefinition(string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (Path.GetDirectoryName(path) is not { } directory) return false;
        var name = Path.GetFileName(path);
        var folder = Path.GetFileName(directory);
        if (folder.Equals(".fumo", comparison) && name.Equals("mcp.json", comparison)) return true;
        if (Path.GetDirectoryName(directory) is not { } parent) return false;
        if (folder.Equals("tools", comparison) && Path.GetFileName(parent).Equals(".fumo", comparison) &&
            name.EndsWith(".json", comparison)) return true;
        if (!Path.GetFileName(parent).Equals("skills", comparison) || Path.GetDirectoryName(parent) is not { } source ||
            !name.Equals("SKILL.md", comparison) && !name.Equals(folder + ".md", comparison)) return false;
        var root = Path.GetFileName(source);
        return root.Equals(".fumo", comparison) || root.Equals(".agents", comparison) || root.Equals(".claude", comparison);
    }

    internal string DescribeFileDenial(string path, string operation) => FileDenial(path, operation).Summary;

    private SecurityDecision FileDenial(string path, string operation)
    {
        try
        {
            var full = KernelPathResolver.ResolvePath(path, workspaceRoot);
            var real = RealPath(full);
            if (IsPrivateDataPath(path, full, real))
                return new(SecurityAction.Deny, "kernel-data", operation is "write" or "delete"
                    ? "内核私有数据目录不可写入/删除。" : "内核私有数据目录受保护。");
            var missing = MissingFileGrant(full, real, operation);
            if (missing != AgentGrants.None) return MissingGrant(missing);
            if (operation is "write" or "delete" &&
                SessionDirectories is { } roDirs &&
                (roDirs.IsExplicitlyReadOnly(full) || roDirs.IsExplicitlyReadOnly(real)))
                return new(SecurityAction.Deny, "file", "该目录在当前会话中以只读 (ro) 模式绑定，不允许写入或删除。");
            if (ManagedWorkspaceRoot is { } managed)
            {
                bool InManaged(string candidate)
                {
                    var relative = Path.GetRelativePath(managed, candidate);
                    return !Path.IsPathRooted(relative) && relative != ".." &&
                        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
                        !relative.Split(Path.DirectorySeparatorChar).Contains(".git", PlatformFs.PathComparer);
                }
                if (!InManaged(full) || !InManaged(real))
                    return new(SecurityAction.Deny, "file", "受管工作树会话仅限访问工作树内文件。");
            }
        }
        catch { }
        return new(SecurityAction.Deny, "file", "文件访问规则拒绝（如需放行，可自主选择经 ask_user 申请调整 security.rules.files）。")
        {
            BlockedKey = "security.rules.files",
            AuditTarget = path
        };
    }

    private bool IsPrivateDataPath(string path, string? resolvedFull = null, string? resolvedReal = null)
    {
        if (ManagedWorkspaceRoot is not null) return false;
        var full = resolvedFull ?? KernelPathResolver.ResolvePath(path, workspaceRoot);
        var real = resolvedReal ?? RealPath(full);
        var dataRoot = _cachedPrivateDataRoot ??= RealPath(Path.GetDirectoryName(store.FilePath)!);
        var dataPrefix = _cachedPrivateDataPrefix ??= Path.TrimEndingDirectorySeparator(dataRoot) + Path.DirectorySeparatorChar;
        bool IsPrivate(string candidate) => string.Equals(candidate, dataRoot, PlatformFs.PathComparison) ||
            candidate.StartsWith(dataPrefix, PlatformFs.PathComparison);
        return IsPrivate(full) || IsPrivate(real);
    }

    // A relative rule applies to the candidate's contents, even when the worktree is stored under AppData.
    private static bool TargetsAbsolutePath(string pattern)
    {
        var expanded = Environment.ExpandEnvironmentVariables(pattern).Replace('\\', '/');
        return Path.IsPathRooted(expanded) || expanded == "~" || expanded.StartsWith("~/", StringComparison.Ordinal);
    }

    public static string RealPath(string path) => PlatformFs.ResolveRealPath(path);
    internal static bool Glob(string value, string pattern)
    {
        pattern = Environment.ExpandEnvironmentVariables(pattern);
        if (pattern == "~" || pattern.StartsWith("~/", StringComparison.Ordinal) || pattern.StartsWith("~\\", StringComparison.Ordinal))
            pattern = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) + pattern[1..];
        pattern = pattern.Replace('\\', '/');
        if (pattern.EndsWith('/')) pattern += "**";
        var regex = Regex.Escape(pattern).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]");
        // A directory rule ending /** also protects the directory name itself.
        if (pattern.EndsWith("/**", StringComparison.Ordinal)) regex = regex[..^3] + "(?:/.*)?";
        return Regex.IsMatch(value, "^" + regex + "$", (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None) | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    }
    public static SecurityAction NetworkAction(Uri uri, SecuritySettings settings)
    {
        if (!settings.Enabled) return SecurityAction.Allow;
        if (uri.Scheme is not ("http" or "https")) return SecurityAction.Ask;
        var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
        foreach (var rule in settings.NetworkRules)
        {
            var domain = rule.Pattern.Trim().ToLowerInvariant().TrimEnd('.');
            var wildcard = domain.StartsWith("*.", StringComparison.Ordinal);
            if (wildcard) domain = domain[2..];
            if (Uri.TryCreate(domain, UriKind.Absolute, out var ruleUri)) domain = ruleUri.IdnHost;
            if (host == domain || (wildcard && host.EndsWith("." + domain, StringComparison.Ordinal))) return rule.Action;
        }
        var local = host == "localhost" || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        return uri.Scheme == "https" ? SecurityAction.Allow : local ? settings.LocalHttpAction : settings.RemoteHttpAction;
    }
    private static readonly HashSet<string> SubshellWrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "powershell", "pwsh", "sh", "bash", "dash", "ash", "ksh", "zsh", "fish",
        "env", "xargs", "sudo", "su", "doas", "pkexec", "start", "nohup", "time", "nice"
    };

    private static IEnumerable<string> ExtractExecutableTokens(string piece)
    {
        var text = piece.Trim().TrimStart('(', ')', '@');
        if (text.Length == 0) yield break;
        var tokens = Regex.Matches(text, "\"[^\"]*\"|'[^']*'|[^\\s]+")
            .Select(m => m.Value.Trim('\"', '\''))
            .Where(t => t.Length > 0)
            .ToArray();
        if (tokens.Length == 0) yield break;

        var firstProg = NormalizeProgramName(tokens[0]);
        yield return firstProg;

        // 仅当首词是子壳/包装器（cmd /c, pwsh -c, sudo, env, xargs 等）时，继续抽取其包裹的真正命令名（含引号内子命令）。
        if (!SubshellWrappers.Contains(firstProg)) yield break;
        for (var i = 1; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            if (tok.StartsWith('-') || tok.StartsWith('/')) continue;
            if (tok.Contains('=') && !tok.Contains('/') && !tok.Contains('\\')) continue;
            // 若包装器参数是带空格的子命令行（如 cmd /c "diskpart.exe /s x"），递归切分抽取。
            if (tok.IndexOfAny([' ', ';', '&', '|']) >= 0)
            {
                foreach (var subPiece in Regex.Split(tok, @"[;&|\r\n]+").Where(x => !string.IsNullOrWhiteSpace(x)))
                    foreach (var nested in ExtractExecutableTokens(subPiece))
                        yield return nested;
                break;
            }
            yield return NormalizeProgramName(tok);
            if (!SubshellWrappers.Contains(NormalizeProgramName(tok))) break;
        }
    }

    private static string NormalizeProgramName(string token)
    {
        var file = Path.GetFileName(token.Replace('\\', '/'));
        return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file[..^4] : Path.GetFileNameWithoutExtension(file);
    }

    public static SecurityDecision EvaluateCommand(string command, SecuritySettings settings)
    {
        if (!settings.Enabled) return new(SecurityAction.Allow, "policy", "安全策略未启用。");
        var pieces = Regex.Split(command, @"[;&|\r\n]+|\$\(|`").Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        var hasShellComposition = pieces.Length != 1 || Regex.IsMatch(command,
            @"[;&|<>`\r\n]|\$\(|\^|%|\$\{" +
            (OperatingSystem.IsWindows() ? string.Empty : @"|\\|\$[A-Za-z_]|~(?:/|\s|$)"),
            RegexOptions.IgnoreCase);
        var hasWrapperOrEval = Regex.IsMatch(command,
            @"\b(?:cmd|powershell|pwsh|sh|bash|dash|ash|ksh|zsh|fish|env|xargs|sudo|su|doas|pkexec|eval|exec|source)\b",
            RegexOptions.IgnoreCase);
        var compound = hasShellComposition || hasWrapperOrEval;

        SecurityDecision result = new(SecurityAction.Ask, "shell", "shell 可访问当前用户权限下的文件和网络，需要确认；不提供进程隔离。") { AuditTarget = command };
        foreach (var piece in pieces)
        {
            var text = piece.Trim().TrimStart('(', ')', '@');
            var tokens = Regex.Matches(text, "\"[^\"]*\"|'[^']*'|[^\\s]+").Select(m => m.Value.Trim('\"', '\'')).ToArray();
            foreach (var execProg in ExtractExecutableTokens(piece))
            {
                if (settings.BlockedPrograms.Any(p => string.Equals(NormalizeProgramName(p), execProg, StringComparison.OrdinalIgnoreCase)))
                    return new(SecurityAction.Deny, "program", $"调用包含已禁止的程序 '{execProg}'（如需放行，可经 ask_user 申请调整 security.rules.blocked-programs）。")
                    { BlockedKey = "security.rules.blocked-programs", AuditTarget = command };
            }
            var normalized = string.Join(' ', tokens);
            if (tokens.Length > 0)
            {
                var first = Path.GetFileName(tokens[0].Replace('\\', '/'));
                if (first.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) first = first[..^4];
                normalized = first + (tokens.Length > 1 ? " " + string.Join(' ', tokens.Skip(1)) : "");
            }
            foreach (var rule in settings.CommandRules)
            {
                var prefix = rule.Pattern.Trim();
                if (prefix.EndsWith(" *", StringComparison.Ordinal)) prefix = prefix[..^2].TrimEnd();
                bool PrefixMatch(string candidate) => candidate.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
                    (candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && candidate.Length > prefix.Length && char.IsWhiteSpace(candidate[prefix.Length]));
                if (!PrefixMatch(text) && !PrefixMatch(normalized)) continue;
                if (rule.Action == SecurityAction.Deny)
                    return new(SecurityAction.Deny, "command", "命令命中禁止规则（如需放行，可经 ask_user 申请调整 security.rules.commands）。")
                    { BlockedKey = "security.rules.commands", AuditTarget = command };
                // 显式匹配命令前缀规则时，复合语法或子壳/包装器（env/sudo/xargs/bash/cmd/eval 等）仍降级 Ask。
                result = new(compound ? SecurityAction.Ask : rule.Action, "command", "命令前缀规则；复合命令需要确认。") { AuditTarget = command };
                break;
            }
        }
        if (settings.BehaviorReviewEnabled && Regex.IsMatch(command,
                @"(?i)\b(?:rm|del|rmdir|format|diskpart|sudo|su|doas|pkexec|dd|mkfs(?:\.[a-z0-9]+)?|shred|wipefs|chmod|chown|chattr|crontab|systemctl|fdisk|parted|killall|pkill|reg|schtasks|curl|wget|invoke-expression|iex|remove-item|start-process)\b|(?:-[a-z]*[rf]{2}|-recurse|--force|reset\s+--hard|push\s+--force)"))
            return result.Action == SecurityAction.Deny ? result : new(SecurityAction.Ask, "behavior", "本地行为规则发现删除、提权、下载或破坏性命令，需要人工确认。") { AuditTarget = command };
        return result;
    }
}
