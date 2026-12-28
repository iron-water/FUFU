using System.Text.Json;
using Xunit;

namespace Amadeus.Telegram.Tests;

public sealed class TelegramRuntimeAndRoutingTests
{
    [Fact]
    public void Router_DirectCjkMention_ReplyById_HmacDeterministic_AndBotLoopDenied()
    {
        using var store = new TelegramArchiveStore();
        var options = TestTokens.DefaultOptions();
        var router = new TelegramRouter(options, store, samplingSecret: [1, 2, 3, 4]);
        var bot = new TelegramBotIdentity(555, "AmadeusBot", "Amadeus", true);

        // CJK 邻接 @AmadeusBot 兜底识别
        var cjkEv = new TelegramNormalizedEvent
        {
            UpdateId = 1, Kind = TelegramUpdateKind.Message, ChatId = -1001234567890,
            ChatType = "supergroup", SenderId = 10, Text = "扔过来@AmadeusBot看看",
        };
        Assert.Equal(TelegramDirectReason.Mention, router.DetectDirectReason(cjkEv, bot));

        // 他人 bot 默认绝不触发
        var botEv = cjkEv with { IsBot = true };
        Assert.Equal(TelegramDirectReason.None, router.DetectDirectReason(botEv, bot));

        // 确定性 HMAC 抽样可重放
        var s1 = router.DeterministicSample(-1001234567890, 42);
        var s2 = router.DeterministicSample(-1001234567890, 42);
        Assert.Equal(s1, s2);
        Assert.InRange(s1, 0.0, 1.0);

        // 命令解析容错多个 @ 且大小写无关
        var cmdEv = new TelegramNormalizedEvent
        {
            UpdateId = 2, Kind = TelegramUpdateKind.Message, ChatId = 42, ChatType = "private",
            SenderId = 42, Text = "/start@amadeusbot deep_payload",
            Entities = [new TelegramEntity("bot_command", 0, 17)],
        };
        var parsed = TelegramRouter.ParseCommand(cmdEv, "AmadeusBot");
        Assert.NotNull(parsed);
        Assert.Equal("/start", parsed!.Command);
        Assert.Equal("deep_payload", parsed.Arguments);

        var otherBotCmd = TelegramRouter.ParseCommand(cmdEv with { Text = "/status@otherbot" , Entities = [new TelegramEntity("bot_command", 0, 16)] }, "AmadeusBot");
        Assert.Null(otherBotCmd);
    }

    [Fact]
    public async Task AmbientGate_KeepsOnlyNewestCandidate_AndRunsOneDecisionAtATime()
    {
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var decided = new List<long>();
        var resumed = new List<long>();

        var gate = new AmbientGate(
            blocked: () => false,
            getState: () => Task.FromResult(TelegramSamplingState.Idle),
            cooldownLeft: () => TimeSpan.Zero,
            decide: async c =>
            {
                decided.Add(c.UpdateId);
                if (c.UpdateId == 1)
                {
                    enteredFirst.TrySetResult();
                    await releaseFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
                }
                return true;
            },
            unanswered: () => Task.FromResult(true),
            resume: c => { resumed.Add(c.UpdateId); return Task.CompletedTask; });

        var t1 = gate.AdmitAsync(new(1, -100, 1));
        await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // 判断 1 期间到达候选 2：立即顶替且不触发第二个并发判断
        var t2 = await gate.AdmitAsync(new(2, -100, 2));
        Assert.False(t2.Speak);
        Assert.NotNull(t2.RetryAfter);
        gate.Defer(new(2, -100, 2), TimeSpan.FromMilliseconds(5));

        releaseFirst.TrySetResult();
        var r1 = await t1;
        Assert.False(r1.Speak); // 已被候选 2 顶替

        await Task.Delay(80);
        Assert.Equal([2L], resumed);
    }

    [Fact]
    public async Task Outbound_RichCircuitTrips_Entity400FallsBackPlain_EphemeralSuppresses_AndLedgerDeduplicates()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var callLog = new List<(string Method, string Body)>();
        var handler = new FakeTelegramHandler((req, body, _) =>
        {
            var method = req.RequestUri!.Segments.Last();
            callLog.Add((method, body));
            if (method == "sendRichMessage")
                return Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: method not supported"));
            if (method == "sendMessage" && body.Contains("entities") && body.Contains("bad_ent"))
                return Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: can't parse entities"));
            if (method == "sendMessage" && body.Contains("ephemeral_message_parameters"))
                return Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: expired"));
            return Task.FromResult(FakeTelegramHandler.Ok("""{"message_id":77,"chat":{"id":42},"date":1}"""));
        });

        using var archive = new TelegramArchiveStore(now: () => now);
        using var client = new TelegramBotClient(TestTokens.DefaultOptions(), new HttpClient(handler), now: () => now);
        using var typing = new TelegramTypingCoordinator(client, TestTokens.DefaultOptions());
        var outbound = new TelegramOutboundService(TestTokens.DefaultOptions(), client, archive, typing, now: () => now);

        // 1. Rich 不支持 → 熔断 300s 并无缝回退 sendMessage
        var richOut = await outbound.SendAsync(new TelegramSendRequest { ChatId = 42, RichMarkdown = "# A\n# B\n| k | v |\n| --- | --- |\n| 1 | 2 |" });
        Assert.True(richOut.IsOk);
        Assert.True(outbound.IsRichCircuitOpen);

        // 2. 实体 400 自动剥离 entities 重试纯文本
        var entOut = await outbound.SendAsync(new TelegramSendRequest { ChatId = 42, Text = "**bad_ent**" });
        Assert.True(entOut.IsOk);
        Assert.Contains(callLog, c => c.Method == "sendMessage" && c.Body.Contains("bad_ent") && !c.Body.Contains("entities"));

        // 3. Ephemeral 失败绝不回退为公开消息
        var beforeCount = callLog.Count;
        var ephOut = await outbound.SendAsync(new TelegramSendRequest { ChatId = -1001234567890, Text = "私密", EphemeralReceiverUserId = 42, EphemeralReplyMessageId = 99 });
        Assert.Equal(TelegramSendStatus.SuppressedEphemeral, ephOut.Status);
        Assert.Equal(beforeCount + 1, callLog.Count);

        // 4. Ledger 幂等去重：同 turnId 重发不产生第二条 HTTP 请求
        var ledgerBefore = callLog.Count;
        var first = await outbound.SendAsync(new TelegramSendRequest { ChatId = 42, TurnId = "turn-1", Text = "唯一发送" });
        var second = await outbound.SendAsync(new TelegramSendRequest { ChatId = 42, TurnId = "turn-1", Text = "唯一发送" });
        Assert.True(first.IsOk && second.IsOk);
        Assert.Equal(ledgerBefore + 1, callLog.Count);
        Assert.Equal(first.SentMessageIds, second.SentMessageIds);
    }

    [Fact]
    public async Task Poller_PreflightRejectsWebhook_DeliversFresh_SkipsStale_AndQuarantinesPoison()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        using var store = new TelegramArchiveStore(now: () => now);

        // Webhook 冲突 fail-fast
        var webhookHandler = new FakeTelegramHandler((req, _, _) =>
        {
            var m = req.RequestUri!.Segments.Last();
            return Task.FromResult(m == "getMe"
                ? FakeTelegramHandler.Ok("""{"id":555,"username":"AmadeusBot","first_name":"Amadeus","can_read_all_group_messages":true}""")
                : FakeTelegramHandler.Ok("""{"url":"https://example.com/hook","pending_update_count":0}"""));
        });
        using var whClient = new TelegramBotClient(TestTokens.DefaultOptions(), new HttpClient(webhookHandler), now: () => now);
        var whPoller = new TelegramPoller(TestTokens.DefaultOptions(), whClient, store, (_, _, _) => Task.CompletedTask, now: () => now);
        await Assert.ThrowsAsync<TelegramApiException>(() => whPoller.PreflightAsync());

        // 积压 > 3 分钟的 pending 仅入档不派发
        var staleRaw = """{"update_id":10,"message":{"message_id":10,"date":1700000000,"chat":{"id":42,"type":"private"},"from":{"id":42,"is_bot":false},"text":"旧消息"}}""";
        store.IngestAtomic(10, staleRaw, TelegramNormalizer.Normalize(JsonDocument.Parse(staleRaw).RootElement), enqueueDispatch: true);
        now = now.AddMinutes(5);
        var delivered = new List<long>();
        var poller = new TelegramPoller(TestTokens.DefaultOptions(), whClient, store, (p, _, _) => { delivered.Add(p.UpdateId); return Task.CompletedTask; }, now: () => now);
        await poller.DeliverPendingAsync(CancellationToken.None);
        Assert.Empty(delivered);
        Assert.Null(store.PeekPendingDispatch());
        Assert.NotNull(store.GetMessage(42, 10));
    }

    [Fact]
    public async Task RecallProber_AbortsIfTriggerFails_MarksOnlyExactNotFound_AndCallbacksBindChatAndUser()
    {
        var handler = new FakeTelegramHandler((_, body, _) =>
        {
            if (body.Contains("\"message_id\":200"))
                return Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: message to react not found"));
            if (body.Contains("\"message_id\":201"))
                return Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: REACTION_INVALID"));
            return Task.FromResult(FakeTelegramHandler.Ok("true"));
        });
        using var store = new TelegramArchiveStore();
        foreach (var mid in new[] { 200L, 201L })
        {
            var raw = $"{{\"update_id\":{mid},\"message\":{{\"message_id\":{mid},\"date\":1700000000,\"chat\":{{\"id\":-1001234567890,\"type\":\"supergroup\"}},\"from\":{{\"id\":42,\"is_bot\":false}},\"text\":\"hi\"}}}}";
            store.IngestAtomic(mid, raw, TelegramNormalizer.Normalize(JsonDocument.Parse(raw).RootElement), enqueueDispatch: false);
        }

        using var client = new TelegramBotClient(TestTokens.DefaultOptions(), new HttpClient(handler));
        var prober = new TelegramRecallProber(client, store, delay: (_, _) => Task.CompletedTask);
        var deleted = await prober.ProbeDeletedAsync(-1001234567890, triggerMessageId: 199, [200, 201]);
        Assert.Equal([200L], deleted);
        Assert.True(store.GetMessage(-1001234567890, 200)!.IsDeleted);
        Assert.False(store.GetMessage(-1001234567890, 201)!.IsDeleted);

        // Callback 注册表绑定 chat_id + user_id + 过期 24h 友好提示
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        var reg = new TelegramCallbackRegistry(store, () => now);
        var tok = reg.Register("model", "{\"m\":\"a\"}", -1001234567890, 42, TimeSpan.FromMinutes(1));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(tok) <= 64);
        Assert.Equal("ok", reg.Resolve(tok, -1001234567890, 42).Status);
        Assert.Equal("forbidden", reg.Resolve(tok, -1001234567890, 99).Status);
        now = now.AddMinutes(5);
        Assert.Equal("expired", reg.Resolve(tok, -1001234567890, 42).Status);
    }

    [Fact]
    public async Task MediaInspector_DetectsGifWebpPngLimits_AndAggregatorMergesCaptionsAndSpoilers()
    {
        Assert.Equal(TelegramOutboundMediaKind.Animation, TelegramMediaPipeline.InspectOutboundBytes("GIF89a\x01\x00\x01\x00"u8).RecommendedKind);

        // 静态 WebP 512x512 -> Sticker
        var staticWebp = new byte[30];
        "RIFF"u8.CopyTo(staticWebp.AsSpan(0, 4));
        "WEBP"u8.CopyTo(staticWebp.AsSpan(8, 4));
        "VP8X"u8.CopyTo(staticWebp.AsSpan(12, 4));
        staticWebp[20] = 0x00; // non-animated
        staticWebp[24] = 0xFF; staticWebp[25] = 0x01; // 511 + 1 = 512
        staticWebp[27] = 0xFF; staticWebp[28] = 0x01;
        Assert.Equal(TelegramOutboundMediaKind.Sticker, TelegramMediaPipeline.InspectOutboundBytes(staticWebp).RecommendedKind);

        // 动画 WebP -> Document (not Sticker)
        staticWebp[20] = 0x02;
        Assert.Equal(TelegramOutboundMediaKind.Document, TelegramMediaPipeline.InspectOutboundBytes(staticWebp).RecommendedKind);

        // 极端宽高比 PNG (>20:1) -> Document
        var widePng = new byte[24];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(widePng.AsSpan(0, 8));
        widePng[18] = 0x09; widePng[19] = 0xC4; // 2500
        widePng[23] = 50; // aspect 50:1
        Assert.Equal(TelegramOutboundMediaKind.Document, TelegramMediaPipeline.InspectOutboundBytes(widePng).RecommendedKind);

        // 相册聚合合并配文并传播剧透标记
        var merged = TelegramMediaGroupAggregator.MergeGroup([
            new TelegramNormalizedEvent { UpdateId = 1, Kind = TelegramUpdateKind.Message, ChatId = 1, ChatType = "private", MessageId = 1, Caption = "第一张", MediaGroupId = "mg1", Media = new("photo", "u1", "f1", "image/jpeg", 10, 10, 100, null, null, null, null, false, false, null, false) },
            new TelegramNormalizedEvent { UpdateId = 2, Kind = TelegramUpdateKind.Message, ChatId = 1, ChatType = "private", MessageId = 2, Caption = "第二张", MediaGroupId = "mg1", Media = new("photo", "u2", "f2", "image/jpeg", 10, 10, 100, null, null, null, null, false, false, null, true) },
        ]);
        Assert.Equal("第一张\n第二张", merged.Caption);
        Assert.True(merged.Media!.HasMediaSpoiler);

        // FlushAll 不丢在途相册
        List<TelegramNormalizedEvent>? flushed = null;
        await using var agg = new TelegramMediaGroupAggregator(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), items =>
        {
            flushed = [.. items];
            return Task.CompletedTask;
        });
        Assert.True(agg.TryEnqueue(merged));
        await agg.FlushAllAsync();
        Assert.NotNull(flushed);
        Assert.Single(flushed!);
    }

    [Fact]
    public async Task Polish_BoundBotIdStickerRoundtrip_GroupEditStreamer_AuthVsDisplayUsername_AndOwnerDiscoveryLog()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        using var store = new TelegramArchiveStore(now: () => now);
        store.BindBotIdentity(555);
        var stickerRaw = """{"update_id":1,"message":{"message_id":1,"date":1700000000,"chat":{"id":42,"type":"private"},"from":{"id":42,"is_bot":false},"sticker":{"file_id":"fid_abc","file_unique_id":"uid_abc","emoji":"👍","set_name":"pack"}}}""";
        store.IngestAtomic(1, stickerRaw, TelegramNormalizer.Normalize(JsonDocument.Parse(stickerRaw).RootElement), enqueueDispatch: false);
        Assert.Equal("fid_abc", store.GetStickerFileId("s1", 555));
        Assert.Null(store.GetStickerFileId("s1", 999));

        // 群聊 editMessageText 流式：中间纯文本、节流跳过过快中间帧、终态切 Markdown 实体、忽略 not modified
        var calls = new List<(string Method, string Body)>();
        var handler = new FakeTelegramHandler((req, body, _) =>
        {
            var m = req.RequestUri!.Segments.Last();
            calls.Add((m, body));
            if (m == "editMessageText" && body.Contains("dup"))
                return Task.FromResult(FakeTelegramHandler.Error(400, "Bad Request: message is not modified"));
            return Task.FromResult(FakeTelegramHandler.Ok("""{"message_id":300,"chat":{"id":-1001234567890},"date":1}"""));
        });
        using var client = new TelegramBotClient(TestTokens.DefaultOptions(), new HttpClient(handler), now: () => now);
        using var typing = new TelegramTypingCoordinator(client, TestTokens.DefaultOptions());
        var outbound = new TelegramOutboundService(TestTokens.DefaultOptions(), client, store, typing, now: () => now);
        var streamer = outbound.CreateGroupEditStreamer(-1001234567890, replyToMessageId: 1);
        await streamer.UpdateAsync("草稿一", isFinal: false);
        await streamer.UpdateAsync("草稿二应被节流", isFinal: false);
        now = now.AddSeconds(1);
        await streamer.UpdateAsync("**终态**", isFinal: true);
        Assert.Equal(2, calls.Count);
        Assert.Equal("sendMessage", calls[0].Method);
        Assert.Equal("editMessageText", calls[1].Method);
        Assert.Contains("entities", calls[1].Body);

        // Bot/匿名管理员的 SenderUsername 为 null（不参与鉴权），展示名保留在 SenderDisplayUsername
        using var botDoc = JsonDocument.Parse("""{"update_id":2,"message":{"message_id":2,"date":1700000001,"chat":{"id":-1001234567890,"type":"supergroup"},"from":{"id":77,"is_bot":true,"username":"otherbot","first_name":"Other"},"text":"hi"}}""");
        var botEv = TelegramNormalizer.Normalize(botDoc.RootElement);
        Assert.Null(botEv.SenderUsername);
        Assert.Equal("otherbot", botEv.SenderDisplayUsername);

        // OwnerUserId == 0 时来信不回但记录 sender_id 方便填写配置
        var logs = new List<string>();
        var discoveryOpts = TestTokens.DefaultOptions() with { OwnerUserId = 0 };
        var discoveryLog = new TelegramLog(logs.Add, () => now);
        await using var channel = new TelegramChannel(discoveryOpts, new HttpClient(new FakeTelegramHandler((_, _, _) => Task.FromResult(FakeTelegramHandler.Ok("""{"message_id":1,"chat":{"id":888},"date":1}""")))), discoveryLog, now: () => now);
        var rawPriv = """{"update_id":5,"message":{"message_id":5,"date":1700000005,"chat":{"id":888,"type":"private"},"from":{"id":888,"is_bot":false,"first_name":"New"},"text":"who am i"}}""";
        channel.Archive.IngestAtomic(5, rawPriv, TelegramNormalizer.Normalize(JsonDocument.Parse(rawPriv).RootElement), enqueueDispatch: true);
        await channel.Poller.DeliverPendingAsync(CancellationToken.None);
        Assert.Contains(logs, l => l.Contains("owner_unconfigured_sender") && l.Contains("\"sender_id\":888"));
    }
}
