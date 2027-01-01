using Fumo.Kernel;
using Fumo.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Core.Security;
using Fumo.Shell;
using FuFuCode.Core.Surfaces;

namespace FuFuCode.Cli;

/// <summary>Settings commands never start Pi. Optional settings accept the literal null to clear them.</summary>
public static class CliSettingsCommands
{
    public const string CredentialStatusKey = "endpointCredentialConfigured";
    public const string CredentialKey = "endpointCredential";
    public const string FumoShellKey = "fumo.shell";
    public const string FumoShellProfileKey = "fumo.shell-profile";
    public const string FumoCommandTimeoutKey = "fumo.command-timeout";
    public const string FumoAllowCommandTimeoutOverrideKey = "fumo.allow-command-timeout-override";
    public const string FumoNativeWebSearchKey = "fumo.native-web-search";
    public const string FumoProjectDocMaxCharsKey = "fumo.project-doc-max-chars";
    public const string FumoRulesMaxCharsKey = "fumo.rules-max-chars";
    public const string FumoAdditionalDirInstructionsKey = SettingKeys.FumoAdditionalDirInstructions;
    public const string FumoDefaultApprovalKey = SettingKeys.FumoDefaultApproval;
    public const string SecurityResetKey = "security.reset";
    public const string ClearAlwaysAllowKey = "security.clear-always-allow";

    private static readonly Dictionary<string, (string JsonField, bool IsToggle, object DefaultValue)> BrowserKeys =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [CapabilityRegistry.BrowserEnabled] = ("browserUseEnabled", true, true),
            [CapabilityRegistry.BrowserExternalEnabled] = ("externalBrowserEnabled", true, false),
            [CapabilityRegistry.BrowserSiteTools] = ("enableSiteTools", true, true),
            [CapabilityRegistry.BrowserDefaultBrowse] = ("defaultBrowsePermission", false, "allow"),
            [CapabilityRegistry.BrowserDefaultDownload] = ("defaultDownloadPermission", false, "allow"),
            [CapabilityRegistry.BrowserFullCdp] = ("enableFullCdpAccess", true, true),
        };

    public const string SupportedKeys =
        "selectedModel, thinkingLevel, theme, proxyUrl, endpoint, endpointCredential, " +
        "fumo.checkpoints, fumo.shell, fumo.shell-profile, fumo.command-timeout, fumo.allow-command-timeout-override, fumo.native-web-search, fumo.project-doc-max-chars, fumo.rules-max-chars, fumo.additional-dir-instructions, fumo.default-approval, " +
        "team.completion-delivery, team.busy-operator-send, team.idle-root-send, " +
        "fumo.write-isolation, fumo.disable-isolation-in-full, fumo.writable-roots, fumo.model-grants, fumo.model-grant.<flag>, " +
        "security.enabled, security.high-risk-command, security.injection-protection, " +
        "security.sensitive-data, security.audit, security.remote-http, security.local-http, security.rules.*, " +
        "mcp.trust-project-config, " +
        "browser.enabled, browser.external-enabled, browser.site-tools, browser.default-browse, browser.default-download, browser.full-cdp, " +
        "ui.sidebar.control, ui.sidebar.scripts, ui.sidebar.protected-tabs, ui.island.control, ui.island.chip, ui.surface.native-compile, " +
        "<lockableKey>.locked, <lockableKey>.bound (session.approval, session.plan, session.directories, project.trusted, mcp.trust-project-config, security.*, fumo.*, team.*, browser.*, ui.*, ext.<id>, registered extension keys); " +
        "endpointCredentialConfigured is read-only";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <param name="arguments">Command arguments after settings: get [key] [--project [dir]] or set key value [--project [dir]].</param>
    public static async Task RunAsync(IReadOnlyList<string> arguments, AppSettingsStore settings,
        ICredentialResolver credentials, bool json, TextWriter output, CancellationToken cancellationToken = default,
        string? projectRoot = null)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(credentials);
        ArgumentNullException.ThrowIfNull(output);
        cancellationToken.ThrowIfCancellationRequested();
        var (positional, effectiveProjectRoot) = ExtractOptions(arguments, projectRoot);
        var verb = positional.Count > 0 ? positional[0].ToLowerInvariant() : "";
        if (positional.Count is 1 or 2 && verb == "get")
        {
            var requestedKey = positional.Count == 2 ? CanonicalKey(positional[1]) : null;
            var values = await ReadAsync(settings, requestedKey, credentials, cancellationToken, effectiveProjectRoot);
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(values, JsonOptions));
            else foreach (var pair in values)
                await output.WriteLineAsync($"{pair.Key}={Format(pair.Value)}");
            return;
        }
        if (positional.Count == 3 && verb == "set")
        {
            var key = CanonicalKey(positional[1]);
            var value = positional[2];
            if (key == CredentialKey)
            {
                if (settings.Current.Endpoint is not { } endpoint)
                    throw new ArgumentException("Configure endpoint before its credential.");
                if (credentials is not ICredentialStore store)
                    throw new InvalidOperationException("Credential storage is unavailable on this platform; configure the endpoint environment variable externally.");
                if (value == "null") store.Delete(endpoint.ApiKeyEnvironmentVariable);
                else store.Save(endpoint.ApiKeyEnvironmentVariable, value);
                var configured = !string.IsNullOrWhiteSpace(await credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, cancellationToken));
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { key, updated = true, configured })
                    : $"{CredentialStatusKey}={(configured ? "true" : "false")}");
                return;
            }
            if (string.Equals(key, SecurityResetKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!SecurityPolicyKeys.ParseBool(value, key))
                    throw new ArgumentException($"{key} requires true.");
                new SecurityPolicyStore(settings.DataRoot).Update(SecurityPolicyKeys.ResetSecurityRulesOnly);
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { key, updated = true }) : $"{key}=true");
                return;
            }
            if (string.Equals(key, ClearAlwaysAllowKey, StringComparison.OrdinalIgnoreCase))
            {
                if (!SecurityPolicyKeys.ParseBool(value, key))
                    throw new ArgumentException($"{key} requires true.");
                ApprovalRuleStore.Clear(settings.DataRoot);
                await output.WriteLineAsync(json ? JsonSerializer.Serialize(new { key, updated = true }) : $"{key}=true");
                return;
            }
            var locks = new PermissionLockStore(settings.DataRoot, effectiveProjectRoot);
            if (TryParseBoundKey(key, locks, out var boundBaseKey))
            {
                var def = locks.RequireLockable(boundBaseKey);
                if (!PermissionLockBound.TryParseHumanSpecForEntry(value, def, out var state, out var parsedBound, out var parseErr))
                    throw new ArgumentException(parseErr);
                PermissionLockResult result;
                if (state == PermissionLockState.Free)
                {
                    result = effectiveProjectRoot is not null
                        ? locks.ClearProject(boundBaseKey)
                        : locks.ClearHuman(boundBaseKey);
                }
                else
                {
                    var spec = new LockSpec(state, parsedBound, SetBy: "human");
                    result = effectiveProjectRoot is not null
                        ? locks.SetProject(boundBaseKey, spec)
                        : locks.SetHuman(boundBaseKey, spec);
                }
                if (!result.Success)
                    throw new ArgumentException(result.Message);
                var resolution = result.Resolution ?? locks.Resolve(boundBaseKey);
                var boundText = resolution.IsBounded && resolution.Bound is { } b ? PermissionLockBound.Format(b) : null;
                if (json)
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        key = boundBaseKey + ".bound",
                        updated = true,
                        state = resolution.State.ToString().ToLowerInvariant(),
                        bound = resolution.Bound,
                        boundText,
                        layer = resolution.Layer ?? (effectiveProjectRoot is not null ? "project" : "global"),
                        setBy = resolution.SetBy,
                    }));
                }
                else
                {
                    await output.WriteLineAsync($"{boundBaseKey}.bound={(boundText ?? resolution.State.ToString().ToLowerInvariant())}");
                }
                return;
            }
            if (TryParseLockKey(key, locks, out var lockBaseKey))
            {
                var locked = SecurityPolicyKeys.ParseBool(value, key);
                var result = effectiveProjectRoot is not null
                    ? locks.SetProjectLocked(lockBaseKey, locked)
                    : locks.SetHumanLocked(lockBaseKey, locked);
                if (!result.Success)
                    throw new ArgumentException(result.Message);
                var resolution = result.Resolution ?? locks.Resolve(lockBaseKey);
                var layer = effectiveProjectRoot is not null ? "project" : "global";
                if (json)
                {
                    await output.WriteLineAsync(JsonSerializer.Serialize(new
                    {
                        key = lockBaseKey + ".locked",
                        updated = true,
                        locked = resolution.IsLocked,
                        layer = resolution.Layer ?? layer,
                        setBy = resolution.SetBy,
                    }));
                }
                else
                {
                    await output.WriteLineAsync($"{lockBaseKey}.locked={Format(resolution.IsLocked)}");
                }
                return;
            }
            if (string.Equals(key, CapabilityRegistry.McpTrustProjectConfig, StringComparison.OrdinalIgnoreCase))
            {
                var beforeVal = Fumo.McpConfigLoader.IsProjectConfigTrusted();
                var afterVal = SecurityPolicyKeys.ParseBool(value, key);
                StaticCapabilitiesCatalog.SetMcpTrustProjectConfig(afterVal);
                PermissionLockStore.AutoLockOnHumanTighten(locks, key, beforeVal, afterVal);
                if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key, updated = true, value = afterVal }));
                else await output.WriteLineAsync($"{key}={Format(afterVal)}");
                return;
            }
            if (BrowserKeys.TryGetValue(key, out var browserSpec))
            {
                var beforeVal = ReadBrowserSetting(settings.DataRoot, key, browserSpec);
                var afterVal = WriteBrowserSetting(settings.DataRoot, key, browserSpec, value);
                PermissionLockStore.AutoLockOnHumanTighten(locks, key, beforeVal, afterVal);
                if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key, updated = true, value = afterVal }));
                else await output.WriteLineAsync($"{key}={Format(afterVal)}");
                return;
            }
            if (CapabilityRegistry.TryResolve(key, out var surfaceEntry) && surfaceEntry.Kind == EntryKind.SurfaceControl)
            {
                var jsonVal = value.StartsWith('[') || value.StartsWith('{')
                    ? JsonDocument.Parse(value).RootElement.Clone()
                    : JsonSerializer.SerializeToElement(value);
                var updatedControls = SurfaceControlsFile.Update(settings.DataRoot, c => c.Apply(surfaceEntry.Key, jsonVal));
                var readVal = updatedControls.Read(surfaceEntry.Key);
                if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key = surfaceEntry.Key, updated = true, value = readVal }));
                else await output.WriteLineAsync($"{surfaceEntry.Key}={Format(readVal)}");
                return;
            }
            if (SecurityPolicyKeys.IsKnown(key))
            {
                var policyStore = new SecurityPolicyStore(settings.DataRoot);
                var beforeGrants = ModelGrant.None;
                var afterGrants = ModelGrant.None;
                object? beforeVal = null;
                object? afterVal = null;
                var updatedPolicy = policyStore.Update(current =>
                {
                    beforeGrants = current.ModelGrants;
                    beforeVal = SecurityPolicyKeys.Read(current, key);
                    var next = SecurityPolicyKeys.Apply(current, key, value);
                    afterGrants = next.ModelGrants;
                    afterVal = SecurityPolicyKeys.Read(next, key);
                    return next;
                });
                var globalLocks = new PermissionLockStore(settings.DataRoot);
                if ((beforeGrants & ~afterGrants) != ModelGrant.None)
                    PermissionLockStore.LockRevokedModelGrants(globalLocks, beforeGrants, afterGrants);
                PermissionLockStore.AutoLockOnHumanTighten(globalLocks, key, beforeVal, afterVal);
                if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key, updated = true }));
                else await output.WriteLineAsync($"{key}={Format(SecurityPolicyKeys.Read(updatedPolicy, key))}");
                return;
            }
            ValidateWritableKey(key);
            // Validation and persistence are atomic in AppSettingsStore.Update.
            object? beforeAppVal = Value(settings.Current, key);
            var updated = settings.Update(current => Change(current, key, value));
            object? afterAppVal = Value(updated, key);
            PermissionLockStore.AutoLockOnHumanTighten(new PermissionLockStore(settings.DataRoot), key, beforeAppVal, afterAppVal);
            if (json) await output.WriteLineAsync(JsonSerializer.Serialize(new { key, updated = true }));
            else await output.WriteLineAsync($"{key}={Format(afterAppVal)}");
            return;
        }
        throw new ArgumentException("Usage: settings get [key] [--project [dir]] | settings set <key> <value> [--project [dir]].");
    }

    private static (List<string> Positional, string? ProjectRoot) ExtractOptions(IReadOnlyList<string> arguments, string? defaultProjectRoot)
    {
        var positional = new List<string>(arguments.Count);
        var projectRoot = string.IsNullOrWhiteSpace(defaultProjectRoot) ? null : defaultProjectRoot;
        for (var i = 0; i < arguments.Count; i++)
        {
            var arg = arguments[i];
            if (string.Equals(arg, "--project", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < arguments.Count && !arguments[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    projectRoot = arguments[++i];
                }
                else
                {
                    projectRoot ??= Directory.GetCurrentDirectory();
                }
            }
            else if (arg.StartsWith("--project=", StringComparison.OrdinalIgnoreCase))
            {
                var raw = arg["--project=".Length..].Trim();
                projectRoot = raw.Length > 0 ? raw : Directory.GetCurrentDirectory();
            }
            else
            {
                positional.Add(arg);
            }
        }
        return (positional, projectRoot);
    }

    public static async Task SetModelAsync(RemoteAppSession session, AppSettingsStore settings, string providerModel,
        bool json, TextWriter output, CancellationToken cancellationToken = default, string? thinkingLevel = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(output);
        var normalizedThinking = string.IsNullOrWhiteSpace(thinkingLevel) ? null : ThinkingLevels.Normalize(thinkingLevel);
        var state = await session.Remote.SetModelAsync(providerModel, normalizedThinking, cancellationToken).ConfigureAwait(false);
        var confirmed = state.Model ?? providerModel;
        var confirmedThinking = normalizedThinking is null ? null : (state.ThinkingLevel ?? normalizedThinking);
        var global = await SaveDefaultsAsync(settings, session.Session.Id, confirmed, confirmedThinking, cancellationToken);
        if (json)
        {
            var scope = global ? "application" : "session";
            await output.WriteLineAsync(confirmedThinking is null
                ? JsonSerializer.Serialize(new { model = confirmed, saved = true, scope })
                : JsonSerializer.Serialize(new { model = confirmed, thinkingLevel = confirmedThinking, saved = true, scope }));
        }
        else
        {
            var suffix = confirmedThinking is null ? "" : $" · {confirmedThinking}";
            var saved = global ? "saved as application default" : "saved for this session";
            await output.WriteLineAsync($"{confirmed}{suffix} ({saved})");
        }
    }

    internal static async Task<bool> SaveDefaultsAsync(AppSettingsStore settings, string sessionId,
        string? model, string? thinking, CancellationToken ct)
    {
        // 会话刚刚已由宿主保存。与 FUI 一致，写应用默认前核对实时归属；不按会话来源或父子关系猜测。
        var options = new RemoteSessionOptions(new AppDataLayout(settings.DataRoot), "cli-models") { StartHost = false };
        var snapshot = await RemoteSession.QueryAsync<TeamResult>(options, HostProtocol.Ops.Team, new TeamCommand("list"), ct);
        return SaveDefaultsIfIndependent(settings, snapshot, sessionId, model, thinking);
    }

    internal static bool SaveDefaultsIfIndependent(AppSettingsStore settings, TeamResult snapshot, string sessionId,
        string? model, string? thinking)
    {
        if (snapshot.Teams.Any(t => t.Members.Any(m => m.Id == sessionId))) return false;
        settings.Update(current => current with
        {
            SelectedModel = model ?? current.SelectedModel,
            Endpoint = model != null && current.Endpoint is { } ep ? ep with { ModelId = model } : current.Endpoint,
            ThinkingLevel = thinking ?? current.ThinkingLevel
        });
        return true;
    }

    private static async Task<Dictionary<string, object?>> ReadAsync(AppSettingsStore store, string? key,
        ICredentialResolver credentials, CancellationToken cancellationToken, string? projectRoot = null)
    {
        var settings = store.Current;
        var locks = new PermissionLockStore(store.DataRoot, projectRoot);
        if (key is not null && TryParseBoundKey(key, locks, out var boundBaseKey))
        {
            var res = locks.Resolve(boundBaseKey);
            return new Dictionary<string, object?>
            {
                [boundBaseKey + ".bound"] = res.IsBounded && res.Bound is { } b ? PermissionLockBound.Format(b) : res.State.ToString().ToLowerInvariant(),
                ["state"] = res.State.ToString().ToLowerInvariant(),
                ["layer"] = res.Layer,
                ["setBy"] = res.SetBy,
            };
        }
        if (key is not null && TryParseLockKey(key, locks, out var lockBaseKey))
        {
            return new Dictionary<string, object?> { [lockBaseKey + ".locked"] = locks.IsLocked(lockBaseKey) };
        }
        if (key is not null && string.Equals(key, CapabilityRegistry.McpTrustProjectConfig, StringComparison.OrdinalIgnoreCase))
        {
            return new Dictionary<string, object?> { [key] = Fumo.McpConfigLoader.IsProjectConfigTrusted() };
        }
        if (key is not null && BrowserKeys.TryGetValue(key, out var readBrowserSpec))
        {
            return new Dictionary<string, object?> { [key] = ReadBrowserSetting(store.DataRoot, key, readBrowserSpec) };
        }
        if (key is not null && CapabilityRegistry.TryResolve(key, out var surfaceEntry) && surfaceEntry.Kind == EntryKind.SurfaceControl)
        {
            var controls = SurfaceControlsFile.Load(store.DataRoot);
            return new Dictionary<string, object?> { [surfaceEntry.Key] = controls.Read(surfaceEntry.Key) };
        }
        if (key is not null && key is not (CredentialStatusKey or CredentialKey) && !SecurityPolicyKeys.IsKnown(key))
            ValidateWritableKey(key);
        var values = new Dictionary<string, object?>();
        if (key is not null && SecurityPolicyKeys.IsKnown(key))
        {
            var policy = new SecurityPolicyStore(store.DataRoot).Current;
            values.Add(key, SecurityPolicyKeys.Read(policy, key));
            return values;
        }
        var keys = key is null
            ? new[]
            {
                SettingKeys.Model, SettingKeys.ThinkingLevel, SettingKeys.Theme,
                SettingKeys.ProxyUrl, SettingKeys.Endpoint,
                SettingKeys.FumoCheckpoints, FumoShellKey, FumoShellProfileKey,
                FumoCommandTimeoutKey, FumoAllowCommandTimeoutOverrideKey, FumoNativeWebSearchKey,
                FumoAdditionalDirInstructionsKey, FumoDefaultApprovalKey,
                SettingKeys.TeamCompletionDelivery, SettingKeys.TeamBusyOperatorSend, SettingKeys.TeamIdleRootSend,
                CredentialStatusKey
            }.Concat(SecurityPolicyKeys.AllKeys).ToArray()
            : new[] { key };
        SecuritySettings? loadedPolicy = null;
        foreach (var name in keys)
        {
            if (name is CredentialStatusKey or CredentialKey)
            {
                var resolved = settings.Endpoint is { } endpoint
                    ? await credentials.ResolveAsync(endpoint.ApiKeyEnvironmentVariable, cancellationToken) : null;
                values.Add(name, !string.IsNullOrWhiteSpace(resolved));
            }
            else if (SecurityPolicyKeys.IsKnown(name))
            {
                loadedPolicy ??= new SecurityPolicyStore(store.DataRoot).Current;
                values.Add(name, SecurityPolicyKeys.Read(loadedPolicy, name));
            }
            else values.Add(name, Value(settings, name));
        }
        return values;
    }

    private static object? Value(AppSettings settings, string key) => key switch
    {
        SettingKeys.Model => settings.SelectedModel,
        SettingKeys.ThinkingLevel => settings.ThinkingLevel,
        SettingKeys.Theme => settings.Theme,
        SettingKeys.ProxyUrl => settings.ProxyUrl,
        SettingKeys.Endpoint => settings.Endpoint,
        SettingKeys.FumoCheckpoints => (settings.Fumo ?? new FumoSettings()).EffectiveCheckpoints,
        FumoShellKey => (settings.Fumo ?? new FumoSettings()).Shell ?? "auto",
        FumoShellProfileKey => (settings.Fumo ?? new FumoSettings()).LoadShellProfile,
        FumoCommandTimeoutKey => (settings.Fumo ?? new FumoSettings()).CommandTimeoutSeconds,
        FumoAllowCommandTimeoutOverrideKey => (settings.Fumo ?? new FumoSettings()).AllowCommandTimeoutOverride,
        FumoNativeWebSearchKey => (settings.Fumo ?? new FumoSettings()).NativeWebSearch,
        FumoProjectDocMaxCharsKey => (settings.Fumo ?? new FumoSettings()).ProjectDocMaxChars,
        FumoRulesMaxCharsKey => (settings.Fumo ?? new FumoSettings()).RulesMaxChars,
        FumoAdditionalDirInstructionsKey => (settings.Fumo ?? new FumoSettings()).LoadAdditionalDirectoryInstructions,
        FumoDefaultApprovalKey => (settings.Fumo ?? new FumoSettings()).EffectiveDefaultApproval.ToString(),
        SettingKeys.TeamCompletionDelivery => settings.EffectiveTeamReports.EffectiveCompletionDelivery,
        SettingKeys.TeamBusyOperatorSend => settings.EffectiveTeamReports.EffectiveBusyOperatorSend,
        SettingKeys.TeamIdleRootSend => settings.EffectiveTeamReports.EffectiveIdleRootSend,
        _ => throw new ArgumentException("Unsupported setting key. Supported: " + SupportedKeys)
    };

    private static void ValidateWritableKey(string key)
    {
        if (key is not (SettingKeys.Model or SettingKeys.ThinkingLevel or SettingKeys.Theme or SettingKeys.ProxyUrl or SettingKeys.Endpoint
            or SettingKeys.FumoCheckpoints or FumoShellKey or FumoShellProfileKey or FumoCommandTimeoutKey or FumoAllowCommandTimeoutOverrideKey or FumoNativeWebSearchKey
            or FumoProjectDocMaxCharsKey or FumoRulesMaxCharsKey or FumoAdditionalDirInstructionsKey or FumoDefaultApprovalKey
            or SettingKeys.TeamCompletionDelivery or SettingKeys.TeamBusyOperatorSend or SettingKeys.TeamIdleRootSend))
            throw new ArgumentException("Unsupported or read-only setting key. Supported: " + SupportedKeys);
    }

    private static AppSettings Change(AppSettings current, string key, string value)
    {
        var optional = value == "null" ? null : value;
        return key switch
        {
            SettingKeys.Model => current with { SelectedModel = ValidateModel(optional) },
            SettingKeys.ThinkingLevel => current with { ThinkingLevel = optional },
            SettingKeys.Theme => current with { Theme = value },
            SettingKeys.ProxyUrl => current with { ProxyUrl = optional },
            SettingKeys.Endpoint => current with { Endpoint = ParseEndpoint(optional) },
            SettingKeys.FumoCheckpoints => UpdateFumo(current, f => f with { Checkpoints = optional is null ? FumoSettings.CheckpointsAuto : FumoSettings.NormalizeCheckpointsMode(optional) }),
            FumoShellKey => UpdateFumo(current, f => f with { Shell = ParseShell(optional, f.CustomShells) }),
            FumoShellProfileKey => UpdateFumo(current, f => f with { LoadShellProfile = SecurityPolicyKeys.ParseBool(value, key) }),
            FumoCommandTimeoutKey => UpdateFumo(current, f => f with { CommandTimeoutSeconds = SecurityPolicyKeys.ParseOptionalPositiveInt(value, key) ?? new FumoSettings().CommandTimeoutSeconds }),
            FumoAllowCommandTimeoutOverrideKey => UpdateFumo(current, f => f with { AllowCommandTimeoutOverride = SecurityPolicyKeys.ParseBool(value, key) }),
            FumoNativeWebSearchKey => UpdateFumo(current, f => f with { NativeWebSearch = SecurityPolicyKeys.ParseBool(value, key) }),
            FumoProjectDocMaxCharsKey => UpdateFumo(current, f => f with { ProjectDocMaxChars = SecurityPolicyKeys.ParseOptionalPositiveInt(value, key) ?? new FumoSettings().ProjectDocMaxChars }),
            FumoRulesMaxCharsKey => UpdateFumo(current, f => f with { RulesMaxChars = SecurityPolicyKeys.ParseOptionalPositiveInt(value, key) ?? new FumoSettings().RulesMaxChars }),
            FumoAdditionalDirInstructionsKey => UpdateFumo(current, f => f with { LoadAdditionalDirectoryInstructions = SecurityPolicyKeys.ParseBool(value, key) }),
            FumoDefaultApprovalKey => UpdateFumo(current, f => f with { DefaultApproval = optional is null ? FumoSettings.DefaultApprovalFull : FumoSettings.NormalizeDefaultApproval(optional) }),
            SettingKeys.TeamCompletionDelivery => UpdateTeamReports(current, r => r with { CompletionDelivery = optional is null ? TeamReportSettings.DeliveryPull : TeamReportSettings.NormalizeCompletionDelivery(optional) }),
            SettingKeys.TeamBusyOperatorSend => UpdateTeamReports(current, r => r with { BusyOperatorSend = optional is null ? TeamReportSettings.SendInTurn : TeamReportSettings.NormalizeBusyOperatorSend(optional) }),
            SettingKeys.TeamIdleRootSend => UpdateTeamReports(current, r => r with { IdleRootSend = optional is null ? TeamReportSettings.IdleRootPassive : TeamReportSettings.NormalizeIdleRootSend(optional) }),
            _ => throw new ArgumentException("Unsupported setting key.")
        };
    }

    private static object ReadBrowserSetting(string dataRoot, string key, (string JsonField, bool IsToggle, object DefaultValue) spec)
    {
        var path = Path.Combine(Path.GetFullPath(dataRoot), "browser-settings.json");
        if (!File.Exists(path)) return spec.DefaultValue;
        try
        {
            if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject obj &&
                obj.TryGetPropertyValue(spec.JsonField, out var node) && node is JsonValue val)
            {
                if (spec.IsToggle && val.TryGetValue<bool>(out var b)) return b;
                if (!spec.IsToggle && val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)) return s.Trim().ToLowerInvariant();
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
        return spec.DefaultValue;
    }

    private static object WriteBrowserSetting(string dataRoot, string key, (string JsonField, bool IsToggle, object DefaultValue) spec, string rawValue)
    {
        var path = Path.Combine(Path.GetFullPath(dataRoot), "browser-settings.json");
        var dir = Path.GetDirectoryName(path);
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
        object stored;
        if (spec.IsToggle)
        {
            var b = SecurityPolicyKeys.ParseBool(rawValue, key);
            doc[spec.JsonField] = b;
            stored = b;
        }
        else
        {
            var mode = rawValue.Trim().ToLowerInvariant();
            if (mode is not ("approval" or "allow" or "block"))
                throw new ArgumentException($"{key} must be approval, allow, or block.");
            doc[spec.JsonField] = mode;
            stored = mode;
        }
        doc["version"] ??= 1;
        PlatformFs.WritePrivateBytesAtomic(path, Encoding.UTF8.GetBytes(doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true })));
        return stored;
    }

    private static bool TryParseLockKey(string key, PermissionLockStore locks, out string baseKey)
    {
        if (key.EndsWith(".locked", StringComparison.OrdinalIgnoreCase) && key.Length > ".locked".Length)
        {
            var rawBase = key[..^".locked".Length];
            var def = locks.RequireLockable(rawBase);
            baseKey = def.Key;
            return true;
        }
        baseKey = "";
        return false;
    }

    private static bool TryParseBoundKey(string key, PermissionLockStore locks, out string baseKey)
    {
        if (key.EndsWith(".bound", StringComparison.OrdinalIgnoreCase) && key.Length > ".bound".Length)
        {
            var rawBase = key[..^".bound".Length];
            var def = locks.RequireLockable(rawBase);
            baseKey = def.Key;
            return true;
        }
        baseKey = "";
        return false;
    }

    private static AppSettings UpdateTeamReports(AppSettings current, Func<TeamReportSettings, TeamReportSettings> change)
    {
        var next = change(current.EffectiveTeamReports);
        return current with { TeamReports = next == new TeamReportSettings() ? null : next };
    }

    private static AppSettings UpdateFumo(AppSettings current, Func<FumoSettings, FumoSettings> change)
    {
        var next = change(current.Fumo ?? new FumoSettings());
        return current with { Fumo = next == new FumoSettings() ? null : next };
    }

    private static string? ParseShell(string? raw, IReadOnlyList<CustomShellSpec>? customShells = null)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        return CommandShells.Find(raw.Trim(), customShells)?.Id
            ?? throw new ArgumentException($"未知命令解释器：{raw}。");
    }

    private static readonly Dictionary<string, string> CanonicalKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        [SettingKeys.Model] = SettingKeys.Model,
        [SettingKeys.ThinkingLevel] = SettingKeys.ThinkingLevel,
        [SettingKeys.Theme] = SettingKeys.Theme,
        [SettingKeys.ProxyUrl] = SettingKeys.ProxyUrl,
        [SettingKeys.Endpoint] = SettingKeys.Endpoint,
        [SettingKeys.FumoCheckpoints] = SettingKeys.FumoCheckpoints,
        [FumoShellKey] = FumoShellKey,
        [FumoShellProfileKey] = FumoShellProfileKey,
        [FumoCommandTimeoutKey] = FumoCommandTimeoutKey,
        [FumoAllowCommandTimeoutOverrideKey] = FumoAllowCommandTimeoutOverrideKey,
        [FumoNativeWebSearchKey] = FumoNativeWebSearchKey,
        [FumoProjectDocMaxCharsKey] = FumoProjectDocMaxCharsKey,
        [FumoRulesMaxCharsKey] = FumoRulesMaxCharsKey,
        [FumoAdditionalDirInstructionsKey] = FumoAdditionalDirInstructionsKey,
        [FumoDefaultApprovalKey] = FumoDefaultApprovalKey,
        [SettingKeys.TeamCompletionDelivery] = SettingKeys.TeamCompletionDelivery,
        [SettingKeys.TeamBusyOperatorSend] = SettingKeys.TeamBusyOperatorSend,
        [SettingKeys.TeamIdleRootSend] = SettingKeys.TeamIdleRootSend,
        [CredentialStatusKey] = CredentialStatusKey,
        [CredentialKey] = CredentialKey,
        [SecurityResetKey] = SecurityResetKey,
        [ClearAlwaysAllowKey] = ClearAlwaysAllowKey,
    };

    private static string CanonicalKey(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.EndsWith(".bound", StringComparison.OrdinalIgnoreCase) && trimmed.Length > ".bound".Length)
        {
            var basePart = CanonicalBaseKey(trimmed[..^".bound".Length]);
            return basePart + ".bound";
        }
        if (trimmed.EndsWith(".locked", StringComparison.OrdinalIgnoreCase) && trimmed.Length > ".locked".Length)
        {
            var basePart = CanonicalBaseKey(trimmed[..^".locked".Length]);
            return basePart + ".locked";
        }
        return CanonicalBaseKey(trimmed);
    }

    private static string CanonicalBaseKey(string trimmed)
    {
        if (CanonicalKeys.TryGetValue(trimmed, out var canonical)) return canonical;
        if (PermissionKeyRegistry.TryCanonicalize(trimmed) is { } permKey) return permKey;
        if (SecurityPolicyKeys.IsKnown(trimmed)) return SecurityPolicyKeys.CanonicalKey(trimmed);
        return trimmed;
    }

    private static string? ValidateModel(string? value)
    {
        if (value is null) return null;
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace))
            throw new ArgumentException("selectedModel cannot be empty or contain whitespace.");
        return value;
    }

    private static CompatibleEndpoint? ParseEndpoint(string? value)
    {
        if (value is null) return null;
        try
        {
            using var document = JsonDocument.Parse(value);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ArgumentException("endpoint requires providerName, baseUrl, modelId and apiKeyEnvironmentVariable (optional api, models).");

            foreach (var prop in root.EnumerateObject())
            {
                if (prop.Name is not ("providerName" or "baseUrl" or "modelId" or "apiKeyEnvironmentVariable"
                    or "api" or "models" or "effectiveApi" or "availableModels"))
                    throw new ArgumentException($"Unknown endpoint property '{prop.Name}'.");
            }

            string RequiredField(string name) => root.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(field.GetString()) ? field.GetString()! :
                throw new ArgumentException("endpoint requires providerName, baseUrl, modelId and apiKeyEnvironmentVariable.");

            string? api = null;
            if (root.TryGetProperty("api", out var apiField) && apiField.ValueKind != JsonValueKind.Null)
            {
                if (apiField.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(apiField.GetString()))
                    throw new ArgumentException("endpoint.api must be a non-empty string or null.");
                api = apiField.GetString();
            }

            string[]? models = null;
            if (root.TryGetProperty("models", out var modelsField) && modelsField.ValueKind != JsonValueKind.Null)
            {
                if (modelsField.ValueKind != JsonValueKind.Array)
                    throw new ArgumentException("endpoint.models must be an array of non-empty strings or null.");
                var parsedModels = new List<string>();
                foreach (var item in modelsField.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                        throw new ArgumentException("endpoint.models must contain only non-empty strings.");
                    parsedModels.Add(item.GetString()!);
                }
                models = parsedModels.ToArray();
            }

            return new CompatibleEndpoint(
                RequiredField("providerName"),
                RequiredField("baseUrl"),
                RequiredField("modelId"),
                RequiredField("apiKeyEnvironmentVariable"),
                Models: models,
                Api: api);
        }
        catch (JsonException) { throw new ArgumentException("endpoint must be a valid JSON object or null."); }
    }

    private static string Format(object? value) => value switch
    {
        null => "null",
        string text => text,
        bool flag => flag ? "true" : "false",
        _ => JsonSerializer.Serialize(value, JsonOptions)
    };
}
