using System.Net;
using System.Text.Json;
using Amadeus.Mind;
using Fumo.Kernel;
using Xunit;

namespace Amadeus.Host.Tests;

public sealed class HostAndTelegramPrivateTests
{
    private const string FakeBotToken = "123456789:ABCDEFghijKLMNopqrSTUVwxyz1234567";

    private static HostConfig CreateConfig(long ownerId = 42, long dailyLimit = 0) => new()
    {
        Owner = new OwnerConfig { Name = "他", TelegramId = ownerId },
        Mind = new MindModelConfig { Api = "anthropic-messages", BaseUrl = "https://example.invalid", Model = "fake-model", KeyEnv = "TEST_KEY" },
        Telegram = new TelegramHostConfig { TokenEnv = "TEST_TG_TOKEN", Groups = [] },
        DailyTokenLimit = dailyLimit,
    };

    private static JsonElement MakePrivateUpdate(long updateId, long chatId, long senderId, long messageId, string text, long dateUnix = 1798500000) =>
        JsonSerializer.SerializeToElement(new
        {
            update_id = updateId,
            message = new
            {
                message_id = messageId,
                date = dateUnix,
                chat = new { id = chatId, type = "private" },
                from = new { id = senderId, is_bot = false, first_name = "Alice" },
                text,
            },
        });

    [Fact]
    public async Task CrashAfterArchiveBeforeOffsetAdvance_NeitherDropsNorDuplicates()
    {
        var dir = HostTestPaths.CreateTempDir("crash-offset");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var logs = new List<string>();
            var observer = new HostObserver(logs.Add);
            var update = MakePrivateUpdate(100, chatId: 42, senderId: 42, messageId: 7, text: "早安");

            // 第一次运行：写完 archive.db，在推进 offset 之前模拟进程崩溃
            using (var inbox1 = new HostInboxStore(layout.ArchiveDbPath))
            using (var http = new HttpClient(new FakeTelegramHttpHandler((_, _, _) => FakeTelegramHttpHandler.JsonOk(new { }))))
            {
                await using var tg1 = new TelegramChatChannel(
                    config, inbox1, observer, clock, httpClient: http, envReader: _ => FakeBotToken);
                tg1.OnAfterArchiveBeforeOffsetAdvance = _ => throw new InvalidOperationException("simulated crash before offset advance");

                await Assert.ThrowsAsync<InvalidOperationException>(() => tg1.ProcessUpdateAsync(update, CancellationToken.None));
                Assert.Equal(0, inbox1.GetPollOffset());
                Assert.Equal(1, inbox1.Count(unreadOnly: true));
            }

            // 第二次重启：Telegram 重新投递同一条 update_id=100（因为 offset 没推进）
            using (var inbox2 = new HostInboxStore(layout.ArchiveDbPath))
            using (var http2 = new HttpClient(new FakeTelegramHttpHandler((method, _, _) => method switch
            {
                "sendMessage" => FakeTelegramHttpHandler.JsonOk(new { message_id = 900, date = 1798500001, chat = new { id = 42, type = "private" }, text = "早" }),
                _ => FakeTelegramHttpHandler.JsonOk(new { id = 123456789, username = "amadeus_bot", first_name = "Amadeus", can_read_all_group_messages = true }),
            })))
            {
                await using var tg2 = new TelegramChatChannel(
                    config, inbox2, observer, clock, httpClient: http2, envReader: _ => FakeBotToken);

                // 重投同一个 update：不重复入库，不重复吐出，但正常推进 offset
                var duplicate = await tg2.ProcessUpdateAsync(update, CancellationToken.None);
                Assert.Null(duplicate);
                Assert.Equal(101, inbox2.GetPollOffset());
                Assert.Equal(1, inbox2.Count(unreadOnly: true));

                // 宿主启动对账：把未读的 1 条补跑完，只调 1 次模型并标已读
                var model = new ScriptedModelClient((_, _, _) =>
                    Task.FromResult(new PureModelResponse("<say>早啊。</say>", [], "stop")));
                await using var host = new AmadeusHostRuntime(layout, config, model, tg2, inbox2, observer, clock);
                var recovered = await host.ReconcileOnStartupAsync();
                Assert.Equal(1, recovered);
                Assert.Single(model.Requests);
                Assert.Equal(0, inbox2.Count(unreadOnly: true));
            }
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task ThreeRapidPrivateMessages_CoalesceIntoSingleTurn()
    {
        var dir = HostTestPaths.CreateTempDir("debounce");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var logs = new List<string>();
            var observer = new HostObserver(logs.Add);
            var turnDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var model = new ScriptedModelClient((req, _, _) =>
            {
                turnDone.TrySetResult();
                return Task.FromResult(new PureModelResponse("<say>收到三句了。</say>", [], "stop"));
            });

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, observer, clock);

            var place = config.BuildOwnerPlace();
            var l1 = new ChatLine("tg:42:1", place, "42", "他", true, true, "第一句", clock.Now, null);
            var l2 = new ChatLine("tg:42:2", place, "42", "他", true, true, "第二句", clock.Now.AddMilliseconds(500), null);
            var l3 = new ChatLine("tg:42:3", place, "42", "他", true, true, "第三句", clock.Now.AddSeconds(1), null);

            using var runCts = new CancellationTokenSource();
            var runTask = host.RunAsync(runCts.Token);
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(3));

            inbox.ArchiveIncoming(l1, 1);
            await host.EnqueueIncomingLineAsync(l1);
            await clock.WaitForDelayAtMostAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromMilliseconds(500));
            inbox.ArchiveIncoming(l2, 2);
            await host.EnqueueIncomingLineAsync(l2);
            clock.Advance(TimeSpan.FromMilliseconds(500));
            inbox.ArchiveIncoming(l3, 3);
            await host.EnqueueIncomingLineAsync(l3);

            // 推进 2 秒静默窗口，触发单轮合并
            await clock.WaitForDelayAtMostAsync(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(2.1));
            await turnDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            runCts.Cancel();
            await runTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Single(model.Requests);
            var userText = model.Requests[0].Messages.Last(m => m.Role == PureAgentRole.User && !PromptSectionEngine.IsKernelNote(m)).Content;
            Assert.Contains("第一句", userText);
            Assert.Contains("第二句", userText);
            Assert.Contains("第三句", userText);
            Assert.Single(channel.Sent);
            Assert.Equal("收到三句了。", channel.Sent[0].Text);
            Assert.Equal(0, inbox.Count(unreadOnly: true));
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task StrangerPrivateMessageAndUnconfiguredOwner_TriggerZeroModelCalls()
    {
        var dir = HostTestPaths.CreateTempDir("stranger");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var logs = new List<string>();
            var observer = new HostObserver(logs.Add);

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            using var http = new HttpClient(new FakeTelegramHttpHandler((_, _, _) => FakeTelegramHttpHandler.JsonOk(new { })));

            // 1. ownerId = 42 时，陌生人 999 发私聊不吐出、不触发模型
            var configured = CreateConfig(ownerId: 42);
            await using (var tg = new TelegramChatChannel(configured, inbox, observer, clock, httpClient: http, envReader: _ => FakeBotToken))
            {
                var line = await tg.ProcessUpdateAsync(MakePrivateUpdate(1, 999, 999, 1, "我是陌生人"), CancellationToken.None);
                Assert.Null(line);
                Assert.Equal(0, inbox.Count(unreadOnly: true));
            }

            // 2. ownerId = 0 时，谁都不回，只在控制台打印数字 ID
            var unconfigured = CreateConfig(ownerId: 0);
            await using (var tgZero = new TelegramChatChannel(unconfigured, inbox, observer, clock, httpClient: http, envReader: _ => FakeBotToken))
            {
                var line = await tgZero.ProcessUpdateAsync(MakePrivateUpdate(2, 777888, 777888, 2, "是我"), CancellationToken.None);
                Assert.Null(line);
                Assert.Equal(0, inbox.Count(unreadOnly: true));
                Assert.Contains(logs, l => l.Contains("777888", StringComparison.Ordinal));
            }
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task TelegramTokenNeverAppearsInLogsOrErrors_And429HonorsRetryAfter()
    {
        var dir = HostTestPaths.CreateTempDir("retry-429");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var logs = new List<string>();
            var observer = new HostObserver(logs.Add);

            var sendAttempt = 0;
            var handler = new FakeTelegramHttpHandler((method, _, _) =>
            {
                if (method != "sendMessage")
                    return FakeTelegramHttpHandler.JsonOk(new { });
                sendAttempt++;
                if (sendAttempt == 1)
                    return FakeTelegramHttpHandler.JsonError(HttpStatusCode.TooManyRequests, 429, "Too Many Requests: retry after 7", retryAfter: 7);
                if (sendAttempt == 2)
                    return FakeTelegramHttpHandler.JsonError(HttpStatusCode.BadGateway, 502, $"gateway failure at https://api.telegram.org/bot{FakeBotToken}/sendMessage");
                return FakeTelegramHttpHandler.JsonOk(new { message_id = 501, date = 1798500010, chat = new { id = 42, type = "private" }, text = "重试后发出" });
            });

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            using var http = new HttpClient(handler);
            await using var tg = new TelegramChatChannel(config, inbox, observer, clock, httpClient: http, envReader: _ => FakeBotToken);

            // 启动发送并在后台推进虚拟时钟（429 等 7s，502 等 2s）
            var sendTask = tg.SendAsync(config.BuildOwnerPlace(), "重试后发出", null, CancellationToken.None);
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(3));
            clock.Advance(TimeSpan.FromSeconds(7));
            await clock.WaitForPendingDelayAsync(TimeSpan.FromSeconds(3));
            clock.Advance(TimeSpan.FromSeconds(5));
            await sendTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(3, sendAttempt);
            Assert.Contains(clock.RecordedDelays, d => d == TimeSpan.FromSeconds(7));

            // 全部失败（4 次 503，超出 3 次重试）：异常与日志里绝不含令牌
            var failHandler = new FakeTelegramHttpHandler((_, _, _) =>
                FakeTelegramHttpHandler.JsonError(HttpStatusCode.ServiceUnavailable, 503, $"upstream https://api.telegram.org/bot{FakeBotToken}/sendMessage down"));
            using var failHttp = new HttpClient(failHandler);
            var clock2 = new VirtualHostClock(clock.Now);
            await using var tgFail = new TelegramChatChannel(config, inbox, observer, clock2, httpClient: failHttp, envReader: _ => FakeBotToken);

            var failingTask = tgFail.SendAsync(config.BuildOwnerPlace(), "发不出去", null, CancellationToken.None);
            for (var i = 0; i < 3; i++)
            {
                await clock2.WaitForPendingDelayAsync(TimeSpan.FromSeconds(3));
                clock2.Advance(TimeSpan.FromSeconds(10));
            }
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => failingTask.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.DoesNotContain(FakeBotToken, ex.Message, StringComparison.Ordinal);
            Assert.All(logs, line => Assert.DoesNotContain(FakeBotToken, line, StringComparison.Ordinal));
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task TypingStartsOnlyOnFirstSay_AndSilentTurnShowsNoTyping()
    {
        var dir = HostTestPaths.CreateTempDir("typing");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var turnIndex = 0;

            var model = new ScriptedModelClient(async (_, stream, ct) =>
            {
                turnIndex++;
                if (turnIndex == 1)
                {
                    // 第一轮只思考不说话
                    stream?.OnTextDelta?.Invoke("先想想，不说话。");
                    return new PureModelResponse("先想想，不说话。", [], "stop");
                }

                // 第二轮流式吐出 <say>
                stream?.OnTextDelta?.Invoke("想好了");
                stream?.OnTextDelta?.Invoke("<say>第一句");
                await Task.Yield();
                stream?.OnTextDelta?.Invoke("结束</say>");
                return new PureModelResponse("想好了<say>第一句结束</say>", [], "stop");
            });

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, new HostObserver(_ => { }), clock);
            var place = config.BuildOwnerPlace();

            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:1", place, "42", "他", true, true, "嗯？", clock.Now, null)], null, CancellationToken.None);
            Assert.Empty(channel.Typings);
            Assert.Empty(channel.Sent);

            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:2", place, "42", "他", true, true, "说话呀", clock.Now.AddSeconds(5), null)], null, CancellationToken.None);
            Assert.NotEmpty(channel.Typings);
            Assert.Single(channel.Sent);
            Assert.Equal("第一句结束", channel.Sent[0].Text);
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task OwnerHostCommands_StatusAndSwitch_DoNotEnterMindLog()
    {
        var dir = HostTestPaths.CreateTempDir("commands");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(new PureModelResponse("<say>好。</say>", [], "stop")));

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, new HostObserver(_ => { }), clock);
            var place = config.BuildOwnerPlace();

            var countBefore = host.Mind.Events.Count;
            var statusLine = new ChatLine("tg:42:10", place, "42", "他", true, true, "/status", clock.Now, null);
            inbox.ArchiveIncoming(statusLine, 10);

            var handled = await host.TryHandleOwnerCommandAsync(statusLine);
            Assert.True(handled);
            Assert.Equal(countBefore, host.Mind.Events.Count);
            Assert.Single(channel.Sent);
            Assert.Contains("第 1 代", channel.Sent[0].Text);
            Assert.Equal(0, inbox.Count(unreadOnly: true));

            // 聊一轮后手动 /switch
            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:11", place, "42", "他", true, true, "聊聊", clock.Now.AddMinutes(1), null)], null, CancellationToken.None);
            var switchLine = new ChatLine("tg:42:12", place, "42", "他", true, true, "/switch", clock.Now.AddMinutes(2), null);
            inbox.ArchiveIncoming(switchLine, 12);
            var switchHandled = await host.TryHandleOwnerCommandAsync(switchLine);
            Assert.True(switchHandled);
            Assert.True(host.Mind.Events.CurrentGeneration >= 2);
            // /switch 文本本身绝不作为用户消息进日志
            var allEvents = host.Mind.Events.ReadRange(1, host.Mind.Events.Count);
            Assert.DoesNotContain(allEvents, e => e.Message?.Content?.Contains("/switch", StringComparison.Ordinal) == true);
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task OwnerMemoryCommands_PinsRecentPinUnpinForget_WorkAndNotifyHer()
    {
        var dir = HostTestPaths.CreateTempDir("owner-mem-cmds");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(new PureModelResponse("<say>好。</say>", [], "stop")));

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, new HostObserver(_ => { }), clock);
            var place = config.BuildOwnerPlace();

            // /pin 新建一条主人钉住的事
            Assert.True(await host.TryHandleOwnerCommandAsync(new ChatLine("tg:42:1", place, "42", "他", true, true, "/pin 他对花生过敏", clock.Now, null)));
            var pinned = Assert.Single(host.Mind.Memory.GetPinnedThings());
            Assert.True(pinned.ByOwner);
            Assert.Equal("他对花生过敏", pinned.What);

            // /pins 和 /recent 返回可读清单
            Assert.True(await host.TryHandleOwnerCommandAsync(new ChatLine("tg:42:2", place, "42", "他", true, true, "/pins", clock.Now, null)));
            Assert.Contains("他对花生过敏", channel.Sent[^1].Text);
            Assert.True(await host.TryHandleOwnerCommandAsync(new ChatLine("tg:42:3", place, "42", "他", true, true, "/recent", clock.Now, null)));
            Assert.Contains($"#{pinned.Id}", channel.Sent[^1].Text);

            // /unpin + /forget（放下但不删除）
            Assert.True(await host.TryHandleOwnerCommandAsync(new ChatLine("tg:42:4", place, "42", "他", true, true, $"/unpin {pinned.Id}", clock.Now, null)));
            Assert.Empty(host.Mind.Memory.GetPinnedThings());
            Assert.True(await host.TryHandleOwnerCommandAsync(new ChatLine("tg:42:5", place, "42", "他", true, true, $"/forget {pinned.Id}", clock.Now, null)));
            var afterForget = host.Mind.Memory.GetThing(pinned.Id);
            Assert.NotNull(afterForget);
            Assert.Equal(Weight.LetGo, afterForget!.Weight);

            // 下一轮开头要告诉她刚才钉住和放下了什么
            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:6", place, "42", "他", true, true, "继续聊", clock.Now.AddMinutes(1), null)], null, CancellationToken.None);
            var notes = model.Requests[0].Messages.Where(PromptSectionEngine.IsKernelNote).Select(m => m.Content).ToArray();
            Assert.Contains(notes, n => n.Contains("主人刚刚钉住了一件事", StringComparison.Ordinal));
            Assert.Contains(notes, n => n.Contains("主人刚刚让你放下了一件事", StringComparison.Ordinal));
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task IncompleteImBatch_IsRecoveredOnRestart_AndSingleInstanceLockBlocksSecondProcess()
    {
        var dir = HostTestPaths.CreateTempDir("batch-recovery");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            using var firstLock = layout.AcquireInstanceLock();
            Assert.Throws<InvalidOperationException>(() => layout.AcquireInstanceLock());

            // 确认宿主从未创建 persona.md
            Assert.False(File.Exists(layout.PersonaFilePath));

            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var place = config.BuildOwnerPlace();
            var line = new ChatLine("tg:42:50", place, "42", "他", true, true, "这轮跑到一半崩了", clock.Now, null);

            // 模拟：已入 archive.db、已写 im-batch 事件，但还没写 im-batch-done 就崩溃了
            using (var inbox1 = new HostInboxStore(layout.ArchiveDbPath))
            {
                inbox1.ArchiveIncoming(line, 50);
                var log = new KernelEventLog();
                log.Bind(layout.EventLogPath);
                log.Append(new KernelEvent(AmadeusHostRuntime.ImBatchEventKind, Detail: "owner:1")
                {
                    Payload = JsonSerializer.SerializeToElement(new { batchId = "b-crash", placeId = "owner", ids = new[] { line.Id } }),
                });
            }

            // 重启对账：未完成批次被补跑，且完成后不会再重复
            using var inbox2 = new HostInboxStore(layout.ArchiveDbPath);
            var model = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(new PureModelResponse("<say>补回来了。</say>", [], "stop")));
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox2, new HostObserver(_ => { }), clock);

            var recovered = await host.ReconcileOnStartupAsync();
            Assert.Equal(1, recovered);
            Assert.Single(model.Requests);
            Assert.Single(channel.Sent);
            Assert.Equal(0, inbox2.Count(unreadOnly: true));

            // 再次重启对账：应为 0（已完成批次不再补跑）
            var secondPass = await host.ReconcileOnStartupAsync();
            Assert.Equal(0, secondPass);
            Assert.Single(model.Requests);
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task DailyTokenLimit_SuppressesAutonomousWake_WhileOwnerPrivateStillWorks()
    {
        var dir = HostTestPaths.CreateTempDir("token-limit");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42, dailyLimit: 100);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(new PureModelResponse("<say>收到。</say>", [], "stop", new PureUsage(80, 40))));

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, new HostObserver(_ => { }), clock);
            var place = config.BuildOwnerPlace();

            Assert.False(host.IsDailyLimitReached);
            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:1", place, "42", "他", true, true, "第一句", clock.Now, null)], null, CancellationToken.None);
            Assert.True(host.IsDailyLimitReached);
            Assert.Equal(120, host.DailyTokensUsed);

            // 超额后，主人私聊依然照常回复
            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:2", place, "42", "他", true, true, "超额后的私聊", clock.Now.AddMinutes(1), null)], null, CancellationToken.None);
            Assert.Equal(2, model.Requests.Count);
            Assert.Equal(2, channel.Sent.Count);
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }

    [Fact]
    public async Task SendFailureAfterRetries_NotifiesHerOnNextTurn()
    {
        var dir = HostTestPaths.CreateTempDir("send-fail-notice");
        try
        {
            var layout = new HostLayout(dir);
            layout.EnsureRuntimeDirectories();
            var config = CreateConfig(ownerId: 42);
            var clock = new VirtualHostClock(new DateTimeOffset(2026, 12, 29, 10, 0, 0, TimeSpan.FromHours(8)));
            var model = new ScriptedModelClient((_, _, _) =>
                Task.FromResult(new PureModelResponse("<say>刚才那句重要的话</say>", [], "stop")));

            using var inbox = new HostInboxStore(layout.ArchiveDbPath);
            await using var channel = new FakeChatChannel();
            var failFirst = true;
            channel.SendOverride = (_, _, _) =>
            {
                if (failFirst)
                {
                    failFirst = false;
                    throw new InvalidOperationException("模拟发送最终失败");
                }
                return Task.CompletedTask;
            };

            await using var host = new AmadeusHostRuntime(layout, config, model, channel, inbox, new HostObserver(_ => { }), clock);
            var place = config.BuildOwnerPlace();

            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:1", place, "42", "他", true, true, "听到了吗", clock.Now, null)], null, CancellationToken.None);
            await host.ExecuteOwnerPrivateBatchAsync([new ChatLine("tg:42:2", place, "42", "他", true, true, "怎么没回", clock.Now.AddSeconds(10), null)], null, CancellationToken.None);

            var secondReqNotes = model.Requests[1].Messages
                .Where(m => m.Role == PureAgentRole.User && PromptSectionEngine.IsKernelNote(m))
                .Select(m => m.Content)
                .ToArray();
            Assert.Contains(secondReqNotes, n => n.Contains("没发出去", StringComparison.Ordinal) && n.Contains("刚才那句重要的话", StringComparison.Ordinal));
        }
        finally { HostTestPaths.DeleteDir(dir); }
    }
}
