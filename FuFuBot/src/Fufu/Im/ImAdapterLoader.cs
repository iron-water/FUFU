using System.Reflection;

namespace FuFuCode.Fufu.Im;

/// <summary>
/// Adapters are optional modules: reflect over the current assembly so the base wiring builds
/// before/without any specific platform file. Only an explicitly enabled configuration is loaded.
/// </summary>
public static class ImAdapterLoader
{
    public static IReadOnlyList<(IImAdapter Adapter, ImChannelOptions Options)> Load(
        ImSettings settings, Action<string>? log = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var channels = new List<(IImAdapter, ImChannelOptions)>();
        Type[] types;
        try { types = typeof(ImAdapterLoader).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.OfType<Type>().ToArray(); }

        foreach (var type in types)
        {
            if (type.IsAbstract || type.IsInterface || !typeof(IImAdapter).IsAssignableFrom(type)) continue;
            var platform = PlatformKey(type);
            if (platform is null || !settings.Channels.TryGetValue(platform, out var options) || !options.Enabled)
                continue;
            var ctor = type.GetConstructor(new[] { typeof(ImChannelOptions) });
            if (ctor is null)
            {
                log?.Invoke($"IM adapter {type.Name} skipped: missing (ImChannelOptions) constructor");
                continue;
            }
            try
            {
                var adapter = (IImAdapter)ctor.Invoke(new object?[] { options });
                if (!string.Equals(adapter.Platform, platform, StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke($"IM adapter {type.Name} skipped: platform mismatch");
                    DisposeQuietly(adapter, log);
                    continue;
                }
                channels.Add((adapter, options));
            }
            catch (Exception ex)
            {
                // Constructors may touch configuration/secrets: log only the exception type.
                log?.Invoke($"IM adapter {type.Name} construction failed ({EffectiveType(ex).Name})");
            }
        }

        return channels;
    }

    private static string? PlatformKey(Type type)
    {
        const string suffix = "Adapter";
        var name = type.Name;
        if (!name.EndsWith(suffix, StringComparison.Ordinal) || name.Length == suffix.Length) return null;
        return name[..^suffix.Length].ToLowerInvariant();
    }

    private static Type EffectiveType(Exception exception) =>
        exception is TargetInvocationException { InnerException: { } inner } ? inner.GetType() : exception.GetType();

    private static void DisposeQuietly(IImAdapter adapter, Action<string>? log)
    {
        try
        {
            if (adapter is IDisposable disposable) disposable.Dispose();
        }
        catch (Exception ex) { log?.Invoke($"IM adapter dispose failed ({ex.GetType().Name})"); }
    }
}
