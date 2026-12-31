using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.App.Infrastructure;
using FuFuCode.App.ViewModels;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.Views;

public sealed partial class SettingsExtensionsView
{
    private void RebuildMcp(SettingsPageViewModel vm)
    {
        _mcp.Children.Clear();
        var hasHeader = false;
        TextBlock NextHeader(string text)
        {
            var header = SettingsLayout.GroupHeader(text, first: !hasHeader);
            hasHeader = true;
            return header;
        }

        AppendStatusNotes(_mcp, vm);
        var snap = vm.GlobalMcpSnapshot;
        if (snap is not null)
        {
            foreach (var error in snap.Errors)
                _mcp.Children.Add(SettingsLayout.Note(error, warning: true));
        }

        var search = vm.SearchText;
        var configRows = new List<Control>();
        if (MatchesSearch(search, "信任项目级 MCP 配置 trustProjectConfig mcp.trust-project-config 信任 项目"))
        {
            var trustToggle = new ToggleSwitch
            {
                OnContent = "",
                OffContent = "",
                IsChecked = snap?.TrustProjectConfig == true,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(trustToggle, "marketplace-mcp-trust-project");
            trustToggle.IsCheckedChanged += (_, _) =>
            {
                if (!_syncing)
                    vm.SetMcpTrustProjectConfig(trustToggle.IsChecked == true);
            };
            Control control = trustToggle;
            if (vm.ResolveExtensionLockStore() is { } mcpLocks &&
                CapabilityRegistry.TryResolve(CapabilityRegistry.McpTrustProjectConfig, out var mcpTrustEntry))
            {
                var lockBtn = SettingsLockControl.Create(
                    mcpTrustEntry,
                    mcpLocks,
                    readCurrentValue: () => System.Text.Json.JsonSerializer.SerializeToElement(vm.GlobalMcpSnapshot?.TrustProjectConfig == true),
                    onChanged: vm.RefreshStaticCapabilities,
                    automationId: "marketplace-mcp-trust-project-lock");
                var rowControls = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center
                };
                rowControls.Children.Add(trustToggle);
                rowControls.Children.Add(lockBtn);
                control = rowControls;
            }
            configRows.Add(SettingsLayout.Row("信任项目级 MCP 配置", null, control, "ShieldCheckmark"));
        }

        var globalPath = vm.GlobalMcpConfigPath;
        if (MatchesSearch(search, "配置文件 mcp.json 打开", globalPath))
        {
            var openBtn = new Button { Content = "打开 mcp.json", VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetAutomationId(openBtn, "marketplace-mcp-open-config");
            openBtn.Click += (_, _) => vm.OpenGlobalMcpConfig();
            configRows.Add(SettingsLayout.Row("配置文件", globalPath, openBtn, "Document"));
        }

        if (configRows.Count > 0)
        {
            _mcp.Children.Add(NextHeader("配置"));
            _mcp.Children.Add(SettingsLayout.Group(configRows.ToArray()));
        }

        var serverRows = new List<Control>();
        foreach (var server in vm.GlobalMcpServers)
        {
            if (!MatchesSearch(search, server.Name, server.Transport, server.RedactedSummary, "mcp"))
                continue;
            serverRows.Add(BuildMcpServerRow(vm, server));
        }

        if (serverRows.Count > 0)
        {
            _mcp.Children.Add(NextHeader("全局服务器"));
            _mcp.Children.Add(SettingsLayout.Group(serverRows.ToArray()));
        }
        else if (string.IsNullOrWhiteSpace(search))
        {
            _mcp.Children.Add(SettingsLayout.Note("暂无全局 MCP 服务器"));
        }
        else if (!hasHeader)
        {
            _mcp.Children.Add(SettingsLayout.Note("没有匹配的 MCP 配置"));
        }
    }

    private Control BuildMcpServerRow(SettingsPageViewModel vm, StaticMcpServerEntry server)
    {
        var statusTag = server.Enabled
            ? (server.EffectivelyActive ? "已启用" : "已启用 · 受信任门禁拦截")
            : "已停用";
        var subtitle = $"{server.Transport} · {statusTag} · {server.RedactedSummary}";

        var toggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            IsChecked = server.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(toggle, $"marketplace-mcp-toggle-{server.Scope}-{server.Name}");
        toggle.IsCheckedChanged += (_, _) =>
        {
            var isChecked = toggle.IsChecked == true;
            if (!_syncing && isChecked != server.Enabled)
                vm.SetMcpServerEnabled(server, isChecked);
        };

        var chevron = new PathIcon { Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
        IconResources.Apply(chevron, "Icon.ChevronRight");
        chevron.Classes.Add("meta");

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        controls.Children.Add(toggle);
        controls.Children.Add(chevron);

        var row = SettingsLayout.JumpRowWithControls(server.Name, subtitle, controls,
            () => vm.OpenMcpDetail(server), "PlugConnected");
        SettingsLayout.SetSearchTerms(row, $"{server.Name} {server.Transport} {server.RedactedSummary} {statusTag}");
        AutomationProperties.SetName(row, "打开 MCP 服务器：" + server.Name);
        AutomationProperties.SetAutomationId(row, $"marketplace-mcp-open-{server.Scope}-{server.Name}");
        return row;
    }

    private void RebuildMcpDetail(SettingsPageViewModel vm, StackPanel host, bool projectScope)
    {
        host.Children.Clear();
        AppendStatusNotes(host, vm);

        var server = vm.SelectedMcpServer(projectScope);
        if (server is null)
        {
            host.Children.Add(SettingsLayout.Note("未找到该 MCP 服务器", warning: true));
            return;
        }

        var statusLabel = server.Enabled
            ? (server.EffectivelyActive ? "已启用" : "已启用 · 受信任门禁拦截")
            : "已停用";

        var openBtn = new Button { Content = "打开 mcp.json", VerticalAlignment = VerticalAlignment.Center };
        openBtn.Click += (_, _) =>
        {
            if (projectScope) vm.OpenProjectMcpConfig();
            else vm.OpenGlobalMcpConfig();
        };

        var enableToggle = new ToggleSwitch
        {
            OnContent = "",
            OffContent = "",
            IsChecked = server.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(enableToggle, $"marketplace-mcp-detail-toggle-{server.Scope}-{server.Name}");
        enableToggle.IsCheckedChanged += (_, _) =>
        {
            if (!_syncing && (enableToggle.IsChecked == true) != server.Enabled)
                vm.SetMcpServerEnabled(server, enableToggle.IsChecked == true);
        };

        var overview = new List<Control>
        {
            SettingsLayout.Row(server.Name, server.RedactedSummary, MonoBadge(statusLabel), "PlugConnected"),
            SettingsLayout.ToggleRow("启用", null, enableToggle, "Settings"),
            SettingsLayout.Row("传输协议", null, MonoBadge(server.Transport), "Code"),
            SettingsLayout.Row("配置文件", server.FilePath, openBtn, "Document"),
            SettingsLayout.Row("超时", null, MonoBadge($"{server.TimeoutSeconds}s"), "Info"),
            SettingsLayout.Row("协议版本", null, MonoBadge(server.ProtocolVersion), "Info"),
        };
        if (!string.IsNullOrWhiteSpace(server.WorkingDirectory))
            overview.Add(SettingsLayout.Row("工作目录", server.WorkingDirectory, null, "Folder"));

        host.Children.Add(SettingsLayout.GroupHeader("概览", first: true));
        host.Children.Add(SettingsLayout.Group(overview.ToArray()));

        var authRows = new List<Control>
        {
            SettingsLayout.Row("认证方式", null, MonoBadge(server.AuthDescription ?? "无"), "Key"),
            SettingsLayout.Row("环境变量键名", server.EnvKeys.Count > 0 ? string.Join("、", server.EnvKeys) : "无", null, "Code"),
            SettingsLayout.Row("Header 键名", server.HeaderKeys.Count > 0 ? string.Join("、", server.HeaderKeys) : "无", null, "Code"),
        };
        host.Children.Add(SettingsLayout.GroupHeader("认证与键名"));
        host.Children.Add(SettingsLayout.Group(authRows.ToArray()));
    }

    private void RebuildSkills(SettingsPageViewModel vm)
    {
        _skills.Children.Clear();
        AppendStatusNotes(_skills, vm);

        var search = vm.SearchText;
        var rows = new List<Control>();
        foreach (var skill in vm.GlobalSkills)
        {
            var scopeLabel = SettingsPageViewModel.FormatSkillScope(skill.Scope);
            var statusLabel = SettingsPageViewModel.FormatSkillStatus(skill.Status);
            if (!MatchesSearch(search, skill.Name, scopeLabel, statusLabel, skill.Description, skill.Error, skill.Directory))
                continue;
            rows.Add(BuildSkillRow(vm, skill, projectScope: false));
        }

        if (rows.Count > 0)
        {
            _skills.Children.Add(SettingsLayout.GroupHeader("技能", first: true));
            _skills.Children.Add(SettingsLayout.Group(rows.ToArray()));
        }
        else if (!string.IsNullOrWhiteSpace(search))
        {
            _skills.Children.Add(SettingsLayout.Note("没有匹配的技能"));
        }
        else
        {
            _skills.Children.Add(SettingsLayout.Note("未发现技能"));
        }
    }

    private Control BuildSkillRow(SettingsPageViewModel vm, StaticSkillEntry skill, bool projectScope)
    {
        var scopeLabel = SettingsPageViewModel.FormatSkillScope(skill.Scope);
        var statusLabel = SettingsPageViewModel.FormatSkillStatus(skill.Status);
        var subtitle = string.IsNullOrWhiteSpace(skill.Error)
            ? $"{scopeLabel} · {statusLabel}"
            : $"{scopeLabel} · {statusLabel} · {skill.Error}";
        var icon = skill.IsBrokenLink || skill.Status is "empty" or "error" ? "Warning" : "Sparkle";

        var row = SettingsLayout.ChevronRow(skill.Name, subtitle, () => vm.OpenSkillDetail(skill, projectScope), icon);
        SettingsLayout.SetSearchTerms(row, $"{skill.Name} {scopeLabel} {statusLabel} {skill.Description} {skill.Error}");
        AutomationProperties.SetAutomationId(row, "marketplace-skill-open-" + SettingsPageViewModel.SkillRouteKey(skill));
        return row;
    }

    private void RebuildSkillDetail(SettingsPageViewModel vm, StackPanel host, bool projectScope)
    {
        host.Children.Clear();
        AppendStatusNotes(host, vm);

        var skill = vm.SelectedSkill(projectScope);
        if (skill is null)
        {
            host.Children.Add(SettingsLayout.Note("未找到该技能", warning: true));
            return;
        }

        var scopeLabel = SettingsPageViewModel.FormatSkillScope(skill.Scope);
        var statusLabel = SettingsPageViewModel.FormatSkillStatus(skill.Status);
        var icon = skill.IsBrokenLink || skill.Status is "empty" or "error" ? "Warning" : "Sparkle";

        var dirExists = Directory.Exists(skill.Directory);
        var openDirBtn = new Button
        {
            Content = "打开目录",
            IsEnabled = dirExists,
            VerticalAlignment = VerticalAlignment.Center,
        };
        openDirBtn.Click += (_, _) => vm.OpenCapabilityDirectory(skill.Directory);

        var infoRows = new List<Control>
        {
            SettingsLayout.Row(skill.Name, string.IsNullOrWhiteSpace(skill.Description) ? null : skill.Description,
                MonoBadge(statusLabel), icon),
            SettingsLayout.Row("作用域", null, MonoBadge(scopeLabel), "Info"),
            SettingsLayout.Row("目录", skill.Directory, openDirBtn, "Folder"),
        };
        if (!string.IsNullOrWhiteSpace(skill.Error))
            infoRows.Add(SettingsLayout.Row("状态说明", skill.Error, null, "Warning"));

        if (!string.IsNullOrWhiteSpace(skill.SkillFilePath))
        {
            var fileExists = !skill.IsBrokenLink && File.Exists(skill.SkillFilePath);
            var openFileBtn = new Button
            {
                Content = "打开文件",
                IsEnabled = fileExists,
                VerticalAlignment = VerticalAlignment.Center,
            };
            openFileBtn.Click += (_, _) => vm.OpenCapabilityFile(skill.SkillFilePath);
            infoRows.Add(SettingsLayout.Row("文件", skill.SkillFilePath, openFileBtn, "Document"));
        }

        host.Children.Add(SettingsLayout.GroupHeader("基本信息", first: true));
        host.Children.Add(SettingsLayout.Group(infoRows.ToArray()));

        if (skill.IsBrokenLink || string.IsNullOrWhiteSpace(skill.SkillFilePath)) return;

        var (content, truncated, error) = SettingsPageViewModel.ReadSkillPreview(skill);
        host.Children.Add(SettingsLayout.GroupHeader("SKILL.md 预览"));
        if (!string.IsNullOrWhiteSpace(error))
        {
            host.Children.Add(SettingsLayout.Note(error, warning: true));
            return;
        }

        var preview = new TextBlock
        {
            Text = content,
            TextWrapping = TextWrapping.Wrap,
        };
        preview.Classes.Add("mono");
        preview.Classes.Add("caption");
        var previewCard = new Border { Child = preview };
        previewCard.Classes.Add("settingsPanel");
        host.Children.Add(previewCard);
        if (truncated)
            host.Children.Add(SettingsLayout.Note("已截断，仅显示前 16 KB"));
    }

    private void RebuildScripts(SettingsPageViewModel vm)
    {
        _scripts.Children.Clear();
        var hasHeader = false;
        TextBlock NextHeader(string text)
        {
            var header = SettingsLayout.GroupHeader(text, first: !hasHeader);
            hasHeader = true;
            return header;
        }

        AppendStatusNotes(_scripts, vm);
        var search = vm.SearchText;
        var globalDir = vm.GlobalScriptsDirectory;
        if (globalDir.Length > 0 && MatchesSearch(search, "全局脚本目录 目录 tools", globalDir))
        {
            var openBtn = new Button
            {
                Content = "打开目录",
                IsEnabled = Directory.Exists(globalDir),
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetAutomationId(openBtn, "marketplace-scripts-open-dir");
            openBtn.Click += (_, _) => vm.OpenCapabilityDirectory(globalDir);
            _scripts.Children.Add(NextHeader("目录"));
            _scripts.Children.Add(SettingsLayout.Group(SettingsLayout.Row("全局脚本目录", globalDir, openBtn, "Folder")));
        }

        var scriptRows = new List<Control>();
        foreach (var script in vm.GlobalScripts)
        {
            var statusLabel = SettingsPageViewModel.FormatScriptStatus(script.Status);
            if (!MatchesSearch(search, script.Name, script.Language, statusLabel, script.Description, script.Error))
                continue;
            scriptRows.Add(BuildScriptRow(script));
        }

        if (scriptRows.Count > 0)
        {
            _scripts.Children.Add(NextHeader("脚本清单"));
            _scripts.Children.Add(SettingsLayout.Group(scriptRows.ToArray()));
        }
        else if (string.IsNullOrWhiteSpace(search))
        {
            _scripts.Children.Add(SettingsLayout.Note("暂无全局脚本工具"));
        }
        else if (!hasHeader)
        {
            _scripts.Children.Add(SettingsLayout.Note("没有匹配的脚本工具"));
        }
    }

    private static Border BuildScriptRow(StaticScriptEntry script)
    {
        var statusLabel = SettingsPageViewModel.FormatScriptStatus(script.Status);
        var lang = string.IsNullOrWhiteSpace(script.Language) ? "未知语言" : script.Language;
        var parts = new List<string> { lang, statusLabel };
        if (!string.IsNullOrWhiteSpace(script.Error)) parts.Add(script.Error);
        else if (!string.IsNullOrWhiteSpace(script.Description)) parts.Add(script.Description);
        var icon = script.Status is "error" or "blocked" ? "Warning" : "Wrench";
        var row = SettingsLayout.Row(script.Name, string.Join(" · ", parts), null, icon);
        SettingsLayout.SetSearchTerms(row, $"{script.Name} {lang} {statusLabel} {script.Description} {script.Error}");
        return row;
    }

    private void RebuildProject(SettingsPageViewModel vm)
    {
        _project.Children.Clear();
        AppendStatusNotes(_project, vm);

        if (!vm.HasActiveProject)
        {
            _project.Children.Add(SettingsLayout.Note("当前未打开项目"));
            return;
        }
        if (vm.ProjectCapabilities is not { } snap)
        {
            _project.Children.Add(SettingsLayout.Note("当前无法读取项目配置", warning: true));
            return;
        }

        var onlyMcp = vm.CurrentPageId == "marketplace.project.mcp";
        var onlySkills = vm.CurrentPageId == "marketplace.project.skills";
        var hasHeader = false;
        TextBlock NextHeader(string text)
        {
            var header = SettingsLayout.GroupHeader(text, first: !hasHeader);
            hasHeader = true;
            return header;
        }

        var search = vm.SearchText;

        if (!onlyMcp && !onlySkills)
        {
            var trustRows = new List<Control>();
            if (MatchesSearch(search, "项目路径 project path", snap.ProjectPath))
            {
                var openProjBtn = new Button { Content = "打开目录", VerticalAlignment = VerticalAlignment.Center };
                openProjBtn.Click += (_, _) => vm.OpenCapabilityDirectory(snap.ProjectPath);
                trustRows.Add(SettingsLayout.Row("项目路径", snap.ProjectPath, openProjBtn, "Folder"));
            }

            var trustLabel = SettingsPageViewModel.FormatTrustDecision(snap.Trust.Decision);
            if (MatchesSearch(search, "项目信任 trust", trustLabel, string.Join(" ", snap.Trust.ProtectedResources)))
            {
                var trustDesc = snap.Trust.ProtectedResources.Count > 0
                    ? $"{trustLabel} · {string.Join("、", snap.Trust.ProtectedResources)}"
                    : trustLabel;
                var trustBtn = BuildTrustConfirmButton(vm, snap.ProjectPath, snap.Trust.Decision == ProjectTrustDecision.Trust);
                var denyBtn = new Button
                {
                    Content = "不信任",
                    IsEnabled = snap.Trust.Decision != ProjectTrustDecision.DoNotTrust,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetAutomationId(denyBtn, "marketplace-project-trust-deny");
                denyBtn.Click += (_, _) => vm.SetProjectTrust(ProjectTrustDecision.DoNotTrust);

                var controls = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                controls.Children.Add(trustBtn);
                controls.Children.Add(denyBtn);
                if (vm.ResolveExtensionLockStore() is { } projLocks &&
                    CapabilityRegistry.TryResolve(CapabilityRegistry.ProjectTrusted, out var trustDef))
                {
                    controls.Children.Add(SettingsLockControl.Create(
                        trustDef,
                        projLocks,
                        readCurrentValue: () => System.Text.Json.JsonSerializer.SerializeToElement(snap.Trust.Decision == ProjectTrustDecision.Trust),
                        onChanged: vm.RefreshStaticCapabilities,
                        automationId: "marketplace-project-trust-lock"));
                }
                var trustIcon = snap.Trust.Decision == ProjectTrustDecision.Trust ? "ShieldCheckmark" : "ShieldError";
                trustRows.Add(SettingsLayout.Row("项目信任", trustDesc, controls, trustIcon));
            }

            if (trustRows.Count > 0)
            {
                _project.Children.Add(NextHeader("项目信任"));
                _project.Children.Add(SettingsLayout.Group(trustRows.ToArray()));
            }
        }

        if (!onlySkills)
        {
            var mcpRows = new List<Control>();
            var projectMcpPath = snap.Mcp.ProjectConfigPath ?? StaticCapabilitiesCatalog.ProjectMcpPath(snap.ProjectPath);
            if (MatchesSearch(search, "项目级 MCP 配置文件 mcp.json", projectMcpPath))
            {
                var openMcpBtn = new Button { Content = "打开 mcp.json", VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetAutomationId(openMcpBtn, "marketplace-project-mcp-open-config");
                openMcpBtn.Click += (_, _) => vm.OpenProjectMcpConfig();
                mcpRows.Add(SettingsLayout.Row("配置文件", projectMcpPath, openMcpBtn, "Document"));
            }
            foreach (var server in snap.Mcp.ProjectServers)
            {
                if (!MatchesSearch(search, server.Name, server.Transport, server.RedactedSummary, "mcp 项目"))
                    continue;
                mcpRows.Add(BuildMcpServerRow(vm, server));
            }

            if (mcpRows.Count > 0 || string.IsNullOrWhiteSpace(search))
            {
                _project.Children.Add(NextHeader("项目级 MCP 服务器"));
                if (!snap.Mcp.TrustProjectConfig)
                    _project.Children.Add(SettingsLayout.Note("全局「信任项目级 MCP 配置」未开启，项目 MCP 未生效", warning: true));
                if (!snap.Mcp.ProjectTrusted)
                    _project.Children.Add(SettingsLayout.Note("当前项目未受信任，项目 MCP 未生效", warning: true));
                foreach (var error in snap.Mcp.Errors)
                    _project.Children.Add(SettingsLayout.Note(error, warning: true));
                if (mcpRows.Count > 0)
                    _project.Children.Add(SettingsLayout.Group(mcpRows.ToArray()));
                if (snap.Mcp.ProjectServers.Count == 0 && string.IsNullOrWhiteSpace(search))
                    _project.Children.Add(SettingsLayout.Note("暂无项目级 MCP 服务器"));
            }
        }

        if (!onlyMcp)
        {
            var skillRows = new List<Control>();
            var projectSkillsDir = StaticCapabilitiesCatalog.ProjectSkillsDirectory(snap.ProjectPath);
            if (MatchesSearch(search, "项目级技能 目录 skills", projectSkillsDir))
            {
                var openSkillsBtn = new Button
                {
                    Content = "打开目录",
                    IsEnabled = Directory.Exists(projectSkillsDir),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                openSkillsBtn.Click += (_, _) => vm.OpenCapabilityDirectory(projectSkillsDir);
                skillRows.Add(SettingsLayout.Row("技能目录", projectSkillsDir, openSkillsBtn, "Folder"));
            }
            foreach (var skill in snap.Skills)
            {
                var scopeLabel = SettingsPageViewModel.FormatSkillScope(skill.Scope);
                var statusLabel = SettingsPageViewModel.FormatSkillStatus(skill.Status);
                if (!MatchesSearch(search, skill.Name, scopeLabel, statusLabel, skill.Description, skill.Error))
                    continue;
                skillRows.Add(BuildSkillRow(vm, skill, projectScope: true));
            }

            if (skillRows.Count > 0 || string.IsNullOrWhiteSpace(search))
            {
                _project.Children.Add(NextHeader("项目级技能"));
                if (skillRows.Count > 0)
                    _project.Children.Add(SettingsLayout.Group(skillRows.ToArray()));
                if (snap.Skills.Count == 0 && string.IsNullOrWhiteSpace(search))
                    _project.Children.Add(SettingsLayout.Note("暂无项目级技能"));
            }
        }

        if (!onlyMcp && !onlySkills)
        {
            var scriptRows = new List<Control>();
            var projectScriptsDir = StaticCapabilitiesCatalog.ProjectScriptsDirectory(snap.ProjectPath);
            if (MatchesSearch(search, "项目级脚本 目录 tools scripts", projectScriptsDir))
            {
                var openScriptsBtn = new Button
                {
                    Content = "打开目录",
                    IsEnabled = Directory.Exists(projectScriptsDir),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                openScriptsBtn.Click += (_, _) => vm.OpenCapabilityDirectory(projectScriptsDir);
                scriptRows.Add(SettingsLayout.Row("脚本目录", projectScriptsDir, openScriptsBtn, "Folder"));
            }
            foreach (var script in snap.Scripts)
            {
                var statusLabel = SettingsPageViewModel.FormatScriptStatus(script.Status);
                if (!MatchesSearch(search, script.Name, script.Language, statusLabel, script.Description, script.Error))
                    continue;
                scriptRows.Add(BuildScriptRow(script));
            }

            if (scriptRows.Count > 0 || string.IsNullOrWhiteSpace(search))
            {
                _project.Children.Add(NextHeader("项目级脚本"));
                if (snap.Scripts.Any(s => s.Status == "blocked"))
                    _project.Children.Add(SettingsLayout.Note("当前项目未受信任，项目脚本未生效", warning: true));
                if (scriptRows.Count > 0)
                    _project.Children.Add(SettingsLayout.Group(scriptRows.ToArray()));
                if (snap.Scripts.Count == 0 && string.IsNullOrWhiteSpace(search))
                    _project.Children.Add(SettingsLayout.Note("暂无项目级脚本"));
            }

            var lockRows = new List<Control>();
            foreach (var lk in snap.ProjectLocks)
            {
                var stateLabel = SettingsPageViewModel.FormatLockState(lk.State);
                if (!MatchesSearch(search, lk.Key, stateLabel, lk.SetBy, lk.BoundJson))
                    continue;
                var parts = new List<string> { stateLabel, lk.SetBy };
                if (!string.IsNullOrWhiteSpace(lk.BoundJson)) parts.Add(lk.BoundJson);
                var capturedKey = lk.Key;
                var unlockIcon = new PathIcon { Width = 14, Height = 14 };
                IconResources.Apply(unlockIcon, "Icon.LockOpen");
                var unlockBtn = new Button
                {
                    Width = 28,
                    Height = 28,
                    Padding = new Avalonia.Thickness(4),
                    Content = unlockIcon,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                unlockBtn.Classes.Add("iconButton");
                unlockBtn.Classes.Add("subtle");
                ToolTip.SetTip(unlockBtn, "清除项目锁");
                AutomationProperties.SetName(unlockBtn, "清除项目锁：" + capturedKey);
                AutomationProperties.SetAutomationId(unlockBtn, "marketplace-project-lock-clear-" + capturedKey);
                unlockBtn.Click += (_, _) => vm.UnlockProjectLock(capturedKey);
                lockRows.Add(SettingsLayout.Row(lk.Key, string.Join(" · ", parts), unlockBtn, "Key"));
            }

            if (lockRows.Count > 0 || string.IsNullOrWhiteSpace(search))
            {
                _project.Children.Add(NextHeader("项目权限锁"));
                if (lockRows.Count > 0)
                    _project.Children.Add(SettingsLayout.Group(lockRows.ToArray()));
                else
                    _project.Children.Add(SettingsLayout.Note("暂无项目权限锁"));
            }
        }

        if (!hasHeader && !string.IsNullOrWhiteSpace(search))
            _project.Children.Add(SettingsLayout.Note("没有匹配的项目配置"));
    }

    private static Button BuildTrustConfirmButton(SettingsPageViewModel vm, string projectPath, bool alreadyTrusted)
    {
        var button = new Button
        {
            Content = "信任此项目",
            IsEnabled = !alreadyTrusted,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetAutomationId(button, "marketplace-project-trust-allow");

        var title = new TextBlock { Text = "信任项目", TextWrapping = TextWrapping.Wrap };
        title.Classes.Add("bodyStrong");
        var pathText = new TextBlock { Text = projectPath, TextWrapping = TextWrapping.Wrap };
        pathText.Classes.Add("mono");
        pathText.Classes.Add("caption");
        var scopeText = new TextBlock { Text = "解锁项目级 MCP、技能与脚本", TextWrapping = TextWrapping.Wrap };
        scopeText.Classes.Add("caption");

        var confirm = new Button { Content = "确认信任" };
        confirm.Classes.Add("accent");
        AutomationProperties.SetAutomationId(confirm, "marketplace-project-trust-confirm");
        var cancel = new Button { Content = "取消" };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);

        var flyoutBody = new StackPanel { Spacing = 8, MaxWidth = 320 };
        flyoutBody.Children.Add(title);
        flyoutBody.Children.Add(pathText);
        flyoutBody.Children.Add(scopeText);
        flyoutBody.Children.Add(actions);

        var flyout = new Flyout { Content = flyoutBody, Placement = PlacementMode.BottomEdgeAlignedRight };
        confirm.Click += (_, _) =>
        {
            flyout.Hide();
            vm.SetProjectTrust(ProjectTrustDecision.Trust);
        };
        cancel.Click += (_, _) => flyout.Hide();
        button.Click += (_, _) => flyout.ShowAt(button);
        return button;
    }

    private static void AppendStatusNotes(StackPanel host, SettingsPageViewModel vm)
    {
        if (!string.IsNullOrWhiteSpace(vm.CapabilitiesError))
            host.Children.Add(SettingsLayout.Note(vm.CapabilitiesError, warning: true));
        else if (!string.IsNullOrWhiteSpace(vm.CapabilitiesNotice))
            host.Children.Add(SettingsLayout.Note(vm.CapabilitiesNotice));
    }

    private static TextBlock MonoBadge(string text)
    {
        var block = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        block.Classes.Add("mono");
        block.Classes.Add("caption");
        return block;
    }
}
