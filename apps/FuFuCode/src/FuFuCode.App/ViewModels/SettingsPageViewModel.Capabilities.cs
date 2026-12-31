using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.App.ViewModels;

/// <summary>
/// 设置 → 扩展的静态能力二级菜单状态与操作（MCP / 技能 / 脚本与工具 / 当前项目配置）。
/// 复用 <see cref="StaticCapabilitiesCatalog"/>，绝不暴露任何密钥值，绝不执行脚本。
/// </summary>
public sealed partial class SettingsPageViewModel
{
    private const int SkillPreviewMaxBytes = 16 * 1024;
    private const string EmptyMcpConfigJson = "{\n  \"mcpServers\": {}\n}\n";

    private StaticMcpSnapshot? _globalMcpSnapshot;
    private IReadOnlyList<StaticSkillEntry> _globalSkills = [];
    private IReadOnlyList<StaticScriptEntry> _globalScripts = [];
    private StaticProjectCapabilitiesSnapshot? _projectCapabilities;
    private string? _capabilitiesError;
    private string? _capabilitiesNotice;
    private int _capabilitiesVersion;

    public string? ActiveProjectPath => ResolveActiveProjectPath();
    public bool HasActiveProject => ActiveProjectPath is not null;

    public StaticMcpSnapshot? GlobalMcpSnapshot => _globalMcpSnapshot;
    public IReadOnlyList<StaticMcpServerEntry> GlobalMcpServers => _globalMcpSnapshot?.GlobalServers ?? [];
    public IReadOnlyList<StaticSkillEntry> GlobalSkills => _globalSkills;
    public IReadOnlyList<StaticScriptEntry> GlobalScripts => _globalScripts;
    public StaticProjectCapabilitiesSnapshot? ProjectCapabilities => _projectCapabilities;
    public string? CapabilitiesError => _capabilitiesError;
    public string? CapabilitiesNotice => _capabilitiesNotice;
    public int CapabilitiesVersion => _capabilitiesVersion;

    public string GlobalMcpConfigPath => _globalMcpSnapshot?.GlobalConfigPath ?? StaticCapabilitiesCatalog.GlobalMcpPath();
    public string GlobalScriptsDirectory => DataRoot is { Length: > 0 } root ? StaticCapabilitiesCatalog.GlobalScriptsDirectory(root) : string.Empty;

    public bool ShowMarketplaceMcp => SelectedCategory?.Id == "marketplace" && CurrentPageId == "marketplace.mcp";
    public bool ShowMarketplaceMcpDetail => SelectedCategory?.Id == "marketplace" && MarketplaceSegments() is ["marketplace", "mcp", _];
    public bool ShowMarketplaceSkills => SelectedCategory?.Id == "marketplace" && CurrentPageId == "marketplace.skills";
    public bool ShowMarketplaceSkillDetail => SelectedCategory?.Id == "marketplace" && MarketplaceSegments() is ["marketplace", "skills", _];
    public bool ShowMarketplaceScripts => SelectedCategory?.Id == "marketplace" && CurrentPageId == "marketplace.scripts";
    public bool ShowMarketplaceProject => SelectedCategory?.Id == "marketplace" &&
        CurrentPageId is "marketplace.project" or "marketplace.project.mcp" or "marketplace.project.skills";
    public bool ShowMarketplaceProjectMcpDetail => SelectedCategory?.Id == "marketplace" &&
        MarketplaceSegments() is ["marketplace", "project", "mcp", _];
    public bool ShowMarketplaceProjectSkillDetail => SelectedCategory?.Id == "marketplace" &&
        MarketplaceSegments() is ["marketplace", "project", "skills", _];

    public string MarketplaceMcpSummary
    {
        get
        {
            var count = GlobalMcpServers.Count;
            var trust = _globalMcpSnapshot?.TrustProjectConfig == true ? "已开" : "未开";
            var errors = _globalMcpSnapshot?.Errors.Count ?? 0;
            return errors > 0
                ? $"{count} 个 · 项目信任{trust} · {errors} 异常"
                : $"{count} 个 · 项目信任{trust}";
        }
    }

    public string MarketplaceSkillsSummary
    {
        get
        {
            var broken = _globalSkills.Count(s => s.IsBrokenLink);
            var empty = _globalSkills.Count(s => s.Status == "empty");
            var parts = new List<string> { $"{_globalSkills.Count} 个" };
            if (broken > 0) parts.Add($"{broken} 断链");
            if (empty > 0) parts.Add($"{empty} 空目录");
            return string.Join(" · ", parts);
        }
    }

    public string MarketplaceScriptsSummary
    {
        get
        {
            var errors = _globalScripts.Count(s => s.Status == "error");
            return errors > 0 ? $"{_globalScripts.Count} 个 · {errors} 异常" : $"{_globalScripts.Count} 个";
        }
    }

    public string MarketplaceProjectSummary
    {
        get
        {
            if (_projectCapabilities is not { } snap)
                return HasActiveProject ? "不可用" : "未打开项目";
            var trust = FormatTrustDecision(snap.Trust.Decision);
            return $"{trust} · MCP {snap.Mcp.ProjectServers.Count} · 技能 {snap.Skills.Count} · 脚本 {snap.Scripts.Count} · 锁 {snap.ProjectLocks.Count}";
        }
    }

    internal StaticMcpServerEntry? SelectedMcpServer(bool projectScope)
    {
        var parts = MarketplaceSegments();
        string? encoded = projectScope
            ? (parts is ["marketplace", "project", "mcp", var p] ? p : null)
            : (parts is ["marketplace", "mcp", var g] ? g : null);
        if (encoded is null) return null;
        var list = projectScope ? (_projectCapabilities?.Mcp.ProjectServers ?? []) : GlobalMcpServers;
        return list.FirstOrDefault(s => string.Equals(EncodeRouteSegment(s.Name), encoded, StringComparison.Ordinal));
    }

    internal StaticSkillEntry? SelectedSkill(bool projectScope)
    {
        var parts = MarketplaceSegments();
        string? key = projectScope
            ? (parts is ["marketplace", "project", "skills", var p] ? p : null)
            : (parts is ["marketplace", "skills", var g] ? g : null);
        if (key is null) return null;
        var list = projectScope ? (_projectCapabilities?.Skills ?? []) : _globalSkills;
        return list.FirstOrDefault(s => string.Equals(SkillRouteKey(s), key, StringComparison.Ordinal));
    }

    internal void OpenMcpDetail(StaticMcpServerEntry entry)
    {
        _capabilitiesError = null;
        _capabilitiesNotice = null;
        var encoded = EncodeRouteSegment(entry.Name);
        var route = string.Equals(entry.Scope, "project", StringComparison.OrdinalIgnoreCase)
            ? $"marketplace.project.mcp.{encoded}"
            : $"marketplace.mcp.{encoded}";
        OpenPage(route);
    }

    internal void OpenSkillDetail(StaticSkillEntry entry, bool projectScope)
    {
        _capabilitiesError = null;
        _capabilitiesNotice = null;
        var key = SkillRouteKey(entry);
        var route = projectScope
            ? $"marketplace.project.skills.{key}"
            : $"marketplace.skills.{key}";
        OpenPage(route);
    }

    internal static string EncodeRouteSegment(string raw) =>
        Uri.EscapeDataString(raw).Replace(".", "%2E", StringComparison.Ordinal);

    internal static string SkillRouteKey(StaticSkillEntry entry)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(entry.Scope + "|" + entry.Directory));
        return EncodeRouteSegment(entry.Name) + "--" + Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }

    internal static string FormatTrustDecision(ProjectTrustDecision? decision) => decision switch
    {
        ProjectTrustDecision.Trust => "已信任",
        ProjectTrustDecision.DoNotTrust => "不信任",
        _ => "未决定",
    };

    internal static string FormatSkillScope(string scope) => scope switch
    {
        "project" => "项目",
        "global" => "全局",
        "compat" => "兼容",
        "builtin" => "内置",
        _ => scope,
    };

    internal static string FormatSkillStatus(string status) => status switch
    {
        "active" => "已启用",
        "manual" => "仅手动",
        "shadowed" => "被覆盖",
        "blocked" => "未受信任",
        "broken" => "断链",
        "empty" => "空目录",
        "error" => "异常",
        _ => status,
    };

    internal static string FormatScriptStatus(string status) => status switch
    {
        "active" => "已识别",
        "blocked" => "未受信任",
        "error" => "异常",
        _ => status,
    };

    internal static string FormatLockState(PermissionLockState state) => state switch
    {
        PermissionLockState.Locked => "已锁定",
        PermissionLockState.Bounded => "范围锁",
        _ => "未锁定",
    };

    private string? CapabilityPageTitle(string[] parts)
    {
        if (parts.Length == 3 && parts[1] == "mcp")
        {
            return GlobalMcpServers
                .FirstOrDefault(s => string.Equals(EncodeRouteSegment(s.Name), parts[2], StringComparison.Ordinal))?.Name
                ?? Uri.UnescapeDataString(parts[2]);
        }
        if (parts.Length == 3 && parts[1] == "skills")
        {
            return _globalSkills
                .FirstOrDefault(s => string.Equals(SkillRouteKey(s), parts[2], StringComparison.Ordinal))?.Name;
        }
        if (parts.Length == 3 && parts[1] == "project")
        {
            return parts[2] switch
            {
                "mcp" => "MCP 服务器",
                "skills" => "技能",
                _ => null,
            };
        }
        if (parts.Length == 4 && parts[1] == "project" && parts[2] == "mcp")
        {
            return (_projectCapabilities?.Mcp.ProjectServers ?? [])
                .FirstOrDefault(s => string.Equals(EncodeRouteSegment(s.Name), parts[3], StringComparison.Ordinal))?.Name
                ?? Uri.UnescapeDataString(parts[3]);
        }
        if (parts.Length == 4 && parts[1] == "project" && parts[2] == "skills")
        {
            return (_projectCapabilities?.Skills ?? [])
                .FirstOrDefault(s => string.Equals(SkillRouteKey(s), parts[3], StringComparison.Ordinal))?.Name;
        }
        return null;
    }

    private void OnCapabilityRouteChanged(string value)
    {
        if (value.Length == 0 || value.StartsWith("marketplace.", StringComparison.Ordinal))
        {
            _capabilitiesError = null;
            _capabilitiesNotice = null;
            RefreshStaticCapabilities();
        }
    }

    public void RefreshStaticCapabilities()
    {
        var dataRoot = DataRoot;
        var projectPath = ResolveActiveProjectPath();

        try
        {
            _globalMcpSnapshot = StaticCapabilitiesCatalog.ReadMcp(projectPath: null, userHome: null, dataRoot: dataRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _globalMcpSnapshot = null;
            _capabilitiesError = "读取全局 MCP 配置失败：" + ex.GetBaseException().Message;
        }

        try
        {
            _globalSkills = StaticCapabilitiesCatalog.ReadSkills(projectPath: null, userHome: null, dataRoot: dataRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _globalSkills = [];
            _capabilitiesError = "扫描技能目录失败：" + ex.GetBaseException().Message;
        }

        try
        {
            _globalScripts = !string.IsNullOrWhiteSpace(dataRoot) && Directory.Exists(dataRoot)
                ? StaticCapabilitiesCatalog.ReadScripts(projectPath: null, dataRoot: dataRoot)
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _globalScripts = [];
            _capabilitiesError = "扫描脚本目录失败：" + ex.GetBaseException().Message;
        }

        if (projectPath is not null && !string.IsNullOrWhiteSpace(dataRoot))
        {
            try
            {
                _projectCapabilities = StaticCapabilitiesCatalog.ReadProject(projectPath, dataRoot);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                _projectCapabilities = null;
                _capabilitiesError = "读取项目配置失败：" + ex.GetBaseException().Message;
            }
        }
        else
        {
            _projectCapabilities = null;
        }

        _capabilitiesVersion++;
        NotifyStaticCapabilitiesChanged();
    }

    internal void SetMcpTrustProjectConfig(bool trusted)
    {
        _capabilitiesError = null;
        _capabilitiesNotice = null;
        try
        {
            var before = _globalMcpSnapshot?.TrustProjectConfig == true;
            StaticCapabilitiesCatalog.SetMcpTrustProjectConfig(trusted);
            if (ResolveExtensionLockStore() is { } mcpLocks)
                PermissionLockStore.AutoLockOnHumanTighten(mcpLocks, CapabilityRegistry.McpTrustProjectConfig, before, trusted);
            _capabilitiesNotice = trusted ? "已开启项目级 MCP 信任" : "已关闭项目级 MCP 信任";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _capabilitiesError = "更新 trustProjectConfig 失败：" + ex.GetBaseException().Message;
        }
        RefreshStaticCapabilities();
    }

    internal void SetMcpServerEnabled(StaticMcpServerEntry entry, bool enabled)
    {
        _capabilitiesError = null;
        _capabilitiesNotice = null;
        try
        {
            var projectPath = string.Equals(entry.Scope, "project", StringComparison.OrdinalIgnoreCase)
                ? ActiveProjectPath
                : null;
            var changed = StaticCapabilitiesCatalog.SetMcpServerEnabled(entry.Scope, entry.Name, enabled, projectPath: projectPath);
            if (!changed)
                _capabilitiesError = $"未在配置文件中找到服务器「{entry.Name}」";
            else
                _capabilitiesNotice = enabled ? $"已启用 {entry.Name}" : $"已停用 {entry.Name}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _capabilitiesError = $"更新 {entry.Name} 失败：" + ex.GetBaseException().Message;
        }
        RefreshStaticCapabilities();
    }

    internal void SetProjectTrust(ProjectTrustDecision decision)
    {
        _capabilitiesError = null;
        _capabilitiesNotice = null;
        if (ActiveProjectPath is not { } projectPath || string.IsNullOrWhiteSpace(DataRoot))
        {
            _capabilitiesError = "当前未打开项目";
            NotifyStaticCapabilitiesChanged();
            return;
        }
        try
        {
            var before = _projectCapabilities?.Trust.Decision == ProjectTrustDecision.Trust;
            StaticCapabilitiesCatalog.SetProjectTrust(projectPath, DataRoot, decision);
            if (ResolveExtensionLockStore() is { } locks)
                PermissionLockStore.AutoLockOnHumanTighten(locks, CapabilityRegistry.ProjectTrusted, before, decision == ProjectTrustDecision.Trust, projectLayer: true);
            _capabilitiesNotice = $"已设为{FormatTrustDecision(decision)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _capabilitiesError = "更新项目信任失败：" + ex.GetBaseException().Message;
        }
        RefreshStaticCapabilities();
    }

    internal void UnlockProjectLock(string key)
    {
        _capabilitiesError = null;
        _capabilitiesNotice = null;
        if (ResolveExtensionLockStore() is not { ProjectFilePath: not null } locks)
        {
            _capabilitiesError = "当前未打开项目";
            NotifyStaticCapabilitiesChanged();
            return;
        }
        try
        {
            var res = locks.ClearProject(key);
            if (!res.Success) _capabilitiesError = res.Message;
            else _capabilitiesNotice = $"已清除项目锁：{key}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            _capabilitiesError = "清除项目锁失败：" + ex.GetBaseException().Message;
        }
        RefreshStaticCapabilities();
    }

    internal void OpenGlobalMcpConfig()
    {
        _capabilitiesError = null;
        try
        {
            var home = StaticCapabilitiesCatalog.ResolveUserHome();
            var path = StaticCapabilitiesCatalog.GlobalMcpPath(home);
            StaticCapabilitiesCatalog.EnsureConfigFileExists(home, path, EmptyMcpConfigJson);
            OpenShellFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception)
        {
            _capabilitiesError = "打开 mcp.json 失败：" + ex.GetBaseException().Message;
            NotifyStaticCapabilitiesChanged();
        }
        RefreshStaticCapabilities();
    }

    internal void OpenProjectMcpConfig()
    {
        _capabilitiesError = null;
        if (ActiveProjectPath is not { } projectPath)
        {
            _capabilitiesError = "当前未打开项目";
            NotifyStaticCapabilitiesChanged();
            return;
        }
        try
        {
            var path = StaticCapabilitiesCatalog.ProjectMcpPath(projectPath);
            StaticCapabilitiesCatalog.EnsureConfigFileExists(projectPath, path, EmptyMcpConfigJson);
            OpenShellFile(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or Win32Exception)
        {
            _capabilitiesError = "打开项目 mcp.json 失败：" + ex.GetBaseException().Message;
            NotifyStaticCapabilitiesChanged();
        }
        RefreshStaticCapabilities();
    }

    internal void OpenCapabilityDirectory(string? path)
    {
        _capabilitiesError = null;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            _capabilitiesError = "目录不存在";
            NotifyStaticCapabilitiesChanged();
            return;
        }
        try
        {
            var full = Path.GetFullPath(path);
            if (_context?.OpenFolder is { } open && !IsMock)
                _ = open(full);
            else
                Process.Start(new ProcessStartInfo(full) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            _capabilitiesError = "打开目录失败：" + ex.GetBaseException().Message;
            NotifyStaticCapabilitiesChanged();
        }
    }

    internal void OpenCapabilityFile(string? path)
    {
        _capabilitiesError = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            _capabilitiesError = "文件不存在";
            NotifyStaticCapabilitiesChanged();
            return;
        }
        try
        {
            OpenShellFile(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception)
        {
            _capabilitiesError = "打开文件失败：" + ex.GetBaseException().Message;
            NotifyStaticCapabilitiesChanged();
        }
    }

    internal static (string Content, bool Truncated, string? Error) ReadSkillPreview(StaticSkillEntry entry)
    {
        if (entry.IsBrokenLink || string.IsNullOrWhiteSpace(entry.SkillFilePath) || !File.Exists(entry.SkillFilePath))
            return ("", false, entry.Error ?? "未找到 SKILL.md");
        try
        {
            using var stream = new FileStream(entry.SkillFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[SkillPreviewMaxBytes + 1];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = stream.Read(buffer, total, buffer.Length - total);
                if (read == 0) break;
                total += read;
            }
            var truncated = total > SkillPreviewMaxBytes;
            var count = truncated ? SkillPreviewMaxBytes : total;
            return (Encoding.UTF8.GetString(buffer, 0, count), truncated, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ("", false, ex.Message);
        }
    }

    private static void OpenShellFile(string fullPath)
    {
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("文件不存在。", fullPath);
        Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
    }

    private string? ResolveActiveProjectPath()
    {
        var raw = _context?.ProjectPath?.Invoke();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith('(') && raw.EndsWith(')')) return null;
        if (!Path.IsPathRooted(raw)) return null;
        try
        {
            var full = Path.GetFullPath(raw);
            return Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private void NotifyStaticCapabilitiesChanged()
    {
        foreach (var name in new[]
                 {
                     nameof(ActiveProjectPath), nameof(HasActiveProject),
                     nameof(GlobalMcpSnapshot), nameof(GlobalMcpServers),
                     nameof(GlobalSkills), nameof(GlobalScripts),
                     nameof(ProjectCapabilities),
                     nameof(CapabilitiesError), nameof(CapabilitiesNotice),
                     nameof(CapabilitiesVersion),
                     nameof(MarketplaceMcpSummary), nameof(MarketplaceSkillsSummary),
                     nameof(MarketplaceScriptsSummary), nameof(MarketplaceProjectSummary),
                 })
            OnPropertyChanged(name);
    }
}
