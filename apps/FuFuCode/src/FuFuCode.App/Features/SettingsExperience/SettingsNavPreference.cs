using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace FuFuCode.App.Features.SettingsExperience;

/// <summary>
/// 统一面包屑页面固定偏好（v2）：
/// 任何在面包屑中可作为独立页面出现的路由（含顶级分类、二级/三级子页、快捷键分组、大型扩展设置页）
/// 均可自由固定到一级侧栏，或从默认侧栏取消固定收纳进「其他」。
/// <list type="bullet">
/// <item><c>Pinned</c>：用户手动固定到侧栏的路由 ID（默认未固定项、子页或扩展设置页）。</item>
/// <item><c>Unpinned</c>：用户从默认侧栏取消固定、收纳进「其他」的默认固定路由 ID（如外观、关于等）。</item>
/// </list>
/// 侧栏顺序 = (默认固定 \ Unpinned) + Pinned + 「其他」。
/// </summary>
public sealed record SettingsNavPreference
{
    public IReadOnlyList<string> Pinned { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Unpinned { get; init; } = Array.Empty<string>();

    public static SettingsNavPreference Empty { get; } = new();

    public bool Equals(SettingsNavPreference? other) =>
        other is not null &&
        Pinned.SequenceEqual(other.Pinned, StringComparer.Ordinal) &&
        Unpinned.SequenceEqual(other.Unpinned, StringComparer.Ordinal);

    public override int GetHashCode() =>
        HashCode.Combine(string.Join('\u0001', Pinned), string.Join('\u0001', Unpinned));

    /// <summary>是否属于默认固定在侧栏的顶级分类。</summary>
    public static bool IsDefaultPinned(string? routeId) =>
        !string.IsNullOrWhiteSpace(routeId) &&
        SettingsNavCatalog.TierOf(routeId) is SettingsNavTier.Basic or SettingsNavTier.Features;

    /// <summary>任意非「其他」桶本身的有效路由均可固定/取消固定。</summary>
    public static bool CanPin(string? routeId) =>
        !string.IsNullOrWhiteSpace(routeId) &&
        !string.Equals(routeId.Trim(), "other", StringComparison.OrdinalIgnoreCase);

    /// <summary>去重、去除非法占位项，并保留未知扩展路由（避免扩展暂未加载时丢掉固定偏好）。</summary>
    public SettingsNavPreference Normalize()
    {
        var pinned = CleanPinned(Pinned);
        var unpinned = CleanUnpinned(Unpinned);
        if (pinned.Count == Pinned.Count && unpinned.Count == Unpinned.Count &&
            pinned.SequenceEqual(Pinned, StringComparer.Ordinal) &&
            unpinned.SequenceEqual(Unpinned, StringComparer.Ordinal))
            return this;
        return new SettingsNavPreference { Pinned = pinned, Unpinned = unpinned };
    }

    private static IReadOnlyList<string> CleanPinned(IReadOnlyList<string> source)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(source.Count);
        foreach (var raw in source)
        {
            var id = raw?.Trim();
            if (string.IsNullOrEmpty(id) || !CanPin(id) || IsDefaultPinned(id)) continue;
            if (!seen.Add(id)) continue;
            result.Add(id);
        }
        return result;
    }

    private static IReadOnlyList<string> CleanUnpinned(IReadOnlyList<string> source)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>(source.Count);
        foreach (var raw in source)
        {
            var id = raw?.Trim();
            if (string.IsNullOrEmpty(id) || !IsDefaultPinned(id)) continue;
            if (!seen.Add(id)) continue;
            result.Add(id);
        }
        return result;
    }

    /// <summary>指定路由当前是否固定在侧栏。</summary>
    public bool IsPinned(string? routeId)
    {
        if (!CanPin(routeId)) return false;
        var id = routeId!.Trim();
        return IsDefaultPinned(id)
            ? !Unpinned.Contains(id, StringComparer.Ordinal)
            : Pinned.Contains(id, StringComparer.Ordinal);
    }

    /// <summary>顶级目录项的生效层级（固定在侧栏 = Features，收纳在「其他」= Other）。</summary>
    public SettingsNavTier EffectiveTier(string id) =>
        IsPinned(id) ? SettingsNavTier.Features : SettingsNavTier.Other;

    /// <summary>翻转任意面包屑路由的侧栏固定状态。</summary>
    public SettingsNavPreference TogglePin(string routeId)
    {
        if (!CanPin(routeId)) return this;
        var id = routeId.Trim();
        var pinned = new List<string>(Pinned);
        var unpinned = new List<string>(Unpinned);

        if (IsDefaultPinned(id))
        {
            pinned.RemoveAll(x => string.Equals(x, id, StringComparison.Ordinal));
            if (unpinned.Contains(id, StringComparer.Ordinal))
                unpinned.RemoveAll(x => string.Equals(x, id, StringComparison.Ordinal));
            else
                unpinned.Add(id);
        }
        else
        {
            unpinned.RemoveAll(x => string.Equals(x, id, StringComparison.Ordinal));
            if (pinned.Contains(id, StringComparer.Ordinal))
                pinned.RemoveAll(x => string.Equals(x, id, StringComparison.Ordinal));
            else
                pinned.Add(id);
        }

        return new SettingsNavPreference { Pinned = pinned, Unpinned = unpinned }.Normalize();
    }
}

/// <summary>
/// 侧栏固定偏好的落盘存储：<c>&lt;dataRoot&gt;/settings-nav.json</c>（v2，兼容读取 v1）。
/// 原子写入，读取被占用时回退到 last-good 快照，绝不覆盖损坏文件。
/// </summary>
public sealed class SettingsNavPreferenceStore
{
    public const string FileName = "settings-nav.json";
    public const string LastGoodFileName = "settings-nav.last-good.json";
    private const int ReadAttempts = 4;

    private readonly string? _path;
    private readonly string? _lastGoodPath;
    private readonly object _gate = new();
    private SettingsNavPreference _current;

    public SettingsNavPreferenceStore(string? dataRoot)
    {
        _path = string.IsNullOrWhiteSpace(dataRoot) ? null : Path.Combine(dataRoot, FileName);
        _lastGoodPath = string.IsNullOrWhiteSpace(dataRoot) ? null : Path.Combine(dataRoot, LastGoodFileName);
        _current = Load(SettingsNavPreference.Empty);
    }

    public SettingsNavPreference Current { get { lock (_gate) return _current; } }
    public string? LastLoadError { get; private set; }
    public bool UsedLastGood { get; private set; }
    public bool IsPersistent => _path is not null;

    public event Action<SettingsNavPreference>? Changed;

    public bool Reload()
    {
        SettingsNavPreference previous, next;
        lock (_gate)
        {
            previous = _current;
            next = Load(previous);
            if (next == previous) return false;
            _current = next;
        }
        Changed?.Invoke(next);
        return true;
    }

    private SettingsNavPreference Load(SettingsNavPreference fallback)
    {
        LastLoadError = null;
        UsedLastGood = false;
        if (_path is null || !File.Exists(_path)) return SettingsNavPreference.Empty;
        try
        {
            var settings = Parse(ReadJson());
            WriteLastGood(settings);
            return settings;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException
            or FormatException or ArgumentException)
        {
            LastLoadError = error.GetType().Name;
            if (ReadLastGood() is { } lastGood)
            {
                UsedLastGood = true;
                return lastGood;
            }
            UsedLastGood = fallback != SettingsNavPreference.Empty;
            return fallback;
        }
    }

    private static SettingsNavPreference Parse(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject
            ?? throw new FormatException("设置侧栏偏好必须是 JSON 对象");
        var version = root["version"] is JsonValue value && value.TryGetValue(out int parsed) ? parsed : 1;
        if (version > 2) throw new FormatException($"不支持的侧栏偏好版本 {version}");
        if (version == 1)
        {
            return new SettingsNavPreference
            {
                Pinned = ReadIds(root["promoted"]),
                Unpinned = ReadIds(root["demoted"]),
            }.Normalize();
        }
        return new SettingsNavPreference
        {
            Pinned = ReadIds(root["pinned"]),
            Unpinned = ReadIds(root["unpinned"]),
        }.Normalize();
    }

    private SettingsNavPreference? ReadLastGood()
    {
        if (_lastGoodPath is null) return null;
        try
        {
            return File.Exists(_lastGoodPath) ? Parse(File.ReadAllText(_lastGoodPath)) : null;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException
            or FormatException or ArgumentException)
        {
            return null;
        }
    }

    private void WriteLastGood(SettingsNavPreference preference)
    {
        if (_lastGoodPath is null) return;
        var temporary = _lastGoodPath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, Serialize(preference));
            File.Move(temporary, _lastGoodPath, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    private static string Serialize(SettingsNavPreference preference) =>
        new JsonObject
        {
            ["version"] = 2,
            ["pinned"] = new JsonArray(preference.Pinned.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["unpinned"] = new JsonArray(preference.Unpinned.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });

    private string ReadJson()
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return File.ReadAllText(_path!); }
            catch (Exception error) when (attempt < ReadAttempts &&
                                          error is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(40 * attempt);
            }
        }
    }

    private static IReadOnlyList<string> ReadIds(JsonNode? node)
    {
        if (node is not JsonArray array) return Array.Empty<string>();
        var ids = new List<string>(array.Count);
        foreach (var element in array)
            if (element is JsonValue value && value.TryGetValue(out string? id) && id is not null)
                ids.Add(id);
        return ids;
    }

    public SettingsNavPreference Save(SettingsNavPreference next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var normalized = next.Normalize();
        lock (_gate)
        {
            if (_path is not null && normalized != Current)
            {
                var json = Serialize(normalized);
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                var temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    File.WriteAllText(temporary, json);
                    File.Move(temporary, _path, overwrite: true);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            _current = normalized;
        }
        WriteLastGood(Current);
        Changed?.Invoke(Current);
        return Current;
    }
}
