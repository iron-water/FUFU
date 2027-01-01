using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Backend;

/// <summary>
/// 浏览器配置的权威持久化模型（BRW-1 / A1-P1-8 单一事实源）：原子落盘到
/// <c>&lt;dataRoot&gt;/browser-settings.json</c>，由 Core、Daemon、App、FUI、CLI 共同读写。
/// 所有枚举型取值用稳定字符串表示，写入前经 <see cref="Normalize"/> 收敛到白名单，
/// 未知/损坏值回退到默认值而不是静默写入非法状态。
/// </summary>
public sealed record BrowserSettings
{
    public const int CurrentVersion = 1;
    public const string DefaultSearchTemplate = "https://www.google.com/search?q={0}";

    public int Version { get; init; } = CurrentVersion;

    // ── 常规 ──
    /// <summary>让智能体控制内置浏览器的主开关；关闭时浏览器仍可手动使用。</summary>
    public bool BrowserUseEnabled { get; init; } = true;

    public string WebUrlOpenTarget { get; init; } = "builtin";
    public string LocalUrlOpenTarget { get; init; } = "builtin";
    public bool ShowFullUrl { get; init; } = true;
    public string ScreenshotMode { get; init; } = "ask";
    public string DefaultDownloadDirectory { get; init; } = "";
    /// <summary>地址栏无法识别为网址时的搜索 URL 模板；{0} 处填入转义后的搜索词。</summary>
    public string SearchUrlTemplate { get; init; } = DefaultSearchTemplate;
    /// <summary>页面显示用自定义 UA；空 = 使用 WebView2 默认值。</summary>
    public string UserAgent { get; init; } = "";
    /// <summary>通用表单自动填充（姓名、地址、电话等）。</summary>
    public bool EnableAutofill { get; init; } = true;
    /// <summary>密码自动保存（WebView2 内置密码管理）。</summary>
    public bool EnablePasswordAutosave { get; init; } = true;

    // ── 内存生命周期 ──
    /// <summary>WebView2 子进程 PrivateMemorySize64 总预算（MB）。</summary>
    public int BrowserMemoryBudgetMb { get; init; } = 500;
    /// <summary>同时保留 controller 的页签上限（含当前页签）。</summary>
    public int BrowserHotTabLimit { get; init; } = 3;
    public int BrowserBackgroundSuspendMinutes { get; init; } = 2;
    public int BrowserBackgroundDiscardMinutes { get; init; } = 5;
    public int BrowserBackgroundDiscardAllMinutes { get; init; } = 10;

    // ── 标注 ──
    /// <summary>标注回传聊天时是否一并附上整页截图（截图模式为 never 时不附）。</summary>
    public bool AnnotationIncludeScreenshot { get; init; } = true;

    // ── 设备自带浏览器控制扩展与网关 ──
    /// <summary>是否启动外部浏览器桥（本机回环服务 + Chrome/Edge 扩展）。</summary>
    public bool ExternalBrowserEnabled { get; init; } = false;
    /// <summary>外部浏览器桥首选端口；被占用时实际端口从设置页状态读取。</summary>
    public int ExternalBrowserPort { get; init; } = 54321;
    /// <summary>扩展配对用的 4 位 PIN；为空时由应用生成并落盘。</summary>
    public string ExternalBrowserPin { get; init; } = "";
    /// <summary>扩展配对后使用的长期令牌；为空时由应用生成并落盘。</summary>
    public string ExternalBrowserToken { get; init; } = "";
    /// <summary>可选网关绑定地址（默认 127.0.0.1；持久化值不允许通配地址）。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BrowserRelayBind { get; init; }
    /// <summary>可选移动端配对权限范围；未配置时沿用设备账本默认范围。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? MobileScopes { get; init; }

    // ── 下载 ──
    public bool PromptDownloadLocation { get; init; }
    public bool DownloadHistoryEnabled { get; init; } = true;

    // ── 权限与智能体控制 ──
    public string DefaultBrowsePermission { get; init; } = "allow";
    public string DefaultDownloadPermission { get; init; } = "allow";
    public bool EnableSiteTools { get; init; } = true;
    public bool EnableFullCdpAccess { get; init; } = true;
    public IReadOnlyList<BrowserSitePermission> AllowedSites { get; init; } = Array.Empty<BrowserSitePermission>();

    public static readonly string[] WebUrlTargets = { "builtin", "system" };
    public static readonly string[] ScreenshotModes = { "always", "ask", "never" };
    public static readonly string[] PermissionModes = { "approval", "allow", "block" };

    public static BrowserSettings Default => new();

    public BrowserSettings Normalize() => this with
    {
        Version = CurrentVersion,
        WebUrlOpenTarget = Pick(WebUrlOpenTarget, "builtin", WebUrlTargets),
        LocalUrlOpenTarget = Pick(LocalUrlOpenTarget, "builtin", WebUrlTargets),
        ScreenshotMode = Pick(ScreenshotMode, "ask", ScreenshotModes),
        DefaultBrowsePermission = Pick(DefaultBrowsePermission, "allow", PermissionModes),
        DefaultDownloadPermission = Pick(DefaultDownloadPermission, "allow", PermissionModes),
        DefaultDownloadDirectory = (DefaultDownloadDirectory ?? string.Empty).Trim(),
        SearchUrlTemplate = NormalizeTemplate(SearchUrlTemplate),
        UserAgent = (UserAgent ?? string.Empty).Trim(),
        ExternalBrowserPort = ExternalBrowserPort is >= 1024 and <= 65535 ? ExternalBrowserPort : 54321,
        BrowserMemoryBudgetMb = Math.Clamp(BrowserMemoryBudgetMb, 128, 8192),
        BrowserHotTabLimit = Math.Clamp(BrowserHotTabLimit, 1, 12),
        BrowserBackgroundSuspendMinutes = Math.Clamp(BrowserBackgroundSuspendMinutes, 1, 60),
        BrowserBackgroundDiscardMinutes = Math.Clamp(BrowserBackgroundDiscardMinutes, 2, 180),
        BrowserBackgroundDiscardAllMinutes = Math.Clamp(BrowserBackgroundDiscardAllMinutes, 3, 360),
        ExternalBrowserPin = NormalizePin(ExternalBrowserPin),
        ExternalBrowserToken = (ExternalBrowserToken ?? string.Empty).Trim(),
        BrowserRelayBind = string.IsNullOrWhiteSpace(BrowserRelayBind) ? null : BrowserRelayBind.Trim(),
        AllowedSites = NormalizeSites(AllowedSites),
    };

    private static string NormalizePin(string? pin)
    {
        var digits = new string((pin ?? string.Empty).Where(char.IsDigit).ToArray());
        return digits.Length == 4 ? digits : string.Empty;
    }

    /// <summary>搜索模板必须含一个 {0} 且能格式化；否则回退默认模板，不写入非法状态。</summary>
    private static string NormalizeTemplate(string? template)
    {
        var value = (template ?? string.Empty).Trim();
        if (value.Length == 0 || !value.Contains("{0}", StringComparison.Ordinal)) return DefaultSearchTemplate;
        try { return Uri.TryCreate(string.Format(value, "test"), UriKind.Absolute, out _) ? value : DefaultSearchTemplate; }
        catch (FormatException) { return DefaultSearchTemplate; }
    }

    private static string Pick(string? value, string fallback, string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        foreach (var candidate in allowed)
            if (string.Equals(candidate, value, StringComparison.OrdinalIgnoreCase)) return candidate;
        return fallback;
    }

    private static IReadOnlyList<BrowserSitePermission> NormalizeSites(IReadOnlyList<BrowserSitePermission>? sites)
    {
        if (sites is null || sites.Count == 0) return Array.Empty<BrowserSitePermission>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<BrowserSitePermission>();
        foreach (var site in sites)
        {
            if (site is null || !site.IsUsable) continue;
            if (!seen.Add(site.Host)) continue;
            result.Add(site.Normalize());
        }
        return result;
    }
}

/// <summary>单个站点的智能体授权例外；与全局默认权限分开记录。</summary>
public sealed record BrowserSitePermission(string Host, string Permission = "approval")
{
    public const string ListSeparator = "\u001F";

    /// <summary>单个站点行是否可用：主机名非空且不含协议路径（只存主机名或通配主机，不存完整 URL）。</summary>
    public bool IsUsable
    {
        get
        {
            var host = Host?.Trim() ?? string.Empty;
            if (host.Length == 0 || host.Length > 253) return false;
            if (host.Contains('/', StringComparison.Ordinal) || host.Contains('\\', StringComparison.Ordinal)) return false;
            if (host.Contains(' ', StringComparison.Ordinal)) return false;
            return true;
        }
    }

    public BrowserSitePermission Normalize() => new(
        (Host ?? string.Empty).Trim().ToLowerInvariant(),
        BrowserSettings.PermissionModes is { Length: 3 } modes && Array.IndexOf(modes, Permission) >= 0 ? Permission : "approval");
}

/// <summary>
/// 浏览器网关（FumoHost）读取 <c>browser-settings.json</c> 的统一快照：
/// 保留未显式配置时的网关兼容默认值（例如缺失键时外部网关与截图默认放行），同时完整暴露规范化后的站点规则与配置。
/// </summary>
public sealed record BrowserRelaySettingsSnapshot(
    BrowserSettings Settings,
    bool ExternalBrowserEnabled,
    string ScreenshotPolicy,
    string[]? MobileScopes);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(BrowserSettings))]
internal partial class BrowserSettingsJsonContext : JsonSerializerContext;

/// <summary>
/// 浏览器设置的唯一原子持久化存储：<c>&lt;dataRoot&gt;/browser-settings.json</c>。
/// 写入先落临时文件再替换，进程崩溃不会留下半份配置；未知版本或损坏文件保留原文件并回退默认值，
/// 同时通过 <see cref="LastLoadError"/> 如实报告，不静默覆盖用户数据。
/// </summary>
public sealed class BrowserSettingsStore
{
    public const string FileName = "browser-settings.json";
    private static readonly JsonSerializerOptions PatchWriteOptions = new() { WriteIndented = true };

    private readonly string _path;
    private readonly object _gate = new();
    private BrowserSettings _current;

    public BrowserSettingsStore(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        var root = System.IO.Path.GetFullPath(dataRoot);
        Directory.CreateDirectory(root);
        _path = System.IO.Path.Combine(root, FileName);
        _current = Load();
    }

    public event Action<BrowserSettings>? Changed;

    /// <summary>文件路径；供设置页显示与诊断使用。</summary>
    public string Path => _path;

    /// <summary>上次加载失败原因；null 表示文件缺失或读取成功。</summary>
    public string? LastLoadError { get; private set; }

    /// <summary>文件当前是否存在（自测/诊断断言用）。</summary>
    public bool Exists => File.Exists(_path);

    public BrowserSettings Current { get { lock (_gate) return _current; } }

    public static string GetFilePath(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        return System.IO.Path.Combine(System.IO.Path.GetFullPath(dataRoot), FileName);
    }

    /// <summary>原子写入一份新配置；返回实际生效值。序列化失败不改变内存与磁盘上的旧值。</summary>
    public BrowserSettings Save(BrowserSettings next)
    {
        ArgumentNullException.ThrowIfNull(next);
        BrowserSettings normalized;
        string text;
        try
        {
            normalized = next.Normalize();
            text = JsonSerializer.Serialize(normalized, BrowserSettingsJsonContext.Default.BrowserSettings);
        }
        catch (Exception error) when (error is JsonException or NotSupportedException or ArgumentException)
        {
            LastLoadError = error.GetType().Name + ": " + error.Message;
            return Current;
        }

        lock (_gate)
        {
            if (normalized == _current)
            {
                LastLoadError = null;
                return _current;
            }
            var temp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temp, text);
                File.Move(temp, _path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            _current = normalized;
            LastLoadError = null;
        }
        Changed?.Invoke(_current);
        return _current;
    }

    public BrowserSettings Update(Func<BrowserSettings, BrowserSettings> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Save(change(Current));
    }

    /// <summary>重新从磁盘读取（外部改动或测试夹具写文件后调用）。</summary>
    public BrowserSettings Reload()
    {
        var loaded = Load();
        lock (_gate) _current = loaded;
        Changed?.Invoke(_current);
        return _current;
    }

    /// <summary>按当前存储中的规则判定目标 URL 或主机名的站点权限（allow / approval / block）。</summary>
    public string EvaluateSitePermission(string? urlOrHost) =>
        EvaluateSitePermission(Current, urlOrHost);

    /// <summary>
    /// 直接从磁盘读取 <c>browser-settings.json</c> 并归一化；文件缺失或不可读时返回默认值。
    /// </summary>
    public static BrowserSettings LoadOrDefault(string? dataRoot) => LoadOrDefault(dataRoot, out _);

    public static BrowserSettings LoadOrDefault(string? dataRoot, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(dataRoot)) return BrowserSettings.Default;
        return LoadFromPath(GetFilePath(dataRoot), out error);
    }

    /// <summary>
    /// 读取原始 JSON 对象（用于保留未知字段的局部更新与可读性诊断）。
    /// 文件缺失返回空 <see cref="JsonObject"/>；文件损坏或不可读返回 <c>null</c>。
    /// </summary>
    public static JsonObject? ReadDocument(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return null;
        var path = GetFilePath(dataRoot);
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 原子局部更新 <c>browser-settings.json</c> 中的单个字段，完整保留文件中其余字段与站点列表。
    /// </summary>
    public static void PatchFieldAtomic(string dataRoot, string fieldName, JsonNode? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        var path = GetFilePath(dataRoot);
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) PlatformFs.EnsurePrivateDirectory(dir);

        JsonObject doc;
        try
        {
            doc = File.Exists(path)
                ? (JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject())
                : new JsonObject();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException($"读取 browser-settings.json 失败：{ex.Message}", ex);
        }

        doc[fieldName] = value;
        doc["version"] ??= BrowserSettings.CurrentVersion;
        var bytes = Encoding.UTF8.GetBytes(doc.ToJsonString(PatchWriteOptions));
        PlatformFs.WritePrivateBytesAtomic(path, bytes);
    }

    /// <summary>
    /// 供浏览器网关读取统一设置：在保留网关缺失字段默认放行语义的同时，避免重复手写 JSON 解析。
    /// </summary>
    public static BrowserRelaySettingsSnapshot ReadRelaySettings(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot))
            return new(BrowserSettings.Default, ExternalBrowserEnabled: true, ScreenshotPolicy: "allow", MobileScopes: null);

        var path = GetFilePath(dataRoot);
        if (!File.Exists(path))
            return new(BrowserSettings.Default, ExternalBrowserEnabled: true, ScreenshotPolicy: "allow", MobileScopes: null);

        try
        {
            var json = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(BrowserSettings.Default, ExternalBrowserEnabled: true, ScreenshotPolicy: "allow", MobileScopes: null);

            var version = TryGetPropertyIgnoreCase(root, "version", out var versionElement) &&
                versionElement.ValueKind == JsonValueKind.Number
                ? versionElement.GetInt32() : BrowserSettings.CurrentVersion;
            var settings = version <= BrowserSettings.CurrentVersion
                ? (JsonSerializer.Deserialize(json, BrowserSettingsJsonContext.Default.BrowserSettings)?.Normalize() ?? BrowserSettings.Default)
                : BrowserSettings.Default;

            var enabled = TryGetPropertyIgnoreCase(root, "externalBrowserEnabled", out var enabledEl) &&
                enabledEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? enabledEl.GetBoolean()
                : true;

            var screenshot = TryGetPropertyIgnoreCase(root, "screenshotMode", out var ssEl) &&
                ssEl.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(ssEl.GetString())
                ? ssEl.GetString()!.Trim().ToLowerInvariant()
                : "allow";

            string[]? mobileScopes = null;
            if (TryGetPropertyIgnoreCase(root, "mobileScopes", out var scopesEl))
            {
                mobileScopes = scopesEl.ValueKind == JsonValueKind.Array &&
                    scopesEl.EnumerateArray().All(item => item.ValueKind == JsonValueKind.String)
                    ? scopesEl.EnumerateArray().Select(item => item.GetString()!).ToArray()
                    : ["read"];
            }

            return new(settings, enabled, screenshot, mobileScopes);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return new(BrowserSettings.Default, ExternalBrowserEnabled: true, ScreenshotPolicy: "allow", MobileScopes: null);
        }
    }

    /// <summary>
    /// 按数据根中的 <c>browser-settings.json</c> 判定目标 URL 或主机名的站点权限。
    /// 无配置文件或无匹配规则时回退 <see cref="BrowserSettings.DefaultBrowsePermission"/>（默认 <c>allow</c>）。
    /// </summary>
    public static string EvaluateSitePermission(string? dataRoot, string? urlOrHost) =>
        EvaluateSitePermission(LoadOrDefault(dataRoot), urlOrHost);

    /// <summary>
    /// 站点权限纯判定：先精确匹配 <see cref="BrowserSettings.AllowedSites"/>，再匹配 <c>*.domain</c> 通配规则，
    /// 未命中时回退 <see cref="BrowserSettings.DefaultBrowsePermission"/>（默认 <c>allow</c>）。
    /// </summary>
    public static string EvaluateSitePermission(BrowserSettings? settings, string? urlOrHost)
    {
        var effective = (settings ?? BrowserSettings.Default).Normalize();
        var host = ExtractHost(urlOrHost);
        if (host is not null && effective.AllowedSites.Count > 0)
        {
            foreach (var site in effective.AllowedSites)
            {
                if (string.Equals(site.Host, host, StringComparison.OrdinalIgnoreCase))
                    return site.Permission;
            }
            foreach (var site in effective.AllowedSites)
            {
                if (site.Host.StartsWith("*.", StringComparison.Ordinal) && site.Host.Length > 2)
                {
                    var bare = site.Host[2..];
                    var suffix = site.Host[1..];
                    if (string.Equals(host, bare, StringComparison.OrdinalIgnoreCase) ||
                        host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                        return site.Permission;
                }
            }
        }
        return effective.DefaultBrowsePermission;
    }

    /// <summary>提取 http/https URL 或裸主机名；非网页协议或空值返回 null。</summary>
    public static string? ExtractHost(string? urlOrHost)
    {
        if (string.IsNullOrWhiteSpace(urlOrHost)) return null;
        var trimmed = urlOrHost.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps
                ? NormalizeHost(uri.Host)
                : null;
        }
        if (trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal) ||
            trimmed.Contains('\\', StringComparison.Ordinal) ||
            trimmed.Any(char.IsWhiteSpace))
            return null;
        return NormalizeHost(trimmed);
    }

    private static string? NormalizeHost(string? raw)
    {
        var host = (raw ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();
        return host.Length is > 0 and <= 253 ? host : null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string camelName, out JsonElement value)
    {
        if (obj.TryGetProperty(camelName, out value)) return true;
        var pascal = char.ToUpperInvariant(camelName[0]) + camelName[1..];
        if (obj.TryGetProperty(pascal, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, camelName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private BrowserSettings Load()
    {
        var loaded = LoadFromPath(_path, out var error);
        LastLoadError = error;
        return loaded;
    }

    private static BrowserSettings LoadFromPath(string path, out string? error)
    {
        error = null;
        if (!File.Exists(path)) return BrowserSettings.Default;
        try
        {
            var json = File.ReadAllText(path);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("根节点必须是对象。");
            var version = TryGetPropertyIgnoreCase(document.RootElement, "version", out var versionElement) &&
                versionElement.ValueKind == JsonValueKind.Number
                ? versionElement.GetInt32() : BrowserSettings.CurrentVersion;
            if (version > BrowserSettings.CurrentVersion)
                throw new InvalidOperationException($"浏览器设置由更新的版本写入（{version}），保留原文件不覆盖。");
            var loaded = JsonSerializer.Deserialize(json, BrowserSettingsJsonContext.Default.BrowserSettings)
                ?? throw new JsonException("浏览器设置为空。");
            return loaded.Normalize();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException
            or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            return BrowserSettings.Default;
        }
    }
}
