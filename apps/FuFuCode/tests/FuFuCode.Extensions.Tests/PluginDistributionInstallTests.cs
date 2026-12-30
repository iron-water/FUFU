using Fumo.Extensions;
using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.Core.Extensions;

namespace FuFuCode.Extensions.Tests;

/// <summary>
/// 扩展原地发现、多根优先级、真实程序集加载（AntiFuFu）、无效清单报错与 RescanAsync 版本热重载验证。
/// </summary>
internal static class PluginDistributionInstallTests
{
    private const string ExtensionId = "tool.antifufu";

    public static async Task RunAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fufucode-ext-dist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await TestInPlaceAssemblyLoadAsync(checks, root);
            await TestMultiRootPrecedenceAndInvalidManifestAsync(checks, root);
            await TestRescanReloadsVersionChangeAsync(checks, root);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task TestInPlaceAssemblyLoadAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "ext");
        var dataRoot = Path.Combine(root, "data");
        var pluginDir = Path.Combine(extRoot, "antifufu");
        Directory.CreateDirectory(pluginDir);

        File.Copy(Path.Combine(AppContext.BaseDirectory, "FuFuCode.Extensions.AntiFuFu.dll"),
            Path.Combine(pluginDir, "FuFuCode.Extensions.AntiFuFu.dll"), overwrite: true);
        var repoExt = FindRepoExtDirectory();
        File.Copy(Path.Combine(repoExt, "antifufu", "manifest.json"),
            Path.Combine(pluginDir, "manifest.json"), overwrite: true);

        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Face = ExtensionFaces.Fui,
            Roots = [extRoot],
            WatchState = false,
        });
        await runtime.StartAsync(root);

        var pkg = runtime.Catalog.Find(ExtensionId);
        checks.Check(pkg is not null && pkg.Manifest.Fumo == "FuFuCode.Extensions.AntiFuFu.dll",
            "从扩展根直接原地发现 AntiFuFu 清单与程序集（无需二次拷贝）");
        checks.Check(runtime.IsActive(ExtensionId), "启用态通过 ExtensionLoadContext 真正激活 AntiFuFu 程序集");
        checks.Check(runtime.Panels.For(ExtensionId).Any(p => p.PanelId == "antifufu"),
            "未部署工作台时优雅降级为待命状态并暴露 antifufu 诊断面板");

        await runtime.SetEnabledAsync(ExtensionId, false);
        checks.Check(!runtime.IsActive(ExtensionId) && !runtime.Panels.For(ExtensionId).Any(),
            "停用后撤回面板与工具注册");
        await runtime.SetEnabledAsync(ExtensionId, true);
        checks.Check(runtime.IsActive(ExtensionId) && runtime.Panels.For(ExtensionId).Any(),
            "重新启用后恢复激活");
    }

    private static string FindRepoExtDirectory()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
                // 仓库根标记：新布局 Fufu.slnx，兼容旧布局 FuFuCode.sln；源码扩展目录是 extensions/fufucode/。
                if (File.Exists(Path.Combine(dir.FullName, "Fufu.slnx")) ||
                    File.Exists(Path.Combine(dir.FullName, "FuFuCode.sln"))) return Path.Combine(dir.FullName, "extensions", "fufucode");
        throw new DirectoryNotFoundException("Fufu.slnx not found.");
    }

    private static Task TestMultiRootPrecedenceAndInvalidManifestAsync(Checks checks, string root)
    {
        var primaryRoot = Path.Combine(root, "root-primary");
        var secondaryRoot = Path.Combine(root, "root-secondary");
        Directory.CreateDirectory(Path.Combine(primaryRoot, "dup"));
        Directory.CreateDirectory(Path.Combine(secondaryRoot, "dup"));
        Directory.CreateDirectory(Path.Combine(secondaryRoot, "bad-sdk"));

        File.WriteAllText(Path.Combine(primaryRoot, "dup", "manifest.json"),
            """{"sdk":2,"id":"test.dup","version":"2.0.0","name":"Primary","fumo":"A.dll"}""");
        File.WriteAllText(Path.Combine(secondaryRoot, "dup", "manifest.json"),
            """{"sdk":2,"id":"test.dup","version":"1.0.0","name":"Secondary","fumo":"A.dll"}""");
        File.WriteAllText(Path.Combine(secondaryRoot, "bad-sdk", "manifest.json"),
            """{"sdk":1,"id":"test.old","version":"1.0.0","name":"Old","fumo":"Old.dll"}""");

        var catalog = ExtensionCatalog.Scan([primaryRoot, secondaryRoot]);
        checks.Equal("2.0.0", catalog.Find("test.dup")?.Manifest.Version,
            "多根目录扫描同 id 先到先得（主根覆盖次根）");
        checks.Check(catalog.Find("test.old") is null && catalog.Errors.Any(e => e.Error.Contains("sdk")),
            "非 sdk 2 清单如实记入 Errors，不静默加载或丢弃");

        var prev = Environment.GetEnvironmentVariable(ExtensionCatalog.RootVariable);
        try
        {
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, primaryRoot + ";" + secondaryRoot);
            var defaults = ExtensionCatalog.DefaultRoots(root);
            checks.Equal(2, defaults.Count, "FUFUCODE_EXTENSION_ROOT 分号分隔覆盖默认扫描根");
        }
        finally
        {
            Environment.SetEnvironmentVariable(ExtensionCatalog.RootVariable, prev);
        }
        return Task.CompletedTask;
    }

    private static async Task TestRescanReloadsVersionChangeAsync(Checks checks, string root)
    {
        var extRoot = Path.Combine(root, "rescan-ext");
        var dataRoot = Path.Combine(root, "rescan-data");
        var dir = Path.Combine(extRoot, "reloadable");
        Directory.CreateDirectory(dir);
        var manifestPath = Path.Combine(dir, "manifest.json");
        File.WriteAllText(manifestPath,
            """{"sdk":2,"id":"test.reloadable","version":"1.0.0","name":"Reloadable","fumo":"R.dll","enabledByDefault":true}""");

        var activations = 0;
        var disposals = 0;
        await using var runtime = new ExtensionRuntime(new ExtensionRuntimeOptions
        {
            DataRoot = dataRoot,
            Roots = [extRoot],
            WatchState = false,
            Factories = new Dictionary<string, Func<IReadOnlyList<IExtension>>>(StringComparer.OrdinalIgnoreCase)
            {
                ["test.reloadable"] = () => [new VersionProbeExtension(() => activations++, () => disposals++)],
            },
        });
        await runtime.StartAsync(root);
        checks.Equal(1, activations, "首次启动激活一次");

        await runtime.RescanAsync();
        checks.Equal(1, activations, "版本未变时 RescanAsync 保持运行不重启");

        File.WriteAllText(manifestPath,
            """{"sdk":2,"id":"test.reloadable","version":"1.1.0","name":"Reloadable","fumo":"R.dll","enabledByDefault":true}""");
        await runtime.RescanAsync();
        checks.Equal(1, disposals, "版本变化后旧实例被回收");
        checks.Equal(2, activations, "版本变化后新实例重新激活");
        checks.Equal("1.1.0", runtime.Status("test.reloadable")?.Manifest.Version, "目录元数据刷新为新版本");

        var dllPath = Path.Combine(dir, "R.dll");
        File.WriteAllBytes(dllPath, [1, 2, 3, 4]);
        await runtime.RescanAsync();
        checks.Equal(2, disposals, "同版本载荷变更后旧实例被回收");
        checks.Equal(3, activations, "同版本载荷变更后新实例重新激活");

        var cmdManifest = ExtensionManifest.Parse("""{"sdk":2,"id":"test.cli","version":"1.0.0","name":"CLI","bin":"Tool","command":"tool"}""");
        checks.Check(cmdManifest.IsCommandTool && cmdManifest.Kind == "command-tool", "仅声明 bin 的清单识别为 command-tool");
        var extManifest = ExtensionManifest.Parse("""{"sdk":2,"id":"test.ext","version":"1.0.0","name":"Ext","fumo":"Ext.dll"}""");
        checks.Check(!extManifest.IsCommandTool && extManifest.Kind == "extension", "含 fumo/faces 的清单识别为 extension");

        var delegated = new CapabilityDescriptor(new PureToolDefinition("client_tool", "Delegated tool", """{"type":"object"}"""), ToolEffect.Read)
        {
            Source = ToolSource.Delegated,
            Origin = "host:delegated",
            CustomClaim = (_, _) => new ResourceClaim("delegated:test", ResourceAccess.Read),
        };
        var (_, deferred) = PromptSectionEngine.PartitionTools(
            Enumerable.Range(0, 6).Select(i => delegated with { Definition = delegated.Definition with { Name = $"d_{i}" } }).ToArray());
        checks.Equal(0, deferred.Count, "ToolSource.Delegated 不按扩展组阈值压入 ext 门面");
        checks.Equal("delegated:test", delegated.Claim(new PureToolCall("c1", "client_tool", "{}"), root).Key,
            "ToolSource.Delegated 保留 CustomClaim");
    }

    private sealed class VersionProbeExtension(Action onStart, Action onStop) : IExtension
    {
        public Task ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
        {
            onStart();
            scope.OnDispose(onStop);
            return Task.CompletedTask;
        }
    }
}
