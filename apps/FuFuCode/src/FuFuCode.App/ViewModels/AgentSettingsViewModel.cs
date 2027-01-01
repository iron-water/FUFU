using Fumo.Kernel;
using Fumo.Security;
using Fumo.Shell;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 智能体：执行与环境（FUMO 运行参数）、审批与模型授权（默认档位、会话锁、ModelGrants）。</summary>
public sealed partial class AgentSettingsViewModel : ObservableObject
{
    public sealed record ShellOption(string Id, string Label, bool Installed)
    {
        public override string ToString() => Label;
    }

    private AppSettingsStore? _store;
    private SecurityCenterViewModel? _security;
    private PermissionLockStore? _locks;
    private string? _projectRoot;

    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _hasError;

    public IReadOnlyList<ShellOption> ShellOptions { get; private set; } = [];
    public IPermissionLocks? PermissionLocks => _locks;
    public Action<string>? Navigate { get; set; }

    public void Attach(AppSettingsStore store, SecurityCenterViewModel? security = null, string? projectRoot = null)
    {
        if (_security is not null) _security.PropertyChanged -= OnSecurityChanged;
        _store = store;
        _security = security;
        _projectRoot = projectRoot;
        _locks = new PermissionLockStore(store.DataRoot, projectRoot);
        if (_security is not null) _security.PropertyChanged += OnSecurityChanged;
        IsAvailable = true;
        Refresh();
    }

    public void SetProjectRoot(string? projectRoot)
    {
        if (_store is null || string.Equals(_projectRoot, projectRoot, StringComparison.OrdinalIgnoreCase)) return;
        _projectRoot = projectRoot;
        _locks = new PermissionLockStore(_store.DataRoot, projectRoot);
        OnPropertyChanged(nameof(PermissionLocks));
        OnPropertyChanged(nameof(Current));
    }

    private void OnSecurityChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SecurityCenterViewModel.Settings) or nameof(SecurityCenterViewModel.IsAvailable))
        {
            OnPropertyChanged(nameof(Policy));
            OnPropertyChanged(nameof(IsPolicyAvailable));
        }
    }

    public void Refresh()
    {
        var customShells = Current.CustomShells;
        var list = new List<ShellOption> { new("auto", "自动选择", true) };
        foreach (var kind in CommandShells.GetAll(customShells))
        {
            var installed = CommandShells.FindExecutable(kind.Id, customShells) is not null;
            var baseName = kind.Aliases is { Count: > 0 }
                ? $"{kind.DisplayName} ({string.Join('/', kind.Aliases)})"
                : kind.DisplayName;
            list.Add(new ShellOption(kind.Id, installed ? baseName : baseName + "（未安装）", installed));
        }
        ShellOptions = list;
        _security?.Refresh();
        OnPropertyChanged(nameof(ShellOptions));
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(Policy));
        OnPropertyChanged(nameof(IsPolicyAvailable));
        OnPropertyChanged(nameof(EffectiveShellText));
    }

    public FumoSettings Current => _store?.Current.Fumo ?? new FumoSettings();
    public SecuritySettings Policy => _security?.Settings ?? new SecuritySettings();
    public bool IsPolicyAvailable => _security?.IsAvailable == true;

    public string SelectedShellId => string.IsNullOrWhiteSpace(Current.Shell) ? "auto" : Current.Shell;
    public string SelectedCheckpointsMode => Current.EffectiveCheckpoints;
    public string SelectedDefaultApproval => Current.EffectiveDefaultApproval.ToString();

    public string EffectiveShellText
    {
        get
        {
            var resolved = CommandShells.Resolve(Current.Shell, out var error, Current.CustomShells);
            if (resolved is null) return error ?? "不可用";
            return resolved.IsFallback
                ? $"{resolved.Kind.DisplayName} · {resolved.Executable}"
                : resolved.Executable;
        }
    }

    public void SetShell(string id)
    {
        var normalized = string.IsNullOrWhiteSpace(id) || string.Equals(id, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : CommandShells.Find(id, Current.CustomShells)?.Id ?? id;
        if (string.Equals(normalized ?? "auto", SelectedShellId, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { Shell = normalized });
    }

    public void SetLoadProfile(bool value) => Save(current => current with { LoadShellProfile = value });

    public void SetCommandTimeout(int seconds) =>
        Save(current => current with { CommandTimeoutSeconds = Math.Clamp(seconds, 1, FumoSettings.MaxCommandTimeoutSeconds) });

    public void SetAllowCommandTimeoutOverride(bool value)
    {
        var before = Current.AllowCommandTimeoutOverride;
        Save(current => current with { AllowCommandTimeoutOverride = value });
        if (_locks is not null)
            PermissionLockStore.AutoLockOnHumanTighten(_locks, "fumo.allow-command-timeout-override", before, value);
    }

    public void SetNativeWebSearch(bool value)
    {
        var before = Current.NativeWebSearch;
        Save(current => current with { NativeWebSearch = value });
        if (_locks is not null)
            PermissionLockStore.AutoLockOnHumanTighten(_locks, "fumo.native-web-search", before, value);
    }

    public void SetProjectDocMaxChars(int chars) =>
        Save(current => current with { ProjectDocMaxChars = Math.Clamp(chars, 1, FumoSettings.MaxProjectDocMaxChars) });

    public void SetRulesMaxChars(int chars) =>
        Save(current => current with { RulesMaxChars = Math.Clamp(chars, 1, FumoSettings.MaxRulesMaxChars) });

    public void SetLoadAdditionalDirectoryInstructions(bool value)
    {
        var before = Current.LoadAdditionalDirectoryInstructions;
        Save(current => current with { LoadAdditionalDirectoryInstructions = value });
        if (_locks is not null)
            PermissionLockStore.AutoLockOnHumanTighten(_locks, SettingKeys.FumoAdditionalDirInstructions, before, value);
    }

    public void SetCheckpoints(string mode)
    {
        var normalized = FumoSettings.NormalizeCheckpointsMode(mode);
        if (string.Equals(normalized, SelectedCheckpointsMode, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { Checkpoints = normalized });
    }

    public void SetDefaultApproval(string level)
    {
        var before = SelectedDefaultApproval;
        var normalized = FumoSettings.NormalizeDefaultApproval(level);
        if (string.Equals(normalized, before, StringComparison.OrdinalIgnoreCase)) return;
        Save(current => current with { DefaultApproval = normalized });
        if (_locks is not null)
            PermissionLockStore.AutoLockOnHumanTighten(_locks, SettingKeys.FumoDefaultApproval, before, normalized);
    }

    public void ResetRuntime() => Save(_ => new FumoSettings(), clear: true);

    public bool SavePolicy(Func<SecuritySettings, SecuritySettings> change)
    {
        if (_security is null) return false;
        var ok = _security.Save(change);
        HasError = !ok && _security.HasError;
        Status = HasError ? _security.Status : null;
        OnPropertyChanged(nameof(Policy));
        return ok;
    }

    public bool AddProjectModelGrant(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) { SetError("请输入项目完整路径"); return false; }
        string full;
        try
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) { SetError("项目路径必须为完整路径"); return false; }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) { SetError("路径无效：" + ex.Message); return false; }
        return SavePolicy(s =>
        {
            var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            if (!map.ContainsKey(full)) map[full] = s.ModelGrants;
            return s with { ProjectModelGrants = map };
        });
    }

    public bool UpdateProjectModelGrant(string projectPath, ModelGrant flag, bool enabled)
    {
        var before = Policy.ProjectModelGrants.TryGetValue(projectPath, out var cur) ? cur : Policy.ModelGrants;
        var after = enabled ? before | flag : before & ~flag;
        var ok = SavePolicy(s =>
        {
            var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            map[projectPath] = after;
            return s with { ProjectModelGrants = map };
        });
        if (ok && _locks is not null && (before & ~after) != ModelGrant.None)
        {
            var projLocks = new PermissionLockStore(_store!.DataRoot, projectPath);
            PermissionLockStore.LockRevokedModelGrants(projLocks, before, after);
        }
        return ok;
    }

    public bool RemoveProjectModelGrant(string projectPath) => SavePolicy(s =>
    {
        var map = new Dictionary<string, ModelGrant>(s.ProjectModelGrants, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        map.Remove(projectPath);
        return s with { ProjectModelGrants = map };
    });

    public bool ResetModelGrants() => SavePolicy(s => s with
    {
        ModelGrants = ModelGrant.All,
        ProjectModelGrants = new Dictionary<string, ModelGrant>(),
    });

    public void ReportError(string message) => SetError(message);

    private void SetError(string message)
    {
        HasError = true;
        Status = message;
    }

    private void Save(Func<FumoSettings, FumoSettings> change, bool clear = false)
    {
        if (_store is null) return;
        try
        {
            _store.Update(settings =>
            {
                var next = change(settings.Fumo ?? new FumoSettings());
                return settings with { Fumo = clear || next == new FumoSettings() ? null : next };
            });
            HasError = false;
            Status = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            HasError = true;
            Status = "保存失败：" + error.GetBaseException().Message;
        }
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(EffectiveShellText));
    }
}
