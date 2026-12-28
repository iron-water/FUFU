using System.Text;
using System.Text.Json;
using global::Fumo.Kernel;

namespace FuFuCode.Fumo.Tests;

/// <summary>只留当前代的日志：换代、重启、断电与旧日志接入都必须和整份读取得到同样的事实。</summary>
internal static class EventWindowTests
{
    private static readonly PureToolDefinition[] Tools = [new("t", "d", "{}")];
    private const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    public static async Task RunAsync(Checks checks)
    {
        var dir = TestTemp.Create("event-window");
        try
        {
            var path = Path.Combine(dir, "a.jsonl");
            await WindowMatchesFullLog(checks, path);
            TornTail(checks, dir, path);
            await LegacyLogShrinks(checks, dir);
        }
        finally { TestTemp.Delete(dir); }
    }

    private static async Task WindowMatchesFullLog(Checks checks, string path)
    {
        var log = Open(path);
        var engine = Engine(log, new Model());
        engine.GenerationState = () => JsonSerializer.SerializeToElement(new { what = "宿主状态" });
        log.Append(new("selection") { Selection = new("offline", "high", "chat", ApprovalLevel.Full) });
        for (var generation = 0; generation < 4; generation++)
        {
            if (generation == 0)
                log.DeliverInbound(new("early", "peer", "早先已消费的入站", Delivery: InboundDelivery.Followup, External: true));
            for (var i = 0; i < 12; i++) await Turn(engine, $"{generation}-{i}");
            if (generation == 3)
            {
                log.DeliverInbound(new("late", "peer", "换代时还没处理", Delivery: InboundDelivery.Followup, External: true)
                    { Images = [new(Png, "image/png")] });
                log.Append(new("suspended", Call: new("wait", "ask", "{}"), Result: new("wait", true, "")
                    { Suspension = new("peer", Blocking: false) }) { BatchId = "batch" });
            }
            engine.ReloadGeneration();
        }
        checks.Check(log.WindowStart > 0 && log.ReadWindow().Count < 5 && log.Count > 200, "换代后内存只留当前代，序号仍全局连续");

        var restored = Open(path);
        checks.Check(Facts(restored) == Facts(log), "重启得到的状态与不停机一致");
        checks.Check(restored.ReadWindow()[0].Payload?.GetProperty("what").GetString() == "宿主状态" &&
            restored.LastSelection?.Model == "offline", "宿主状态和选择随换代行带到新一代");
        var full = Open(path, window: false);
        var expected = full.ReadFull().Select(Text).ToArray();
        checks.Check(full.Count == log.Count && new[] { 0L, 1, 40, log.WindowStart - 1, log.WindowStart, log.Count, log.Count + 5 }
            .All(from => restored.ReadFull(from).Select(Text).SequenceEqual(expected.Skip((int)from))), "从任意序号回磁盘都与整份读取逐条相同");
        checks.Check(restored.ReadRange(33, 35).Select(Text).SequenceEqual(expected[32..35]), "按序号取一段原文");
        checks.Check(restored.ReadRange(10, 5).Count == 0 && restored.ReadRange(0, 0).Count == 0, "空或反向区间返回空数组");

        checks.Check(restored.DeliverInbound(new("late", "peer", "重复", Delivery: InboundDelivery.Followup, External: true)).Sequence > 0 &&
            restored.DeliverInbound(new("early", "peer", "早先重复", Delivery: InboundDelivery.Followup, External: true)).Sequence > 0 &&
            restored.Count == log.Count, "跨代重复投递不重复入账");
        checks.Check(restored.IsPending("wait"), "上一代等待答复的挂起仍在");
        var model = new Model();
        await Engine(restored, model).RunTurnAsync(new([], ["t"], "offline", Tools));
        checks.Check(model.Seen[0].Messages.Last(m => m.Content.Contains("换代时还没处理")).Images is [{ FilePath: { } image }] && File.Exists(image),
            "上一代没处理的消息和图片在重启后补上");

        var interrupted = false;
        var probe = new Model
        {
            OnGenerate = ct =>
            {
                restored.DeliverInbound(new("early", "peer", "重复打断", Delivery: InboundDelivery.Interrupt, External: true));
                interrupted = ct.IsCancellationRequested;
            }
        };
        var turn = await Engine(restored, probe).RunTurnAsync(new([new(PureAgentRole.User, "检查旧打断")], ["t"], "offline", Tools));
        checks.Check(!interrupted && turn.Status == PureAgentTurnStatus.Completed, "跨代记忆中的旧入站 ID 即使改为 Interrupt 也不会误触发打断");
    }

    private static void TornTail(Checks checks, string dir, string source)
    {
        var broken = Path.Combine(dir, "torn.jsonl");
        File.Copy(source, broken);
        var count = Open(source, window: false).Count;
        var half = Encoding.UTF8.GetBytes($"{{\"Kind\":\"message\",\"Sequence\":{count + 1},\"Gener");
        using (var stream = File.Open(broken, FileMode.Append)) stream.Write(half);
        var restored = Open(broken);
        var backup = Directory.GetFiles(dir, "torn.jsonl.*.bak").Single();
        checks.Check(restored.Count == count && File.ReadAllBytes(backup).SequenceEqual(half) &&
            restored.Append(new("next")).Sequence == count + 1 && Open(broken, window: false).Count == count + 1, "断电残行只备份末行，修复后可继续追加");
    }

    private static async Task LegacyLogShrinks(Checks checks, string dir)
    {
        var path = Path.Combine(dir, "old.jsonl");
        var old = Engine(Open(path, window: false), new Model());
        for (var i = 0; i < 12; i++) await Turn(old, "旧" + i);
        old.ReloadGeneration();
        checks.Check(!File.ReadAllText(path).Contains("\"Carry\""), "默认模式不写新字段");
        var log = Open(path);
        checks.Check(log.WindowStart == 0 && log.Count == old.Events.Count, "旧日志第一次仍整份读取");
        var engine = Engine(log, new Model());
        await Turn(engine, "新");
        engine.ReloadGeneration();
        checks.Check(log.WindowStart > 0 && Facts(Open(path)) == Facts(log), "下一次换代后只留当前代");
        checks.Check(engine.RollbackGeneration().StartsWith("已退回", StringComparison.Ordinal) &&
            engine.GetState().History!.Any(m => m.Content == "新"), "退回上一代时从磁盘取回旧视图");
    }

    private static KernelEventLog Open(string path, bool window = true)
    {
        var log = new KernelEventLog { CurrentGenerationOnly = window };
        log.Bind(path);
        return log;
    }

    private static PureCSharpAgentEngine Engine(KernelEventLog log, Model model)
    {
        var engine = new PureCSharpAgentEngine(modelClient: model) { Events = log };
        if (log.Count > 0) engine.RefreshView();
        return engine;
    }

    private static Task Turn(PureCSharpAgentEngine engine, string text) =>
        engine.RunTurnAsync(new([new(PureAgentRole.User, text)], ["t"], "offline", Tools));

    private static string Text(KernelEvent e) => JsonSerializer.Serialize(e);

    private static string Facts(KernelEventLog log) => JsonSerializer.Serialize(new
    {
        log.Count, log.WindowStart, log.CurrentGeneration, log.LastSelection, log.IsBlocked,
        Pending = log.PendingSuspensions.Select(e => e.Sequence),
        Window = log.ReadWindow().Select(e => (e.Sequence, e.Kind).ToString()),
    });

    private sealed class Model : IPureModelClient
    {
        public List<PureModelRequest> Seen { get; } = [];
        public Action<CancellationToken>? OnGenerate { get; init; }
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default)
        {
            Seen.Add(request);
            OnGenerate?.Invoke(cancellationToken);
            return Task.FromResult(PureModelResponse.FromText("ok"));
        }
    }
}
