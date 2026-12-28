using System.Text.Json;
using Xunit;

namespace Amadeus.Telegram.Tests;

public sealed class TelegramNormalizationAndArchiveTests
{
    [Fact]
    public void Normalizer_HandlesAnonymousAdmin_AnimationBeforeDoc_ForumTopicRoot_QuoteRichTexts_AndExternalReply()
    {
        // 1. 匿名管理员：from.is_bot=true (GroupAnonymousBot 1087968824) 但有 sender_chat == chat.id -> IsBot=false, IsPrivate=false
        using var anonDoc = JsonDocument.Parse("""
            {"update_id":1,"message":{"message_id":10,"date":1700000000,"chat":{"id":-1001234567890,"type":"supergroup","is_forum":true},
            "from":{"id":1087968824,"is_bot":true,"first_name":"Group"},"sender_chat":{"id":-1001234567890,"type":"supergroup","title":"调试群"},
            "is_topic_message":true,"message_thread_id":55,
            "reply_to_message":{"message_id":55,"forum_topic_created":{"name":"开发"}},
            "animation":{"file_id":"a1","file_unique_id":"au1","width":320,"height":240,"mime_type":"video/mp4"},
            "document":{"file_id":"d1","file_unique_id":"du1","file_name":"anim.mp4"},
            "caption":"动图说明"}}
            """);
        var anon = TelegramNormalizer.Normalize(anonDoc.RootElement);
        Assert.False(anon.IsBot);
        Assert.False(anon.IsPrivate);
        Assert.True(anon.IsAnonymousAdmin);
        Assert.True(anon.IsTopicMessage);
        Assert.Equal(55, anon.ThreadId);
        Assert.True(anon.Reply!.IsForumTopicRootSuppressed);
        Assert.Equal("animation", anon.Media!.Kind);

        // 2. General topic (is_forum && thread_id=1) -> ThreadId=null, IsTopicMessage=false
        using var genDoc = JsonDocument.Parse("""
            {"update_id":2,"message":{"message_id":11,"date":1700000001,"chat":{"id":-1001234567890,"type":"supergroup","is_forum":true},
            "from":{"id":42,"is_bot":false,"first_name":"他"},"is_topic_message":true,"message_thread_id":1,"text":"general"}}
            """);
        var gen = TelegramNormalizer.Normalize(genDoc.RootElement);
        Assert.Null(gen.ThreadId);
        Assert.False(gen.IsTopicMessage);

        // 3. Bot API 10.5 quote.rich_texts[]（quote.text 为空）+ external_reply 隔离前缀
        using var quoteDoc = JsonDocument.Parse("""
            {"update_id":3,"message":{"message_id":12,"date":1700000002,"chat":{"id":42,"type":"private"},
            "from":{"id":42,"is_bot":false,"first_name":"他"},"text":"看这句",
            "external_reply":{"chat":{"id":-100999,"type":"supergroup"},"message_id":7,"origin":{"type":"hidden_user","sender_user_name":"路人甲","date":1699999999}},
            "quote":{"text":"","rich_texts":[{"type":"bold","text":"重点片段"}]}}}
            """);
        var qev = TelegramNormalizer.Normalize(quoteDoc.RootElement);
        Assert.Equal("external:-100999:7", qev.Reply!.ExternalKey);
        Assert.Equal("重点片段", qev.QuoteText);
    }

    [Fact]
    public void RichProjector_ProjectsBlocksWithCheckboxesTablesAndBounds()
    {
        using var doc = JsonDocument.Parse("""
            {"blocks":[
              {"type":"heading","text":"标题"},
              {"type":"list","items":[{"label":"1.","has_checkbox":true,"is_checked":true,"blocks":[{"type":"paragraph","text":"完成项"}]}]},
              {"type":"table","cells":[[{"text":"A"},{"text":"B"}],[{"text":"1"},{"text":"2"}]]},
              {"type":"anchor","name":"skip"},
              {"type":"blockquote","blocks":[{"type":"paragraph","text":"引文"}],"credit":"作者"}
            ]}
            """);
        var projected = TelegramRichProjector.Project(doc.RootElement);
        Assert.Contains("标题", projected);
        Assert.Contains("1. [x] 完成项", projected);
        Assert.Contains("A | B", projected);
        Assert.Contains("1 | 2", projected);
        Assert.Contains("> 引文", projected);
        Assert.Contains("— 作者", projected);
        Assert.DoesNotContain("skip", projected);
    }

    [Fact]
    public void ArchiveStore_IsAtomic_QuarantinesPoison_OrdersNumerically_UsesFtsAndShortLike_AndExpires7DayCursor()
    {
        var now = new DateTimeOffset(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        using var store = new TelegramArchiveStore(now: () => now);
        store.BindBotIdentity(123456);

        // 数值排序验证：#99 与 #100 同秒时 #100 必须排在 #99 前面（修复 jingmei TEXT 排序 bug）
        foreach (var mid in new[] { 99L, 100L })
        {
            var raw = $"{{\"update_id\":{mid},\"message\":{{\"message_id\":{mid},\"date\":1700000000,\"chat\":{{\"id\":-1001234567890,\"type\":\"supergroup\"}},\"from\":{{\"id\":42,\"is_bot\":false,\"first_name\":\"他\"}},\"text\":\"测试神经科学第{mid}条\"}}}}";
            using var d = JsonDocument.Parse(raw);
            store.IngestAtomic(mid, raw, TelegramNormalizer.Normalize(d.RootElement), enqueueDispatch: true);
        }

        Assert.Equal(101, store.GetPollOffset());
        var page = store.QueryMessages(new ArchiveMessageQuery(-1001234567890, Limit: 10));
        Assert.Equal([100L, 99L], page.Rows.Select(r => r.MessageId).ToArray());

        // FTS5 trigram (>=3 字符) + 短词 LIKE (<3 字符)
        Assert.Equal(2, store.QueryMessages(new ArchiveMessageQuery(-1001234567890, TextContains: "神经科")).Rows.Count);
        Assert.Equal(2, store.QueryMessages(new ArchiveMessageQuery(-1001234567890, TextContains: "神经")).Rows.Count);

        // 控制消息永久排除出检索与渲染
        store.MarkControlMessage(-1001234567890, 99);
        Assert.Single(store.QueryMessages(new ArchiveMessageQuery(-1001234567890)).Rows);
        var rendered = TelegramMessageRenderer.Render(store, page.Rows);
        Assert.DoesNotContain("#99", rendered);
        Assert.Contains("#100", rendered);

        // 毒消息隔离推进 offset
        store.QuarantinePoisonUpdate(105, "{bad json", new InvalidDataException("boom"));
        Assert.Equal(106, store.GetPollOffset());

        // 7 天无消息后游标自动归零（防 Telegram 随机重置 update_id）
        now = now.AddDays(8);
        Assert.Equal(0, store.GetPollOffset());

        // 更换 bot_id 清空 media_file_ids 与 offset
        store.IngestAtomic(200, "{\"update_id\":200}", TelegramNormalizer.Normalize(JsonDocument.Parse("{\"update_id\":200}").RootElement), enqueueDispatch: false);
        Assert.Equal(201, store.GetPollOffset());
        store.BindBotIdentity(999999);
        Assert.Equal(0, store.GetPollOffset());
    }

    [Fact]
    public void MarkdownRenderer_EntitiesNoMarkdownV2_SpoilerBeatsCode_DefusesMentions_CjkBareUrl_AndSurrogateSplit()
    {
        var trusted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase) { ["alice"] = 7 };
        var rendered = TelegramMarkdownRenderer.Render(
            "拿去google.com/android/uncertified注册，告诉 @stranger 和 @alice，密钥 ||`secret123`||",
            defuseBareMentions: true,
            trustedMentions: trusted);

        Assert.Contains("@\u2060stranger", rendered.Text);
        Assert.Contains(rendered.Entities, e => e.Type == "text_mention" && e.UserId == 7);
        Assert.Contains(rendered.Entities, e => e.Type == "text_link" && e.Url == "google.com/android/uncertified");
        Assert.Contains(rendered.Entities, e => e.Type == "spoiler");
        // 普通文件名不应被误判为 URL
        var fileMsg = TelegramMarkdownRenderer.Render("修改了main.go和config.yaml文件");
        Assert.DoesNotContain(fileMsg.Entities, e => e.Type == "text_link");

        // 代理对 + 实体边界安全分片
        var longText = new string('a', 4095) + "😀" + new string('b', 100);
        var chunks = TelegramMarkdownRenderer.SplitFormatted(new TelegramFormattedMessage(longText, []));
        Assert.Equal(longText, string.Concat(chunks.Select(c => c.Text)));
        Assert.All(chunks, c =>
        {
            Assert.True(c.Text.Length <= 4096);
            Assert.False(char.IsHighSurrogate(c.Text[^1]));
            Assert.False(char.IsLowSurrogate(c.Text[0]));
        });

        // 表格转 CJK 等宽 pre & ShouldUseRichMessage 判定
        var tableMd = "# A\n# B\n| 列名 | 值 |\n| --- | --- |\n| 测试 | 1 |";
        Assert.True(TelegramMarkdownRenderer.ShouldUseRichMessage(tableMd));
        var tableMsg = TelegramMarkdownRenderer.Render(tableMd);
        Assert.Contains(tableMsg.Entities, e => e.Type == "pre");
        Assert.False(TelegramMarkdownRenderer.ShouldUseRichMessage("```fold\n秘密\n```"));
    }
}
