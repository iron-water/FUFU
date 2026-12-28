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
            var layout = new HostLayout();
            using var instanceLock = layout.AcquireInstanceLock();
            var config = HostConfig.LoadOrCreateDefault(layout.ConfigPath);

            if (string.IsNullOrWhiteSpace(config.Mind.BaseUrl) || string.IsNullOrWhiteSpace(config.Mind.Model))
            {
                observer.Error($"请先填写配置文件中的 mind.baseUrl 与 mind.model：{layout.ConfigPath}");
                return 2;
            }

            var apiKey = config.ResolveModelApiKey();
            var modelClient = ModelApi.CreateClient(config.Mind.Api, config.Mind.BaseUrl, apiKey, config.Mind.Model);

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var telegram = new TelegramChatChannel(config, inbox, observer);
            await using var runtime = new AmadeusHostRuntime(
                layout,
                config,
                modelClient,
                telegram,
                inbox,
                observer);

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
}
