using System.Reflection;
using System.Runtime.Loader;
using FuFuCode.Setup.Engine;

namespace FuFuCode.Setup.Hosting;

/// <summary>
/// Dynamically loads the optional setup/fancy/FuFuCode.Setup.Fancy.dll plugin when present.
/// Missing or removed fancy assets never fail startup: the caller transparently falls back
/// to the built-in plain Avalonia install/uninstall windows.
/// </summary>
public static class FancyModuleLoader
{
    public const string FancyAssemblyFileName = "FuFuCode.Setup.Fancy.dll";

    public static string GetFancyDirectory(string? baseDir = null)
    {
        var root = string.IsNullOrWhiteSpace(baseDir) ? AppContext.BaseDirectory : baseDir;
        return Path.Combine(root, InstallExecutor.FancySubDirectoryName);
    }

    public static string GetFancyAssemblyPath(string? baseDir = null) =>
        Path.Combine(GetFancyDirectory(baseDir), FancyAssemblyFileName);

    public static bool HasFancyModule(string? baseDir = null) =>
        File.Exists(GetFancyAssemblyPath(baseDir));

    public static bool TryLoad(
        out ISetupGuideHost? host,
        out string diagnostic,
        string? baseDir = null)
    {
        host = null;
        var dllPath = GetFancyAssemblyPath(baseDir);
        if (!File.Exists(dllPath))
        {
            diagnostic = $"Optional fancy module not present at '{dllPath}'; using plain UI.";
            return false;
        }

        try
        {
            var alc = new FancyPluginLoadContext(dllPath);
            var asm = alc.LoadFromAssemblyPath(Path.GetFullPath(dllPath));
            var factoryType = asm.GetTypes().FirstOrDefault(t =>
                !t.IsAbstract && !t.IsInterface && typeof(ISetupGuideHost).IsAssignableFrom(t));
            if (factoryType is null)
            {
                diagnostic = $"No ISetupGuideHost implementation found in '{dllPath}'.";
                return false;
            }

            if (Activator.CreateInstance(factoryType) is not ISetupGuideHost created)
            {
                diagnostic = $"Failed to instantiate '{factoryType.FullName}'.";
                return false;
            }

            host = created;
            diagnostic = $"Loaded optional fancy guide from '{dllPath}'.";
            return true;
        }
        catch (Exception ex)
        {
            diagnostic = $"Failed to load optional fancy guide ({ex.GetType().Name}: {ex.Message}); falling back to plain UI.";
            return false;
        }
    }

    private sealed class FancyPluginLoadContext(string pluginPath)
        : AssemblyLoadContext("FuFuCode.Setup.Fancy", isCollectible: false)
    {
        private readonly AssemblyDependencyResolver _resolver = new(pluginPath);

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            var name = assemblyName.Name;
            if (string.IsNullOrWhiteSpace(name))
                return null;

            // Keep host contract, Avalonia, and SkiaSharp unified in the default ALC
            // so Window/Control/SKCanvas types match without identity conflicts.
            if (name.Equals("FuFuCode.Setup", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("Avalonia", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("SkiaSharp", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("HarfBuzzSharp", StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith("MicroCom", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            // If already loaded in Default ALC, share it.
            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, name, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            var resolved = _resolver.ResolveAssemblyToPath(assemblyName);
            if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                return LoadFromAssemblyPath(resolved);

            var localSibling = Path.Combine(Path.GetDirectoryName(pluginPath) ?? string.Empty, name + ".dll");
            if (File.Exists(localSibling))
                return LoadFromAssemblyPath(localSibling);

            return null;
        }

        protected override nint LoadUnmanagedDll(string unmanagedDllName)
        {
            var resolved = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return !string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved)
                ? LoadUnmanagedDllFromPath(resolved)
                : IntPtr.Zero;
        }
    }
}
