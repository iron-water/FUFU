using System.Text.Json;
using Fumo.Acp;

namespace FuFuCode.Extensions.Acp;

/// <summary>
/// 加载内置与用户自定义 `<dataDirectory>/profiles.json` 配置，并按安全规则定位可执行文件。
/// 拒绝覆盖原生 `fumo`，拒绝 `.ps1` 脚本与包含控制字符的路径/参数。
/// </summary>
public static class AcpProfileLoader
{
    public const string ProfilesFileName = "profiles.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public sealed record LoadResult(
        IReadOnlyList<AcpProfile> Profiles,
        IReadOnlyList<string> Diagnostics);

    private sealed class ProfileFileDto
    {
        public List<ProfileEntryDto>? Profiles { get; set; }
    }

    private sealed class ProfileEntryDto
    {
        public string? Id { get; set; }
        public string? DisplayName { get; set; }
        public List<string>? Executables { get; set; }
        public List<string>? Arguments { get; set; }
        public List<string>? ExtraSearchDirs { get; set; }
        public string? ExecutableEnvVar { get; set; }
        public Dictionary<string, string>? Env { get; set; }
        public string? CompanionExecutableEnvVar { get; set; }
        public List<string>? CompanionExecutables { get; set; }
        public List<string>? CompanionSearchDirs { get; set; }
        public string? LoginHint { get; set; }
        public List<string>? SystemPromptMetaPath { get; set; }
        public string? Description { get; set; }
        public bool? Enabled { get; set; }
    }

    public static LoadResult Load(string dataDirectory, IReadOnlyList<AcpProfile>? builtins = null)
    {
        var diagnostics = new List<string>();
        var map = new Dictionary<string, AcpProfile>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        foreach (var profile in builtins ?? AcpBuiltinProfiles.CreateDefaults())
        {
            map[profile.Id] = profile;
            order.Add(profile.Id);
        }

        var path = Path.Combine(dataDirectory, ProfilesFileName);
        if (!File.Exists(path))
            return new(order.Select(id => map[id]).ToArray(), diagnostics);

        ProfileFileDto? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ProfileFileDto>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            diagnostics.Add($"读取 {ProfilesFileName} 失败（保留内置预设）：{ex.Message}");
            return new(order.Select(id => map[id]).ToArray(), diagnostics);
        }

        if (parsed?.Profiles is null)
        {
            diagnostics.Add($"{ProfilesFileName} 缺少 profiles 数组（保留内置预设）。");
            return new(order.Select(id => map[id]).ToArray(), diagnostics);
        }

        for (var i = 0; i < parsed.Profiles.Count; i++)
        {
            var entry = parsed.Profiles[i];
            var id = entry.Id?.Trim();
            if (string.IsNullOrWhiteSpace(id))
            {
                diagnostics.Add($"profiles[{i}] 缺少 id，已跳过。");
                continue;
            }
            if (string.Equals(id, "fumo", StringComparison.OrdinalIgnoreCase))
            {
                diagnostics.Add($"profiles[{i}] 不允许覆盖原生 fumo 内核，已跳过。");
                continue;
            }
            if (HasControlChar(id))
            {
                diagnostics.Add($"profiles[{i}] 的 id 含非法控制字符，已跳过。");
                continue;
            }

            map.TryGetValue(id, out var existing);
            var executables = entry.Executables is { Count: > 0 }
                ? entry.Executables.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray()
                : existing?.Executables ?? [];
            if (executables.Count == 0)
            {
                diagnostics.Add($"profile '{id}' 缺少 executables，已跳过。");
                continue;
            }
            if (executables.Any(e => HasControlChar(e) || IsPowerShellScript(e)))
            {
                diagnostics.Add($"profile '{id}' 含非法字符或 .ps1 启动项（Windows 请用 .exe/.cmd），已跳过。");
                continue;
            }

            var arguments = entry.Arguments is not null
                ? entry.Arguments.Select(a => a ?? "").ToArray()
                : existing?.Arguments ?? [];
            if (arguments.Any(HasControlChar))
            {
                diagnostics.Add($"profile '{id}' 的 arguments 含非法控制字符，已跳过。");
                continue;
            }

            var metaPath = entry.SystemPromptMetaPath is not null
                ? entry.SystemPromptMetaPath.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToArray()
                : existing?.SystemPromptMetaPath;
            if (metaPath is { Count: > 0 } && metaPath.Any(HasControlChar))
            {
                diagnostics.Add($"profile '{id}' 的 systemPromptMetaPath 含非法控制字符，已跳过。");
                continue;
            }

            var merged = new AcpProfile(
                Id: existing?.Id ?? id,
                DisplayName: string.IsNullOrWhiteSpace(entry.DisplayName) ? existing?.DisplayName ?? $"{id} (ACP)" : entry.DisplayName.Trim(),
                Executables: executables,
                Arguments: arguments,
                ExtraSearchDirs: entry.ExtraSearchDirs ?? existing?.ExtraSearchDirs,
                ExecutableEnvVar: entry.ExecutableEnvVar ?? existing?.ExecutableEnvVar,
                Env: entry.Env ?? existing?.Env,
                CompanionExecutableEnvVar: entry.CompanionExecutableEnvVar ?? existing?.CompanionExecutableEnvVar,
                CompanionExecutables: entry.CompanionExecutables ?? existing?.CompanionExecutables,
                CompanionSearchDirs: entry.CompanionSearchDirs ?? existing?.CompanionSearchDirs,
                LoginHint: entry.LoginHint ?? existing?.LoginHint,
                SystemPromptMetaPath: metaPath,
                Description: entry.Description ?? existing?.Description,
                Enabled: entry.Enabled ?? existing?.Enabled ?? true,
                Source: existing is null ? "custom" : "custom-override");

            if (!map.ContainsKey(merged.Id)) order.Add(merged.Id);
            map[merged.Id] = merged;
        }

        return new(order.Select(id => map[id]).ToArray(), diagnostics);
    }

    public static string? FindExecutable(
        AcpProfile profile,
        IReadOnlyDictionary<string, string?>? env = null,
        string? home = null) =>
        FindFromSpecs(profile.Executables, profile.ExecutableEnvVar, profile.ExtraSearchDirs, env, home);

    public static string? FindCompanionExecutable(
        AcpProfile profile,
        IReadOnlyDictionary<string, string?>? env = null,
        string? home = null)
    {
        if (profile.CompanionExecutables is not { Count: > 0 }) return null;
        return FindFromSpecs(profile.CompanionExecutables, profile.CompanionExecutableEnvVar, profile.CompanionSearchDirs, env, home);
    }

    public static async Task<ExternalAgentProbeResult> ProbeAsync(
        AcpProfile profile,
        string? explicitExecutable = null,
        CancellationToken cancellationToken = default)
    {
        var exe = ResolveExplicitOrLocated(profile, explicitExecutable);
        if (exe is null)
        {
            var hint = string.IsNullOrWhiteSpace(profile.ExecutableEnvVar)
                ? $"请安装 {string.Join(" / ", profile.Executables)}"
                : $"请安装 {string.Join(" / ", profile.Executables)} 或设置 {profile.ExecutableEnvVar}";
            return new(false, null, null, $"未找到 ACP 可执行文件（{profile.Id}）。{hint}。");
        }

        // 零计费握手探测：只启动子进程做 ACP initialize 后立即关闭，避免各 CLI --version 参数语义不一致。
        var probeDir = Path.GetTempPath();
        try
        {
            var env = BuildProcessEnvironment(profile, null);
            await using var client = AcpJsonRpcClient.Start(new AcpClientOptions(
                exe,
                profile.Arguments,
                probeDir,
                EnvironmentVariables: env,
                ClientName: "fufucode-acp-probe",
                RequestTimeout: TimeSpan.FromSeconds(15),
                ShutdownTimeout: TimeSpan.FromSeconds(3)));
            var init = await client.InitializeAsync(cancellationToken).ConfigureAwait(false);
            var label = string.Join(' ', new[] { init.AgentName, init.AgentVersion }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return new(true, exe, string.IsNullOrWhiteSpace(label) ? $"acp-v{init.ProtocolVersion}" : label, null);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or AcpProtocolException or System.ComponentModel.Win32Exception)
        {
            return new(false, exe, null, $"探测 {profile.Id} 失败：{ex.Message}");
        }
    }

    public static string? ResolveExplicitOrLocated(AcpProfile profile, string? explicitExecutable)
    {
        if (!string.IsNullOrWhiteSpace(explicitExecutable) &&
            !HasControlChar(explicitExecutable) &&
            !IsPowerShellScript(explicitExecutable) &&
            File.Exists(explicitExecutable))
        {
            return Path.GetFullPath(explicitExecutable);
        }
        return FindExecutable(profile);
    }

    public static Dictionary<string, string>? BuildProcessEnvironment(
        AcpProfile profile,
        IReadOnlyDictionary<string, string>? slotEnvironment)
    {
        Dictionary<string, string>? env = null;
        if (profile.Env is { Count: > 0 })
        {
            env = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in profile.Env)
            {
                if (!string.IsNullOrWhiteSpace(key) && !HasControlChar(key) && !HasControlChar(value))
                    env[key] = value;
            }
        }

        if (!string.IsNullOrWhiteSpace(profile.CompanionExecutableEnvVar) &&
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(profile.CompanionExecutableEnvVar)) &&
            (env is null || !env.ContainsKey(profile.CompanionExecutableEnvVar)) &&
            FindCompanionExecutable(profile) is { } companion)
        {
            env ??= new Dictionary<string, string>(StringComparer.Ordinal);
            env[profile.CompanionExecutableEnvVar] = companion;
        }

        if (slotEnvironment is not null)
        {
            foreach (var key in new[] { "FUMO_PORT_START", "FUMO_PORT_END" })
            {
                if (slotEnvironment.TryGetValue(key, out var value))
                {
                    env ??= new Dictionary<string, string>(StringComparer.Ordinal);
                    env[key] = value;
                }
            }
        }
        return env;
    }

    private static string? FindFromSpecs(
        IReadOnlyList<string> names,
        string? envVarName,
        IReadOnlyList<string>? extraDirs,
        IReadOnlyDictionary<string, string?>? env,
        string? home)
    {
        var windows = OperatingSystem.IsWindows();
        var userHome = !string.IsNullOrWhiteSpace(home)
            ? home
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        string GetEnv(string key)
        {
            if (env is not null)
            {
                if (env.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)) return val;
                if (windows)
                {
                    foreach (var pair in env)
                        if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
                            return pair.Value;
                }
                return "";
            }
            return Environment.GetEnvironmentVariable(key) ?? "";
        }

        string ExpandDir(string raw)
        {
            var expanded = raw.Trim();
            if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith(@"~\", StringComparison.Ordinal))
                expanded = Path.Combine(userHome, expanded[2..]);
            else if (expanded == "~")
                expanded = userHome;
            if (windows)
            {
                expanded = expanded
                    .Replace("%LOCALAPPDATA%", GetEnv("LOCALAPPDATA") is { Length: > 0 } local ? local : Path.Combine(userHome, "AppData", "Local"), StringComparison.OrdinalIgnoreCase)
                    .Replace("%APPDATA%", GetEnv("APPDATA") is { Length: > 0 } roaming ? roaming : Path.Combine(userHome, "AppData", "Roaming"), StringComparison.OrdinalIgnoreCase)
                    .Replace("%USERPROFILE%", userHome, StringComparison.OrdinalIgnoreCase);
            }
            return expanded;
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(envVarName))
        {
            var explicitPath = GetEnv(envVarName).Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(explicitPath)) candidates.Add(explicitPath);
        }

        // 若 names 本身是绝对路径，也允许直接命中（便于 profiles.json 直接写死路径）。
        var relativeNames = new List<string>();
        foreach (var rawName in names)
        {
            var trimmed = rawName.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(trimmed) || IsPowerShellScript(trimmed)) continue;
            if (Path.IsPathFullyQualified(trimmed)) candidates.Add(trimmed);
            else relativeNames.Add(trimmed);
        }

        if (relativeNames.Count > 0)
        {
            var pathVar = GetEnv("PATH");
            var sep = windows ? ';' : ':';
            foreach (var rawDir in pathVar.Split(sep, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var dir = rawDir.Trim('"');
                if (dir.Length == 0) continue;
                foreach (var name in relativeNames) candidates.Add(Path.Combine(dir, name));
            }
            if (extraDirs is { Count: > 0 })
            {
                foreach (var rawDir in extraDirs)
                {
                    var dir = ExpandDir(rawDir);
                    if (string.IsNullOrWhiteSpace(dir)) continue;
                    foreach (var name in relativeNames) candidates.Add(Path.Combine(dir, name));
                }
            }
        }

        foreach (var candidate in candidates.Distinct(windows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
        {
            if (HasControlChar(candidate) || IsPowerShellScript(candidate)) continue;
            try
            {
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
            catch
            {
                // 跳过无权限或无效路径
            }
        }
        return null;
    }

    private static bool IsPowerShellScript(string path) =>
        path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase);

    private static bool HasControlChar(string value) =>
        value.IndexOfAny(['\0', '\r', '\n']) >= 0;
}
