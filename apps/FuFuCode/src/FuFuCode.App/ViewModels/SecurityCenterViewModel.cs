using Fumo.Kernel;
using Fumo.Security;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using FuFuCode.App.Integration;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Security;

namespace FuFuCode.App.ViewModels;

/// <summary>安全防护视图模型；与智能体/团队页、FUI、CLI 共享同一 security.json、approval-rules.json 与审计账本。</summary>
public sealed class SecurityCenterViewModel : ObservableObject
{
    private SecurityPolicyStore? _store;
    private SecurityAuditStore? _audit;
    private PermissionLockStore? _locks;
    private string? _dataRoot;
    private string? _projectRoot;
    private SecuritySettings _settings = new();
    private string _status = "";
    private bool _hasError;

    public SecuritySettings Settings { get => _settings; private set => SetProperty(ref _settings, value); }
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public bool HasError { get => _hasError; private set => SetProperty(ref _hasError, value); }
    public bool IsAvailable => _store is not null;
    public IPermissionLocks? PermissionLocks => _locks;
    public string? DataRoot => _dataRoot;
    public string? ProjectRoot => _projectRoot;
    public Action<string>? Navigate { get; set; }
    public Action<string>? OpenFolder { get; set; }

    public void Attach(string? dataRoot, Action<string>? openFolder = null, string? projectRoot = null)
    {
        _dataRoot = dataRoot;
        _projectRoot = projectRoot;
        OpenFolder = openFolder;
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            _store = null;
            _audit = null;
            _locks = null;
            HasError = true;
            Status = "安全策略存储不可用";
        }
        else
        {
            try
            {
                _store = new SecurityPolicyStore(dataRoot);
                _audit = new SecurityAuditStore(dataRoot);
                _locks = new PermissionLockStore(dataRoot, projectRoot);
                Settings = _store.Current;
                HasError = false;
                Status = "";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or SecurityPolicyException)
            {
                _store = null;
                _audit = new SecurityAuditStore(dataRoot);
                _locks = new PermissionLockStore(dataRoot, projectRoot);
                HasError = true;
                Status = "无法读取安全策略：" + error.Message;
            }
        }
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(PermissionLocks));
    }

    public void SetProjectRoot(string? projectRoot)
    {
        if (string.Equals(_projectRoot, projectRoot, StringComparison.OrdinalIgnoreCase)) return;
        _projectRoot = projectRoot;
        _locks = !string.IsNullOrWhiteSpace(_dataRoot) ? new PermissionLockStore(_dataRoot, projectRoot) : null;
        OnPropertyChanged(nameof(PermissionLocks));
        OnPropertyChanged(nameof(Settings));
    }

    public bool IsLocked(string key) => _locks?.IsLocked(key) == true;

    public bool ToggleLock(string key) => SetLocked(key, !IsLocked(key));

    public bool SetLocked(string key, bool locked)
    {
        if (_locks is null) { Fail("权限锁存储不可用"); return false; }
        try
        {
            var result = _locks.SetHumanLocked(key, locked);
            if (!result.Success) { Fail(result.Message); return false; }
            HasError = false;
            Status = "";
            OnPropertyChanged(nameof(Settings));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException)
        {
            Fail("更新锁失败：" + error.Message);
            return false;
        }
    }

    public bool Save(Func<SecuritySettings, SecuritySettings> change, string? tightenedKey = null)
    {
        if (_store is null) { Fail("安全策略存储不可用"); return false; }
        try
        {
            SecuritySettings before = Settings;
            SecuritySettings after = Settings;
            Settings = _store.Update(current =>
            {
                before = current;
                after = change(current);
                return after;
            });
            if (_locks is not null)
            {
                if ((before.ModelGrants & ~after.ModelGrants) != ModelGrant.None)
                    PermissionLockStore.LockRevokedModelGrants(_locks, before.ModelGrants, after.ModelGrants);
                if (!string.IsNullOrWhiteSpace(tightenedKey))
                {
                    var beforeVal = SecurityPolicyKeys.Read(before, tightenedKey);
                    var afterVal = SecurityPolicyKeys.Read(after, tightenedKey);
                    PermissionLockStore.AutoLockOnHumanTighten(_locks, tightenedKey, beforeVal, afterVal);
                }
            }
            HasError = false;
            Status = "";
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or SecurityPolicyException)
        {
            Fail("保存失败：" + error.Message);
            return false;
        }
    }

    public bool SetSecurityKey(string canonicalKey, string rawText) =>
        Save(s => SecurityPolicyKeys.Apply(s, canonicalKey, rawText), tightenedKey: canonicalKey);

    public bool AddWritableRoot(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) { Fail("请输入完整目录路径"); return false; }
        string full;
        try
        {
            var trimmed = rawPath.Trim();
            if (!Path.IsPathFullyQualified(trimmed)) { Fail("可写目录必须为完整路径"); return false; }
            full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch (Exception ex) { Fail("路径无效：" + ex.Message); return false; }
        return Save(s =>
        {
            if (s.WritableRoots.Any(p => string.Equals(p, full, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                return s;
            return s with { WritableRoots = [.. s.WritableRoots, full] };
        });
    }

    public bool RemoveWritableRoot(string path) => Save(s =>
        s with { WritableRoots = s.WritableRoots.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToArray() },
        tightenedKey: SecurityPolicyKeys.WritableRoots);

    /// <summary>仅重置安全防护规则字段（保留智能体模型授权与团队派发边界）；兼容损坏文件恢复。</summary>
    public bool ResetSecurityRules()
    {
        if (_dataRoot is null) return false;
        try
        {
            if (_store is null)
            {
                // security.json 损坏时备份并重建默认，不死锁。
                var path = Path.Combine(_dataRoot, "security.json");
                if (File.Exists(path))
                {
                    try { File.Move(path, path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true); }
                    catch (IOException) { }
                }
                _store = new SecurityPolicyStore(_dataRoot);
                Settings = _store.Update(_ => new SecuritySettings());
            }
            else
            {
                Settings = _store.Update(SecurityPolicyKeys.ResetSecurityRulesOnly);
            }
            _audit ??= new SecurityAuditStore(_dataRoot);
            _locks ??= new PermissionLockStore(_dataRoot, _projectRoot);
            HasError = false;
            Status = "";
            OnPropertyChanged(nameof(IsAvailable));
            OnPropertyChanged(nameof(PermissionLocks));
            return true;
        }
        catch (Exception error) { Fail("恢复默认失败：" + error.Message); return false; }
    }

    public bool Reset()
    {
        if (_dataRoot is null) return false;
        try
        {
            if (_store is null)
            {
                var path = Path.Combine(_dataRoot, "security.json");
                if (File.Exists(path))
                {
                    try { File.Move(path, path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss"), overwrite: true); }
                    catch (IOException) { }
                }
                _store = new SecurityPolicyStore(_dataRoot);
            }
            Settings = _store.Update(_ => new SecuritySettings());
            _audit ??= new SecurityAuditStore(_dataRoot);
            _locks ??= new PermissionLockStore(_dataRoot, _projectRoot);
            HasError = false;
            Status = "";
            OnPropertyChanged(nameof(IsAvailable));
            OnPropertyChanged(nameof(PermissionLocks));
            return true;
        }
        catch (Exception error) { Fail("恢复默认失败：" + error.Message); return false; }
    }

    public bool LoadSensitiveFilePresets() => Save(s =>
    {
        var existing = new HashSet<string>(s.FileRules.Select(r => r.Pattern), StringComparer.OrdinalIgnoreCase);
        var added = SecuritySettings.SensitiveFileRulePresets.Where(r => !existing.Contains(r.Pattern)).ToArray();
        return added.Length == 0 ? s : s with { FileRules = s.FileRules.Concat(added).ToArray() };
    });

    public IReadOnlyList<ApprovalRuleStore.Rule> ApprovalRules() =>
        string.IsNullOrWhiteSpace(_dataRoot) ? [] : ApprovalPolicy.ListRules(_dataRoot);

    public bool RemoveApprovalRule(string project, string tool)
    {
        if (string.IsNullOrWhiteSpace(_dataRoot)) return false;
        if (ApprovalPolicy.RemoveRule(project, tool, _dataRoot))
        {
            HasError = false;
            Status = "";
            return true;
        }
        Fail("移除放行规则失败");
        return false;
    }

    public bool ClearApprovalRules()
    {
        if (string.IsNullOrWhiteSpace(_dataRoot)) return false;
        if (ApprovalPolicy.ClearRules(_dataRoot))
        {
            HasError = false;
            Status = "";
            return true;
        }
        Fail("清空放行表失败");
        return false;
    }

    public void Refresh()
    {
        if (_store is null) return;
        try { Settings = _store.Current; HasError = false; Status = ""; }
        catch (Exception error) { Fail("读取失败：" + error.Message); }
    }

    public IReadOnlyList<SecurityAuditEntry> AuditEntries()
    {
        try
        {
            return _audit?.ReadRecent(100) ?? [];
        }
        catch (Exception error) { Fail("读取审计失败：" + error.Message); return []; }
    }

    public IReadOnlyList<string> AuditLines() =>
        AuditEntries().Select(FormatAuditLine).ToArray();

    internal static string FormatAuditLine(SecurityAuditEntry entry)
    {
        var parts = new List<string>
        {
            entry.At.ToLocalTime().ToString("MM-dd HH:mm:ss"),
            $"[{entry.Category}]",
            entry.Action,
        };
        if (!string.IsNullOrWhiteSpace(entry.Key)) parts.Add(entry.Key);
        else if (!string.IsNullOrWhiteSpace(entry.Tool)) parts.Add(entry.Tool);
        if (!string.IsNullOrWhiteSpace(entry.Scope)) parts.Add($"({entry.Scope})");
        if (entry.BypassedByFull == true) parts.Add("[Full]");
        return string.Join(" ", parts);
    }

    public void ExportAudit(string path)
    {
        try
        {
            if (_audit is null) throw new InvalidOperationException("审计存储不可用");
            _audit.Export(path);
            HasError = false;
            Status = "已导出到 " + path;
        }
        catch (Exception error) { Fail("导出失败：" + error.Message); }
    }

    public void ClearAudit()
    {
        try
        {
            if (_audit is null) throw new InvalidOperationException("审计存储不可用");
            _audit.Clear();
            HasError = false;
            Status = "";
        }
        catch (Exception error) { Fail("清空失败：" + error.Message); }
    }

    public void Complete(string message) { HasError = false; Status = message; }
    public void Fail(string message) { HasError = true; Status = message; }
}
