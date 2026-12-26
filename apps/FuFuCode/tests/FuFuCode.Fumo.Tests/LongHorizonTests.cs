using global::Fumo.Kernel;
using global::Fumo.Protocols;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// 长程能力回归：回合内压缩、上下文超限恢复、瞬时失败重试、
/// 以及流式请求的 usage 声明。这些是长任务能否跑完的关键路径，
/// 不能用“最后再压缩一次”或“失败即终态”冒充完成。
/// </summary>
internal static class LongHorizonTests
{
    public static async Task RunAsync(Checks checks)
    {
        using var _ = ModelRetryPolicy.UseDelayOverrideForTesting((_, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });

        await MidLoopCompactionAsync(checks);
        await ContextOverflowRecoveryAsync(checks);
        await NonStreamingRetryAsync(checks);
        await StreamingRetryBeforeDeltaAsync(checks);
        await MidStreamRestartAsync(checks);
        await StreamErrorRetryAsync(checks);
        await SseWrappedRateLimitRetryAsync(checks);
        await Proxy502BackoffNoDowngradeAfterDeliveryAndRetryingActivityAsync(checks);
        await NonStreamingFallbackAsync(checks);
        await RetryAfterAndHttp408RetryAsync(checks);
        await HttpClientTimeoutIsRetryableAsync(checks);
        await StreamUsageFallbackAsync(checks);
        ContextOverflowClassification(checks);
        await NoFixedCharThresholdAsync(checks);
        await ProjectInstructionsAutoLoadedAsync(checks);
        await ContextInjectionTests.RunAsync(checks);
        RestoreRepairsToolPairing(checks);
    }

    private static async Task ProjectInstructionsAutoLoadedAsync(Checks checks)
    {
        var root = Path.Combine(Path.GetTempPath(), "fumo-agents-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "AGENTS.md"),
                "# 项目规则\n所有路径使用相对路径。\n测试命令：flutter test。");
            var engine = new PureCSharpAgentEngine(modelClient: new CapturingTextClient("ok"));
            await using var session = new NativeCSharpChatSession(
                engine, "agents-test", "m", workspaceRoot: root);
            var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled.TrySetResult(); };
            await session.SendAsync("hi");
            await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var system = engine.GetState().History!.First(m => m.Role == PureAgentRole.System).Content;
            checks.Check(system.Contains("<project_instructions", StringComparison.Ordinal) &&
                         system.Contains("AGENTS.md", StringComparison.Ordinal),
                "系统提示以带路径的 project_instructions 块承载项目约定");
            checks.Check(system.Contains("所有路径使用相对路径", StringComparison.Ordinal),
                "系统提示包含项目约定正文，模型不必先读一遍");
            checks.Check(!system.Contains("当前工作区根目录", StringComparison.Ordinal),
                "工作区路径不进稳定前缀（多 worktree 才能共享前缀缓存）");
            checks.Check(engine.GetState().History!.Any(m => m.Role == PureAgentRole.User &&
                    m.Content is { } c && c.Contains("当前工作区根目录", StringComparison.Ordinal)),
                "工作区路径以尾部差量注入，首轮可见");

            // 祖先链：仓库根 → cwd 累加，越靠近 cwd 越靠后。
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            var nested = Path.Combine(root, "sub");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "AGENTS.md"), "# 子目录规则\n子目录规则生效。");
            var engine3 = new PureCSharpAgentEngine(modelClient: new CapturingTextClient("ok"));
            await using var session3 = new NativeCSharpChatSession(
                engine3, "agents-test-3", "m", workspaceRoot: nested);
            var settled3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session3.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled3.TrySetResult(); };
            await session3.SendAsync("hi");
            await settled3.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var system3 = engine3.GetState().History!.First(m => m.Role == PureAgentRole.System).Content;
            checks.Check(system3.Contains("所有路径使用相对路径", StringComparison.Ordinal) &&
                         system3.Contains("子目录规则生效", StringComparison.Ordinal),
                "祖先链累加：仓库根与子目录约定同时注入");

            File.WriteAllText(Path.Combine(root, "AGENTS.md"), new string('x', 40_000));
            var engine2 = new PureCSharpAgentEngine(modelClient: new CapturingTextClient("ok"));
            await using var session2 = new NativeCSharpChatSession(
                engine2, "agents-test-2", "m", workspaceRoot: root);
            var settled2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            session2.Event += (_, e) => { if (e is SessionEvent.TurnSettled) settled2.TrySetResult(); };
            await session2.SendAsync("hi");
            await settled2.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var system2 = engine2.GetState().History!.First(m => m.Role == PureAgentRole.System).Content;
            checks.Check(system2.Contains("已截断", StringComparison.Ordinal),
                "超大项目约定被截断并标注");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task NoFixedCharThresholdAsync(Checks checks)
    {
        // 窗口未知时不能用 400k 字符这种拍脑袋阈值裁剪正常历史；
        // 只有达到物理内存保护线才压缩。
        var engine = new PureCSharpAgentEngine(modelClient: new FixedTextClient("ok"));
        var history = new List<PureAgentMessage> { new(PureAgentRole.System, "系统") };
        for (var i = 0; i < 20; i++)
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, new string('x', 20_000)));
        engine.RestoreHistory(history);

        await engine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "继续") }, Array.Empty<string>(), "m"));

        var after = engine.GetState().History!;
        checks.Check(!after.Any(m => m.Content.Contains("[上下文摘要", StringComparison.Ordinal)),
            "窗口未知时 400k 字符历史不会被固定阈值误压缩");
    }

    private static void RestoreRepairsToolPairing(Checks checks)
    {
        var engine = new PureCSharpAgentEngine(modelClient: new FixedTextClient("x"));
        var assistant = new PureAgentMessage(PureAgentRole.Assistant, "",
            ToolCalls: new[]
            {
                new PureToolCall("a", "read_file", "{\"path\":\"a\"}"),
                new PureToolCall("b", "read_file", "{\"path\":\"b\"}"),
            });
        engine.RestoreHistory(new[]
        {
            new PureAgentMessage(PureAgentRole.User, "读取两个文件"),
            assistant,
            new PureAgentMessage(PureAgentRole.Tool, "a 的内容", ToolCallId: "a"),
            new PureAgentMessage(PureAgentRole.Tool, "孤立结果", ToolCallId: "ghost"),
        });

        var repaired = engine.GetState().History!;
        checks.Check(repaired.Count(m => m.Role == PureAgentRole.Tool) == 2,
            "恢复历史移除孤立 tool_result 并补齐缺失结果");
        checks.Check(repaired.Any(m => m.ToolCallId == "b" &&
                                       m.Content.Contains("canceled before completion", StringComparison.Ordinal)),
            "缺失的 tool_call 得到可识别的合成结果");
        checks.Check(!repaired.Any(m => m.ToolCallId == "ghost"), "没有对应调用的工具结果被丢弃");

        var valid = new List<PureAgentMessage>
        {
            new(PureAgentRole.User, "读取文件"),
            assistant,
            new PureAgentMessage(PureAgentRole.Tool, "a", ToolCallId: "a"),
            new PureAgentMessage(PureAgentRole.Tool, "b", ToolCallId: "b"),
        };
        var other = new PureCSharpAgentEngine();
        other.RestoreHistory(valid);
        checks.Check(other.GetState().History!.SequenceEqual(valid), "恢复到新会话时，配对完整的历史保持原样");
    }

    private sealed class CompactionScriptClient : IPureModelClient
    {
        private int _toolRounds;
        private readonly int _roundsBeforeFinal;

        public CompactionScriptClient(int roundsBeforeFinal) => _roundsBeforeFinal = roundsBeforeFinal;

        public int Requests { get; private set; }
        public int SummaryCalls { get; private set; }
        public bool SawCompactedHistory { get; private set; }

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests++;
            var isCompaction =
                request.Messages.Any(m => m.Role == PureAgentRole.System &&
                                          m.Content.Contains("上下文压缩器", StringComparison.Ordinal)) ||
                (request.Messages.Count > 0 &&
                 request.Messages[^1].Role == PureAgentRole.User &&
                 request.Messages[^1].Content.Contains("[系统内部指令：上下文压缩]", StringComparison.Ordinal));
            if (isCompaction)
            {
                SummaryCalls++;
                return Task.FromResult(PureModelResponse.FromText("## 1. 用户目标\n继续"));
            }

            if (request.Messages.Any(m => m.Content.Contains("[上下文摘要", StringComparison.Ordinal)))
                SawCompactedHistory = true;

            if (_toolRounds++ < _roundsBeforeFinal)
            {
                return Task.FromResult(PureModelResponse.FromToolCalls(
                    new[] { new PureToolCall($"c{_toolRounds}", "run_command", "{\"command\":\"echo x\"}") }));
            }
            return Task.FromResult(PureModelResponse.FromText("完成"));
        }
    }

    private sealed class LargeOutputDispatcher : IPureToolDispatcher
    {
        public Task<PureToolResult> DispatchAsync(PureToolCall call,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(new PureToolResult(call.Id, true, new string('x', 20_000)));
    }

    private static async Task MidLoopCompactionAsync(Checks checks)
    {
        var client = new CompactionScriptClient(roundsBeforeFinal: 6);
        var engine = new PureCSharpAgentEngine(new LargeOutputDispatcher(), client)
        {
            // 故意给一个很小的真实窗口：字符兜底阈值 = 1000 * 3。
            ContextLengthResolver = (_, _) => Task.FromResult<long?>(1_000),
        };

        var result = await engine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "执行一个需要多轮工具的长任务。") },
            new[] { "run_command" }, "test-model"));

        checks.Equal(PureAgentTurnStatus.Completed, result.Status, "长任务在同一回合内完成");
        checks.Check(client.SummaryCalls >= 1, "回合内超过窗口时触发压缩，而不是等到回合结束");
        checks.Check(client.SawCompactedHistory, "压缩后的请求确实包含摘要消息");

        // 压缩发生在工具轮之间：保留窗口不能留下没有 tool_call 的孤立结果。
        var history = engine.GetState().History!.ToList();
        var before = history.Count;
        PureCSharpAgentEngine.RepairToolCallPairing(history);
        checks.Equal(before, history.Count, "回合内压缩后 tool_call 与 tool_result 仍完整配对");
    }

    private sealed class OverflowThenSucceedClient : IPureModelClient
    {
        private int _calls;
        public int Calls => _calls;
        public int SummaryCalls { get; private set; }

        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _calls++;
            var isCompaction =
                request.Messages.Any(m => m.Role == PureAgentRole.System &&
                                          m.Content.Contains("上下文压缩器", StringComparison.Ordinal)) ||
                (request.Messages.Count > 0 &&
                 request.Messages[^1].Role == PureAgentRole.User &&
                 request.Messages[^1].Content.Contains("[系统内部指令：上下文压缩]", StringComparison.Ordinal));
            if (isCompaction)
            {
                SummaryCalls++;
                return Task.FromResult(PureModelResponse.FromText("## 1. 用户目标\n继续"));
            }
            if (_calls == 1)
            {
                throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                    "maximum context length exceeded", 400, "context_length_exceeded");
            }
            return Task.FromResult(PureModelResponse.FromText("恢复后完成"));
        }
    }

    private static async Task ContextOverflowRecoveryAsync(Checks checks)
    {
        var client = new OverflowThenSucceedClient();
        var engine = new PureCSharpAgentEngine(modelClient: client);
        var history = new List<PureAgentMessage>
        {
            new(PureAgentRole.System, "你是编码 Agent。"),
            new(PureAgentRole.User, "这是一个很长的任务。"),
        };
        for (var i = 0; i < 8; i++)
            // Overflow recovery requires an actual reduction after summary/ledger insertion.
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, $"第 {i} 步输出。" + new string('x', 2_000)));
        engine.RestoreHistory(history);

        var result = await engine.RunTurnAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "继续") },
            Array.Empty<string>(), "test-model"));

        checks.Equal(PureAgentTurnStatus.Completed, result.Status, "上下文超限后可压缩恢复并继续");
        checks.Equal(1, client.SummaryCalls, "超限恢复只压缩一次");
        checks.Check(client.Calls >= 3, "超限错误后确实重试了模型请求");
    }

    private static OpenAiCompatibleModelClient ClientWith(
        Func<HttpRequestMessage, string, HttpResponseMessage> responder,
        out ScriptedHttpMessageHandler handler)
    {
        handler = new ScriptedHttpMessageHandler(responder);
        return new OpenAiCompatibleModelClient("http://unit.test/v1", "k", "m",
            new HttpClient(handler));
    }

    private static async Task NonStreamingRetryAsync(Checks checks)
    {
        var calls = 0;
        var client = ClientWith((_, _) =>
        {
            calls++;
            return calls < 3
                ? ScriptedHttpMessageHandler.JsonError(HttpStatusCode.InternalServerError,
                    "{\"error\":{\"message\":\"boom\"}}")
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]}",
                        Encoding.UTF8, "application/json")
                };
        }, out _);

        var response = await client.GenerateAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"));

        checks.Equal(3, calls, "5xx 在未产生副作用时按策略重试");
        checks.Equal("ok", response.Text, "重试成功后返回真实内容");
    }

    private static async Task StreamingRetryBeforeDeltaAsync(Checks checks)
    {
        var calls = 0;
        string? body = null;
        var client = ClientWith((_, requestBody) =>
        {
            calls++;
            body = requestBody;
            if (calls == 1)
                return ScriptedHttpMessageHandler.JsonError(HttpStatusCode.ServiceUnavailable,
                    "{\"error\":{\"message\":\"unavailable\"}}");
            var frame = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"OK\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(
                Sse.Utf8(frame + Sse.Done));
        }, out _);

        var deltas = new List<string>();
        var response = await client.GenerateStreamingAsync(new PureModelRequest(
                new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"),
            new ModelStreamCallbacks { OnTextDelta = delta => deltas.Add(delta) });

        checks.Equal(2, calls, "流式请求在首个增量前失败时可安全重试");
        checks.Equal("OK", response.Text, "流式重试后内容正确");
        checks.Check(deltas.Count == 1, "重试不会重复派发文本");
        checks.Check(body?.Contains("\"include_usage\":true", StringComparison.Ordinal) == true,
            "流式请求声明 include_usage，用量统计不靠猜");
    }

    /// <summary>先送出已缓冲的数据，随后模拟连接被重置。</summary>
    private sealed class ThrowingByteStream(byte[] first) : System.IO.Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_sent) throw new System.IO.IOException("connection reset by peer");
            _sent = true;
            first.AsMemory(0, Math.Min(first.Length, buffer.Length)).CopyTo(buffer);
            return ValueTask.FromResult(Math.Min(first.Length, buffer.Length));
        }

        public override void Flush() { }
        public override long Seek(long offset, System.IO.SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task MidStreamRestartAsync(Checks checks)
    {
        var calls = 0;
        var client = ClientWith((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                var first = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"PART\"}}]}\n\n";
                var content = new StreamContent(new ThrowingByteStream(Encoding.UTF8.GetBytes(first)));
                content.Headers.ContentType =
                    new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            var full = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"FULL\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(full + Sse.Done));
        }, out _);

        var deltas = new List<string>();
        var restarts = 0;
        var response = await client.GenerateStreamingAsync(new PureModelRequest(
                new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"),
            new ModelStreamCallbacks
            {
                OnTextDelta = delta => deltas.Add(delta),
                OnRestart = () => restarts++,
            });

        checks.Equal(2, calls, "流中断后重放同一请求");
        checks.Equal(1, restarts, "重放前通知 UI 丢弃半成品");
        checks.Equal("FULL", response.Text, "最终响应只包含重试后的完整内容");
        checks.Check(deltas.SequenceEqual(new[] { "PART", "FULL" }),
            "增量按“旧片段 → 重试片段”顺序派发，UI 可据此重置");
    }

    private static async Task StreamErrorRetryAsync(Checks checks)
    {
        var calls = 0;
        var client = ClientWith((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                var errorFrame =
                    "data: {\"error\":{\"message\":\"the reply broke off: ECONNRESET\"}}\n\n";
                return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(errorFrame));
            }
            var frame = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"OK\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(frame + Sse.Done));
        }, out _);

        var response = await client.GenerateStreamingAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"));

        checks.Equal(2, calls, "网关以 SSE error 帧报告上游断流时同样重试");
        checks.Equal("OK", response.Text, "SSE error 重试后返回真实内容");
    }

    private static async Task SseWrappedRateLimitRetryAsync(Checks checks)
    {
        // 1. 分类回归：网关在 HTTP 200 SSE error 帧里包装的 429 / Cloudflare 1015 / 5xx 必须正确归类，
        //    同时不能把含大数字（如 429502 tokens）的上下文超限误判为限流。
        using (var doc1015 = System.Text.Json.JsonDocument.Parse(
            "{\"message\":\"Krill: You are being rate-limited by the website owner's configuration. (HTTP 429, https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-1xxx-errors/error-1015/)\"}"))
        {
            var err = ModelClientErrorMapper.FromStreamError(doc1015.RootElement);
            checks.Equal(ModelClientErrorKind.RateLimited, err.Kind, "SSE 包装的 Cloudflare 1015 / HTTP 429 归类为 RateLimited");
            checks.Equal(429, err.StatusCode, "SSE 包装的 429 补全状态码 429");
            checks.Check(ModelRetryPolicy.IsRetryable(err) && ModelRetryPolicy.IsRateLimited(err),
                "Cloudflare 1015 识别为可重试限流");
        }
        using (var doc502 = System.Text.Json.JsonDocument.Parse("{\"message\":\"upstream HTTP 502 bad gateway\"}"))
        {
            var err = ModelClientErrorMapper.FromStreamError(doc502.RootElement);
            checks.Equal(ModelClientErrorKind.ServerError, err.Kind, "SSE 包装的 502 归类为 ServerError");
            checks.Equal(502, err.StatusCode, "SSE 包装的 502 保留推断状态码");
        }
        using (var docOverflow = System.Text.Json.JsonDocument.Parse(
            "{\"message\":\"This model's maximum context length is 200000 tokens. However, you requested 429502 tokens.\"}"))
        {
            var err = ModelClientErrorMapper.FromStreamError(docOverflow.RootElement);
            checks.Equal(ModelClientErrorKind.StreamError, err.Kind, "token 计数包含 429502 不误判为 RateLimited");
            checks.Check(!ModelRetryPolicy.IsRetryable(err), "上下文超限不走瞬时重试");
            checks.Check(NativeAgentLoop.IsContextOverflow(err), "上下文超限仍可触发自动压缩恢复");
        }

        // 2. 端到端流式重试：连续两次 SSE 429 走限流退避曲线（3s、8s）后恢复成功。
        var delays = new List<TimeSpan>();
        using var delayHook = ModelRetryPolicy.UseDelayOverrideForTesting((delay, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var calls = 0;
        var client = ClientWith((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                const string cf1015 =
                    "data: {\"error\":{\"message\":\"Krill: You are being rate-limited by the website owner's configuration. (HTTP 429, https://developers.cloudflare.com/support/troubleshooting/http-status-codes/cloudflare-1xxx-errors/error-1015/)\"}}\n\n";
                return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(cf1015));
            }
            if (calls == 2)
            {
                const string rl =
                    "data: {\"error\":{\"message\":\"rate limit exceeded\",\"type\":\"rate_limit_error\",\"code\":\"rate_limit_exceeded\"}}\n\n";
                return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(rl));
            }
            const string ok = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"recovered-1015\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(ok + Sse.Done));
        }, out _);

        var response = await client.GenerateStreamingAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"));
        checks.Equal(3, calls, "SSE 包装的 429 / Cloudflare 1015 自动重试并在第 3 次成功");
        checks.Equal("recovered-1015", response.Text, "限流重试后返回完整内容");
        checks.Equal(2, delays.Count, "记录 2 次限流退避");
        checks.Equal(TimeSpan.FromSeconds(3), delays[0], "限流第 1 次退避为 3s");
        checks.Equal(TimeSpan.FromSeconds(8), delays[1], "限流第 2 次退避为 8s");
        checks.Equal(TimeSpan.FromSeconds(20), ModelRetryPolicy.ComputeDelay(3, new ModelClientException(ModelClientErrorKind.RateLimited, "429")),
            "限流第 3 次退避为 20s");
        checks.Equal(TimeSpan.FromSeconds(40), ModelRetryPolicy.ComputeDelay(4, new ModelClientException(ModelClientErrorKind.RateLimited, "429")),
            "限流第 4 次退避为 40s（4 次重试跨度 71s，覆盖 60s 限流窗口）");

        // 3. 持续限流耗尽重试后不得降级到非流式通道（防止双倍撞限流或在纯流式端点掩盖 429）。
        var persistentCalls = 0;
        var sawNonStream = false;
        var rateLimitedClient = ClientWith((_, body) =>
        {
            persistentCalls++;
            if (body.Contains("\"stream\":false", StringComparison.Ordinal)) sawNonStream = true;
            const string cf1015 =
                "data: {\"error\":{\"message\":\"Krill: You are being rate-limited (HTTP 429, error-1015)\"}}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(cf1015));
        }, out _);
        var exhausted = await checks.CapturesAsync<ModelClientException>(() => rateLimitedClient.GenerateStreamingAsync(
            new PureModelRequest(new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m")));
        checks.Equal(ModelClientErrorKind.RateLimited, exhausted?.Kind, "持续 429 耗尽重试后保留 RateLimited 语义");
        checks.Equal(rateLimitedClient.MaxAttempts, persistentCalls, "持续 429 不再降级触发额外非流式请求");
        checks.Check(!sawNonStream, "持续 429 未发送 stream:false 降级请求");

        // 4. 上游排队背压（如 Qoder queued / try again in 60s）归类为 RateLimited 并解析 RetryAfter，
        //    同时严禁将余额/套餐耗尽误判为可重试限流；累计重试时间窗超限时及时止损交回协调器。
        using (var docQueue = System.Text.Json.JsonDocument.Parse(
            "{\"message\":\"Qoder queued the request for dfmodel (this plan's queue: p4); try again in 60s (the queue hasn't moved in 5 minutes with nothing ahead)\"}"))
        {
            var err = ModelClientErrorMapper.FromStreamError(docQueue.RootElement);
            checks.Equal(ModelClientErrorKind.RateLimited, err.Kind, "上游队列背压 + try again in 60s 归类为 RateLimited");
            checks.Equal(429, err.StatusCode, "上游队列背压补全状态码 429");
            checks.Equal(TimeSpan.FromSeconds(60), err.RetryAfter, "从错误文本提取 try again in 60s 到 RetryAfter");
            checks.Equal(TimeSpan.FromSeconds(60), ModelRetryPolicy.ComputeDelay(1, err), "存在文本 RetryAfter=60s 时首次退避尊重 60s");
            checks.Check(ModelRetryPolicy.IsRetryable(err) && ModelRetryPolicy.IsRateLimited(err), "队列背压可重试且计为限流");
        }
        using (var docBilling = System.Text.Json.JsonDocument.Parse(
            "{\"message\":\"Krill: balance billing is disabled for this key; redeem or upgrade a plan to continue\"}"))
        {
            var err = ModelClientErrorMapper.FromStreamError(docBilling.RootElement);
            checks.Equal(ModelClientErrorKind.StreamError, err.Kind, "套餐/余额耗尽不误判为 RateLimited");
            checks.Check(!ModelRetryPolicy.IsRetryable(err), "套餐/余额耗尽立即失败不空转重试");
        }
        checks.Check(ModelRetryPolicy.HasRetryBudget(TimeSpan.FromSeconds(423), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10)),
            "7 分钟首次慢队列失败后仍保留 1 次 60s 重试预算（483s <= 600s）");
        checks.Check(!ModelRetryPolicy.HasRetryBudget(TimeSpan.FromSeconds(840), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(10)),
            "二次慢队列失败累计超 10 分钟后停止重试交回上层");

        var queueCalls = 0;
        var queueClient = ClientWith((_, _) =>
        {
            queueCalls++;
            if (queueCalls == 1)
            {
                const string q =
                    "data: {\"error\":{\"message\":\"Qoder queued the request for dfmodel (this plan's queue: p4); try again in 60s\"}}\n\n";
                return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(q));
            }
            const string ok = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"queue-recovered\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(ok + Sse.Done));
        }, out _);
        var queueRecovered = await queueClient.GenerateStreamingAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"));
        checks.Equal(2, queueCalls, "SSE 上游队列背压自动重试一次后恢复");
        checks.Equal("queue-recovered", queueRecovered.Text, "队列背压重试后返回真实内容");

        var cappedCalls = 0;
        var cappedClient = ClientWith((_, _) =>
        {
            cappedCalls++;
            const string q =
                "data: {\"error\":{\"message\":\"Qoder queued the request for dfmodel; try again in 60s\"}}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(q));
        }, out _);
        cappedClient.MaxRetryWindow = TimeSpan.FromSeconds(30);
        var cappedErr = await checks.CapturesAsync<ModelClientException>(() => cappedClient.GenerateStreamingAsync(
            new PureModelRequest(new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m")));
        checks.Equal(ModelClientErrorKind.RateLimited, cappedErr?.Kind, "超出重试时间窗上限时保留 RateLimited 异常");
        checks.Equal(1, cappedCalls, "下一次退避（60s）已超 MaxRetryWindow（30s）时立即止损不盲等");

        // 5. HTTP 429 周期配额/账号额度耗尽（如 ChatGPT allowance reset / OpenAI insufficient_quota）立即快速失败，
        //    保留 RateLimited 诊断语义，不再盲目重放 5 次浪费数分钟。
        var allowanceCalls = 0;
        var allowanceClient = ClientWith((_, _) =>
        {
            allowanceCalls++;
            return ScriptedHttpMessageHandler.JsonError(HttpStatusCode.TooManyRequests,
                "{\"error\":{\"message\":\"ChatGPT: The usage limit has been reached (out of its allowance: not asked again before 23:46 UTC+8)\"}}");
        }, out _);
        var allowanceErr = await checks.CapturesAsync<ModelClientException>(() => allowanceClient.GenerateStreamingAsync(
            new PureModelRequest(new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m")));
        checks.Equal(ModelClientErrorKind.RateLimited, allowanceErr?.Kind, "周期配额耗尽 HTTP 429 保留 RateLimited 诊断分类");
        checks.Check(ModelRetryPolicy.IsQuotaOrAllowanceExhausted(allowanceErr), "周期配额耗尽被准确识别为 QuotaOrAllowanceExhausted");
        checks.Check(!ModelRetryPolicy.IsRetryable(allowanceErr!), "周期配额耗尽不走短窗高频重试");
        checks.Equal(1, allowanceCalls, "周期配额耗尽在第 1 次尝试即快速失败不空转重试");
    }

    private static async Task Proxy502BackoffNoDowngradeAfterDeliveryAndRetryingActivityAsync(Checks checks)
    {
        // 1. 5xx / 代理 TCP 断连走 2s -> 5s -> 12s -> 25s -> 45s 退避曲线（合计 89s，覆盖代理重连与网关 502 抖动）。
        var err502 = new ModelClientException(ModelClientErrorKind.ServerError, "HTTP 502 BadGateway: wsarecv forcibly closed", statusCode: 502);
        var errTcp = new ModelClientException(ModelClientErrorKind.Transport, "wsarecv: An existing connection was forcibly closed");
        checks.Equal(TimeSpan.FromSeconds(2), ModelRetryPolicy.ComputeDelay(1, err502), "502 第 1 次退避 2s");
        checks.Equal(TimeSpan.FromSeconds(5), ModelRetryPolicy.ComputeDelay(2, err502), "502 第 2 次退避 5s");
        checks.Equal(TimeSpan.FromSeconds(12), ModelRetryPolicy.ComputeDelay(3, err502), "502 第 3 次退避 12s");
        checks.Equal(TimeSpan.FromSeconds(25), ModelRetryPolicy.ComputeDelay(4, errTcp), "传输断连第 4 次退避 25s");
        checks.Equal(TimeSpan.FromSeconds(45), ModelRetryPolicy.ComputeDelay(5, errTcp), "传输断连第 5 次退避 45s（5 次合计 89s）");

        // 2. 流式已交付过增量后遇连续 502：只走 SSE 重试与 OnRetry，耗尽后绝不降级到 stream:false（避免长推理静默挂死）。
        var retryEvents = new List<(int Attempt, int Max, TimeSpan Delay)>();
        var calls = 0;
        var sawNonStream = false;
        var midStreamFailClient = ClientWith((_, body) =>
        {
            calls++;
            if (body.Contains("\"stream\":false", StringComparison.Ordinal)) sawNonStream = true;
            if (calls == 1)
            {
                var first = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"PART\"}}]}\n\n";
                var content = new StreamContent(new ThrowingByteStream(Encoding.UTF8.GetBytes(first)));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            return ScriptedHttpMessageHandler.JsonError(HttpStatusCode.BadGateway,
                "{\"error\":{\"message\":\"wsarecv: An existing connection was forcibly closed\"}}");
        }, out _);

        var exhausted = await checks.CapturesAsync<ModelClientException>(() => midStreamFailClient.GenerateStreamingAsync(
            new PureModelRequest(new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"),
            new ModelStreamCallbacks
            {
                OnRetry = (attempt, max, delay, _) => retryEvents.Add((attempt, max, delay)),
            }));
        checks.Equal(ModelClientErrorKind.ServerError, exhausted?.Kind, "流中交付后持续 502 保留 ServerError");
        checks.Equal(midStreamFailClient.MaxAttempts, calls, "已交付增量后耗尽 SSE 重试不再降级发 stream:false");
        checks.Check(!sawNonStream, "已交付增量后未发送 stream:false 降级请求");
        checks.Equal(midStreamFailClient.MaxAttempts - 1, retryEvents.Count, "每次重试均触发 OnRetry 回调");
        checks.Check(retryEvents.Select(e => e.Delay).SequenceEqual(new[]
            { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(12), TimeSpan.FromSeconds(25), TimeSpan.FromSeconds(45) }),
            "OnRetry 回调传递完整的 2s/5s/12s/25s/45s 退避序列");

        // 3. 会话层验证：流中未完整工具调用被断连后，UI 收到 SessionActivity.Retrying 与 Cancelled 工具状态，重试成功后平滑恢复 Running 并完成。
        var sessionCalls = 0;
        var sessionClient = ClientWith((_, _) =>
        {
            sessionCalls++;
            if (sessionCalls == 1)
            {
                var partialTool =
                    "data: {\"choices\":[{\"index\":0,\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_half\",\"type\":\"function\",\"function\":{\"name\":\"write_file\",\"arguments\":\"{\\\"path\\\":\\\"a.c\\\"\"}}]}}]}\n\n";
                var content = new StreamContent(new ThrowingByteStream(Encoding.UTF8.GetBytes(partialTool)));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            var ok = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"reconnected-ok\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(ok + Sse.Done));
        }, out _);

        await using var session = new NativeCSharpChatSession(sessionClient, null, maxIterations: 2);
        var activities = new List<SessionActivity>();
        var toolStatuses = new List<ToolCallStatus>();
        var settled = new TaskCompletionSource<SessionOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Event += (_, e) =>
        {
            if (e is SessionEvent.ActivityChanged a) activities.Add(a.Activity);
            else if (e is SessionEvent.ToolCallStatusChanged t) toolStatuses.Add(t.Status);
            else if (e is SessionEvent.TurnSettled s) settled.TrySetResult(s.Outcome);
        };
        await session.SendAsync("write file");
        var outcome = await settled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        checks.Equal(SessionOutcome.Completed, outcome, "流中工具断连经重试后会话正常完成");
        checks.Check(activities.Contains(SessionActivity.Retrying), "重试退避期间向 UI 派发 SessionActivity.Retrying");
        checks.Check(toolStatuses.Contains(ToolCallStatus.Cancelled), "流中断丢弃的未完整工具调用卡片标记为 Cancelled 而非滞留待执行");
    }

    private static async Task NonStreamingFallbackAsync(Checks checks)
    {
        var calls = 0;
        string? lastBody = null;
        var client = ClientWith((_, requestBody) =>
        {
            calls++;
            lastBody = requestBody;
            if (requestBody.Contains("\"stream\":true", StringComparison.Ordinal))
                return ScriptedHttpMessageHandler.JsonError(HttpStatusCode.BadGateway,
                    "{\"error\":{\"message\":\"upstream reset\"}}");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"fallback ok\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8, "application/json")
            };
        }, out _);

        var deltas = new List<string>();
        var response = await client.GenerateStreamingAsync(new PureModelRequest(
                new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"),
            new ModelStreamCallbacks { OnTextDelta = delta => deltas.Add(delta) });

        checks.Equal(6, client.MaxAttempts, "默认重试上限提升至 6 次（5 次退避重试）以覆盖长任务与代理断连恢复");
        checks.Equal(client.MaxAttempts + 1, calls, "SSE 连续失败后改用一次性通道，而不是把长任务判死");
        checks.Check(lastBody?.Contains("\"stream\":false", StringComparison.Ordinal) == true,
            "降级请求确实是非流式");
        checks.Equal("fallback ok", response.Text, "降级路径返回真实模型结果");
        checks.Check(deltas.SequenceEqual(new[] { "fallback ok" }),
            "降级结果整块回放给 UI，不伪造分片");
    }

    private static async Task RetryAfterAndHttp408RetryAsync(Checks checks)
    {
        var delays = new List<TimeSpan>();
        using var delayHook = ModelRetryPolicy.UseDelayOverrideForTesting((delay, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var calls = 0;
        var client = ClientWith((_, _) =>
        {
            calls++;
            if (calls == 1)
            {
                var limited = ScriptedHttpMessageHandler.JsonError(HttpStatusCode.TooManyRequests,
                    "{\"error\":{\"message\":\"rate limited\"}}");
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(12));
                return limited;
            }
            if (calls == 2)
            {
                var huge = ScriptedHttpMessageHandler.JsonError(HttpStatusCode.ServiceUnavailable,
                    "{\"error\":{\"message\":\"busy\"}}");
                huge.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(300));
                return huge;
            }
            if (calls == 3)
            {
                return ScriptedHttpMessageHandler.JsonError(HttpStatusCode.RequestTimeout,
                    "{\"error\":{\"message\":\"request timeout\"}}");
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"recovered\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8, "application/json")
            };
        }, out _);

        var response = await client.GenerateAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"));
        checks.Equal("recovered", response.Text, "429(Retry-After) + 503 + 408 连续瞬时故障可自动恢复");
        checks.Equal(4, calls, "3 次可重试故障后第 4 次成功");
        checks.Equal(3, delays.Count, "记录 3 次退避等待");
        checks.Equal(TimeSpan.FromSeconds(12), delays[0], "429 严格遵循 Retry-After 秒数");
        checks.Equal(TimeSpan.FromSeconds(60), delays[1], "超大 Retry-After 封顶在 60 秒");
        checks.Equal(TimeSpan.FromSeconds(2), delays[2], "无 Retry-After 的 408 回落到指数退避（第 3 次为 2s）");
    }

    private sealed class DelayingHandler(TimeSpan delay) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"late\"}}]}",
                    Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task HttpClientTimeoutIsRetryableAsync(Checks checks)
    {
        var http = new HttpClient(new DelayingHandler(TimeSpan.FromMilliseconds(400)))
        {
            Timeout = TimeSpan.FromMilliseconds(50),
        };
        var client = new OpenAiCompatibleModelClient("http://unit.test/v1", "k", "m", http)
        {
            MaxAttempts = 2,
        };

        var error = await checks.CapturesAsync<ModelClientException>(() =>
            client.GenerateAsync(new PureModelRequest(
                new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m")));

        checks.Check(error is not null && error.Kind == ModelClientErrorKind.Transport,
            "注入 HttpClient 的超时归类为可重试的传输失败，而不是用户取消");
    }

    private static async Task StreamUsageFallbackAsync(Checks checks)
    {
        var calls = 0;
        string? secondBody = null;
        var client = ClientWith((_, requestBody) =>
        {
            calls++;
            if (calls == 1)
            {
                checks.Check(requestBody.Contains("\"include_usage\":true", StringComparison.Ordinal),
                    "首次流式请求声明流式 usage");
                return ScriptedHttpMessageHandler.JsonError(HttpStatusCode.BadRequest,
                    "{\"error\":{\"message\":\"unknown field stream_options\"}}");
            }
            secondBody = requestBody;
            var frame = "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"OK\"}}]}\n\n";
            return ScriptedHttpMessageHandler.SseResponse(Sse.Utf8(frame + Sse.Done));
        }, out _);

        var response = await client.GenerateStreamingAsync(new PureModelRequest(
            new[] { new PureAgentMessage(PureAgentRole.User, "hi") }, Array.Empty<string>(), "m"));

        checks.Equal(2, calls, "网关拒绝 stream_options 时自动降级重试");
        checks.Check(secondBody?.Contains("stream_options", StringComparison.Ordinal) == false,
            "降级后请求不再携带 stream_options");
        checks.Equal("OK", response.Text, "降级后流式内容仍正常");
    }

    private static void ContextOverflowClassification(Checks checks)
    {
        checks.Check(NativeAgentLoop.IsContextOverflow(new ModelClientException(
                ModelClientErrorKind.InvalidRequest, "This model's maximum context length is 8192 tokens")),
            "识别 maximum context length 错误");
        checks.Check(NativeAgentLoop.IsContextOverflow(new ModelClientException(
                ModelClientErrorKind.InvalidRequest, "上下文长度超出限制")),
            "识别中文上下文超限错误");
        checks.Check(!NativeAgentLoop.IsContextOverflow(new ModelClientException(
                ModelClientErrorKind.InvalidRequest, "invalid tool schema")),
            "普通 400 不会被误判为上下文超限");
    }
}
