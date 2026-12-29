using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Plugins;
using FuFuCode.Core.Security;
using FuFuCode.Fufu.Applications;
using FuFuCode.Fufu.Assistant;
using FuFuCode.Fufu.Integration.ComputerUse;

namespace FuFuCode.Fufu.Bot;

/// <summary>
/// FUFU's own composition root. Mirrors NativeSessionFactory's security/skill/MCP assembly,
/// but injects the image-aware model client and the optional computer-control tool catalog.
/// </summary>
public static class FufuSessionFactory
{
    public static NativeCSharpChatSession Create(AppSettingsStore settings, AppDataLayout layout,
        string sessionId, string workspaceRoot, string persistFilePath,
        IPluginSystemPromptProvider systemPromptProvider, FufuComputerUseRuntime computer,
        ApplicationToolCatalog? applications = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(computer);
        var current = settings.Current;
        if (current.Endpoint is not { } endpoint)
            throw new InvalidOperationException("端点未配置");

        var apiKey = Environment.GetEnvironmentVariable(endpoint.ApiKeyEnvironmentVariable);
        var modelId = string.IsNullOrWhiteSpace(endpoint.ModelId) ? current.SelectedModel : endpoint.ModelId;
        var ownedClient = new OpenAiCompatibleModelClient(endpoint.BaseUrl, apiKey, modelId ?? "");
        IPureModelClient client = new ComputerUseImageBridge(ownedClient, computer.Captures);

        var securityPolicy = new SecurityPolicyStore(layout.Root);
        var securityEvaluator = new SecurityPolicyEvaluator(securityPolicy, Path.GetFullPath(workspaceRoot));
        var securityAudit = new SecurityAuditStore(layout.Root);
        var builtin = new ProductionToolDispatcher(workspaceRoot)
        {
            SecurityEvaluator = securityEvaluator,
            SecurityBackups = new SecurityBackupStore(layout.Root),
        };
        securityEvaluator.IsExternalTool = name =>
            computer.Handler.Registrations.Any(r => string.Equals(r.Name, name, StringComparison.Ordinal)) ||
            applications?.OwnsToolName(name) == true;

        var skills = SkillRegistry.Discover(workspaceRoot);
        var mcp = McpManager.Load(workspaceRoot);
        IPureToolDispatcher capabilities = new FufuComputerAwareDispatcher(builtin, computer, applications);
        capabilities = new SkillAwareDispatcher(capabilities, skills);
        capabilities = new McpGatewayDispatcher(capabilities, mcp);
        var dispatcher = new SecurityToolDispatcher(capabilities, securityEvaluator, securityAudit);

        var chat = CreateRuntime(client, dispatcher, sessionId, modelId, workspaceRoot,
            systemPromptProvider, new CombinedToolCatalog(computer.Catalog, applications), persistFilePath,
            async (requestedModel, ct) =>
            {
                var target = string.IsNullOrWhiteSpace(requestedModel) ? modelId : requestedModel;
                if (string.IsNullOrWhiteSpace(target)) return null;
                using var catalog = new ModelCatalogClient();
                var entries = await catalog.ListAsync(endpoint.BaseUrl, apiKey, ct).ConfigureAwait(false);
                return entries.FirstOrDefault(e => string.Equals(e.Id, target, StringComparison.OrdinalIgnoreCase))?.ContextLength;
            }, skills, mcp, ownedClient);

        if (!string.IsNullOrWhiteSpace(current.ThinkingLevel) && current.ThinkingLevel != "off")
            chat.SetThinkingLevel(current.ThinkingLevel);
        return chat;
    }

    /// <summary>The same session assembly is used by production and isolated runtime tests.</summary>
    public static NativeCSharpChatSession CreateRuntime(IPureModelClient client, IPureToolDispatcher dispatcher,
        string sessionId, string? modelId, string workspaceRoot, IPluginSystemPromptProvider? prompt = null,
        IPluginToolCatalog? tools = null, string? persistFilePath = null,
        Func<string?, CancellationToken, Task<long?>>? contextLengthResolver = null,
        SkillRegistry? skills = null, McpManager? mcp = null, IDisposable? ownedResource = null)
    {
        var engine = new PureCSharpAgentEngine(dispatcher, client, maxIterations: 50)
        {
            ContextLengthResolver = contextLengthResolver,
        };
        return new NativeCSharpChatSession(engine, sessionId, modelId,
            systemPromptProvider: prompt, pluginTools: tools, persistFilePath: persistFilePath,
            supportsImages: true, skills: skills, mcp: mcp, workspaceRoot: workspaceRoot,
            ownedResource: ownedResource)
        {
            BaseSystemPromptOverride = FufuAssistantProfile.BuildBasePrompt(workspaceRoot),
        };
    }

    private sealed class CombinedToolCatalog(IPluginToolCatalog computer, IPluginToolCatalog? applications) : IPluginToolCatalog
    {
        public IReadOnlyList<PluginToolRegistration> ActiveRegistrations => computer.ActiveRegistrations
            .Concat(applications?.ActiveRegistrations ?? []).ToArray();
        public IReadOnlyList<string> ActiveToolNames => ActiveRegistrations.Select(r => r.Name).ToArray();
    }

    /// <summary>Computer-control calls go through the original plugin handler; everything else is builtin.</summary>
    private sealed class FufuComputerAwareDispatcher(IPureToolDispatcher builtin, FufuComputerUseRuntime computer,
        ApplicationToolCatalog? applications)
        : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call, CancellationToken cancellationToken = default) =>
            applications?.OwnsToolName(call.Name) == true
                ? applications.DispatchAsync(call, cancellationToken)
                : computer.Handler.OwnsToolName(call.Name)
                ? computer.Handler.ExecuteAsync(call, cancellationToken)
                : builtin.DispatchAsync(call, cancellationToken);
    }
}
