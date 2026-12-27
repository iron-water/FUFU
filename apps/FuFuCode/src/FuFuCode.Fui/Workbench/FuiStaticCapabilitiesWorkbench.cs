using Fumo.Kernel;
using System.Diagnostics;
using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal static class FuiStaticCapabilitiesWorkbench
{
    internal const string InstalledTitle = "已安装的扩展";
    internal const string InstalledSettingsTitle = "设置 › 扩展总览 › 已安装的扩展";
    internal const string McpTitle = "设置 › 扩展总览 › MCP 服务器";
    internal const string SkillsTitle = "设置 › 扩展总览 › 技能";
    internal const string ScriptsTitle = "设置 › 扩展总览 › 脚本与工具";
    internal const string ProjectTitle = "设置 › 扩展总览 › 当前项目配置";

    internal const string McpFooter = "↑↓ 选择 · Space 启停 · F5 刷新 · Enter 详情/执行 · Esc 返回";
    internal const string SkillsFooter = "↑↓ 选择 · F5 刷新 · Enter 详情/预览 · Esc 返回";
    internal const string ScriptsFooter = "只读 · ↑↓ 选择 · F5 刷新 · Enter 详情 · Esc 返回";
    internal const string ProjectFooter = "↑↓ 选择 · Space 切换 · F5 刷新 · Enter 详情/执行 · Esc 返回";
    internal const string DetailFooter = "↑↓ 选择 · Enter 执行/查看 · Esc 返回";

    internal const string JumpToGlobalMcpValue = "jump:settings-ext-mcp";
    internal const string JumpToSettingsExtensionsValue = "jump:settings-extensions";

    internal const string InitialGlobalMcpJson = "{\n  \"trustProjectConfig\": false,\n  \"servers\": {}\n}\n";
    internal const string InitialProjectMcpJson = "{\n  \"servers\": {}\n}\n";

    /// <summary>与统一文档抽取预算对齐（56,000 字符），不再在 24 行 / 4 KB 处硬腰斩 SKILL.md 预览。</summary>
    private const int MaxSkillPreviewBytes = DocumentExtractors.MaxExtractedChars;

    private static readonly HashSet<string> GuiEditorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "code", "code-insiders", "cursor", "codium", "subl", "sublime_text", "zed",
        "notepad", "notepad++", "gedit", "kate", "gvim", "neovide", "mate", "bbedit"
    };

    private static readonly HashSet<string> TerminalEditorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "vi", "vim", "nvim", "nano", "emacs", "pico", "hx", "helix", "micro", "kak", "less", "more"
    };

    internal static IReadOnlyList<FuiChoice> BuildGlobalMcpChoices(StaticMcpSnapshot snap)
    {
        var choices = new List<FuiChoice>(snap.GlobalServers.Count + snap.Errors.Count + 6)
        {
            new(
                "toggle:trust-project-config",
                $"{(snap.TrustProjectConfig ? "●" : "○")} 信任项目级 MCP 配置 · {(snap.TrustProjectConfig ? "开" : "关")}",
                $"文件  {snap.GlobalConfigPath}\n" +
                $"当前  {(snap.TrustProjectConfig ? "已开启" : "已关闭")}\n" +
                "说明  全局开关：开启后，已信任项目中的 .fumo/mcp.json 才会生效。",
                SearchText: "trustProjectConfig 信任 项目 mcp 全局 开关"),
            new(
                "action:edit-global-mcp",
                "▸ 编辑 mcp.json",
                $"路径  {snap.GlobalConfigPath}\n" +
                $"状态  {(snap.GlobalConfigExists ? "已存在" : "尚未创建（打开时安全创建空模板）")}",
                SearchText: $"edit 编辑 mcp.json {snap.GlobalConfigPath}")
        };

        AppendMcpErrors(choices, snap.Errors);

        var servers = snap.GlobalServers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        choices.Add(FuiChoiceGroups.Header($"全局服务器 · {servers.Length}"));
        if (servers.Length == 0)
        {
            choices.Add(new(
                "info:empty-global",
                "○ （暂无全局 MCP 服务器）",
                $"配置文件  {snap.GlobalConfigPath}\n可通过上方“编辑 mcp.json”添加服务器配置。"));
        }
        else
        {
            foreach (var server in servers)
                choices.Add(BuildMcpServerChoice(server, snap));
        }

        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildMcpDetailChoices(
        StaticMcpServerEntry server,
        StaticMcpSnapshot snap,
        string backLabel)
    {
        var choices = new List<FuiChoice>();
        choices.Add(FuiChoiceGroups.Header("操作"));
        choices.Add(new(
            "action:toggle",
            server.Enabled ? "▸ 停用此服务器" : "▸ 启用此服务器",
            $"{(server.Enabled ? "停用" : "启用")} {server.Name}（{ScopeLabel(server.Scope)}）\n文件  {server.FilePath}"));
        choices.Add(new(
            "action:edit-file",
            "▸ 编辑 mcp.json",
            $"文件  {server.FilePath}"));

        choices.Add(FuiChoiceGroups.Header("配置摘要（已脱敏）"));
        var gateNote = BuildMcpGateNote(server, snap);
        if (gateNote is not null)
            choices.Add(new("fact:gate", $"◌ 生效状态  {gateNote}", gateNote));
        else
            choices.Add(new("fact:state", $"状态  {(server.EffectivelyActive ? "已启用 · 可生效" : "已停用")}", FormatMcpDetail(server, snap)));

        choices.Add(new("fact:transport", $"传输  {server.Transport}", server.Transport));
        choices.Add(new("fact:target", $"目标  {TerminalText.SingleLine(server.RedactedSummary)}", server.RedactedSummary));
        choices.Add(new("fact:auth", $"认证  {server.AuthDescription ?? "未配置"}", server.AuthDescription ?? "未配置（不显示任何凭据值）"));
        var envKeys = server.EnvKeys.Count == 0 ? "无" : string.Join(", ", server.EnvKeys);
        choices.Add(new("fact:env", $"环境变量键  {envKeys}", "仅显示键名，不显示值：\n" + envKeys));
        var headerKeys = server.HeaderKeys.Count == 0 ? "无" : string.Join(", ", server.HeaderKeys);
        choices.Add(new("fact:headers", $"Header 键  {headerKeys}", "仅显示键名，不显示值：\n" + headerKeys));
        if (!string.IsNullOrWhiteSpace(server.WorkingDirectory))
            choices.Add(new("fact:cwd", $"工作目录  {server.WorkingDirectory}", server.WorkingDirectory));
        choices.Add(new("fact:timeout", $"超时  {server.TimeoutSeconds}s", $"{server.TimeoutSeconds} 秒"));
        choices.Add(new("fact:protocol", $"协议版本  {server.ProtocolVersion}", server.ProtocolVersion));
        choices.Add(new("fact:file", $"配置文件  {server.FilePath}", server.FilePath));

        choices.Add(FuiChoiceGroups.Header("导航"));
        choices.Add(new("back", $"← {backLabel}"));
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildSkillsChoices(IReadOnlyList<StaticSkillEntry> skills)
    {
        var ordered = skills
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => ScopeSortOrder(s.Scope))
            .ThenBy(s => s.Directory, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var choices = new List<FuiChoice>(ordered.Length);
        foreach (var skill in ordered)
            choices.Add(BuildSkillChoice(skill));
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildSkillDetailChoices(StaticSkillEntry skill, string backLabel)
    {
        var choices = new List<FuiChoice>();
        choices.Add(FuiChoiceGroups.Header("概况"));
        choices.Add(new("info:status", $"状态  {SkillStatusLabel(skill.Status)}", FormatSkillDetail(skill)));
        if (!string.IsNullOrWhiteSpace(skill.Error))
            choices.Add(new("info:error", $"说明  {TerminalText.SingleLine(skill.Error)}", skill.Error));

        choices.Add(FuiChoiceGroups.Header("操作"));
        if (skill.IsBrokenLink)
        {
            choices.Add(new("info:broken", "× 断链目标不存在，无法打开", skill.Error ?? skill.Directory));
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(skill.SkillFilePath))
                choices.Add(new("action:open-file", "▸ 打开 SKILL.md", skill.SkillFilePath));
            choices.Add(new("action:open-dir", "▸ 打开技能目录", skill.Directory));
        }

        if (!skill.IsBrokenLink && ReadSkillPreview(skill, out var previewTruncated) is { Length: > 0 } preview)
        {
            choices.Add(FuiChoiceGroups.Header(previewTruncated ? "SKILL.md 预览（已截断）" : "SKILL.md 预览"));
            var previewLines = preview.Split('\n');
            for (var i = 0; i < previewLines.Length; i++)
            {
                var line = previewLines[i];
                var shown = string.IsNullOrEmpty(line) ? " " : TerminalText.SingleLine(line);
                choices.Add(new($"preview:{i}", shown, preview, SearchText: line));
            }
        }

        choices.Add(FuiChoiceGroups.Header("导航"));
        choices.Add(new("back", $"← {backLabel}"));
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildScriptsChoices(
        IReadOnlyList<StaticScriptEntry> scripts,
        string? scriptsDir)
    {
        var choices = new List<FuiChoice>(scripts.Count + 4);
        if (!string.IsNullOrWhiteSpace(scriptsDir))
        {
            choices.Add(new(
                "action:open-dir",
                "▸ 打开脚本目录",
                $"目录  {scriptsDir}\n说明  只读扫描工具清单，不会执行任何脚本。",
                SearchText: $"open dir 目录 {scriptsDir}"));
        }

        var ordered = scripts
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Scope, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        choices.Add(FuiChoiceGroups.Header($"脚本与工具 · {ordered.Length}"));
        if (ordered.Length == 0)
        {
            choices.Add(new(
                "info:empty-scripts",
                "○ （暂无脚本工具清单）",
                string.IsNullOrWhiteSpace(scriptsDir)
                    ? "未连接数据根，无法定位全局 tools 目录。"
                    : $"目录  {scriptsDir}\n说明  未发现 *.json 脚本工具清单；只读，不执行脚本。"));
        }
        else
        {
            foreach (var script in ordered)
                choices.Add(BuildScriptChoice(script));
        }

        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildScriptDetailChoices(StaticScriptEntry script, string backLabel)
    {
        var choices = new List<FuiChoice>();
        choices.Add(FuiChoiceGroups.Header("操作"));
        if (!string.Equals(script.ManifestPath, script.Directory, StringComparison.OrdinalIgnoreCase))
            choices.Add(new("action:open-manifest", "▸ 打开清单文件", script.ManifestPath));
        choices.Add(new("action:open-dir", "▸ 打开脚本目录", script.Directory));

        choices.Add(FuiChoiceGroups.Header("元数据（只读 · 不执行）"));
        choices.Add(new("fact:name", $"名称  {script.Name}", FormatScriptDetail(script)));
        choices.Add(new("fact:status", $"状态  {ScriptStatusLabel(script.Status)}", script.Error ?? ScriptStatusLabel(script.Status)));
        choices.Add(new("fact:scope", $"作用域  {ScopeLabel(script.Scope)}", script.Scope));
        choices.Add(new("fact:lang", $"语言  {(string.IsNullOrWhiteSpace(script.Language) ? "未声明" : script.Language)}", script.Language));
        if (!string.IsNullOrWhiteSpace(script.Description))
            choices.Add(new("fact:desc", $"描述  {TerminalText.SingleLine(script.Description)}", script.Description));
        choices.Add(new("fact:manifest", $"清单  {script.ManifestPath}", script.ManifestPath));
        choices.Add(new("fact:dir", $"目录  {script.Directory}", script.Directory));
        if (!string.IsNullOrWhiteSpace(script.Error))
            choices.Add(new("fact:error", $"异常  {TerminalText.SingleLine(script.Error)}", script.Error));

        choices.Add(FuiChoiceGroups.Header("导航"));
        choices.Add(new("back", $"← {backLabel}"));
        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildProjectChoices(StaticProjectCapabilitiesSnapshot snap)
    {
        var isTrusted = snap.Trust.Decision == ProjectTrustDecision.Trust;
        var choices = new List<FuiChoice>();

        choices.Add(FuiChoiceGroups.Header($"项目信任 · {TrustLabel(snap.Trust.Decision)}"));
        choices.Add(new(
            "info:project-trust",
            $"{(isTrusted ? "●" : "○")} 项目路径  {snap.ProjectPath}",
            FuiRuntimeCatalogWorkbench.TrustDetail(snap.Trust),
            SearchText: $"project trust 信任 {snap.ProjectPath}"));
        foreach (var decision in Enum.GetValues<ProjectTrustDecision>())
        {
            if (decision == snap.Trust.Decision) continue;
            choices.Add(new(
                "trust:" + decision,
                $"▸ {FuiRuntimeCatalogWorkbench.TrustChoiceLabel(decision)}",
                FuiRuntimeCatalogWorkbench.TrustDetail(snap.Trust),
                SearchText: $"trust 信任 {decision} {FuiRuntimeCatalogWorkbench.TrustChoiceLabel(decision)}"));
        }

        if (!string.IsNullOrWhiteSpace(snap.Mcp.ProjectConfigPath))
        {
            choices.Add(new(
                "action:edit-project-mcp",
                "▸ 编辑项目 mcp.json",
                $"路径  {snap.Mcp.ProjectConfigPath}\n" +
                $"状态  {(snap.Mcp.ProjectConfigExists ? "已存在" : "尚未创建（打开时安全创建空模板）")}",
                SearchText: $"edit project mcp.json {snap.Mcp.ProjectConfigPath}"));
        }

        AppendMcpErrors(choices, snap.Mcp.Errors);

        var mcpGateSuffix = !snap.Mcp.TrustProjectConfig && !isTrusted
            ? "（全局项目 MCP 信任关闭 · 项目未受信任）"
            : !snap.Mcp.TrustProjectConfig
                ? "（全局项目 MCP 信任关闭）"
                : !isTrusted
                    ? "（项目未受信任）"
                    : "";
        var projectServers = snap.Mcp.ProjectServers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        choices.Add(FuiChoiceGroups.Header($"项目 MCP 服务器 · {projectServers.Length}{mcpGateSuffix}"));
        if (projectServers.Length == 0)
        {
            choices.Add(new(
                "info:empty-project-mcp",
                "○ （暂无项目 MCP 服务器）",
                $"配置文件  {snap.Mcp.ProjectConfigPath ?? "（无）"}"));
        }
        else
        {
            foreach (var server in projectServers)
                choices.Add(BuildMcpServerChoice(server, snap.Mcp));
        }

        var skillsSuffix = isTrusted ? "" : "（项目未受信任）";
        var projectSkills = snap.Skills
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => ScopeSortOrder(s.Scope))
            .ToArray();
        choices.Add(FuiChoiceGroups.Header($"项目技能 · {projectSkills.Length}{skillsSuffix}"));
        if (projectSkills.Length == 0)
            choices.Add(new("info:empty-project-skills", "○ （暂无项目技能）", "未在项目目录中发现技能。"));
        else
            foreach (var skill in projectSkills)
                choices.Add(BuildSkillChoice(skill));

        var scriptsSuffix = isTrusted ? "" : "（项目未受信任）";
        var projectScripts = snap.Scripts
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        choices.Add(FuiChoiceGroups.Header($"项目脚本与工具 · {projectScripts.Length}{scriptsSuffix}"));
        if (projectScripts.Length == 0)
            choices.Add(new("info:empty-project-scripts", "○ （暂无项目脚本）", "未在 .fumo/tools 中发现脚本工具清单。"));
        else
            foreach (var script in projectScripts)
                choices.Add(BuildScriptChoice(script));

        var projectLocks = snap.ProjectLocks
            .OrderBy(l => l.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        choices.Add(FuiChoiceGroups.Header($"项目权限锁 · {projectLocks.Length}"));
        if (projectLocks.Length == 0)
        {
            choices.Add(new("info:empty-project-locks", "○ （暂无项目权限锁）",
                $"文件  {StaticCapabilitiesCatalog.ProjectLocksPath(snap.ProjectPath)}"));
        }
        else
        {
            foreach (var lockEntry in projectLocks)
            {
                var stateLabel = LockStateLabel(lockEntry.State);
                var glyph = lockEntry.State == PermissionLockState.Locked ? "●"
                    : lockEntry.State == PermissionLockState.Bounded ? "◐" : "○";
                choices.Add(new(
                    LockChoiceKey(lockEntry),
                    $"{glyph} {lockEntry.Key} · {stateLabel} · {lockEntry.SetBy}",
                    FormatLockDetail(lockEntry),
                    SearchText: $"{lockEntry.Key} {stateLabel} {lockEntry.SetBy} lock 锁"));
            }
        }

        return choices;
    }

    internal static IReadOnlyList<FuiChoice> BuildLockDetailChoices(StaticLockEntry lockEntry, string backLabel) =>
    [
        FuiChoiceGroups.Header("操作"),
        new("action:unlock-project-lock", "▸ 清除此项目权限锁", $"从项目层移除 {lockEntry.Key} 的锁定/范围约束"),
        FuiChoiceGroups.Header("权限锁详情"),
        new("fact:key", $"键  {lockEntry.Key}", lockEntry.Key),
        new("fact:layer", $"层  {lockEntry.Layer}", lockEntry.Layer),
        new("fact:state", $"状态  {LockStateLabel(lockEntry.State)}", LockStateLabel(lockEntry.State)),
        new("fact:by", $"设置者  {lockEntry.SetBy}", lockEntry.SetBy),
        new("fact:bound", $"范围  {lockEntry.BoundJson ?? "无"}", lockEntry.BoundJson ?? "无"),
        new("fact:at", $"时间  {(lockEntry.At is { } at ? at.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "未记录")}",
            lockEntry.At?.ToString("O") ?? "未记录"),
        FuiChoiceGroups.Header("导航"),
        new("back", $"← {backLabel}")
    ];

    internal static string McpChoiceKey(StaticMcpServerEntry server) =>
        $"mcp:{server.Scope}:{server.Name}";

    internal static string SkillChoiceKey(StaticSkillEntry skill) =>
        $"skill:{skill.Scope}|{skill.Directory}";

    internal static string ScriptChoiceKey(StaticScriptEntry script) =>
        $"script:{script.Scope}|{script.ManifestPath}";

    internal static string LockChoiceKey(StaticLockEntry lockEntry) =>
        $"lock:{lockEntry.Key}";

    internal static string TrustLabel(ProjectTrustDecision? decision) =>
        FuiRuntimeCatalogWorkbench.TrustStatusLabel(decision);

    internal static string ScopeLabel(string scope) => scope.ToLowerInvariant() switch
    {
        "builtin" => "内置",
        "global" => "全局",
        "compat" => "兼容目录",
        "project" => "项目",
        _ => scope
    };

    internal static string SkillStatusLabel(string status) => status.ToLowerInvariant() switch
    {
        "active" => "启用",
        "manual" => "仅手动",
        "broken" => "断链",
        "empty" => "空目录",
        "shadowed" => "被覆盖",
        "blocked" => "未信任",
        "error" => "异常",
        _ => status
    };

    internal static string ScriptStatusLabel(string status) => status.ToLowerInvariant() switch
    {
        "active" => "可用",
        "blocked" => "未信任",
        "error" => "异常",
        _ => status
    };

    internal static string LockStateLabel(PermissionLockState state) => state switch
    {
        PermissionLockState.Locked => "已锁定",
        PermissionLockState.Bounded => "范围受限",
        PermissionLockState.Free => "自由",
        _ => state.ToString()
    };

    internal static string FormatMcpDetail(StaticMcpServerEntry server, StaticMcpSnapshot snap)
    {
        var lines = new List<string>
        {
            $"名称  {server.Name}",
            $"作用域  {ScopeLabel(server.Scope)}",
            $"状态  {(server.Enabled ? "已启用" : "已停用")}" +
                (BuildMcpGateNote(server, snap) is { } gate ? $"（{gate}）" : server.EffectivelyActive ? "（可生效）" : ""),
            $"传输  {server.Transport}",
            $"目标  {server.RedactedSummary}",
            $"认证  {server.AuthDescription ?? "未配置"}",
            $"环境变量键  {(server.EnvKeys.Count == 0 ? "无" : string.Join(", ", server.EnvKeys))}",
            $"Header 键  {(server.HeaderKeys.Count == 0 ? "无" : string.Join(", ", server.HeaderKeys))}",
        };
        if (!string.IsNullOrWhiteSpace(server.WorkingDirectory))
            lines.Add($"工作目录  {server.WorkingDirectory}");
        lines.Add($"超时  {server.TimeoutSeconds}s");
        lines.Add($"协议版本  {server.ProtocolVersion}");
        lines.Add($"文件  {server.FilePath}");
        lines.Add("提示  仅展示脱敏元数据，绝不显示密钥、环境变量值或 Header 值。");
        return string.Join('\n', lines);
    }

    internal static string FormatSkillDetail(StaticSkillEntry skill)
    {
        var lines = new List<string>
        {
            $"名称  {skill.Name}",
            $"来源  {ScopeLabel(skill.Scope)}",
            $"状态  {SkillStatusLabel(skill.Status)}",
            $"目录  {skill.Directory}",
            $"根目录  {skill.RootPath}"
        };
        if (!string.IsNullOrWhiteSpace(skill.SkillFilePath))
            lines.Add($"文件  {skill.SkillFilePath}");
        if (!string.IsNullOrWhiteSpace(skill.Description))
            lines.Add($"描述  {skill.Description}");
        if (skill.Status is "active" or "manual")
            lines.Add($"调用  /skill:{skill.Name}");
        if (!string.IsNullOrWhiteSpace(skill.Error))
            lines.Add($"异常  {skill.Error}");
        return string.Join('\n', lines);
    }

    internal static string FormatScriptDetail(StaticScriptEntry script)
    {
        var lines = new List<string>
        {
            $"名称  {script.Name}",
            $"来源  {ScopeLabel(script.Scope)}",
            $"状态  {ScriptStatusLabel(script.Status)}",
            $"语言  {(string.IsNullOrWhiteSpace(script.Language) ? "未声明" : script.Language)}",
            $"清单  {script.ManifestPath}",
            $"目录  {script.Directory}"
        };
        if (!string.IsNullOrWhiteSpace(script.Description))
            lines.Add($"描述  {script.Description}");
        if (!string.IsNullOrWhiteSpace(script.Error))
            lines.Add($"异常  {script.Error}");
        lines.Add("说明  只读元数据，不会执行脚本。");
        return string.Join('\n', lines);
    }

    internal static string FormatLockDetail(StaticLockEntry lockEntry)
    {
        var lines = new List<string>
        {
            $"键  {lockEntry.Key}",
            $"层  {lockEntry.Layer}",
            $"状态  {LockStateLabel(lockEntry.State)}",
            $"设置者  {lockEntry.SetBy}"
        };
        if (!string.IsNullOrWhiteSpace(lockEntry.BoundJson))
            lines.Add($"范围  {lockEntry.BoundJson}");
        if (lockEntry.At is { } at)
            lines.Add($"时间  {at.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        lines.Add("说明  只读视图。");
        return string.Join('\n', lines);
    }

    internal static string? ReadSkillPreview(StaticSkillEntry skill) =>
        ReadSkillPreview(skill, out _);

    internal static string? ReadSkillPreview(StaticSkillEntry skill, out bool truncated)
    {
        truncated = false;
        if (skill.IsBrokenLink || string.IsNullOrWhiteSpace(skill.SkillFilePath)) return null;
        try
        {
            if (PlatformFs.IsSymlinkOrReparsePoint(skill.Directory))
            {
                var target = new DirectoryInfo(skill.Directory).ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists) return null;
            }
            if (!File.Exists(skill.SkillFilePath)) return null;
            using var stream = new FileStream(skill.SkillFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var readLen = (int)Math.Min(stream.Length, MaxSkillPreviewBytes);
            if (readLen <= 0) return null;
            var buffer = new byte[readLen];
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) return null;
            truncated = stream.Length > read;
            var result = new UTF8Encoding(false, throwOnInvalidBytes: false).GetString(buffer, 0, read)
                .Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .TrimEnd('\n');
            if (truncated)
                result += "\n…（预览已截断）";
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static FuiLinkOpenResult OpenTargetSafely(string fullPath, bool isDirectory)
    {
        string normalized;
        try
        {
            normalized = Path.GetFullPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new(false, $"路径无效：{ex.Message}");
        }

        if (isDirectory ? !Directory.Exists(normalized) : !File.Exists(normalized))
            return new(false, $"目标不存在：{normalized}");

        if (!isDirectory)
        {
            var editorRaw = FirstNonEmpty(
                Environment.GetEnvironmentVariable("VISUAL"),
                Environment.GetEnvironmentVariable("EDITOR"));
            if (!string.IsNullOrWhiteSpace(editorRaw) && TryParseEditorCommand(editorRaw, out var exe, out var extraArgs))
            {
                var exeName = Path.GetFileNameWithoutExtension(exe);
                if (TerminalEditorNames.Contains(exeName))
                {
                    return new(false,
                        $"检测到终端编辑器 ({exeName})，为避免占用 FUI 终端未直接启动；请在新终端执行：{exe} \"{normalized}\"");
                }
                if (GuiEditorNames.Contains(exeName))
                {
                    try
                    {
                        var psi = new ProcessStartInfo
                        {
                            FileName = exe,
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardInput = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        };
                        foreach (var arg in extraArgs) psi.ArgumentList.Add(arg);
                        psi.ArgumentList.Add(normalized);
                        using var proc = Process.Start(psi);
                        if (proc is not null)
                        {
                            try { proc.StandardInput.Close(); } catch { }
                            return new(true, $"已在 {exeName} 打开：{Path.GetFileName(normalized)}");
                        }
                    }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
                    {
                        // 回退到系统默认打开方式。
                    }
                }
            }
        }

        return FuiFileLinks.Open(FuiFileLinks.BuildFileUri(normalized));
    }

    private static FuiChoice BuildMcpServerChoice(StaticMcpServerEntry server, StaticMcpSnapshot snap)
    {
        var gateNote = BuildMcpGateNote(server, snap);
        var glyph = !server.Enabled ? "○" : gateNote is not null ? "◌" : "●";
        var status = !server.Enabled ? "已停用" : gateNote is not null ? $"已启用 · {gateNote}" : "已启用";
        return new(
            McpChoiceKey(server),
            $"{glyph} {server.Name} · {server.Transport} · {status}",
            FormatMcpDetail(server, snap),
            SearchText: $"{server.Name} {server.Scope} {server.Transport} {status} {server.RedactedSummary}");
    }

    private static FuiChoice BuildSkillChoice(StaticSkillEntry skill)
    {
        var glyph = skill.Status switch
        {
            "active" or "manual" => "●",
            "broken" or "error" => "×",
            "empty" => "○",
            "shadowed" or "blocked" => "◌",
            _ => "·"
        };
        var scopeLabel = ScopeLabel(skill.Scope);
        var statusLabel = SkillStatusLabel(skill.Status);
        return new(
            SkillChoiceKey(skill),
            $"{glyph} {skill.Name} · {scopeLabel} · {statusLabel}",
            FormatSkillDetail(skill),
            SearchText: $"{skill.Name} {skill.Scope} {scopeLabel} {statusLabel} {skill.Description} {skill.Error}");
    }

    private static FuiChoice BuildScriptChoice(StaticScriptEntry script)
    {
        var glyph = script.Status switch
        {
            "active" => "●",
            "blocked" => "◌",
            "error" => "×",
            _ => "○"
        };
        var statusLabel = ScriptStatusLabel(script.Status);
        var langSuffix = string.IsNullOrWhiteSpace(script.Language) ? "" : $" · {script.Language}";
        return new(
            ScriptChoiceKey(script),
            $"{glyph} {script.Name} · {statusLabel}{langSuffix}",
            FormatScriptDetail(script),
            SearchText: $"{script.Name} {script.Scope} {script.Language} {statusLabel} {script.Description} {script.Error}");
    }

    private static void AppendMcpErrors(List<FuiChoice> choices, IReadOnlyList<string> errors)
    {
        if (errors.Count == 0) return;
        choices.Add(FuiChoiceGroups.Header($"配置异常 · {errors.Count}"));
        for (var i = 0; i < errors.Count; i++)
        {
            var err = errors[i];
            choices.Add(new(
                $"error:{i}",
                $"× {TerminalText.SingleLine(err)}",
                err,
                SearchText: err));
        }
    }

    private static string? BuildMcpGateNote(StaticMcpServerEntry server, StaticMcpSnapshot snap)
    {
        if (!server.Enabled || server.EffectivelyActive ||
            !string.Equals(server.Scope, "project", StringComparison.OrdinalIgnoreCase))
            return null;
        if (!snap.TrustProjectConfig && !snap.ProjectTrusted)
            return "全局未开启且项目未受信任";
        if (!snap.TrustProjectConfig)
            return "全局未开启项目 MCP 信任";
        if (!snap.ProjectTrusted)
            return "项目未受信任";
        return null;
    }

    private static int ScopeSortOrder(string scope) => scope.ToLowerInvariant() switch
    {
        "project" => 0,
        "global" => 1,
        "compat" => 2,
        "builtin" => 3,
        _ => 4
    };

    private static string? FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static bool TryParseEditorCommand(string raw, out string executable, out List<string> args)
    {
        executable = "";
        args = [];
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuote = '\0';
        foreach (var ch in raw.Trim())
        {
            if (inQuote != '\0')
            {
                if (ch == inQuote) inQuote = '\0';
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                inQuote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        if (tokens.Count == 0) return false;
        executable = tokens[0];
        for (var i = 1; i < tokens.Count; i++) args.Add(tokens[i]);
        return true;
    }
}
