using Fumo.Kernel;

namespace Fumo.Extensions;

/// <summary>由宿主执行工具名检查并返回可撤销的登记。</summary>
public interface IExtensionToolRegistry
{
    IDisposable Add(string extensionId, ICapabilityProvider provider);
}

/// <summary>固定工具集的便捷提供方。</summary>
public sealed class StaticCapabilities(IReadOnlyList<Capability> capabilities) : ICapabilityProvider
{
    public IEnumerable<Capability> Capabilities => capabilities;
}

public static class ExtensionToolScopeExtensions
{
    public static void AddTools(this IExtensionScope scope, ICapabilityProvider provider) =>
        scope.Add(scope.Require<IExtensionToolRegistry>().Add(scope.Context.Id, provider));

    public static void AddTools(this IExtensionScope scope, params Capability[] capabilities) =>
        scope.AddTools(new StaticCapabilities(capabilities));

    /// <summary>外部效应未知的工具：内核按双向屏障调度。</summary>
    public static Capability Tool(string name, string description, string parametersJsonSchema,
        Func<PureToolCall, CancellationToken, Task<PureToolResult>> execute, ToolEffect effects = ToolEffect.Unknown,
        string? origin = null, CapabilityPromptMetadata? prompt = null, bool deferred = false) =>
        new(new CapabilityDescriptor(new PureToolDefinition(name, description, parametersJsonSchema), effects, TrustTier.External)
        {
            Source = ToolSource.Extension,
            Origin = origin,
            Prompt = prompt,
            Deferred = deferred,
        }, execute);
}
