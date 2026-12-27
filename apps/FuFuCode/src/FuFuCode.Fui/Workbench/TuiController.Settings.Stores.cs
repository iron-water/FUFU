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
            var locks = TryGetPermissionLockStore();
            var def = locks is not null
                ? locks.RequireLockable(key)
                : FuFuCode.Core.Backend.CapabilityRegistry.RequireLockable(key);
            var layerNote = "";
            if (locks is not null)
            {
                if (projectScope && string.IsNullOrWhiteSpace(locks.ProjectFilePath))
                {
                    Error("当前没有打开项目，无法写入项目层锁。");
                    return false;
                }
                var currentVal = state != Fumo.Kernel.PermissionLockState.Free ? ReadCurrentValueJson(def.Key) : null;
                var spec = new FuFuCode.Core.Backend.LockSpec(state, bound, SetBy: "human", CurrentValue: currentVal);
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

    private System.Text.Json.JsonElement? ReadCurrentValueJson(string canonicalKey)
    {
        try
        {
            if (FuiFumoSettingsCatalog.Find(canonicalKey) is { } fumoDef)
                return System.Text.Json.JsonSerializer.SerializeToElement(fumoDef.Read(CurrentFumoSettings()));
            if (FuiTeamSettingsCatalog.Find(canonicalKey) is { } teamDef)
                return System.Text.Json.JsonSerializer.SerializeToElement(teamDef.Read(CurrentTeamReportSettings()));
            if (FuFuCode.Core.Security.SecurityPolicyKeys.IsKnown(canonicalKey))
                return System.Text.Json.JsonSerializer.SerializeToElement(
                    FuFuCode.Core.Security.SecurityPolicyKeys.Read(CurrentSecuritySettings(), canonicalKey));
            if (FuiBrowserSettingsCatalog.Find(canonicalKey) is { } browserDef)
                return System.Text.Json.JsonSerializer.SerializeToElement(
                    FuiBrowserSettingsCatalog.ReadRawValue(FuiBrowserSettingsCatalog.ReadDocument(EffectiveDataRoot()), browserDef));
            if (FuFuCode.Core.Backend.CapabilityRegistry.TryResolve(canonicalKey, out var reg) &&
                reg.Kind == FuFuCode.Core.Backend.EntryKind.SurfaceControl)
                return System.Text.Json.JsonSerializer.SerializeToElement(CurrentSurfaceControls().Read(reg.Key));
        }
        catch { }
        return null;
    }

    private bool ApplySecuritySettings(Func<Fumo.Security.SecuritySettings, Fumo.Security.SecuritySettings> change,
        string? notice, bool statusOnly = false)
    {
        try
        {
            Fumo.Security.SecuritySettings before = new();
            Fumo.Security.SecuritySettings after = new();
            if (TryGetSecurityPolicyStore() is { } store)
            {
                store.Update(current =>
                {
                    before = current;
                    after = change(current);
                    return after;
                });
                if (TryGetPermissionLockStore() is { } lockStore)
                    AutoLockTightenedSecuritySettings(lockStore, before, after);
            }
            else
            {
                before = _ephemeralSecuritySettings;
                _ephemeralSecuritySettings = change(_ephemeralSecuritySettings);
                after = _ephemeralSecuritySettings;
                var revoked = before.ModelGrants & ~after.ModelGrants;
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

    private static void AutoLockTightenedSecuritySettings(
        FuFuCode.Core.Backend.PermissionLockStore lockStore,
        Fumo.Security.SecuritySettings before,
        Fumo.Security.SecuritySettings after)
    {
        if ((before.ModelGrants & ~after.ModelGrants) != Fumo.Kernel.ModelGrant.None)
            FuFuCode.Core.Backend.PermissionLockStore.LockRevokedModelGrants(lockStore, before.ModelGrants, after.ModelGrants);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecurityEnabled, before.Enabled, after.Enabled);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.WriteIsolation, before.WriteIsolation, after.WriteIsolation);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.DisableIsolationInFull, before.DisableIsolationInFullMode, after.DisableIsolationInFullMode);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecurityHighRiskCommand, before.BehaviorReviewEnabled, after.BehaviorReviewEnabled);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecurityInjectionProtection, before.InjectionProtectionEnabled, after.InjectionProtectionEnabled);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecuritySensitiveData, before.SensitiveDataProtectionEnabled, after.SensitiveDataProtectionEnabled);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecurityAudit, before.AuditEnabled, after.AuditEnabled);
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecurityRemoteHttp, before.RemoteHttpAction.ToString(), after.RemoteHttpAction.ToString());
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.SecurityLocalHttp, before.LocalHttpAction.ToString(), after.LocalHttpAction.ToString());
        FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.Security.SecurityPolicyKeys.DispatchEnabled, before.Dispatch.Enabled, after.Dispatch.Enabled);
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
            Fumo.Kernel.FumoSettings before = new();
            Fumo.Kernel.FumoSettings after = new();
            if (TryGetAppSettingsStore() is { } store)
            {
                store.Update(settings =>
                {
                    before = settings.Fumo ?? new Fumo.Kernel.FumoSettings();
                    after = change(before);
                    return settings with { Fumo = after == new Fumo.Kernel.FumoSettings() ? null : after };
                });
                if (TryGetPermissionLockStore() is { } lockStore)
                {
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, FuFuCode.Core.SettingKeys.FumoDefaultApproval, before.EffectiveDefaultApproval.ToString(), after.EffectiveDefaultApproval.ToString());
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, "fumo.native-web-search", before.NativeWebSearch, after.NativeWebSearch);
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, "fumo.allow-command-timeout-override", before.AllowCommandTimeoutOverride, after.AllowCommandTimeoutOverride);
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, "fumo.command-timeout", before.CommandTimeoutSeconds, after.CommandTimeoutSeconds);
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, "fumo.project-doc-max-chars", before.ProjectDocMaxChars, after.ProjectDocMaxChars);
                    FuFuCode.Core.Backend.PermissionLockStore.AutoLockOnHumanTighten(lockStore, "fumo.rules-max-chars", before.RulesMaxChars, after.RulesMaxChars);
                }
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
