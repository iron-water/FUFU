using System.Diagnostics;
using Amadeus.Mind;
using Fumo.Kernel;
using Xunit;

namespace Amadeus.Mind.Tests;

public sealed class MemoryStoreTests
{
    [Fact]
    public void DeleteAndRebuildMemoryDb_ProducesIdenticalTables()
    {
        var dir = TestPaths.CreateTempDir("memory-store-rebuild");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var dbPath = Path.Combine(dir, "memory.db");
            var t0 = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.FromHours(8));
            var privatePlace = ChatPlaceRules.DefaultOwnerPlace;
            var groupPlace = new ChatPlace("tg:-1001", PlaceKind.Group, "研发群");

            var log = new KernelEventLog { CurrentGenerationOnly = true };
            log.Bind(logPath);
            log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.User, "我对海鲜过敏")) { Timestamp = t0 });
            log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.Assistant, "<say>记住了，不吃海鲜。</say>")) { Timestamp = t0.AddMinutes(1) });

            List<Thing> thingsBefore;
            List<ThingUse> usesBefore;
            List<(string Token, long ThingId)> tokensBefore;
            List<MemorySearchHit> entriesBefore;

            using (var store = new MemoryStore(dbPath))
            {
                store.SyncFromLog(log);

                var r1 = store.WriteThing(log, new ThingDraft(
                    "他对海鲜过敏，点菜要避开。", Weight.Pinned, 1, 2, privatePlace,
                    By: "owner", Timestamp: t0.AddMinutes(2)));
                Assert.True(r1.Success);

                var r2 = store.WriteThing(log, new ThingDraft(
                    "研发群讨论周五聚餐地点。", Weight.Normal, 1, 2, groupPlace,
                    Due: t0.AddDays(3), Refs: [r1.Thing!.Id], Timestamp: t0.AddMinutes(5)));
                Assert.True(r2.Success);

                var r3 = store.WriteThing(log, new ThingDraft(
                    "聚餐改到周六晚上。", Weight.Normal, 1, 2, groupPlace,
                    Replaces: r2.Thing!.Id, Refs: [r2.Thing.Id], Timestamp: t0.AddDays(1)));
                Assert.True(r3.Success);

                Assert.True(store.RecordUse(log, r1.Thing.Id, new DateOnly(2026, 6, 2), "said", t0.AddDays(1)));
                Assert.True(store.RecordUse(log, r3.Thing!.Id, new DateOnly(2026, 6, 3), "ref", t0.AddDays(2)));
                Assert.True(store.MarkThing(log, r3.Thing.Id, "due", due: t0.AddDays(5), timestamp: t0.AddDays(2)).Success);
                Assert.True(store.MarkThing(log, r3.Thing.Id, "fired", timestamp: t0.AddDays(5)).Success);

                thingsBefore = store.GetAllThings().ToList();
                usesBefore = store.GetAllUses().ToList();
                tokensBefore = store.GetAllThingTokens().ToList();
                entriesBefore = store.GetAllEntries().ToList();
            }

            // 删除数据库文件并重新打开同步
            File.Delete(dbPath);
            Assert.False(File.Exists(dbPath));

            var reopenedLog = new KernelEventLog { CurrentGenerationOnly = true };
            reopenedLog.Bind(logPath);
            using var rebuilt = new MemoryStore(dbPath);
            rebuilt.SyncFromLog(reopenedLog);

            var thingsAfter = rebuilt.GetAllThings().ToList();
            var usesAfter = rebuilt.GetAllUses().ToList();
            var tokensAfter = rebuilt.GetAllThingTokens().ToList();
            var entriesAfter = rebuilt.GetAllEntries().ToList();

            Assert.Equal(thingsBefore.Count, thingsAfter.Count);
            for (var i = 0; i < thingsBefore.Count; i++)
            {
                var a = thingsBefore[i];
                var b = thingsAfter[i];
                Assert.Equal(a.Id, b.Id);
                Assert.Equal(a.What, b.What);
                Assert.Equal(a.Weight, b.Weight);
                Assert.Equal(a.ByOwner, b.ByOwner);
                Assert.Equal(a.At, b.At);
                Assert.Equal(a.From, b.From);
                Assert.Equal(a.To, b.To);
                Assert.Equal(a.Place, b.Place);
                Assert.Equal(a.Due, b.Due);
                Assert.Equal(a.Fired, b.Fired);
                Assert.Equal(a.ReplacedBy, b.ReplacedBy);
                Assert.Equal(a.Refs, b.Refs);
            }

            Assert.Equal(usesBefore, usesAfter);
            Assert.Equal(tokensBefore, tokensAfter);
            Assert.Equal(entriesBefore.Select(e => (e.Sequence, e.Content, e.Spoken, e.Speaker)),
                         entriesAfter.Select(e => (e.Sequence, e.Content, e.Spoken, e.Speaker)));
        }
        finally { TestPaths.DeleteDir(dir); }
    }

    [Fact]
    public void PinnedCapOf20_Rejects21st_AndSucceedsWithInsteadReplacement()
    {
        var log = new KernelEventLog();
        using var store = new MemoryStore();
        var t0 = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.FromHours(8));

        var pinnedIds = new List<long>();
        for (var i = 1; i <= 20; i++)
        {
            var res = store.WriteThing(log, new ThingDraft(
                $"第 {i} 件必须记住的重要事情", Weight.Pinned, 1, 1, ChatPlaceRules.DefaultOwnerPlace,
                By: "self", Timestamp: t0.AddMinutes(i)));
            Assert.True(res.Success);
            pinnedIds.Add(res.Thing!.Id);
        }

        // 第 21 件直接钉住失败，且报错里列出已钉住清单
        var fail21 = store.WriteThing(log, new ThingDraft(
            "第 21 件钉住的事", Weight.Pinned, 1, 1, ChatPlaceRules.DefaultOwnerPlace,
            By: "self", Timestamp: t0.AddMinutes(21)));
        Assert.False(fail21.Success);
        Assert.Contains($"#{pinnedIds[0]}", fail21.Message);
        Assert.Equal(20, store.GetPinnedThings().Count);

        // 指定换下第 1 件，成功，总数仍为 20
        var swapped = store.WriteThing(log, new ThingDraft(
            "第 21 件钉住的事", Weight.Pinned, 1, 1, ChatPlaceRules.DefaultOwnerPlace,
            By: "self", InsteadOfPinId: pinnedIds[0], Timestamp: t0.AddMinutes(22)));
        Assert.True(swapped.Success);
        Assert.Equal(20, store.GetPinnedThings().Count);
        Assert.Equal(Weight.Normal, store.GetThing(pinnedIds[0])!.Weight);
        Assert.Equal(Weight.Pinned, store.GetThing(swapped.Thing!.Id)!.Weight);
    }

    [Fact]
    public void OwnerPinnedThing_CannotBeUnpinnedOrLetGoOrReplacedByHer_ButOwnerCan()
    {
        var log = new KernelEventLog();
        using var store = new MemoryStore();
        var t0 = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.FromHours(8));

        var ownerPinned = store.WriteThing(log, new ThingDraft(
            "绝不能透露家庭住址", Weight.Pinned, 1, 1, ChatPlaceRules.DefaultOwnerPlace,
            By: "owner", Timestamp: t0));
        Assert.True(ownerPinned.Success);
        var id = ownerPinned.Thing!.Id;
        Assert.True(ownerPinned.Thing.ByOwner);

        // 她尝试取下、放下、标成过时，全部失败
        Assert.False(store.MarkThing(log, id, "normal", by: "self").Success);
        Assert.False(store.MarkThing(log, id, "let_go", by: "self").Success);
        Assert.False(store.WriteThing(log, new ThingDraft(
            "其实可以随便说", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace,
            Replaces: id, By: "self")).Success);
        Assert.Equal(Weight.Pinned, store.GetThing(id)!.Weight);
        Assert.Null(store.GetThing(id)!.ReplacedBy);

        // 主人自己取下，成功
        var ownerUnpin = store.MarkThing(log, id, "normal", by: "owner");
        Assert.True(ownerUnpin.Success);
        Assert.Equal(Weight.Normal, store.GetThing(id)!.Weight);
        Assert.False(store.GetThing(id)!.ByOwner);
    }

    [Fact]
    public void RecordingUseThreeTimesOnSameDay_ProducesSingleRecord()
    {
        var log = new KernelEventLog();
        using var store = new MemoryStore();
        var t0 = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.FromHours(8));

        var thing = store.WriteThing(log, new ThingDraft(
            "膝盖下雨天会疼", Weight.Normal, 1, 1, ChatPlaceRules.DefaultOwnerPlace, Timestamp: t0)).Thing!;

        var day = new DateOnly(2026, 6, 5);
        Assert.True(store.RecordUse(log, thing.Id, day, "said", t0.AddDays(4)));
        Assert.False(store.RecordUse(log, thing.Id, day, "said", t0.AddDays(4).AddHours(1)));
        Assert.False(store.RecordUse(log, thing.Id, day, "ref", t0.AddDays(4).AddHours(2)));

        var uses = store.GetUses(thing.Id);
        Assert.Single(uses);
        Assert.Equal(day, uses[0].Day);
        Assert.Equal(1, log.Read().Count(e => e.Kind == MemoryStore.MemoryUseEventKind));
    }

    [Fact]
    public void OneYearSyntheticLogRebuild_StaysWellBelow500MbPeakMemory()
    {
        var dir = TestPaths.CreateTempDir("one-year-rebuild");
        try
        {
            var logPath = Path.Combine(dir, "events.jsonl");
            var dbPath = Path.Combine(dir, "memory.db");
            var start = new DateTimeOffset(2025, 12, 29, 8, 0, 0, TimeSpan.FromHours(8));

            // 用缓冲流直接写出覆盖一整年（365 天 × 每天 1 代 + 24 条原话 + 4 件记忆事，共 10,585 条带 Carry 偏移的真实 JSONL 日志）
            var jsonOptions = new System.Text.Json.JsonSerializerOptions
            {
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            };
            long seq = 0;
            long priorOffset = 0;
            long priorSequence = 1;
            using (var fs = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
            {
                void WriteEvent(KernelEvent ev)
                {
                    var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ev, jsonOptions);
                    fs.Write(bytes);
                    fs.WriteByte((byte)'\n');
                }

                for (var day = 0; day < 365; day++)
                {
                    var dayTime = start.AddDays(day);
                    var gen = day + 1;
                    var genOffset = fs.Position;
                    var genSeq = ++seq;
                    WriteEvent(new KernelEvent("generation")
                    {
                        Sequence = genSeq,
                        Generation = gen,
                        Timestamp = dayTime,
                        View = [new PureAgentMessage(PureAgentRole.System, "persona")],
                        Carry = new GenerationCarry(priorOffset, priorSequence),
                    });
                    priorOffset = genOffset;
                    priorSequence = genSeq;

                    for (var turn = 0; turn < 12; turn++)
                    {
                        var ts = dayTime.AddMinutes(turn * 10);
                        WriteEvent(new KernelEvent("message",
                            Message: new PureAgentMessage(PureAgentRole.User, $"第 {day} 天第 {turn} 轮讨论编译优化、键盘手感、咖啡豆烘焙与项目排期。"))
                        {
                            Sequence = ++seq,
                            Generation = gen,
                            Timestamp = ts,
                        });
                        WriteEvent(new KernelEvent("message",
                            Message: new PureAgentMessage(PureAgentRole.Assistant, $"<say>收到第 {day} 天第 {turn} 轮，我记着这件事。</say>"))
                        {
                            Sequence = ++seq,
                            Generation = gen,
                            Timestamp = ts.AddSeconds(5),
                        });
                    }

                    // 每天记下 4 件事（1 年 = 1460 件）
                    for (var m = 0; m < 4; m++)
                    {
                        var ts = dayTime.AddHours(12).AddMinutes(m);
                        var what = $"第 {day} 天的事件 {m}：记录了主题{day % 97}与进度。";
                        WriteEvent(new KernelEvent(MemoryStore.MemoryEventKind, Detail: what)
                        {
                            Sequence = ++seq,
                            Generation = gen,
                            Timestamp = ts,
                            Payload = System.Text.Json.JsonSerializer.SerializeToElement(new
                            {
                                what,
                                weight = "normal",
                                from = Math.Max(1, seq - 20),
                                to = seq,
                                place = new { id = "owner", kind = "private", name = "私聊" },
                                by = "self",
                            }),
                        });
                    }
                }
                fs.Flush();
            }

            Assert.True(seq > 10_000);

            var reopened = new KernelEventLog { CurrentGenerationOnly = true };
            reopened.Bind(logPath);
            Assert.Equal(seq, reopened.Count);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            var beforeBytes = GC.GetTotalMemory(forceFullCollection: true);

            using var store = new MemoryStore(dbPath);
            store.RebuildFromLog(reopened);

            var afterBytes = GC.GetTotalMemory(forceFullCollection: false);
            var workingSetMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            var managedDeltaMb = Math.Max(0, afterBytes - beforeBytes) / (1024.0 * 1024.0);

            Assert.Equal(365 * 4, store.ThingCount);
            Assert.Equal(365 * 24, store.EntryCount);
            Assert.True(managedDeltaMb < 200, $"Managed memory delta too high: {managedDeltaMb:F1} MB");
            Assert.True(workingSetMb < 500, $"Process working set exceeded 500 MB: {workingSetMb:F1} MB");
        }
        finally { TestPaths.DeleteDir(dir); }
    }
}
