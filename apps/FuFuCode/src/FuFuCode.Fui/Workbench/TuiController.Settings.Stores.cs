using Fumo.Kernel;
using Fumo.Security;
namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private FuFuCode.Core.AppSettingsStore? TryGetAppSettingsStore()
    {
        if (_active is IFuiAppSettingsSession appSession)
            return appSession.AppSettings;
        if (!string.IsNullOrWhiteSpace(_dataRoot))
            return _lazyAppSettings ??= new FuFuCode.Core.AppSettingsStore(new FuFuCode.Core.AppDataLayout(_dataRoot));
        return null;
    }

    private string? EffectiveDataRoot() => TryGetAppSettingsStore()?.DataRoot ?? _dataRoot;

    private Fumo.Security.SecurityPolicyStore? TryGetSecurityPolicyStore()
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        return _lazySecurityStore ??= new Fumo.Security.SecurityPolicyStore(root);
    }

    private FuFuCode.Core.Backend.PermissionLockStore? TryGetPermissionLockStore()
    {
        var root = EffectiveDataRoot();
        if (string.IsNullOrWhiteSpace(root)) return null;
        var project = _active?.Project is { Length: > 0 } p ? p : null;
        if (_lazyLockStore is null ||
            !string.Equals(_lazyLockRoot, root, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_lazyLockProject, project, StringComparison.OrdinalIgnoreCase))
        {
            _lazyLockRoot = root;
            _lazyLockProject = project;
            _lazyLockStore = new FuFuCode.Core.Backend.PermissionLockStore(root, project);
        }
        return _lazyLockStore;
    }

    private FuFuCode.Core.Backend.PermissionLockResolution ResolveKeyLockResolution(string key)
    {
        if (TryGetPermissionLockStore() is { } locks)
            return locks.Resolve(key);
        var canonical = FuFuCode.Core.Backend.CapabilityRegistry.TryCanonicalize(key) ?? key;
        if (_ephemeralLocks.Contains(canonical))
            return new(canonical, Fumo.Kernel.PermissionLockState.Locked, null, "memory", "human");
        if (_ephemeralBounds.TryGetValue(canonical, out var bound))
            return new(canonical, Fumo.Kernel.PermissionLockState.Bounded, bound, "memory", "human");
        return new(canonical, Fumo.Kernel.PermissionLockState.Free, null, null, null);
    }

    private bool IsKeyLocked(string key) =>
        ResolveKeyLockResolution(key).IsLocked;

    private bool ApplyKeyLock(string key, bool locked, string label, bool statusOnly = false, bool projectScope = false)
    {
        return ApplyKeyLockSpec(key, locked ? Fumo.Kernel.PermissionLockState.Locked : Fumo.Kernel.PermissionLockState.Free,
            bound: null, label, statusOnly, projectScope);
    }

    private bool ApplyKeyLockSpec(string key, Fumo.Kernel.PermissionLockState state, System.Text.Json.JsonElement? bound,
        string label, bool statusOnly = false, bool projectScope = false)
    {
        try
        {
            var def = FuFuCode.Core.Backend.PermissionKeyRegistry.RequireLockable(key);
            var layerNote = "";
            if (TryGetPermissionLockStore() is { } locks)
            {
                if (projectScope && string.IsNullOrWhiteSpace(locks.ProjectFilePath))
                {
                    Error("当前没有打开项目，无法写入项目层锁。");
                    return false;
                }
                var spec = new FuFuCode.Core.Backend.LockSpec(state, bound, SetBy: "human");
                var result = state == Fumo.Kernel.PermissionLockState.Free
                    ? (projectScope ? locks.ClearProject(def.Key) : locks.ClearHuman(def.Key))
                    : (projectScope ? locks.SetProject(def.Key, spec) : locks.SetHuman(def.Key, spec));
                if (!result.Success)
                {
                    Error(result.Message);
                    return false;
                }
                if (state == Fumo.Kernel.PermissionLockState.Free)
                {
                    var after = locks.Resolve(def.Key);
                    if (!after.IsFree)
                    {
                        var clearedLayer = projectScope ? "项目" : "全局";
                        layerNote = $"（已清除{clearedLayer}层锁，但仍受 {after.Layer ?? "other"}/{after.SetBy ?? "human"} 层锁约束）";
                    }
                }
            }
            else
            {
                if (projectScope)
                {
                    Error("未连接数据根，无法写入项目层锁。");
                    return false;
                }
                _ephemeralLocks.Remove(def.Key);
                _ephemeralBounds.Remove(def.Key);
                if (state == Fumo.Kernel.PermissionLockState.Locked)
                    _ephemeralLocks.Add(def.Key);
                else if (state == Fumo.Kernel.PermissionLockState.Bounded && bound is { } b)
                    _ephemeralBounds[def.Key] = b.Clone();
            }
            var scopeTag = projectScope ? "[项目] " : "";
            var notice = state switch
            {
                Fumo.Kernel.PermissionLockState.Locked => $"已锁定：{scopeTag}{label}",
                Fumo.Kernel.PermissionLockState.Bounded =>
                    $"已设范围锁：{scopeTag}{label}（{(bound is { } b ? FuFuCode.Core.Backend.PermissionLockBound.Format(b) : "")}）",
                _ => string.IsNullOrEmpty(layerNote) ? $"已解锁：{scopeTag}{label}" : $"{label}{layerNote}"
            };
            if (statusOnly) _status = notice;
            else Info(notice);
            Dirty = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
    }

    private FuFuCode.Core.Surfaces.SurfaceControlConfig CurrentSurfaceControls()
    {
        if (EffectiveDataRoot() is { Length: > 0 } root)
            return FuFuCode.Core.Surfaces.SurfaceControlsFile.Load(root);
        return _ephemeralSurfaceControls;
    }

    private bool ApplySurfaceControl(string key, string rawValue, string? label = null, bool statusOnly = false)
    {
        try
        {
            var elem = rawValue.TrimStart().StartsWith('[') || rawValue.TrimStart().StartsWith('{')
                ? System.Text.Json.JsonDocument.Parse(rawValue).RootElement.Clone()
                : System.Text.Json.JsonSerializer.SerializeToElement(rawValue);
            FuFuCode.Core.Surfaces.SurfaceControlConfig next;
            if (EffectiveDataRoot() is { Length: > 0 } root)
                next = FuFuCode.Core.Surfaces.SurfaceControlsFile.Update(root, c => c.Apply(key, elem));
            else
                next = _ephemeralSurfaceControls = _ephemeralSurfaceControls.Apply(key, elem).Normalize();
            var formatted = FormatSurfaceControlValue(key, next);
            var msg = $"{label ?? key}：{formatted}";
            if (statusOnly) _status = msg;
            else Info(msg);
            Dirty = true;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
    }

    private static string FormatSurfaceControlValue(string key, FuFuCode.Core.Surfaces.SurfaceControlConfig controls) =>
        controls.Read(key) switch
        {
            bool b => b ? "开" : "关",
            string[] arr => arr.Length == 0 ? "无" : string.Join(", ", arr),
            object o => o.ToString() ?? "",
            null => ""
        };

    private Fumo.Security.SecuritySettings CurrentSecuritySettings()
    {
        if (TryGetSecurityPolicyStore() is { } store)
        {
            try { return store.Current; }
            catch (Fumo.Security.SecurityPolicyException) { return new Fumo.Security.SecuritySettings(); }
        }
        return _ephemeralSecuritySettings;
    }

    private bool ApplySecuritySettings(Func<Fumo.Security.SecuritySettings, Fumo.Security.SecuritySettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            var beforeGrants = Fumo.Kernel.ModelGrant.None;
            var afterGrants = Fumo.Kernel.ModelGrant.None;
            if (TryGetSecurityPolicyStore() is { } store)
            {
                store.Update(current =>
                {
                    beforeGrants = current.ModelGrants;
                    var next = change(current);
                    afterGrants = next.ModelGrants;
                    return next;
                });
                if ((beforeGrants & ~afterGrants) != Fumo.Kernel.ModelGrant.None &&
                    TryGetPermissionLockStore() is { } lockStore)
                {
                    FuFuCode.Core.Backend.PermissionLockStore.LockRevokedModelGrants(lockStore, beforeGrants, afterGrants);
                }
            }
            else
            {
                beforeGrants = _ephemeralSecuritySettings.ModelGrants;
                _ephemeralSecuritySettings = change(_ephemeralSecuritySettings);
                afterGrants = _ephemeralSecuritySettings.ModelGrants;
                var revoked = beforeGrants & ~afterGrants;
                if (revoked != Fumo.Kernel.ModelGrant.None)
                {
                    foreach (var flag in Fumo.Kernel.ModelAuthority.Labels.Keys)
                    {
                        if (revoked.HasFlag(flag))
                            _ephemeralLocks.Add("fumo.model-grant." + flag.ToString().ToLowerInvariant());
                    }
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException or Fumo.Security.SecurityPolicyException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }

    private Fumo.Kernel.FumoSettings CurrentFumoSettings()
    {
        if (TryGetAppSettingsStore() is { } store)
        {
            store.ReloadIfChanged();
            return store.Current.Fumo ?? new Fumo.Kernel.FumoSettings();
        }
        return _ephemeralFumoSettings;
    }

    private bool ApplyFumoSettings(Func<Fumo.Kernel.FumoSettings, Fumo.Kernel.FumoSettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            if (TryGetAppSettingsStore() is { } store)
            {
                store.Update(settings =>
                {
                    var next = change(settings.Fumo ?? new Fumo.Kernel.FumoSettings());
                    return settings with { Fumo = next == new Fumo.Kernel.FumoSettings() ? null : next };
                });
            }
            else
            {
                _ephemeralFumoSettings = change(_ephemeralFumoSettings);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }

        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }

    private FuFuCode.Core.TeamReportSettings CurrentTeamReportSettings()
    {
        if (TryGetAppSettingsStore() is { } store)
        {
            store.ReloadIfChanged();
            return store.Current.EffectiveTeamReports;
        }
        return _ephemeralTeamReports;
    }

    private bool ApplyTeamReportSettings(Func<FuFuCode.Core.TeamReportSettings, FuFuCode.Core.TeamReportSettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            if (TryGetAppSettingsStore() is { } store)
            {
                store.Update(settings =>
                {
                    var next = change(settings.EffectiveTeamReports);
                    return settings with { TeamReports = next == new FuFuCode.Core.TeamReportSettings() ? null : next };
                });
            }
            else
            {
                _ephemeralTeamReports = change(_ephemeralTeamReports);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Error(ex.GetBaseException().Message);
            return false;
        }
        if (notice is { Length: > 0 })
        {
            if (statusOnly) _status = notice;
            else Info(notice);
        }
        Dirty = true;
        return true;
    }
}
