using Fumo.Kernel;
using Fumo.Security;
using System;
using System.ComponentModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.ViewModels;

/// <summary>设置 → 团队：协作汇报（team.*）与派发边界（fumo.dispatch.*）。</summary>
public sealed partial class TeamSettingsViewModel : ObservableObject
{
    private AppSettingsStore? _store;
    private SecurityCenterViewModel? _security;
    private PermissionLockStore? _locks;
    private string? _projectRoot;

    [ObservableProperty] private bool _isAvailable;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _hasError;

    public IPermissionLocks? PermissionLocks => _locks;
    public Action<string>? Navigate { get; set; }

    public TeamReportSettings TeamReports => _store?.Current.EffectiveTeamReports ?? new TeamReportSettings();
    public SecuritySettings Policy => _security?.Settings ?? new SecuritySettings();
    public bool IsPolicyAvailable => _security?.IsAvailable == true;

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
        OnPropertyChanged(nameof(TeamReports));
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
        _security?.Refresh();
        OnPropertyChanged(nameof(TeamReports));
        OnPropertyChanged(nameof(Policy));
        OnPropertyChanged(nameof(IsPolicyAvailable));
    }

    public void SetTeamCompletionDelivery(string mode)
    {
        var normalized = TeamReportSettings.NormalizeCompletionDelivery(mode);
        if (string.Equals(normalized, TeamReports.EffectiveCompletionDelivery, StringComparison.OrdinalIgnoreCase)) return;
        SaveTeamReports(current => current with { CompletionDelivery = normalized });
    }

    public void SetTeamBusyOperatorSend(string mode)
    {
        var normalized = TeamReportSettings.NormalizeBusyOperatorSend(mode);
        if (string.Equals(normalized, TeamReports.EffectiveBusyOperatorSend, StringComparison.OrdinalIgnoreCase)) return;
        SaveTeamReports(current => current with { BusyOperatorSend = normalized });
    }

    public void SetTeamIdleRootSend(string mode)
    {
        var normalized = TeamReportSettings.NormalizeIdleRootSend(mode);
        if (string.Equals(normalized, TeamReports.EffectiveIdleRootSend, StringComparison.OrdinalIgnoreCase)) return;
        SaveTeamReports(current => current with { IdleRootSend = normalized });
    }

    public bool SetDispatchFromRegistry(string canonicalKey, string rawText)
    {
        if (_security is null) return false;
        var before = SecurityPolicyKeys.Read(Policy, canonicalKey);
        var ok = _security.Save(s => SecurityPolicyKeys.Apply(s, canonicalKey, rawText));
        HasError = !ok && _security.HasError;
        Status = HasError ? _security.Status : null;
        if (ok && _locks is not null)
        {
            var after = SecurityPolicyKeys.Read(Policy, canonicalKey);
            PermissionLockStore.AutoLockOnHumanTighten(_locks, canonicalKey, before, after);
        }
        OnPropertyChanged(nameof(Policy));
        return ok;
    }

    public bool ResetDispatch()
    {
        if (_security is null) return false;
        var ok = _security.Save(s => s with { Dispatch = new DispatchPolicy() });
        HasError = !ok && _security.HasError;
        Status = HasError ? _security.Status : null;
        OnPropertyChanged(nameof(Policy));
        return ok;
    }

    public void ReportError(string message)
    {
        HasError = true;
        Status = message;
    }

    private void SaveTeamReports(Func<TeamReportSettings, TeamReportSettings> change)
    {
        if (_store is null) return;
        try
        {
            _store.Update(settings =>
            {
                var next = change(settings.EffectiveTeamReports);
                return settings with { TeamReports = next == new TeamReportSettings() ? null : next };
            });
            HasError = false;
            Status = null;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            HasError = true;
            Status = "保存失败：" + error.GetBaseException().Message;
        }
        OnPropertyChanged(nameof(TeamReports));
    }
}
