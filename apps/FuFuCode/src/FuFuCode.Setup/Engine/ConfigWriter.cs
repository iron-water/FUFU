using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace FuFuCode.Setup.Engine;

/// <summary>
/// Non-destructively merges C1 / C2 / C4 / C5 installer choices into real FuFuCode v3.1+/3.2 JSON files
/// (settings.json, security.json, workspace-root.json, ~/.fumo/mcp.json, data-root.txt) without
/// clobbering existing untouched fields.
/// </summary>
public static class ConfigWriter
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    private static readonly string[] SensitivePresets =
    [
        "**/.ssh/**", "**/.aws/**", "**/.azure/**", "**/.gnupg/**", "**/.kube/**",
        "**/.env*", "**/secrets/**", "**/*credentials*", "**/.config/**", "**/.fumo/**"
    ];

    public static void ApplyConfiguration(SetupConfiguration config, string installDir, string dataRoot)
    {
        Directory.CreateDirectory(dataRoot);

        // C1: Optional isolated data-root.txt marker inside install directory.
        var markerPath = Path.Combine(installDir, "data-root.txt");
        if (config.UseCustomDataRoot && !string.IsNullOrWhiteSpace(config.CustomDataRoot))
        {
            File.WriteAllText(markerPath, dataRoot + Environment.NewLine, new UTF8Encoding(false));
        }
        else if (File.Exists(markerPath))
        {
            File.Delete(markerPath);
        }

        // C2 / C4 / C5: Merge into <dataRoot>/settings.json.
        WriteSettingsJson(config, dataRoot);

        // C2: Store optional API key securely into Windows Credential Manager (never in settings.json).
        if (config.ConfigureEndpoint &&
            !string.IsNullOrWhiteSpace(config.EndpointApiKeyEnvVar) &&
            !string.IsNullOrWhiteSpace(config.EndpointApiKeySecret))
        {
            CredentialStoreHelper.WriteEndpointApiKey(config.EndpointApiKeyEnvVar, config.EndpointApiKeySecret);
        }

        // C4: Optional <dataRoot>/workspace-root.json.
        if (!string.IsNullOrWhiteSpace(config.WorkspacePoolRoot) || config.WorkspacePoolBudgetGb is > 0)
        {
            WriteWorkspaceRootJson(config, dataRoot);
        }

        // C5: <dataRoot>/security.json (only write if user enabled any guard or write isolation, preserving default geek-unrestricted state).
        if (config.EnableSecurityPolicy || config.LoadSensitiveFilePresets || config.EnableWriteIsolation)
        {
            WriteSecurityJson(config, dataRoot);
        }

        // C5: Optional ~/.fumo/mcp.json trustProjectConfig.
        if (config.TrustProjectMcpConfig)
        {
            WriteUserMcpTrust(trustProjectConfig: true);
        }
    }

    public static async Task<(bool Ok, string Message)> TestEndpointConnectivityAsync(
        SetupConfiguration config,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.EndpointBaseUrl) ||
            !Uri.TryCreate(config.EndpointBaseUrl.Trim(), UriKind.Absolute, out var baseUri))
        {
            return (false, "请填写合法的端点 Base URL（如 https://api.openai.com/v1）。");
        }

        try
        {
            using var handler = new HttpClientHandler();
            if (!string.IsNullOrWhiteSpace(config.ProxyUrl) && Uri.TryCreate(config.ProxyUrl.Trim(), UriKind.Absolute, out var proxyUri))
            {
                handler.Proxy = new System.Net.WebProxy(proxyUri);
                handler.UseProxy = true;
            }
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            var key = !string.IsNullOrWhiteSpace(config.EndpointApiKeySecret)
                ? config.EndpointApiKeySecret.Trim()
                : Environment.GetEnvironmentVariable(config.EndpointApiKeyEnvVar.Trim());
            if (!string.IsNullOrWhiteSpace(key))
            {
                if (config.EndpointApiProtocol.Equals("anthropic-messages", StringComparison.OrdinalIgnoreCase))
                    client.DefaultRequestHeaders.TryAddWithoutValidation("x-api-key", key);
                else
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            }

            var modelsUrl = baseUri.ToString().TrimEnd('/') + "/models";
            using var resp = await client.GetAsync(modelsUrl, ct);
            if (resp.IsSuccessStatusCode)
                return (true, $"连接成功（HTTP {(int)resp.StatusCode}）");
            return (false, $"服务器响应 HTTP {(int)resp.StatusCode}（端点可达但认证或路径需确认）");
        }
        catch (Exception ex)
        {
            return (false, $"连接失败：{ex.Message}");
        }
    }

    public static void LoadExistingInto(SetupConfiguration config, string dataRoot)
    {
        var settingsPath = Path.Combine(dataRoot, "settings.json");
        if (!File.Exists(settingsPath)) return;
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(settingsPath))?.AsObject();
            if (node is null) return;
            if (node["proxyUrl"]?.GetValue<string>() is { Length: > 0 } p) config.ProxyUrl = p;
            if (node["thinkingLevel"]?.GetValue<string>() is { Length: > 0 } t) config.ThinkingLevel = t;
            if (node["autoCheckUpdates"]?.GetValue<bool>() is bool a) config.AutoCheckUpdates = a;

            if (node["endpoint"] is JsonObject ep)
            {
                config.ConfigureEndpoint = true;
                if (ep["providerName"]?.GetValue<string>() is { Length: > 0 } pn) config.EndpointProviderName = pn;
                if (ep["baseUrl"]?.GetValue<string>() is { Length: > 0 } bu) config.EndpointBaseUrl = bu;
                if (ep["modelId"]?.GetValue<string>() is { Length: > 0 } mid) config.EndpointModelId = mid;
                if (ep["apiKeyEnvironmentVariable"]?.GetValue<string>() is { Length: > 0 } env) config.EndpointApiKeyEnvVar = env;
                if (ep["api"]?.GetValue<string>() is { Length: > 0 } api) config.EndpointApiProtocol = api;
            }

            if (node["performance"] is JsonObject perf)
            {
                config.SoftwareRendering = perf["softwareRendering"]?.GetValue<bool>() ?? false;
                config.DisableVisualEffects = perf["disableVisualEffects"]?.GetValue<bool>() ?? false;
                config.ReduceTerminalScrollback = perf["reduceTerminalScrollback"]?.GetValue<bool>() ?? false;
                config.ReduceBackgroundBrowserMemory = perf["reduceBackgroundBrowserMemory"]?.GetValue<bool>() ?? false;
            }

            if (node["fumo"] is JsonObject fumo)
            {
                if (fumo["shell"]?.GetValue<string>() is { Length: > 0 } sh) config.PreferredShell = sh;
                config.LoadShellProfile = fumo["loadShellProfile"]?.GetValue<bool>() ?? false;
                config.CommandTimeoutSeconds = fumo["commandTimeoutSeconds"]?.GetValue<int>() ?? 300;
                config.NativeWebSearch = fumo["nativeWebSearch"]?.GetValue<bool>() ?? true;
                if (fumo["checkpoints"]?.GetValue<string>() is { Length: > 0 } cp) config.StarryCheckpointsMode = cp;
                if (fumo["defaultApproval"]?.GetValue<string>() is { Length: > 0 } ap) config.DefaultApprovalLevel = ap;
            }

            if (node["teamReports"] is JsonObject tr)
            {
                if (tr["completionDelivery"]?.GetValue<string>() is { Length: > 0 } cd) config.TeamCompletionDelivery = cd;
                if (tr["busyOperatorSend"]?.GetValue<string>() is { Length: > 0 } bos) config.TeamBusyOperatorSend = bos;
                if (tr["idleRootSend"]?.GetValue<string>() is { Length: > 0 } irs) config.TeamIdleRootSend = irs;
            }
        }
        catch { }
    }

    private static void WriteSettingsJson(SetupConfiguration config, string dataRoot)
    {
        var path = Path.Combine(dataRoot, "settings.json");
        var root = LoadOrNewObject(path);
        root["version"] = 1;
        root["autoCheckUpdates"] = config.AutoCheckUpdates;

        if (!string.IsNullOrWhiteSpace(config.ThinkingLevel))
            root["thinkingLevel"] = config.ThinkingLevel.Trim();

        if (!string.IsNullOrWhiteSpace(config.ProxyUrl))
            root["proxyUrl"] = config.ProxyUrl.Trim();
        else
            root.Remove("proxyUrl");

        if (config.ConfigureEndpoint &&
            !string.IsNullOrWhiteSpace(config.EndpointBaseUrl) &&
            !string.IsNullOrWhiteSpace(config.EndpointModelId))
        {
            var ep = new JsonObject
            {
                ["providerName"] = string.IsNullOrWhiteSpace(config.EndpointProviderName) ? "Custom" : config.EndpointProviderName.Trim(),
                ["baseUrl"] = config.EndpointBaseUrl.Trim(),
                ["modelId"] = config.EndpointModelId.Trim(),
                ["apiKeyEnvironmentVariable"] = string.IsNullOrWhiteSpace(config.EndpointApiKeyEnvVar) ? "OPENAI_API_KEY" : config.EndpointApiKeyEnvVar.Trim(),
                ["api"] = string.IsNullOrWhiteSpace(config.EndpointApiProtocol) ? "openai-completions" : config.EndpointApiProtocol.Trim()
            };
            root["endpoint"] = ep;
        }

        root["performance"] = new JsonObject
        {
            ["softwareRendering"] = config.SoftwareRendering,
            ["disableVisualEffects"] = config.DisableVisualEffects,
            ["reduceTerminalScrollback"] = config.ReduceTerminalScrollback,
            ["reduceBackgroundBrowserMemory"] = config.ReduceBackgroundBrowserMemory
        };

        var teamReports = root["teamReports"] as JsonObject ?? new JsonObject();
        teamReports["completionDelivery"] = config.TeamCompletionDelivery;
        teamReports["busyOperatorSend"] = config.TeamBusyOperatorSend;
        teamReports["idleRootSend"] = config.TeamIdleRootSend;
        root["teamReports"] = teamReports;

        var fumo = root["fumo"] as JsonObject ?? new JsonObject();
        if (string.IsNullOrWhiteSpace(config.PreferredShell) || config.PreferredShell.Equals("auto", StringComparison.OrdinalIgnoreCase))
            fumo.Remove("shell");
        else
            fumo["shell"] = config.PreferredShell.Trim();

        fumo["loadShellProfile"] = config.LoadShellProfile;
        fumo["commandTimeoutSeconds"] = Math.Clamp(config.CommandTimeoutSeconds, 1, 3600);
        fumo["nativeWebSearch"] = config.NativeWebSearch;
        fumo["checkpoints"] = config.StarryCheckpointsMode is "on" or "off" ? config.StarryCheckpointsMode : "auto";
        fumo["defaultApproval"] = config.DefaultApprovalLevel is "Automatic" or "Rules" or "Human" ? config.DefaultApprovalLevel : "Full";

        // Optional CustomShellSpec entry (v3.1+ extensible shell backend).
        if (!string.IsNullOrWhiteSpace(config.CustomShellId) && !string.IsNullOrWhiteSpace(config.CustomShellExecutable))
        {
            var customShells = fumo["customShells"] as JsonArray ?? new JsonArray();
            var id = config.CustomShellId.Trim();
            for (var i = customShells.Count - 1; i >= 0; i--)
            {
                if (customShells[i] is JsonObject existing &&
                    string.Equals(existing["id"]?.GetValue<string>(), id, StringComparison.OrdinalIgnoreCase))
                {
                    customShells.RemoveAt(i);
                }
            }
            var spec = new JsonObject
            {
                ["id"] = id,
                ["executable"] = config.CustomShellExecutable.Trim()
            };
            var aliases = config.CustomShellAliasesCsv
                .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (aliases.Length > 0)
            {
                var arr = new JsonArray();
                foreach (var a in aliases) arr.Add(a);
                spec["aliases"] = arr;
            }
            customShells.Add(spec);
            fumo["customShells"] = customShells;
        }

        root["fumo"] = fumo;
        WriteAtomicJson(path, root);
    }

    private static void WriteSecurityJson(SetupConfiguration config, string dataRoot)
    {
        var path = Path.Combine(dataRoot, "security.json");
        var root = LoadOrNewObject(path);
        root["enabled"] = config.EnableSecurityPolicy;
        root["writeIsolation"] = config.EnableWriteIsolation;

        if (!string.IsNullOrWhiteSpace(config.WritableRootsSemicolon))
        {
            var arr = new JsonArray();
            foreach (var r in config.WritableRootsSemicolon.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (Path.IsPathFullyQualified(r)) arr.Add(r);
            }
            root["writableRoots"] = arr;
        }

        if (config.LoadSensitiveFilePresets)
        {
            var rules = root["fileRules"] as JsonArray ?? new JsonArray();
            var existingPatterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in rules)
            {
                if (item is JsonObject obj && obj["pattern"]?.GetValue<string>() is { } pat)
                    existingPatterns.Add(pat);
            }
            foreach (var preset in SensitivePresets)
            {
                if (existingPatterns.Add(preset))
                {
                    rules.Add(new JsonObject
                    {
                        ["pattern"] = preset,
                        ["read"] = "Ask",
                        ["write"] = "Ask",
                        ["delete"] = "Ask"
                    });
                }
            }
            root["fileRules"] = rules;
        }

        WriteAtomicJson(path, root);
    }

    private static void WriteWorkspaceRootJson(SetupConfiguration config, string dataRoot)
    {
        var path = Path.Combine(dataRoot, "workspace-root.json");
        var root = LoadOrNewObject(path);
        if (!string.IsNullOrWhiteSpace(config.WorkspacePoolRoot))
            root["root"] = Path.GetFullPath(config.WorkspacePoolRoot.Trim());
        if (config.WorkspacePoolBudgetGb is > 0)
            root["budgetBytes"] = config.WorkspacePoolBudgetGb.Value * 1024L * 1024L * 1024L;
        WriteAtomicJson(path, root);
    }

    private static void WriteUserMcpTrust(bool trustProjectConfig)
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".fumo");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "mcp.json");
        var root = LoadOrNewObject(path);
        root["trustProjectConfig"] = trustProjectConfig;
        if (root["servers"] is null) root["servers"] = new JsonObject();
        WriteAtomicJson(path, root);
    }

    private static JsonObject LoadOrNewObject(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? new JsonObject();
        }
        catch
        {
            return new JsonObject();
        }
    }

    private static void WriteAtomicJson(string path, JsonObject obj)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tmp, obj.ToJsonString(WriteOptions), new UTF8Encoding(false));
        File.Move(tmp, path, overwrite: true);
    }
}
