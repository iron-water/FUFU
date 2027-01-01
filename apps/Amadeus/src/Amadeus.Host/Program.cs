using Amadeus.Host.Autostart;
using Amadeus.Host.Hands;
using Amadeus.Host.Sensing;
using Amadeus.Mind;
using Fumo.Protocols;

namespace Amadeus.Host;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        var observer = new HostObserver();

        try
        {
            var (homeDir, positional) = ParseGlobalArgs(args);
            var layout = new HostLayout(homeDir);

            // 子命令：amadeus autostart on|off|status
            if (positional.Count > 0 && string.Equals(positional[0], "autostart", StringComparison.OrdinalIgnoreCase))
            {
                return HandleAutostartCommand(positional.Skip(1).ToArray(), layout);
            }

            using var instanceLock = layout.AcquireInstanceLock();
            var config = HostConfig.LoadOrCreateDefault(layout.ConfigPath);

            if (string.IsNullOrWhiteSpace(config.Mind.BaseUrl) || string.IsNullOrWhiteSpace(config.Mind.Model))
            {
                observer.Error($"请先填写配置文件中的 mind.baseUrl 与 mind.model：{layout.ConfigPath}");
                return 2;
            }

            var apiKey = config.ResolveModelApiKey();
            var modelClient = ModelApi.CreateClient(config.Mind.Api, config.Mind.BaseUrl, apiKey, config.Mind.Model);

            var tuning = config.Tuning ?? MindTuning.Default;
            var scene = new WindowsScene(
                config.Owner.Name,
                awayBrieflyThreshold: config.Sensing.AwayBrieflyMinutes > 0
                    ? TimeSpan.FromMinutes(config.Sensing.AwayBrieflyMinutes)
                    : tuning.SceneAwayBrieflyThreshold,
                awayLongThreshold: config.Sensing.AwayLongMinutes > 0
                    ? TimeSpan.FromMinutes(config.Sensing.AwayLongMinutes)
                    : tuning.SceneAwayLongThreshold,
                includeWindowTitle: config.Sensing.IncludeWindowTitle);
            var handToolkit = new HostHandToolkit(
                layout.WorkspaceDir,
                config.Projects,
                fufucodeExecutable: config.Hands.FuFuCodeExecutable,
                allowWorkspaceShell: config.Hands.AllowWorkspaceShell);

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var telegram = new TelegramChatChannel(config, inbox, observer, tuning: tuning);
            await using var runtime = new AmadeusHostRuntime(
                layout,
                config,
                modelClient,
                telegram,
                inbox,
                observer,
                tuning: tuning,
                sceneProvider: scene.GetSceneText,
                handToolDispatcherFactory: () => handToolkit,
                handToolDefinitionsProvider: handToolkit.GetToolDefinitions);

            using var shutdownCts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) =>
            {
                e.Cancel = true;
                observer.Info("收到退出信号，停止接收新消息并等待当前回合结束...");
                shutdownCts.Cancel();
            };

            observer.Info($"Amadeus.Host 已启动（数据目录：{layout.RootDir}，第 {runtime.Mind.Events.CurrentGeneration} 代）。");
            await runtime.RunAsync(shutdownCts.Token).ConfigureAwait(false);
            observer.Info("Amadeus.Host 已安全退出。");
            return 0;
        }
        catch (Exception ex)
        {
            observer.Error("Amadeus.Host 启动或运行失败", ex);
            return 1;
        }
    }

    internal static (string? HomeDir, List<string> Positional) ParseGlobalArgs(string[] args)
    {
        string? home = null;
        var positional = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--home", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                home = args[++i];
                continue;
            }
            positional.Add(args[i]);
        }
        return (home, positional);
    }

    private static int HandleAutostartCommand(string[] subArgs, HostLayout layout)
    {
        var action = subArgs.Length > 0 ? subArgs[0].Trim().ToLowerInvariant() : "status";
        switch (action)
        {
            case "on":
            case "enable":
            {
                var exe = Environment.ProcessPath
                    ?? throw new InvalidOperationException("无法确定当前可执行文件路径。");
                var status = AmadeusAutostart.Enable(exe, layout);
                Console.WriteLine($"已开启开机自启：{status.Location}\\{status.EntryName} = {status.Command}");
                return 0;
            }
            case "off":
            case "disable":
            {
                var status = AmadeusAutostart.Disable(layout);
                Console.WriteLine($"已关闭开机自启：{status.Location}\\{status.EntryName}");
                return 0;
            }
            case "status":
            {
                var status = AmadeusAutostart.GetStatus(layout);
                Console.WriteLine(status.Enabled
                    ? $"开机自启已开启：{status.Location}\\{status.EntryName} = {status.Command}"
                    : $"开机自启未开启（{status.EntryName}）。");
                return 0;
            }
            default:
                Console.Error.WriteLine("用法：amadeus autostart on|off|status");
                return 2;
        }
    }
}
