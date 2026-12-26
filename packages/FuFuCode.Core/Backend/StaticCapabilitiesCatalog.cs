using Fumo;
using Fumo.Kernel;
using System.Text;
using System.Text.Json;

namespace FuFuCode.Core.Backend;

/// <summary>静态 MCP 服务器条目（仅包含脱敏元数据，绝不暴露环境变量值、Header 值、Token 或 URL 查询串）。</summary>
public sealed record StaticMcpServerEntry(
    string Name,
    string Scope,
    string FilePath,
    string Transport,
    bool Enabled,
    bool EffectivelyActive,
    string RedactedSummary,
    bool HasAuth,
    string? AuthDescription,
    IReadOnlyList<string> EnvKeys,
    IReadOnlyList<string> HeaderKeys,
    string? WorkingDirectory,
    int TimeoutSeconds,
    string ProtocolVersion);

/// <summary>无会话可用的全局与项目级 MCP 静态快照。</summary>
public sealed record StaticMcpSnapshot(
    string GlobalConfigPath,
    bool GlobalConfigExists,
    string? ProjectConfigPath,
    bool ProjectConfigExists,
    bool TrustProjectConfig,
    bool ProjectTrusted,
    IReadOnlyList<StaticMcpServerEntry> GlobalServers,
    IReadOnlyList<StaticMcpServerEntry> ProjectServers,
    IReadOnlyList<string> Errors);

/// <summary>无会话可用的技能静态条目（含兼容目录、断链与空目录告警）。</summary>
public sealed record StaticSkillEntry(
    string Name,
    string Scope,
    string RootPath,
    string Directory,
    string? SkillFilePath,
    string Description,
    bool DisableModelInvocation,
    string Status,
    string? Error,
    bool IsBrokenLink);

/// <summary>无会话可用的动态脚本工具静态条目（只读元数据，不执行脚本）。</summary>
public sealed record StaticScriptEntry(
    string Name,
    string Scope,
    string Directory,
    string ManifestPath,
    string Language,
    string Description,
    string Status,
    string? Error);

/// <summary>项目层权限锁的只读展示条目。</summary>
public sealed record StaticLockEntry(
    string Key,
    string Layer,
    PermissionLockState State,
    string? BoundJson,
    string SetBy,
    DateTimeOffset? At);

/// <summary>某个项目的静态扩展能力总快照。</summary>
public sealed record StaticProjectCapabilitiesSnapshot(
    string ProjectPath,
    ProjectTrustStatus Trust,
    StaticMcpSnapshot Mcp,
    IReadOnlyList<StaticSkillEntry> Skills,
    IReadOnlyList<StaticScriptEntry> Scripts,
    IReadOnlyList<StaticLockEntry> ProjectLocks);

/// <summary>
/// 无会话可用的静态能力配置目录与最小写入入口（复用 <see cref="McpConfigLoader"/>、
/// <see cref="ProjectTrustState"/> 与 <see cref="PermissionLockStore"/>）。
/// 本类型仅面向人类设置页 / FUI / CLI；模型工具不得调用其中的信任开关写入方法。
/// </summary>
public static class StaticCapabilitiesCatalog
{
    private const int MaxScriptManifestBytes = 128_000;
    private const int MaxSkillFileBytes = 512_000;

    public static string ResolveUserHome(string? userHome = null) =>
        string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Path.GetFullPath(userHome);

    public static string GlobalMcpPath(string? userHome = null) =>
        McpConfigLoader.UserConfigPath(ResolveUserHome(userHome));

    public static string ProjectMcpPath(string projectPath) =>
        McpConfigLoader.ProjectConfigPath(Path.GetFullPath(projectPath));

    public static string GlobalSkillsDirectory(string? userHome = null) =>
        Path.Combine(ResolveUserHome(userHome), ".fumo", "skills");

    public static string ProjectSkillsDirectory(string projectPath) =>
        Path.Combine(Path.GetFullPath(projectPath), ".fumo", "skills");

    public static string GlobalScriptsDirectory(string dataRoot) =>
        Path.Combine(Path.GetFullPath(dataRoot), "tools");

    public static string ProjectScriptsDirectory(string projectPath) =>
        Path.Combine(Path.GetFullPath(projectPath), ".fumo", "tools");

    public static string ProjectLocksPath(string projectPath) =>
        Path.Combine(Path.GetFullPath(projectPath), ".fumo", "locks.json");

    /// <summary>读取全局与可选项目的 MCP 配置快照（含停用项与未受信任项目条目，已脱敏）。</summary>
    public static StaticMcpSnapshot ReadMcp(
        string? projectPath,
        string? userHome = null,
        string? dataRoot = null,
        bool? projectTrusted = null)
    {
        var home = ResolveUserHome(userHome);
        var globalPath = McpConfigLoader.UserConfigPath(home);
        var globalExists = File.Exists(globalPath);
        var errors = new List<string>();
        var trustProjectConfig = false;
        var globalServers = new List<StaticMcpServerEntry>();

        if (globalExists)
        {
            var (parsedGlobal, trustFlag, parseErrors) = McpConfigLoader.Parse(globalPath);
            trustProjectConfig = trustFlag;
            errors.AddRange(parseErrors);
            foreach (var cfg in DeduplicateByName(parsedGlobal))
                globalServers.Add(ToMcpEntry(cfg, "global", globalPath, effectivelyActive: cfg.Enabled));
        }

        string? projPath = null;
        var projExists = false;
        var isProjectTrusted = false;
        var projectServers = new List<StaticMcpServerEntry>();

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var fullProject = Path.GetFullPath(projectPath);
            projPath = McpConfigLoader.ProjectConfigPath(fullProject);
            projExists = File.Exists(projPath);
            isProjectTrusted = projectTrusted ?? (!string.IsNullOrWhiteSpace(dataRoot) &&
                ReadProjectTrust(fullProject, dataRoot).Decision == ProjectTrustDecision.Trust);

            if (projExists)
            {
                var (parsedProject, _, parseErrors) = McpConfigLoader.Parse(projPath);
                errors.AddRange(parseErrors);
                var projectGateOpen = trustProjectConfig && isProjectTrusted;
                foreach (var cfg in DeduplicateByName(parsedProject))
                    projectServers.Add(ToMcpEntry(cfg, "project", projPath, effectivelyActive: cfg.Enabled && projectGateOpen));
            }
        }

        return new StaticMcpSnapshot(
            GlobalConfigPath: globalPath,
            GlobalConfigExists: globalExists,
            ProjectConfigPath: projPath,
            ProjectConfigExists: projExists,
            TrustProjectConfig: trustProjectConfig,
            ProjectTrusted: isProjectTrusted,
            GlobalServers: globalServers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            ProjectServers: projectServers.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            Errors: errors);
    }

    /// <summary>切换全局或项目级 <c>mcp.json</c> 中某个服务器的 <c>enabled</c> 标志。</summary>
    public static bool SetMcpServerEnabled(
        string scope,
        string name,
        bool enabled,
        string? projectPath = null,
        string? userHome = null)
    {
        if (string.Equals(scope, "global", StringComparison.OrdinalIgnoreCase))
        {
            var home = ResolveUserHome(userHome);
            return McpConfigLoader.ToggleServerInFile(home, McpConfigLoader.UserConfigPath(home), name, enabled);
        }
        if (string.Equals(scope, "project", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                throw new ArgumentException("切换项目级 MCP 服务器需要项目路径。", nameof(projectPath));
            var fullProject = Path.GetFullPath(projectPath);
            return McpConfigLoader.ToggleServerInFile(fullProject, McpConfigLoader.ProjectConfigPath(fullProject), name, enabled);
        }
        throw new ArgumentException($"不支持的 MCP 配置作用域：'{scope}'。", nameof(scope));
    }

    /// <summary>人类侧专用：切换用户级 <c>~/.fumo/mcp.json</c> 中的 <c>trustProjectConfig</c> 标志。</summary>
    public static void SetMcpTrustProjectConfig(bool trusted, string? userHome = null)
    {
        var home = ResolveUserHome(userHome);
        McpConfigLoader.SetTrustProjectConfigInFile(home, McpConfigLoader.UserConfigPath(home), trusted);
    }

    /// <summary>安全创建缺失的配置文件（拒绝对抗链接与越界路径；已存在时不覆盖）。</summary>
    public static void EnsureConfigFileExists(string anchorDir, string filePath, string initialContent)
    {
        var fullAnchor = Path.TrimEndingDirectorySeparator(Path.GetFullPath(anchorDir));
        var fullFile = Path.GetFullPath(filePath);
        PlatformFs.EnsureNoSymlinkBelowAnchor(fullAnchor, fullFile, "配置文件");
        if (File.Exists(fullFile)) return;
        PlatformFs.WritePrivateBytesAtomic(fullFile, new UTF8Encoding(false).GetBytes(initialContent));
    }

    /// <summary>
    /// 扫描全局、兼容目录、内置与可选项目的技能目录（按 <see cref="SkillRegistry"/> 同序覆盖），
    /// 并显式识别断链（悬空符号链接/联接点）、空目录与读取错误。
    /// </summary>
    public static IReadOnlyList<StaticSkillEntry> ReadSkills(
        string? projectPath,
        string? userHome = null,
        string? dataRoot = null,
        bool? projectTrusted = null,
        string? builtinRoot = null)
    {
        var home = ResolveUserHome(userHome);
        var roots = new List<(string Path, string Scope, bool RequiresProjectTrust)>();
        var isProjectTrusted = true;

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var fullProject = Path.GetFullPath(projectPath);
            isProjectTrusted = projectTrusted ?? (!string.IsNullOrWhiteSpace(dataRoot) &&
                ReadProjectTrust(fullProject, dataRoot).Decision == ProjectTrustDecision.Trust);
            roots.Add((Path.Combine(fullProject, ".fumo", "skills"), "project", true));
            roots.Add((Path.Combine(fullProject, ".agents", "skills"), "compat", true));
            roots.Add((Path.Combine(fullProject, ".claude", "skills"), "compat", true));
            for (var parent = Directory.GetParent(fullProject); parent is not null; parent = parent.Parent)
                roots.Add((Path.Combine(parent.FullName, ".agents", "skills"), "compat", true));
        }

        roots.Add((Path.Combine(home, ".fumo", "skills"), "global", false));
        roots.Add((Path.Combine(home, ".agents", "skills"), "compat", false));
        roots.Add((Path.Combine(home, ".claude", "skills"), "compat", false));
        var resolvedBuiltin = string.IsNullOrWhiteSpace(builtinRoot)
            ? Path.Combine(AppContext.BaseDirectory, "skills")
            : Path.GetFullPath(builtinRoot);
        roots.Add((resolvedBuiltin, "builtin", false));

        var seenActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<StaticSkillEntry>();
        var seenRoots = new HashSet<string>(PlatformFs.PathComparer);

        foreach (var root in roots)
        {
            var fullRoot = Path.GetFullPath(root.Path);
            if (!seenRoots.Add(fullRoot)) continue;
            if (!DirectoryExistsOrBrokenLink(fullRoot, out var rootBroken))
            {
                if (rootBroken)
                {
                    entries.Add(new StaticSkillEntry(
                        Name: Path.GetFileName(fullRoot),
                        Scope: root.Scope,
                        RootPath: fullRoot,
                        Directory: fullRoot,
                        SkillFilePath: null,
                        Description: "",
                        DisableModelInvocation: false,
                        Status: "broken",
                        Error: "技能根目录链接已失效",
                        IsBrokenLink: true));
                }
                continue;
            }

            string[] subDirs;
            try
            {
                subDirs = Directory.GetFileSystemEntries(fullRoot)
                    .Where(IsDirectoryOrLink)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                entries.Add(new StaticSkillEntry(
                    Name: Path.GetFileName(fullRoot),
                    Scope: root.Scope,
                    RootPath: fullRoot,
                    Directory: fullRoot,
                    SkillFilePath: null,
                    Description: "",
                    DisableModelInvocation: false,
                    Status: "error",
                    Error: ex.Message,
                    IsBrokenLink: false));
                continue;
            }

            foreach (var dir in subDirs)
                entries.Add(InspectSkillDirectory(dir, fullRoot, root.Scope, root.RequiresProjectTrust && !isProjectTrusted, seenActive));
        }

        return entries
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => ScopeOrder(e.Scope))
            .ToArray();
    }

    /// <summary>只读扫描全局与可选项目的动态脚本工具清单（不加载、不执行任何脚本）。</summary>
    public static IReadOnlyList<StaticScriptEntry> ReadScripts(
        string? projectPath,
        string dataRoot,
        bool? projectTrusted = null)
    {
        var results = new List<StaticScriptEntry>();
        var fullData = Path.GetFullPath(dataRoot);
        ScanScriptsFolder(GlobalScriptsDirectory(fullData), "global", blocked: false, results);

        if (!string.IsNullOrWhiteSpace(projectPath))
        {
            var fullProject = Path.GetFullPath(projectPath);
            var isTrusted = projectTrusted ?? ReadProjectTrust(fullProject, fullData).Decision == ProjectTrustDecision.Trust;
            ScanScriptsFolder(ProjectScriptsDirectory(fullProject), "project", blocked: !isTrusted, results);
        }

        return results
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(s => s.Scope, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>读取项目信任状态。</summary>
    public static ProjectTrustStatus ReadProjectTrust(string projectPath, string dataRoot)
    {
        var fullProject = Path.GetFullPath(projectPath);
        var layout = new AppDataLayout(Path.GetFullPath(dataRoot));
        var metadata = new DesktopMetadataStore(layout);
        return ProjectTrustState.Inspect(metadata, layout.Root, fullProject);
    }

    /// <summary>保存人类的项目信任决定。</summary>
    public static ProjectTrustStatus SetProjectTrust(string projectPath, string dataRoot, ProjectTrustDecision decision)
    {
        var fullProject = Path.GetFullPath(projectPath);
        var layout = new AppDataLayout(Path.GetFullPath(dataRoot));
        var metadata = new DesktopMetadataStore(layout);
        return ProjectTrustState.Decide(metadata, layout.Root, fullProject, decision);
    }

    /// <summary>读取项目层（<c>.fumo/locks.json</c>）的活动权限锁。</summary>
    public static IReadOnlyList<StaticLockEntry> ReadProjectLocks(string projectPath, string dataRoot)
    {
        var fullProject = Path.GetFullPath(projectPath);
        var store = new PermissionLockStore(Path.GetFullPath(dataRoot), fullProject);
        return store.All()
            .Where(e => string.Equals(e.Record.Layer, "project", StringComparison.OrdinalIgnoreCase))
            .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .Select(e => new StaticLockEntry(
                Key: e.Key,
                Layer: e.Record.Layer,
                State: e.Record.State,
                BoundJson: e.Record.Bound?.GetRawText(),
                SetBy: e.Record.SetBy,
                At: e.Record.At))
            .ToArray();
    }

    /// <summary>一次读取某个项目的全部静态能力状态。</summary>
    public static StaticProjectCapabilitiesSnapshot ReadProject(
        string projectPath,
        string dataRoot,
        string? userHome = null,
        string? builtinRoot = null)
    {
        var fullProject = Path.GetFullPath(projectPath);
        var trust = ReadProjectTrust(fullProject, dataRoot);
        var isTrusted = trust.Decision == ProjectTrustDecision.Trust;
        var mcp = ReadMcp(fullProject, userHome, dataRoot, isTrusted);
        var skills = ReadSkills(fullProject, userHome, dataRoot, isTrusted, builtinRoot)
            .Where(s => s.Scope == "project" || s.Directory.StartsWith(fullProject, PlatformFs.PathComparison))
            .ToArray();
        var scripts = ReadScripts(fullProject, dataRoot, isTrusted)
            .Where(s => s.Scope == "project")
            .ToArray();
        var locks = ReadProjectLocks(fullProject, dataRoot);
        return new StaticProjectCapabilitiesSnapshot(fullProject, trust, mcp, skills, scripts, locks);
    }

    private static IEnumerable<McpServerConfig> DeduplicateByName(IReadOnlyList<McpServerConfig> servers) =>
        servers.GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase).Select(g => g.Last());

    private static StaticMcpServerEntry ToMcpEntry(McpServerConfig cfg, string scope, string filePath, bool effectivelyActive)
    {
        string? authDesc = null;
        if (cfg.Auth is { } auth)
        {
            authDesc = auth.Type switch
            {
                "bearer" when !string.IsNullOrWhiteSpace(auth.TokenEnvironmentVariable) => $"bearer (env:{auth.TokenEnvironmentVariable})",
                "bearer" => "bearer ([已隐藏])",
                "oauth" => $"oauth ({auth.GrantType ?? "authorization_code"})",
                _ => auth.Type,
            };
        }

        return new StaticMcpServerEntry(
            Name: cfg.Name,
            Scope: scope,
            FilePath: filePath,
            Transport: cfg.Transport,
            Enabled: cfg.Enabled,
            EffectivelyActive: effectivelyActive,
            RedactedSummary: McpConfigLoader.RedactServerSummary(cfg),
            HasAuth: cfg.Auth is not null,
            AuthDescription: authDesc,
            EnvKeys: cfg.Env is { Count: > 0 } env ? env.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray() : [],
            HeaderKeys: cfg.Headers is { Count: > 0 } headers ? headers.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray() : [],
            WorkingDirectory: cfg.WorkingDirectory,
            TimeoutSeconds: cfg.TimeoutSeconds,
            ProtocolVersion: cfg.ProtocolVersion);
    }

    private static int ScopeOrder(string scope) => scope switch
    {
        "project" => 0,
        "global" => 1,
        "compat" => 2,
        "builtin" => 3,
        _ => 4,
    };

    private static bool IsDirectoryOrLink(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.Directory) != 0 || (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch { return false; }
    }

    private static bool DirectoryExistsOrBrokenLink(string path, out bool isBrokenLink)
    {
        isBrokenLink = false;
        try
        {
            if (PlatformFs.IsSymlinkOrReparsePoint(path))
            {
                var info = new DirectoryInfo(path);
                var target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists)
                {
                    isBrokenLink = true;
                    return false;
                }
                return target is DirectoryInfo;
            }
            return Directory.Exists(path);
        }
        catch (IOException)
        {
            isBrokenLink = PlatformFs.IsSymlinkOrReparsePoint(path);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static StaticSkillEntry InspectSkillDirectory(
        string directory, string rootPath, string scope, bool blockedByTrust, HashSet<string> seenActive)
    {
        var folderName = Path.GetFileName(directory);
        if (PlatformFs.IsSymlinkOrReparsePoint(directory))
        {
            try
            {
                var target = new DirectoryInfo(directory).ResolveLinkTarget(returnFinalTarget: true);
                if (target is null || !target.Exists)
                {
                    return new StaticSkillEntry(
                        Name: folderName,
                        Scope: scope,
                        RootPath: rootPath,
                        Directory: directory,
                        SkillFilePath: null,
                        Description: "",
                        DisableModelInvocation: false,
                        Status: "broken",
                        Error: "软链或联接目标不存在",
                        IsBrokenLink: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new StaticSkillEntry(
                    Name: folderName,
                    Scope: scope,
                    RootPath: rootPath,
                    Directory: directory,
                    SkillFilePath: null,
                    Description: "",
                    DisableModelInvocation: false,
                    Status: "broken",
                    Error: ex.Message,
                    IsBrokenLink: true);
            }
        }

        string? skillFile = Path.Combine(directory, "SKILL.md");
        if (!File.Exists(skillFile))
        {
            var alt = Path.Combine(directory, folderName + ".md");
            skillFile = File.Exists(alt) ? alt : null;
        }

        if (skillFile is null)
        {
            return new StaticSkillEntry(
                Name: folderName,
                Scope: scope,
                RootPath: rootPath,
                Directory: directory,
                SkillFilePath: null,
                Description: "",
                DisableModelInvocation: false,
                Status: "empty",
                Error: "未找到 SKILL.md",
                IsBrokenLink: false);
        }

        try
        {
            var fileInfo = new FileInfo(skillFile);
            if (fileInfo.Length > MaxSkillFileBytes)
            {
                return new StaticSkillEntry(
                    Name: folderName,
                    Scope: scope,
                    RootPath: rootPath,
                    Directory: directory,
                    SkillFilePath: skillFile,
                    Description: "",
                    DisableModelInvocation: false,
                    Status: "error",
                    Error: "SKILL.md 超过大小限制",
                    IsBrokenLink: false);
            }

            var raw = File.ReadAllText(skillFile);
            var (frontmatter, body) = SplitFrontmatter(raw);
            var name = ReadFrontmatterValue(frontmatter, "name") ?? folderName;
            var description = ReadFrontmatterValue(frontmatter, "description")
                ?? body.Split('\n').FirstOrDefault(line => !string.IsNullOrWhiteSpace(line))?.Trim()
                ?? string.Empty;
            var disableModel = string.Equals(
                ReadFrontmatterValue(frontmatter, "disable-model-invocation")
                    ?? ReadFrontmatterValue(frontmatter, "disable_model_invocation"),
                "true", StringComparison.OrdinalIgnoreCase);

            string status;
            if (blockedByTrust)
                status = "blocked";
            else if (!seenActive.Add(name))
                status = "shadowed";
            else
                status = disableModel ? "manual" : "active";

            return new StaticSkillEntry(
                Name: name,
                Scope: scope,
                RootPath: rootPath,
                Directory: directory,
                SkillFilePath: skillFile,
                Description: description,
                DisableModelInvocation: disableModel,
                Status: status,
                Error: null,
                IsBrokenLink: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StaticSkillEntry(
                Name: folderName,
                Scope: scope,
                RootPath: rootPath,
                Directory: directory,
                SkillFilePath: skillFile,
                Description: "",
                DisableModelInvocation: false,
                Status: "error",
                Error: ex.Message,
                IsBrokenLink: false);
        }
    }

    private static (Dictionary<string, string> Frontmatter, string Body) SplitFrontmatter(string text)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!text.StartsWith("---", StringComparison.Ordinal)) return (map, text);
        var lines = text.Split('\n');
        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (string.Equals(lines[i].Trim(), "---", StringComparison.Ordinal)) { end = i; break; }
        }
        if (end < 0) return (map, text);
        for (var i = 1; i < end; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                value = value[1..^1];
            map[key] = value;
        }
        return (map, string.Join('\n', lines.Skip(end + 1)));
    }

    private static string? ReadFrontmatterValue(Dictionary<string, string> frontmatter, string key) =>
        frontmatter.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static void ScanScriptsFolder(string folder, string scope, bool blocked, List<StaticScriptEntry> results)
    {
        if (!Directory.Exists(folder)) return;
        try
        {
            if (PlatformFs.IsSymlinkOrReparsePoint(folder))
            {
                results.Add(new StaticScriptEntry(
                    Name: Path.GetFileName(folder),
                    Scope: scope,
                    Directory: folder,
                    ManifestPath: folder,
                    Language: "",
                    Description: "",
                    Status: "error",
                    Error: "脚本目录不接受符号链接或联接点"));
                return;
            }

            foreach (var file in Directory.GetFiles(folder, "*.json").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                var fileName = Path.GetFileNameWithoutExtension(file);
                if (blocked)
                {
                    results.Add(new StaticScriptEntry(fileName, scope, folder, file, "", "", "blocked", "项目未受信任"));
                    continue;
                }
                try
                {
                    PlatformFs.EnsureNoSymlinkBelowAnchor(folder, file, "脚本清单");
                    if (new FileInfo(file).Length > MaxScriptManifestBytes)
                    {
                        results.Add(new StaticScriptEntry(fileName, scope, folder, file, "", "", "error", "脚本清单过大"));
                        continue;
                    }
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(file));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        results.Add(new StaticScriptEntry(fileName, scope, folder, file, "", "", "error", "顶层必须是 JSON 对象"));
                        continue;
                    }
                    var name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? fileName : fileName;
                    var lang = root.TryGetProperty("language", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() ?? "" : "";
                    var desc = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() ?? "" : "";
                    var mismatch = !string.Equals(name, fileName, StringComparison.Ordinal);
                    results.Add(new StaticScriptEntry(
                        Name: name,
                        Scope: scope,
                        Directory: folder,
                        ManifestPath: file,
                        Language: lang,
                        Description: desc,
                        Status: mismatch ? "error" : "active",
                        Error: mismatch ? "文件名与工具名不一致" : null));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    results.Add(new StaticScriptEntry(fileName, scope, folder, file, "", "", "error", ex.Message));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            results.Add(new StaticScriptEntry(Path.GetFileName(folder), scope, folder, folder, "", "", "error", ex.Message));
        }
    }
}
