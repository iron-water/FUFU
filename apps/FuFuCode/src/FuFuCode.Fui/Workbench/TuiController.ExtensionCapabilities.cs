using System.Collections.Concurrent;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    // --- 静态扩展能力（MCP / 技能 / 脚本 / 当前项目配置）---

    private void OpenStaticMcpPicker(
        bool fromSettings = true,
        bool returnToSessionMcp = false,
        string? selectedValue = null,
        string query = "")
    {
        _extMcpFromSettings = fromSettings;
        _extMcpFromSessionMcp = returnToSessionMcp;
        var footer = fromSettings || returnToSessionMcp
            ? FuiStaticCapabilitiesWorkbench.McpFooter
            : FuiStaticCapabilitiesWorkbench.McpFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
        Begin("ext-mcp", _ =>
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildGlobalMcpChoices(snap),
                Title: FuiStaticCapabilitiesWorkbench.McpTitle,
                Query: query,
                SelectedValue: selectedValue,
                Footer: footer,
                PanelKind: FuiOverlayKind.Mcp));
        }, cancellable: true);
    }

    private void ToggleStaticMcpInline(FuiChoice? choice)
    {
        if (_job is not null || choice is null) return;
        var query = _picker?.View.Query ?? "";
        if (choice.Value == "toggle:trust-project-config")
        {
            ToggleMcpTrustProjectConfig(query);
            return;
        }
        if (choice.Value.StartsWith("mcp:global:", StringComparison.Ordinal))
        {
            var name = choice.Value["mcp:global:".Length..];
            ToggleMcpServerAndRefresh("global", name, fromProject: false, returnToDetail: false, query);
        }
    }

    private void AcceptStaticMcpChoice(FuiChoice choice)
    {
        var query = "";
        if (choice.Value == "toggle:trust-project-config")
        {
            ToggleMcpTrustProjectConfig(query);
            return;
        }
        if (choice.Value == "action:edit-global-mcp")
        {
            OpenConfigFileSafely("global");
            OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp, choice.Value);
            return;
        }
        if (choice.Value.StartsWith("error:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("info:", StringComparison.Ordinal))
        {
            if (choice.Value.StartsWith("error:", StringComparison.Ordinal))
                Error(choice.Detail ?? choice.Label);
            else
                Info(choice.Detail ?? choice.Label);
            OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp, choice.Value);
            return;
        }
        if (choice.Value.StartsWith("mcp:global:", StringComparison.Ordinal))
        {
            OpenStaticMcpDetail("global", choice.Value["mcp:global:".Length..], fromProject: false);
        }
    }

    private void ToggleMcpTrustProjectConfig(string query)
    {
        var fromSettings = _extMcpFromSettings;
        var fromSessionMcp = _extMcpFromSessionMcp;
        Begin("ext-mcp", _ =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var before = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
                var next = !before.TrustProjectConfig;
                FuFuCode.Core.Backend.StaticCapabilitiesCatalog.SetMcpTrustProjectConfig(next);
                var dataRoot = EffectiveDataRoot();
                if (!string.IsNullOrWhiteSpace(dataRoot))
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(
                        new FuFuCode.Core.Backend.PermissionLockStore(dataRoot, CurrentProjectPath()),
                        FuFuCode.Core.Backend.CapabilityRegistry.McpTrustProjectConfig,
                        before.TrustProjectConfig,
                        next);
                notice = $"信任项目级 MCP 配置：{(next ? "开" : "关")}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                error = ex.GetBaseException().Message;
            }
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
            var footer = fromSettings || fromSessionMcp
                ? FuiStaticCapabilitiesWorkbench.McpFooter
                : FuiStaticCapabilitiesWorkbench.McpFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
            return Task.FromResult(new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiStaticCapabilitiesWorkbench.BuildGlobalMcpChoices(snap),
                Title: FuiStaticCapabilitiesWorkbench.McpTitle,
                Query: query,
                SelectedValue: "toggle:trust-project-config",
                Footer: footer,
                PanelKind: FuiOverlayKind.Mcp,
                Error: error));
        });
    }

    private void OpenStaticMcpDetail(string scope, string name, bool fromProject, string? selectedValue = null)
    {
        _selectedMcpScope = scope;
        _selectedMcpName = name;
        _extMcpDetailFromProject = fromProject;
        var projectPath = fromProject ? CurrentProjectPath() : null;
        var dataRoot = EffectiveDataRoot();
        var backLabel = fromProject ? "当前项目配置" : "MCP 服务器";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.McpTitle;
        Begin("ext-mcp-detail", _ =>
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath, dataRoot: dataRoot);
            var list = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
                ? snap.ProjectServers
                : snap.GlobalServers;
            var server = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"未找到 MCP 服务器：{name}");
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildMcpDetailChoices(server, snap, backLabel),
                Title: $"{parentTitle} › {server.Name}",
                SelectedValue: selectedValue,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Mcp));
        }, cancellable: true);
    }

    private void AcceptStaticMcpDetailChoice(FuiChoice choice)
    {
        var scope = _selectedMcpScope ?? "global";
        var name = _selectedMcpName;
        var fromProject = _extMcpDetailFromProject;
        if (string.IsNullOrWhiteSpace(name))
        {
            if (fromProject) OpenProjectCapabilitiesPicker();
            else OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp);
            return;
        }
        if (choice.Value == "back")
        {
            var key = $"mcp:{scope}:{name}";
            if (fromProject) OpenProjectCapabilitiesPicker(selectedValue: key);
            else OpenStaticMcpPicker(_extMcpFromSettings, _extMcpFromSessionMcp, selectedValue: key);
            return;
        }
        if (choice.Value == "action:toggle")
        {
            ToggleMcpServerAndRefresh(scope, name, fromProject, returnToDetail: true, query: "");
            return;
        }
        if (choice.Value == "action:edit-file")
        {
            OpenConfigFileSafely(scope);
            OpenStaticMcpDetail(scope, name, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("fact:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticMcpDetail(scope, name, fromProject, selectedValue: choice.Value);
        }
    }

    private void ToggleMcpServerAndRefresh(string scope, string name, bool fromProject, bool returnToDetail, string query)
    {
        var projectPath = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase) ? CurrentProjectPath() : null;
        var dataRoot = EffectiveDataRoot();
        var jobId = returnToDetail ? "ext-mcp-detail" : fromProject ? "ext-project" : "ext-mcp";
        var backLabel = fromProject ? "当前项目配置" : "MCP 服务器";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.McpTitle;
        Begin(jobId, _ =>
        {
            string? notice = null;
            string? error = null;
            try
            {
                var before = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath, dataRoot: dataRoot);
                var list = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
                    ? before.ProjectServers
                    : before.GlobalServers;
                var current = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
                if (current is null)
                    error = $"未找到 MCP 服务器：{name}";
                else
                {
                    var nextEnabled = !current.Enabled;
                    var ok = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.SetMcpServerEnabled(
                        scope, name, nextEnabled, projectPath);
                    if (ok) notice = $"MCP 服务器 {name}：{(nextEnabled ? "已启用" : "已停用")}";
                    else error = $"未能更新 MCP 服务器 {name}（请检查配置文件 servers 对象）。";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                error = ex.GetBaseException().Message;
            }

            if (returnToDetail)
            {
                var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath, dataRoot: dataRoot);
                var list = string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase)
                    ? snap.ProjectServers
                    : snap.GlobalServers;
                var updated = list.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException($"未找到 MCP 服务器：{name}");
                return Task.FromResult(new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: FuiStaticCapabilitiesWorkbench.BuildMcpDetailChoices(updated, snap, backLabel),
                    Title: $"{parentTitle} › {updated.Name}",
                    SelectedValue: "action:toggle",
                    Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                    PanelKind: FuiOverlayKind.Mcp,
                    Error: error));
            }
            if (fromProject && projectPath is not null && !string.IsNullOrWhiteSpace(dataRoot))
            {
                var projSnap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
                return Task.FromResult(new Result(
                    Action: notice is null ? null : new(notice),
                    Choices: FuiStaticCapabilitiesWorkbench.BuildProjectChoices(projSnap),
                    Title: FuiStaticCapabilitiesWorkbench.ProjectTitle,
                    Query: query,
                    SelectedValue: $"mcp:{scope}:{name}",
                    Footer: FuiStaticCapabilitiesWorkbench.ProjectFooter,
                    PanelKind: FuiOverlayKind.Extensions,
                    Error: error));
            }
            var globalFooter = _extMcpFromSettings || _extMcpFromSessionMcp
                ? FuiStaticCapabilitiesWorkbench.McpFooter
                : FuiStaticCapabilitiesWorkbench.McpFooter.Replace("Esc 返回", "Esc 关闭", StringComparison.Ordinal);
            var globalSnap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadMcp(projectPath: null);
            return Task.FromResult(new Result(
                Action: notice is null ? null : new(notice),
                Choices: FuiStaticCapabilitiesWorkbench.BuildGlobalMcpChoices(globalSnap),
                Title: FuiStaticCapabilitiesWorkbench.McpTitle,
                Query: query,
                SelectedValue: $"mcp:{scope}:{name}",
                Footer: globalFooter,
                PanelKind: FuiOverlayKind.Mcp,
                Error: error));
        });
    }

    private void OpenStaticSkillsPicker(string? selectedValue = null, string query = "")
    {
        Begin("ext-skills", _ =>
        {
            var skills = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadSkills(projectPath: null);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildSkillsChoices(skills),
                Title: FuiStaticCapabilitiesWorkbench.SkillsTitle,
                Query: query,
                SelectedValue: selectedValue,
                Message: "未发现全局、兼容目录或内置技能。",
                Footer: FuiStaticCapabilitiesWorkbench.SkillsFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void AcceptStaticSkillsChoice(FuiChoice choice)
    {
        Begin("ext-skill-detail", _ =>
        {
            var skills = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadSkills(projectPath: null);
            var skill = skills.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.SkillChoiceKey(s), choice.Value, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("技能条目已变化，请按 F5 刷新。");
            _selectedSkillEntry = skill;
            _extSkillDetailFromProject = false;
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildSkillDetailChoices(skill, "技能"),
                Title: $"{FuiStaticCapabilitiesWorkbench.SkillsTitle} › {skill.Name}",
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenStaticSkillDetail(FuFuCode.Core.Backend.StaticSkillEntry skill, bool fromProject, string? selectedValue = null)
    {
        _selectedSkillEntry = skill;
        _extSkillDetailFromProject = fromProject;
        var backLabel = fromProject ? "当前项目配置" : "技能";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.SkillsTitle;
        OpenPicker("ext-skill-detail", $"{parentTitle} › {skill.Name}",
            FuiStaticCapabilitiesWorkbench.BuildSkillDetailChoices(skill, backLabel),
            options: new(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                Kind: FuiOverlayKind.Extensions),
            selectedValue: selectedValue);
    }

    private void AcceptStaticSkillDetailChoice(FuiChoice choice)
    {
        var skill = _selectedSkillEntry;
        var fromProject = _extSkillDetailFromProject;
        if (skill is null)
        {
            if (fromProject) OpenProjectCapabilitiesPicker();
            else OpenStaticSkillsPicker();
            return;
        }
        if (choice.Value == "back")
        {
            var key = FuiStaticCapabilitiesWorkbench.SkillChoiceKey(skill);
            if (fromProject) OpenProjectCapabilitiesPicker(selectedValue: key);
            else OpenStaticSkillsPicker(selectedValue: key);
            return;
        }
        if (choice.Value == "action:open-file" && !string.IsNullOrWhiteSpace(skill.SkillFilePath))
        {
            OpenTargetAndReport(skill.SkillFilePath, isDirectory: false);
            OpenStaticSkillDetail(skill, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value == "action:open-dir")
        {
            OpenTargetAndReport(skill.Directory, isDirectory: true);
            OpenStaticSkillDetail(skill, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("info:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("preview:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticSkillDetail(skill, fromProject, selectedValue: choice.Value);
        }
    }

    private void OpenStaticScriptsPicker(string? selectedValue = null, string query = "")
    {
        var dataRoot = EffectiveDataRoot();
        Begin("ext-scripts", _ =>
        {
            if (string.IsNullOrWhiteSpace(dataRoot))
            {
                return Task.FromResult(new Result(
                    Choices: FuiStaticCapabilitiesWorkbench.BuildScriptsChoices([], null),
                    Title: FuiStaticCapabilitiesWorkbench.ScriptsTitle,
                    Query: query,
                    SelectedValue: selectedValue,
                    Footer: FuiStaticCapabilitiesWorkbench.ScriptsFooter,
                    PanelKind: FuiOverlayKind.Extensions));
            }
            var scriptsDir = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.GlobalScriptsDirectory(dataRoot);
            var scripts = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadScripts(projectPath: null, dataRoot);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildScriptsChoices(scripts, scriptsDir),
                Title: FuiStaticCapabilitiesWorkbench.ScriptsTitle,
                Query: query,
                SelectedValue: selectedValue,
                Footer: FuiStaticCapabilitiesWorkbench.ScriptsFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void AcceptStaticScriptsChoice(FuiChoice choice)
    {
        if (choice.Value == "action:open-dir")
        {
            var dataRoot = EffectiveDataRoot();
            if (string.IsNullOrWhiteSpace(dataRoot))
                Error("未连接数据根，无法定位全局脚本目录。");
            else
                OpenTargetAndReport(FuFuCode.Core.Backend.StaticCapabilitiesCatalog.GlobalScriptsDirectory(dataRoot), isDirectory: true);
            OpenStaticScriptsPicker(selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("info:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticScriptsPicker(selectedValue: choice.Value);
            return;
        }
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root))
        {
            Error("未连接数据根，无法读取脚本详情。");
            OpenStaticScriptsPicker();
            return;
        }
        Begin("ext-script-detail", _ =>
        {
            var scripts = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadScripts(projectPath: null, root);
            var script = scripts.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.ScriptChoiceKey(s), choice.Value, StringComparison.Ordinal))
                ?? throw new InvalidOperationException("脚本条目已变化，请按 F5 刷新。");
            _selectedScriptEntry = script;
            _extScriptDetailFromProject = false;
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildScriptDetailChoices(script, "脚本与工具"),
                Title: $"{FuiStaticCapabilitiesWorkbench.ScriptsTitle} › {script.Name}",
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void OpenStaticScriptDetail(FuFuCode.Core.Backend.StaticScriptEntry script, bool fromProject, string? selectedValue = null)
    {
        _selectedScriptEntry = script;
        _extScriptDetailFromProject = fromProject;
        var backLabel = fromProject ? "当前项目配置" : "脚本与工具";
        var parentTitle = fromProject ? FuiStaticCapabilitiesWorkbench.ProjectTitle : FuiStaticCapabilitiesWorkbench.ScriptsTitle;
        OpenPicker("ext-script-detail", $"{parentTitle} › {script.Name}",
            FuiStaticCapabilitiesWorkbench.BuildScriptDetailChoices(script, backLabel),
            options: new(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                Kind: FuiOverlayKind.Extensions),
            selectedValue: selectedValue);
    }

    private void AcceptStaticScriptDetailChoice(FuiChoice choice)
    {
        var script = _selectedScriptEntry;
        var fromProject = _extScriptDetailFromProject;
        if (script is null)
        {
            if (fromProject) OpenProjectCapabilitiesPicker();
            else OpenStaticScriptsPicker();
            return;
        }
        if (choice.Value == "back")
        {
            var key = FuiStaticCapabilitiesWorkbench.ScriptChoiceKey(script);
            if (fromProject) OpenProjectCapabilitiesPicker(selectedValue: key);
            else OpenStaticScriptsPicker(selectedValue: key);
            return;
        }
        if (choice.Value == "action:open-manifest")
        {
            OpenTargetAndReport(script.ManifestPath, isDirectory: false);
            OpenStaticScriptDetail(script, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value == "action:open-dir")
        {
            OpenTargetAndReport(script.Directory, isDirectory: true);
            OpenStaticScriptDetail(script, fromProject, selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("fact:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenStaticScriptDetail(script, fromProject, selectedValue: choice.Value);
        }
    }

    private void OpenProjectCapabilitiesPicker(string? selectedValue = null, string query = "")
    {
        var projectPath = CurrentProjectPath();
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(projectPath))
        {
            OpenEmptyPanel("ext-project", FuiStaticCapabilitiesWorkbench.ProjectTitle,
                "当前没有打开项目。", FuiOverlayKind.Extensions, "Esc 返回");
            return;
        }
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            OpenEmptyPanel("ext-project", FuiStaticCapabilitiesWorkbench.ProjectTitle,
                "未连接数据根，无法读取项目信任与权限锁。", FuiOverlayKind.Extensions, "Esc 返回");
            return;
        }
        Begin("ext-project", _ =>
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            return Task.FromResult(new Result(
                Choices: FuiStaticCapabilitiesWorkbench.BuildProjectChoices(snap),
                Title: FuiStaticCapabilitiesWorkbench.ProjectTitle,
                Query: query,
                SelectedValue: selectedValue,
                Footer: FuiStaticCapabilitiesWorkbench.ProjectFooter,
                PanelKind: FuiOverlayKind.Extensions));
        }, cancellable: true);
    }

    private void ToggleProjectItemInline(FuiChoice? choice)
    {
        if (_job is not null || choice is null) return;
        var projectPath = CurrentProjectPath();
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot)) return;
        var query = _picker?.View.Query ?? "";
        if (choice.Value.StartsWith("trust:", StringComparison.Ordinal) &&
            Enum.TryParse<FuFuCode.Core.ProjectTrustDecision>(choice.Value["trust:".Length..], ignoreCase: true, out var decision))
        {
            var trust = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProjectTrust(projectPath, dataRoot);
            ClosePicker(preserveNavigation: true);
            ConfirmStaticProjectTrust(trust, decision, query);
            return;
        }
        if (choice.Value.StartsWith("mcp:project:", StringComparison.Ordinal))
        {
            ToggleMcpServerAndRefresh("project", choice.Value["mcp:project:".Length..], fromProject: true, returnToDetail: false, query);
        }
    }

    private void AcceptProjectCapabilitiesChoice(FuiChoice choice)
    {
        var projectPath = CurrentProjectPath();
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(dataRoot))
        {
            OpenProjectCapabilitiesPicker();
            return;
        }
        if (choice.Value.StartsWith("trust:", StringComparison.Ordinal) &&
            Enum.TryParse<FuFuCode.Core.ProjectTrustDecision>(choice.Value["trust:".Length..], ignoreCase: true, out var decision))
        {
            var trust = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProjectTrust(projectPath, dataRoot);
            ConfirmStaticProjectTrust(trust, decision, query: "");
            return;
        }
        if (choice.Value == "action:edit-project-mcp")
        {
            OpenConfigFileSafely("project");
            OpenProjectCapabilitiesPicker(selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("error:", StringComparison.Ordinal) ||
            choice.Value.StartsWith("info:", StringComparison.Ordinal))
        {
            if (choice.Value.StartsWith("error:", StringComparison.Ordinal))
                Error(choice.Detail ?? choice.Label);
            else
                Info(choice.Detail ?? choice.Label);
            OpenProjectCapabilitiesPicker(selectedValue: choice.Value);
            return;
        }
        if (choice.Value.StartsWith("mcp:project:", StringComparison.Ordinal))
        {
            OpenStaticMcpDetail("project", choice.Value["mcp:project:".Length..], fromProject: true);
            return;
        }
        if (choice.Value.StartsWith("skill:", StringComparison.Ordinal))
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            var skill = snap.Skills.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.SkillChoiceKey(s), choice.Value, StringComparison.Ordinal));
            if (skill is null) { Error("技能条目已变化，请按 F5 刷新。"); OpenProjectCapabilitiesPicker(); return; }
            OpenStaticSkillDetail(skill, fromProject: true);
            return;
        }
        if (choice.Value.StartsWith("script:", StringComparison.Ordinal))
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            var script = snap.Scripts.FirstOrDefault(s => string.Equals(FuiStaticCapabilitiesWorkbench.ScriptChoiceKey(s), choice.Value, StringComparison.Ordinal));
            if (script is null) { Error("脚本条目已变化，请按 F5 刷新。"); OpenProjectCapabilitiesPicker(); return; }
            OpenStaticScriptDetail(script, fromProject: true);
            return;
        }
        if (choice.Value.StartsWith("lock:", StringComparison.Ordinal))
        {
            var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            var lockEntry = snap.ProjectLocks.FirstOrDefault(l => string.Equals(FuiStaticCapabilitiesWorkbench.LockChoiceKey(l), choice.Value, StringComparison.Ordinal));
            if (lockEntry is null) { Error("权限锁条目已变化，请按 F5 刷新。"); OpenProjectCapabilitiesPicker(); return; }
            OpenProjectLockDetail(lockEntry);
        }
    }

    private void ConfirmStaticProjectTrust(
        FuFuCode.Core.ProjectTrustStatus trust,
        FuFuCode.Core.ProjectTrustDecision decision,
        string query)
    {
        var projectPath = trust.ProjectPath;
        var dataRoot = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(dataRoot)) return;
        OpenDialog(new FuiDialog(
            "capability:confirm",
            FuiRuntimeCatalogWorkbench.TrustChoiceLabel(decision),
            [FuiDialogField.Note("details", FuiRuntimeCatalogWorkbench.TrustDetail(trust))],
            [new("confirm", "确认"), new("cancel", "取消", Primary: true)],
            footerHint: "Tab 选择 · Enter 确认 · Esc 取消",
            onSubmit: (button, _) =>
            {
                if (button != "confirm")
                {
                    OpenProjectCapabilitiesPicker(selectedValue: "trust:" + decision, query: query);
                    return;
                }
                Begin("ext-project", _ =>
                {
                    string? notice = null;
                    string? error = null;
                    try
                    {
                        var beforeTrusted = trust.Decision == FuFuCode.Core.ProjectTrustDecision.Trust;
                        var updated = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.SetProjectTrust(projectPath, dataRoot, decision);
                        var afterTrusted = updated.Decision == FuFuCode.Core.ProjectTrustDecision.Trust;
                        if (TryGetPermissionLockStore() is { } lockStore)
                            FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(
                                lockStore, FuFuCode.Core.Backend.CapabilityRegistry.ProjectTrusted, beforeTrusted, afterTrusted, projectLayer: true);
                        notice = $"项目信任 · {FuiRuntimeCatalogWorkbench.TrustStatusLabel(updated.Decision)} · {updated.ProjectPath}";
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                    {
                        error = ex.GetBaseException().Message;
                    }
                    var snap = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
                    return Task.FromResult(new Result(
                        Action: notice is null ? null : new(notice),
                        Choices: FuiStaticCapabilitiesWorkbench.BuildProjectChoices(snap),
                        Title: FuiStaticCapabilitiesWorkbench.ProjectTitle,
                        Query: query,
                        Footer: FuiStaticCapabilitiesWorkbench.ProjectFooter,
                        PanelKind: FuiOverlayKind.Extensions,
                        Error: error));
                });
            },
            onCancel: _ => OpenProjectCapabilitiesPicker(selectedValue: "trust:" + decision, query: query)));
    }

    private void OpenProjectLockDetail(FuFuCode.Core.Backend.StaticLockEntry lockEntry, string? selectedValue = null)
    {
        _selectedLockEntry = lockEntry;
        OpenPicker("ext-lock-detail", $"{FuiStaticCapabilitiesWorkbench.ProjectTitle} › {lockEntry.Key}",
            FuiStaticCapabilitiesWorkbench.BuildLockDetailChoices(lockEntry, "当前项目配置"),
            options: new(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: FuiStaticCapabilitiesWorkbench.DetailFooter,
                Kind: FuiOverlayKind.Extensions),
            selectedValue: selectedValue);
    }

    private void AcceptProjectLockDetailChoice(FuiChoice choice)
    {
        var lockEntry = _selectedLockEntry;
        if (lockEntry is null || choice.Value == "back")
        {
            OpenProjectCapabilitiesPicker(selectedValue: lockEntry is null ? null : FuiStaticCapabilitiesWorkbench.LockChoiceKey(lockEntry));
            return;
        }
        if (choice.Value == "action:unlock-project-lock")
        {
            if (TryGetPermissionLockStore() is { } locks && !string.IsNullOrWhiteSpace(locks.ProjectFilePath))
            {
                var res = locks.ClearProject(lockEntry.Key);
                if (res.Success) Info($"已清除项目权限锁：{lockEntry.Key}");
                else Error(res.Message);
            }
            else
            {
                Error("当前无法访问项目权限锁存储。");
            }
            OpenProjectCapabilitiesPicker();
            return;
        }
        if (choice.Value.StartsWith("fact:", StringComparison.Ordinal))
        {
            Info(choice.Detail ?? choice.Label);
            OpenProjectLockDetail(lockEntry, selectedValue: choice.Value);
        }
    }

    private void OpenConfigFileSafely(string scope)
    {
        try
        {
            string anchor;
            string path;
            string initial;
            if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase))
            {
                var projectPath = CurrentProjectPath();
                if (string.IsNullOrWhiteSpace(projectPath))
                {
                    Error("当前没有打开项目，无法打开项目级 mcp.json。");
                    return;
                }
                anchor = Path.GetFullPath(projectPath);
                path = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ProjectMcpPath(anchor);
                initial = FuiStaticCapabilitiesWorkbench.InitialProjectMcpJson;
            }
            else
            {
                anchor = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.ResolveUserHome();
                path = FuFuCode.Core.Backend.StaticCapabilitiesCatalog.GlobalMcpPath(anchor);
                initial = FuiStaticCapabilitiesWorkbench.InitialGlobalMcpJson;
            }
            FuFuCode.Core.Backend.StaticCapabilitiesCatalog.EnsureConfigFileExists(anchor, path, initial);
            OpenTargetAndReport(path, isDirectory: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Error($"准备配置文件失败：{ex.GetBaseException().Message}");
        }
    }

    private void OpenTargetAndReport(string fullPath, bool isDirectory)
    {
        var result = FuiStaticCapabilitiesWorkbench.OpenTargetSafely(fullPath, isDirectory);
        if (result.Success)
        {
            Info(result.Message);
            return;
        }
        var copied = _clipboard.CopyText(fullPath);
        Info(result.Message + (copied.Success ? "\n（路径已复制）" : ""));
    }
}
