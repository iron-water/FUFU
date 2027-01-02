using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using FuFuCode.Cli;
using FuFuCode.Core;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;
using FuFuCode.Host.Tests;
using FuFuCode.Imports;
using Fumo.Kernel;
using Fumo.Protocols;

/// <summary>
/// 统一外部 Agent 会话历史导入引擎全链路回归测试：
/// 覆盖四大首批适配器（Claude Code、Codex CLI 含 .jsonl.zst、Kimi Code 含 wire/context/zip、FuFuCode 老会话全代际）、
/// 双层保真投影（Layer 1 完整归档 + Layer 2 协议安全视图 + recall 坐标 + 隔离尾注）、
/// 四态增量同步与分叉保护、FumoHost 单写者 RPC 与 PureCSharpAgentEngine 端到端续聊验证。
/// </summary>
internal static class SessionImportTests
{
    // 1x1 合法透明 PNG（67 字节），用于图片外置与内容寻址校验。
    private static readonly string TinyPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS " + name);
    }

    private static string Quote(string value) => JsonSerializer.Serialize(value);

    private static IReadOnlyList<KernelEvent> ReadEvents(string path)
    {
        using var fs = File.OpenRead(path);
        return KernelEventLog.Parse(fs);
    }

    public static async Task RunAsync(string root)
    {
        _ = root;
        var runDir = HostTestScratch.NewDir("session-imports");
        try
        {
            TestClaudeBranchingFidelityAndResume(runDir);
            TestCodexJsonlAndZstd(runDir);
            TestKimiCodeWireContextAndZip(runDir);
            TestFuFuCodeLegacyAllFormats(runDir);
            TestIncrementalSyncAndDivergenceProtection(runDir);
            TestScopeFoldingDedupeAndDryRun(runDir);
            await TestEndToEndEngineResumeAndHostRpcAsync(runDir).ConfigureAwait(false);
        }
        finally
        {
            HostTestScratch.TryDelete(runDir);
        }
    }

    private static void TestClaudeBranchingFidelityAndResume(string runDir)
    {
        var scratch = Path.Combine(runDir, "claude");
        var layout = new AppDataLayout(Path.Combine(scratch, "data"));
        var projectPath = Path.Combine(scratch, "project");
        Directory.CreateDirectory(projectPath);
        var claudeDir = Path.Combine(scratch, "claude-src", "C--work-project");
        Directory.CreateDirectory(claudeDir);

        var sessionId = "11111111-2222-3333-4444-555555555555";
        var file = Path.Combine(claudeDir, sessionId + ".jsonl");
        var bigToolOutput = "LINE-START\n" + new string('x', 800) + "\nERROR: CS0103 missing symbol\nLINE-END";

        // 包含：废弃分支（u1 -> a_abandoned）与主活跃分支（u1 -> a1 -> u_tr -> a2 -> u2 -> a3），
        // 以及 thinking、tool_use/tool_result 配对、base64 图片、system-reminder、UI 噪音、usage 与 custom-title。
        File.WriteAllLines(file,
        [
            "{\"type\":\"file-history-snapshot\",\"snapshot\":{}}",
            $"{{\"type\":\"user\",\"uuid\":\"u1\",\"parentUuid\":null,\"sessionId\":{Quote(sessionId)},\"cwd\":{Quote(projectPath)},\"timestamp\":\"2026-10-01T10:00:00.000Z\"," +
            $"\"message\":{{\"role\":\"user\",\"content\":[{{\"type\":\"text\",\"text\":\"<system-reminder>注入的规矩</system-reminder>修一下设置页\"}},{{\"type\":\"image\",\"source\":{{\"type\":\"base64\",\"media_type\":\"image/png\",\"data\":{Quote(TinyPngBase64)}}}}}]}}}}",
            // 废弃重试分支：不在最终叶节点 a3 的祖先链上，必须被排除。
            $"{{\"type\":\"assistant\",\"uuid\":\"a_abandoned\",\"parentUuid\":\"u1\",\"sessionId\":{Quote(sessionId)},\"timestamp\":\"2026-10-01T10:00:02.000Z\"," +
            $"\"message\":{{\"id\":\"m_old\",\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":\"这是废弃分支回答不应出现\"}}]}}}}",
            // 主活跃分支
            $"{{\"type\":\"assistant\",\"uuid\":\"a1\",\"parentUuid\":\"u1\",\"sessionId\":{Quote(sessionId)},\"timestamp\":\"2026-10-01T10:00:05.000Z\"," +
            $"\"message\":{{\"id\":\"m1\",\"model\":\"claude-sonnet-4-5\",\"role\":\"assistant\",\"usage\":{{\"input_tokens\":120,\"cache_read_input_tokens\":300,\"cache_creation_input_tokens\":80,\"output_tokens\":50}},\"content\":[{{\"type\":\"thinking\",\"thinking\":\"先检查配置文件结构\"}},{{\"type\":\"text\",\"text\":\"我先运行测试看报错\"}},{{\"type\":\"tool_use\",\"id\":\"toolu_01\",\"name\":\"Bash\",\"input\":{{\"command\":\"dotnet test\"}}}}]}}}}",
            $"{{\"type\":\"user\",\"uuid\":\"u_tr\",\"parentUuid\":\"a1\",\"sessionId\":{Quote(sessionId)},\"timestamp\":\"2026-10-01T10:00:06.000Z\"," +
            $"\"message\":{{\"role\":\"user\",\"content\":[{{\"type\":\"tool_result\",\"tool_use_id\":\"toolu_01\",\"is_error\":true,\"content\":{Quote(bigToolOutput)}}}]}}}}",
            $"{{\"type\":\"user\",\"uuid\":\"u_noise\",\"parentUuid\":\"u_tr\",\"sessionId\":{Quote(sessionId)},\"message\":{{\"role\":\"user\",\"content\":\"<command-name>/model</command-name>\"}}}}",
            $"{{\"type\":\"user\",\"uuid\":\"u_meta\",\"parentUuid\":\"u_noise\",\"isMeta\":true,\"sessionId\":{Quote(sessionId)},\"message\":{{\"role\":\"user\",\"content\":\"内部元消息\"}}}}",
            $"{{\"type\":\"assistant\",\"uuid\":\"a3\",\"parentUuid\":\"u_meta\",\"sessionId\":{Quote(sessionId)},\"timestamp\":\"2026-10-01T10:00:12.000Z\"," +
            $"\"message\":{{\"id\":\"m2\",\"role\":\"assistant\",\"content\":[{{\"type\":\"text\",\"text\":\"已定位到 CS0103 根因。\"}}]}}}}",
            $"{{\"type\":\"custom-title\",\"sessionId\":{Quote(sessionId)},\"customTitle\":\"设置页修复\"}}",
        ]);

        var metadata = new DesktopMetadataStore(layout);
        var svc = new SessionImportService();
        var run = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"],
            FromPaths: [claudeDir],
            Mode: "standard"));

        Check(run.Imported == 1 && run.Failed == 0, "Claude 标准双层导入成功");
        var entry = run.Entries.Single();
        Check(entry.SessionName == "设置页修复", "标题直接保留原名，不再硬拼 [CC] 前缀");
        Check(entry.ToolCallCount == 1 && entry.ImageCount == 1, "Claude 工具调用与 base64 图片被完整提取");

        var importRow = metadata.GetSessionImport(entry.SessionId!);
        Check(importRow is not null && importRow.SourceAgent == "claude" && importRow.ExternalId == sessionId &&
              importRow.SourceModel == "claude-sonnet-4-5", "session_imports 溯源表准确登记来源/外部ID/模型");

        var session = metadata.GetSession(entry.SessionId!);
        var events = ReadEvents(session.FilePath!);

        // 1) 计费账本核对：历史 Inherited=true 用量绝不计入 FuFuCode 新增账单。
        var liveLog = new KernelEventLog();
        liveLog.Bind(session.FilePath!);
        var (billableTokens, unknownBills) = liveLog.CountBillableUsageAfter(0);
        Check(billableTokens == 0 && unknownBills == 0, "导入的历史 Token 标记 Inherited=true，不混入本机计费");

        // 2) Layer 1 归档真源（UI 回放 & recall）：完整保留思考、工具调用、配对结果、外置图片，且排除废弃分支与噪音。
        var transcript = ContextRenderer.Transcript(events);
        Check(!transcript.Any(m => m.Content.Contains("废弃分支", StringComparison.Ordinal)), "uuid/parentUuid 树回溯排除了废弃分支");
        Check(!transcript.Any(m => m.Content.Contains("注入的规矩", StringComparison.Ordinal)), "剥离了 <system-reminder>");
        Check(!transcript.Any(m => m.Content.Contains("/model", StringComparison.Ordinal) || m.Content.Contains("内部元消息", StringComparison.Ordinal)),
            "丢弃了命令回显与 isMeta 伪用户轮次");
        Check(transcript[0].Role == PureAgentRole.User && transcript[0].Content == "修一下设置页" &&
              transcript[0].Images is { Count: 1 } firstImgs && !string.IsNullOrEmpty(firstImgs[0].FilePath),
            "Layer 1 用户消息保留正文并将图片外置至 .assets/");
        Check(File.Exists(Path.Combine(session.FilePath! + ".assets", Path.GetFileName(transcript[0].Images![0].FilePath!))),
            "外置图片文件真实存在");

        var a1 = transcript.First(m => m.Role == PureAgentRole.Assistant && m.ToolCalls is { Count: 1 });
        Check(a1.ReasoningContent == "先检查配置文件结构" && a1.ToolCalls![0].Name == "Bash" && a1.Usage?.InputTokens == 500,
            "Layer 1 保留完整思考块、异构工具调用与含缓存总输入用量（120+300+80=500）");
        var t1 = transcript.First(m => m.Role == PureAgentRole.Tool);
        Check(t1.ToolCallId == a1.ToolCalls![0].Id && t1.ToolIsError == true && t1.Content.Contains("CS0103", StringComparison.Ordinal),
            "Layer 1 工具结果精确配对并保留错误状态与完整原文");

        // 3) Layer 2 模型首代视图（Render）：0 异构 ToolCalls、含 recall 坐标、末尾含标准隔离尾注。
        var rendered = new ContextRenderer().Render(events);
        Check(!rendered.Any(m => m.Role == PureAgentRole.Tool || m.ToolCalls is { Count: > 0 }),
            "Layer 2 模型视图不含任何异构 ToolCalls / Tool 消息（保证四协议安全）");
        Check(rendered.Any(m => m.Role == PureAgentRole.Assistant && m.Content.Contains("recall from=", StringComparison.Ordinal)),
            "Layer 2 为超长工具输出生成精确 recall(from, to) 拉回坐标");
        var note = rendered[^1];
        Check(PromptSectionEngine.IsKernelNote(note) && note.Content.StartsWith("【外部会话导入】", StringComparison.Ordinal),
            "Layer 2 末尾注入标准 OriginKernelNote 外部会话导入隔离注记");

        // 4) 注意力目录：导入会话被识别为可恢复会话串，且 ReadOnlySessionReport 可直接读回。
        var cards = SessionAttentionCatalog.Load(layout, metadata, session.ProjectId, null, session.ProjectId);
        Check(cards.Count == 1 && cards[0].Resumable && cards[0].Summary.HasHumanMessage,
            "导入会话在 SessionAttentionCatalog 中自动可恢复且不把隔离注记当人类输入");
        var readBack = ReadOnlySessionReport.Load(layout, projectPath, session.Id);
        Check(readBack.History.Entries.Count == transcript.Count, "ReadOnlySessionReport 完整读回导入会话");

        // 5) TranscriptOnly 轻量模式校验。
        var liteRun = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"], FromPaths: [claudeDir], Mode: "transcript-only", OnConflict: "duplicate"));
        Check(liteRun.Imported == 1, "transcript-only 轻量模式导入成功");
        var liteSession = metadata.GetSession(liteRun.Entries.Single().SessionId!);
        var liteTranscript = ContextRenderer.Transcript(ReadEvents(liteSession.FilePath!));
        Check(!liteTranscript.Any(m => m.Role == PureAgentRole.Tool) &&
              liteTranscript.Any(m => m.Role == PureAgentRole.Assistant && m.Content.Contains("▸ Bash: dotnet test", StringComparison.Ordinal)),
            "transcript-only 模式将工具压为单行摘要且不落盘 Tool 消息");
    }

    private static void TestCodexJsonlAndZstd(string runDir)
    {
        var scratch = Path.Combine(runDir, "codex");
        var layout = new AppDataLayout(Path.Combine(scratch, "data"));
        var projectPath = Path.Combine(scratch, "repo");
        Directory.CreateDirectory(projectPath);
        var codexDir = Path.Combine(scratch, "codex-sessions", "2026", "12", "20");
        Directory.CreateDirectory(codexDir);

        // 1) 普通 rollout .jsonl（含 developer 注入过滤、magpie_reasoning、function_call/output 退出码、custom_tool_call、compacted）
        var id1 = "01a1ff27-32a6-7f12-8680-adcdff808629";
        var plainFile = Path.Combine(codexDir, $"rollout-2026-12-20T10-00-00-{id1}.jsonl");
        var lines = new[]
        {
            $"{{\"timestamp\":\"2026-12-20T10:00:00Z\",\"type\":\"session_meta\",\"payload\":{{\"session_id\":{Quote(id1)},\"cwd\":{Quote(projectPath)},\"model_provider\":\"openai\",\"originator\":\"codex_cli_rs\"}}}}",
            $"{{\"timestamp\":\"2026-12-20T10:00:01Z\",\"type\":\"turn_context\",\"payload\":{{\"cwd\":{Quote(projectPath)},\"model\":\"gpt-5.4-codex\"}}}}",
            "{\"timestamp\":\"2026-12-20T10:00:02Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"developer\",\"content\":[{\"type\":\"input_text\",\"text\":\"内部系统指令不该进入历史\"}]}}",
            "{\"timestamp\":\"2026-12-20T10:00:02Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"<environment_context>cwd=...</environment_context>\"}]}}",
            "{\"timestamp\":\"2026-12-20T10:00:03Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"帮我排查 Codex 测试失败\"}]}}",
            "{\"timestamp\":\"2026-12-20T10:00:04Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"magpie_reasoning\",\"summary\":[{\"type\":\"summary_text\",\"text\":\"先跑一次测试定位失败点\"}]}}",
            "{\"timestamp\":\"2026-12-20T10:00:05Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"call_id\":\"call_cmd1\",\"name\":\"shell_command\",\"arguments\":\"{\\\"command\\\":\\\"dotnet build\\\"}\"}}",
            "{\"timestamp\":\"2026-12-20T10:00:06Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"function_call_output\",\"call_id\":\"call_cmd1\",\"output\":\"{\\\"output\\\":\\\"build failed\\\",\\\"metadata\\\":{\\\"exit_code\\\":2}}\"}}",
            "{\"timestamp\":\"2026-12-20T10:00:07Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"构建报错退出码 2，已定位。\" }]}}",
            "{\"timestamp\":\"2026-12-20T10:00:08Z\",\"type\":\"token_usage_record\",\"payload\":{\"usage\":{\"input_tokens\":400,\"cached_input_tokens\":250,\"output_tokens\":80,\"total_tokens\":480}}}",
        };
        File.WriteAllLines(plainFile, lines);

        // 2) .jsonl.zst 压缩归档会话（.NET 11 原生 ZstandardStream 透明解压）
        var id2 = "02b2ee38-43b7-8a23-9791-bedeff919730";
        var zstFile = Path.Combine(codexDir, $"rollout-2026-12-10T08-00-00-{id2}.jsonl.zst");
        var zstText = string.Join("\n",
            $"{{\"timestamp\":\"2026-12-10T08:00:00Z\",\"type\":\"session_meta\",\"payload\":{{\"id\":{Quote(id2)},\"cwd\":{Quote(projectPath)}}}}}",
            "{\"timestamp\":\"2026-12-10T08:00:05Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"来自 zstd 归档的历史对话\"}]}}",
            "{\"timestamp\":\"2026-12-10T08:00:08Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"Zstd 透明解压读取成功。\"}]}}") + "\n";
        using (var fs = File.Create(zstFile))
        using (var zs = new ZstandardStream(fs, CompressionMode.Compress))
        using (var sw = new StreamWriter(zs, new UTF8Encoding(false)))
            sw.Write(zstText);

        // 3) 纯提示词 history.jsonl 必须被忽略。
        File.WriteAllText(Path.Combine(codexDir, "history.jsonl"), "{\"session_id\":\"h1\",\"text\":\"just prompt\"}\n");

        var metadata = new DesktopMetadataStore(layout);
        var svc = new SessionImportService();
        var run = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["codex"],
            FromPaths: [Path.Combine(scratch, "codex-sessions")]));

        Check(run.Imported == 2 && run.Failed == 0, "Codex 普通 .jsonl 与 .jsonl.zst 双双导入成功且忽略 history.jsonl");

        var plainEntry = run.Entries.Single(e => e.ExternalId == id1);
        var plainSession = metadata.GetSession(plainEntry.SessionId!);
        var plainTranscript = ContextRenderer.Transcript(ReadEvents(plainSession.FilePath!));
        Check(!plainTranscript.Any(m => m.Content.Contains("内部系统指令", StringComparison.Ordinal) ||
                                        m.Content.Contains("<environment_context>", StringComparison.Ordinal)),
            "Codex 过滤了 developer 角色与 <environment_context> 注入");
        var toolMsg = plainTranscript.First(m => m.Role == PureAgentRole.Tool);
        Check(toolMsg.ToolExitCode == 2 && toolMsg.ToolIsError == true && toolMsg.Content.Contains("build failed", StringComparison.Ordinal),
            "Codex 解析工具退出码与错误状态");
        Check(plainTranscript.Any(m => m.Role == PureAgentRole.Assistant && m.ReasoningContent?.Contains("先跑一次测试", StringComparison.Ordinal) == true),
            "Codex 解析 magpie_reasoning 思考摘要");

        var zstEntry = run.Entries.Single(e => e.ExternalId == id2);
        var zstSession = metadata.GetSession(zstEntry.SessionId!);
        var zstTranscript = ContextRenderer.Transcript(ReadEvents(zstSession.FilePath!));
        Check(zstTranscript.Count == 2 && zstTranscript[1].Content.Contains("Zstd 透明解压读取成功", StringComparison.Ordinal),
            "Codex .jsonl.zst 经 .NET 11 原生 ZstandardStream 完整还原");
    }

    private static void TestKimiCodeWireContextAndZip(string runDir)
    {
        var scratch = Path.Combine(runDir, "kimi");
        var layout = new AppDataLayout(Path.Combine(scratch, "data"));
        var projectPath = Path.Combine(scratch, "kimi-proj");
        Directory.CreateDirectory(projectPath);

        // 1) 现代 ~/.kimi-code 结构：session_index.jsonl + state.json + agents/main/wire.jsonl (含 agent.message.appended & origin.kind=injection)
        var kimiRoot = Path.Combine(scratch, ".kimi-code");
        var wireSessionDir = Path.Combine(kimiRoot, "sessions", "wd_proj_abc123", "session_kimi_wire_01");
        var wireAgentDir = Path.Combine(wireSessionDir, "agents", "main");
        Directory.CreateDirectory(wireAgentDir);
        File.WriteAllText(Path.Combine(kimiRoot, "session_index.jsonl"),
            JsonSerializer.Serialize(new { sessionId = "session_kimi_wire_01", sessionDir = wireSessionDir, workDir = projectPath }) + "\n");
        File.WriteAllText(Path.Combine(wireSessionDir, "state.json"),
            JsonSerializer.Serialize(new { id = "session_kimi_wire_01", title = "Kimi 路由排查", cwd = projectPath, createdAt = "2026-12-21T09:00:00Z", updatedAt = "2026-12-21T09:10:00Z" }));
        File.WriteAllLines(Path.Combine(wireAgentDir, "wire.jsonl"),
        [
            "{\"type\":\"metadata\",\"protocol_version\":\"1.0\",\"created_at\":\"2026-12-21T09:00:00Z\"}",
            "{\"type\":\"context.append_message\",\"time\":1766307600000,\"message\":{\"role\":\"user\",\"origin\":{\"kind\":\"injection\",\"variant\":\"date\"},\"content\":[{\"type\":\"text\",\"text\":\"今天是日期注入不应进入历史\"}]}}",
            "{\"type\":\"agent.message.appended\",\"time\":1766307601000,\"message\":{\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"请分析 Kimi 路由延迟\"}]},\"meta\":{\"origin\":{\"kind\":\"user\"},\"createdAt\":\"2026-12-21T09:00:01Z\"}}}",
            "{\"type\":\"agent.message.appended\",\"time\":1766307603000,\"message\":{\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"think\",\"think\":\"先查延迟日志\"},{\"type\":\"text\",\"text\":\"我先读取日志文件\"}],\"toolCalls\":[{\"id\":\"k_tc_1\",\"function\":{\"name\":\"ReadFile\",\"arguments\":\"{\\\"path\\\":\\\"trace.log\\\"}\"}}]},\"meta\":{\"model\":{\"model\":\"kimi-k2.5\",\"provider\":\"moonshot\"},\"usage\":{\"inputOther\":100,\"inputCacheRead\":400,\"inputCacheCreation\":50,\"output\":60}}}}",
            "{\"type\":\"agent.message.appended\",\"time\":1766307604000,\"message\":{\"message\":{\"role\":\"tool\",\"toolCallId\":\"k_tc_1\",\"content\":[{\"type\":\"text\",\"text\":\"p99=120ms\"}]},\"meta\":{}}}",
            "{\"type\":\"agent.message.appended\",\"time\":1766307606000,\"message\":{\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"日志显示 p99 为 120ms。\"}]},\"meta\":{}}}",
        ]);

        // 2) 经典 kimi-cli context.jsonl（OpenAI 兼容格式）
        var ctxSessionDir = Path.Combine(kimiRoot, "sessions", "wd_proj_abc123", "session_kimi_ctx_02");
        Directory.CreateDirectory(ctxSessionDir);
        File.WriteAllText(Path.Combine(ctxSessionDir, "state.json"),
            JsonSerializer.Serialize(new { id = "session_kimi_ctx_02", cwd = projectPath, title = "Kimi 旧 context" }));
        File.WriteAllLines(Path.Combine(ctxSessionDir, "context.jsonl"),
        [
            "{\"role\":\"system\",\"content\":\"系统提示忽略\"}",
            "{\"role\":\"user\",\"content\":\"旧版 context.jsonl 提问\"}",
            "{\"role\":\"assistant\",\"reasoning_content\":\"推理步骤\",\"content\":\"旧版回复正文\",\"tool_calls\":[{\"id\":\"c1\",\"type\":\"function\",\"function\":{\"name\":\"Shell\",\"arguments\":\"{\\\"cmd\\\":\\\"ls\\\"}\"}}]}",
            "{\"role\":\"tool\",\"tool_call_id\":\"c1\",\"content\":\"README.md\"}",
            "{\"role\":\"_usage\",\"prompt_tokens\":200,\"completion_tokens\":30}",
        ]);

        // 3) Kimi 导出 .zip 包（测试回退到 turn.prompt + context.append_loop_event 路径）
        var zipPath = Path.Combine(scratch, "kimi-export.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var st = zip.CreateEntry("state.json");
            using (var sw = new StreamWriter(st.Open()))
                sw.Write(JsonSerializer.Serialize(new { id = "session_kimi_zip_03", cwd = projectPath, title = "Kimi Zip 导出" }));
            var wr = zip.CreateEntry("agents/main/wire.jsonl");
            using (var sw = new StreamWriter(wr.Open()))
            {
                sw.WriteLine("{\"type\":\"metadata\",\"protocol_version\":\"1.0\"}");
                sw.WriteLine("{\"type\":\"turn.prompt\",\"time\":1766307700000,\"origin\":{\"kind\":\"user\"},\"input\":[{\"type\":\"text\",\"text\":\"压缩包里的提问\"}]}");
                sw.WriteLine("{\"type\":\"context.append_loop_event\",\"time\":1766307701000,\"event\":{\"type\":\"content.part\",\"part\":{\"type\":\"think\",\"think\":\"逐步思考\"}}}");
                sw.WriteLine("{\"type\":\"context.append_loop_event\",\"time\":1766307702000,\"event\":{\"type\":\"content.part\",\"part\":{\"type\":\"text\",\"text\":\"压缩包里的回答\"}}}");
            }
        }

        var metadata = new DesktopMetadataStore(layout);
        var svc = new SessionImportService();
        var run = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["kimicode"],
            FromPaths: [kimiRoot, zipPath]));

        Check(run.Imported == 3 && run.Failed == 0, "Kimi Code wire.jsonl / context.jsonl / .zip 三种形态全部导入成功");

        var wireSession = metadata.GetSession(run.Entries.Single(e => e.ExternalId == "session_kimi_wire_01").SessionId!);
        var wireTranscript = ContextRenderer.Transcript(ReadEvents(wireSession.FilePath!));
        Check(!wireTranscript.Any(m => m.Content.Contains("日期注入", StringComparison.Ordinal)),
            "Kimi Code 过滤 origin.kind=injection 内部注入");
        Check(wireTranscript.Any(m => m.Role == PureAgentRole.Tool && m.Content.Contains("p99=120ms", StringComparison.Ordinal)),
            "Kimi Code wire.jsonl 工具调用与结果完整配对");
        Check(metadata.GetSessionImport(wireSession.Id)?.SourceModel == "kimi-k2.5", "Kimi Code 记录来源模型");

        var zipSession = metadata.GetSession(run.Entries.Single(e => e.ExternalId == "session_kimi_zip_03").SessionId!);
        var zipTranscript = ContextRenderer.Transcript(ReadEvents(zipSession.FilePath!));
        Check(zipTranscript.Count == 2 && zipTranscript[1].ReasoningContent == "逐步思考" && zipTranscript[1].Content == "压缩包里的回答",
            "Kimi Code .zip 导出包经 turn.prompt + loop_event 回退链完整还原");
    }

    private static void TestFuFuCodeLegacyAllFormats(string runDir)
    {
        var scratch = Path.Combine(runDir, "fufucode-legacy");
        var layout = new AppDataLayout(Path.Combine(scratch, "data"));
        var projectPath = Path.Combine(scratch, "my-app");
        Directory.CreateDirectory(projectPath);

        // 在当前数据根下放入：
        // A) 旧版 FUMO v2 .json 快照（含 .json.assets/ 图片）
        // B) 旧版 Pi 树 .jsonl（非 fumo/ 目录，含分支与 compaction）
        // C) 现行活 FUMO .jsonl（必须被默认扫描排除，绝不自己导给自己！）
        var projDir = Path.Combine(layout.SessionsDirectory, "legacyprojid01");
        var fumoDir = Path.Combine(projDir, "fumo");
        Directory.CreateDirectory(fumoDir);
        File.WriteAllText(Path.Combine(projDir, SessionAdoption.MarkerFileName),
            JsonSerializer.Serialize(new { id = "legacyprojid01", path = projectPath }));

        // A) 旧版 FUMO v2 .json + .json.assets
        var legacyJsonPath = Path.Combine(fumoDir, "oldfumo001.json");
        var legacyAssets = legacyJsonPath + ".assets";
        Directory.CreateDirectory(legacyAssets);
        File.WriteAllBytes(Path.Combine(legacyAssets, "shot.png"), Convert.FromBase64String(TinyPngBase64));
        var legacyMessages = new PureAgentMessage[]
        {
            new(PureAgentRole.System, "旧系统提示不应导入"),
            new(PureAgentRole.User, "老版本 FUMO 对话", Images: [new PureImageAttachment("", "image/png", "shot.png")]),
            new(PureAgentRole.Assistant, "收到截图", ToolCalls: [new PureToolCall("tc1", "read_file", "{\"path\":\"a.cs\"}")])
            { ReasoningContent = "老 FUMO 思考" },
            new(PureAgentRole.Tool, "class A {}", ToolCallId: "tc1"),
        };
        File.WriteAllText(legacyJsonPath, JsonSerializer.Serialize(new
        {
            version = 2,
            modelId = "deepseek-v4",
            thinkingLevel = "medium",
            executionMode = "manual",
            updatedAtUtc = "2026-11-15T12:00:00Z",
            messages = legacyMessages,
        }));

        // B) 旧版 Pi 树 .jsonl（包含两条分支，只导活跃分支 + compaction）
        var legacyPiPath = Path.Combine(projDir, "oldpi002.jsonl");
        File.WriteAllLines(legacyPiPath,
        [
            $"{{\"type\":\"session\",\"version\":3,\"id\":\"pi-sess-002\",\"cwd\":{Quote(projectPath)},\"timestamp\":\"2026-10-10T08:00:00Z\"}}",
            "{\"type\":\"compaction\",\"id\":\"c1\",\"parentId\":null,\"summary\":\"早期背景摘要\",\"timestamp\":\"2026-10-10T08:01:00Z\"}",
            "{\"type\":\"message\",\"id\":\"e1\",\"parentId\":\"c1\",\"timestamp\":\"2026-10-10T08:02:00Z\",\"message\":{\"role\":\"user\",\"content\":[{\"type\":\"text\",\"text\":\"旧 Pi 提问\"}]}}",
            "{\"type\":\"message\",\"id\":\"e_dead\",\"parentId\":\"e1\",\"timestamp\":\"2026-10-10T08:02:30Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"已放弃旧分支\"}]}}",
            "{\"type\":\"message\",\"id\":\"e2\",\"parentId\":\"e1\",\"timestamp\":\"2026-10-10T08:03:00Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"thinking\",\"thinking\":\"Pi 思考\"},{\"type\":\"text\",\"text\":\"Pi 主分支回答\"}]}}",
        ]);

        // C) 现行活 FUMO .jsonl（不应被默认扫描导入）
        var liveFumoPath = Path.Combine(fumoDir, "live003.jsonl");
        var liveLog = new KernelEventLog();
        liveLog.Bind(liveFumoPath);
        liveLog.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.User, "当前活会话")));

        // D) CLI 导出 .json（通过显式 --from 导入）
        var exportJsonPath = Path.Combine(scratch, "exported.json");
        File.WriteAllText(exportJsonPath, JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            session = new { id = "exp-004", name = "导出的审查记录", backend = "fumo", project = projectPath, modelId = "claude-opus" },
            exportedAtUtc = "2026-12-25T10:00:00Z",
            messages = new object[]
            {
                new { role = "user", text = "审查 PR", toolCalls = Array.Empty<object>() },
                new { role = "assistant", text = "审查完成无问题", toolCalls = Array.Empty<object>() },
            }
        }));

        var metadata = new DesktopMetadataStore(layout);
        var svc = new SessionImportService();

        // 默认扫描当前数据根：只发现 A (旧 .json) 与 B (旧 Pi .jsonl)，绝不扫入 C (活 .jsonl)。
        var defaultRun = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["fufucode"],
            ScopePath: projectPath));
        Check(defaultRun.Imported == 2 && defaultRun.Failed == 0,
            "FuFuCode 默认扫描导入旧 FUMO .json 与旧 Pi .jsonl，自动排除现行活 fumo/*.jsonl");

        var jsonImported = metadata.GetSession(defaultRun.Entries.Single(e => e.ExternalId.Contains("oldfumo001")).SessionId!);
        var jsonTranscript = ContextRenderer.Transcript(ReadEvents(jsonImported.FilePath!));
        Check(!jsonTranscript.Any(m => m.Role == PureAgentRole.System) &&
              jsonTranscript[0].Images is { Count: 1 } &&
              File.Exists(Path.Combine(jsonImported.FilePath! + ".assets", Path.GetFileName(jsonTranscript[0].Images![0].FilePath!))),
            "旧 FUMO .json 快照剥离旧系统提示并将旧 .json.assets 图片迁移到新 .jsonl.assets/");

        var piImported = metadata.GetSession(defaultRun.Entries.Single(e => e.ExternalId.Contains("pi-sess-002")).SessionId!);
        var piTranscript = ContextRenderer.Transcript(ReadEvents(piImported.FilePath!));
        Check(!piTranscript.Any(m => m.Content.Contains("已放弃旧分支", StringComparison.Ordinal)) &&
              piTranscript.Any(m => m.Content.Contains("早期背景摘要", StringComparison.Ordinal)) &&
              piTranscript.Any(m => m.Content == "Pi 主分支回答" && m.ReasoningContent == "Pi 思考"),
            "旧 Pi 树 .jsonl 准确回溯活跃分支并保留 compaction 与思考块");

        // 显式 --from 导入 CLI 导出 .json
        var expRun = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["fufucode"],
            FromPaths: [exportJsonPath]));
        Check(expRun.Imported == 1 && expRun.Entries[0].SessionName == "导出的审查记录",
            "CLI export --format json 文件可无损回导");
    }

    private static void TestIncrementalSyncAndDivergenceProtection(string runDir)
    {
        var scratch = Path.Combine(runDir, "sync");
        var layout = new AppDataLayout(Path.Combine(scratch, "data"));
        var projectPath = Path.Combine(scratch, "proj");
        Directory.CreateDirectory(projectPath);
        var claudeDir = Path.Combine(scratch, "claude");
        Directory.CreateDirectory(claudeDir);

        var srcFile = Path.Combine(claudeDir, "sync-sess-0001.jsonl");
        File.WriteAllLines(srcFile,
        [
            $"{{\"type\":\"user\",\"cwd\":{Quote(projectPath)},\"timestamp\":\"2026-12-01T10:00:00Z\",\"message\":{{\"role\":\"user\",\"content\":\"第一轮问题\"}}}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-01T10:00:05Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"第一轮回答\"}]}}",
        ]);

        var metadata = new DesktopMetadataStore(layout);
        var svc = new SessionImportService();

        // 1) 首次导入：new -> imported
        var first = svc.Run(layout, metadata, new HostImportRunArgs(Sources: ["claude"], FromPaths: [claudeDir]));
        Check(first.Imported == 1, "增量测试首次导入成功");
        var sid = first.Entries[0].SessionId!;
        // 用户在 FuFuCode 里改名并绑定附加目录，后续 update 必须保留这两项！
        metadata.SetSessionName(sid, "我亲手改的标题");
        var extraDir = Path.Combine(scratch, "extra-lib");
        Directory.CreateDirectory(extraDir);
        metadata.AddSessionDirectory(sid, new SessionDirectoryBinding(extraDir, SessionDirectoryAccess.ReadOnly, "lib"));

        // 2) 未变化重扫：unchanged -> skip
        var scanUnchanged = svc.Scan(layout, metadata, new HostImportScanArgs(Sources: ["claude"], FromPaths: [claudeDir]));
        Check(scanUnchanged.Candidates.Single().SyncStatus == ImportSyncStatuses.Unchanged, "未变更源判定为 unchanged");
        var repeat = svc.Run(layout, metadata, new HostImportRunArgs(Sources: ["claude"], FromPaths: [claudeDir]));
        Check(repeat.Imported == 0 && repeat.Skipped == 1, "重复导入严格幂等跳过");

        // 3) 外部源追加第二轮，而 FuFuCode 未续聊 -> updatable -> update 原地刷新并保留改名与附加目录！
        File.AppendAllLines(srcFile,
        [
            $"{{\"type\":\"user\",\"cwd\":{Quote(projectPath)},\"timestamp\":\"2026-12-01T10:05:00Z\",\"message\":{{\"role\":\"user\",\"content\":\"第二轮追问\"}}}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-12-01T10:05:05Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"第二轮回答\"}]}}",
        ]);
        var scanUpdatable = svc.Scan(layout, metadata, new HostImportScanArgs(Sources: ["claude"], FromPaths: [claudeDir]));
        Check(scanUpdatable.Candidates.Single().SyncStatus == ImportSyncStatuses.Updatable, "源更新且本机未续聊判定为 updatable");

        var updated = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"], FromPaths: [claudeDir], OnConflict: "update"));
        Check(updated.Updated == 1 && updated.Imported == 0 && updated.Entries[0].SessionId == sid,
            "--on-conflict update 原地原子刷新同一 sessionId");
        var refreshedSession = metadata.GetSession(sid);
        Check(refreshedSession.Name == "我亲手改的标题" && metadata.ListSessionDirectories(sid).Count == 1,
            "原地更新保留用户自定义标题与附加目录绑定");
        var refreshedMsgs = ContextRenderer.Transcript(ReadEvents(refreshedSession.FilePath!));
        Check(refreshedMsgs.Count == 4 && refreshedMsgs[^1].Content == "第二轮回答", "原地更新后新回合完整写入");

        // 4) 模拟用户在 FuFuCode 中续聊（日志追加新事件，Sequence > imported_event_seq），之后外部源再次变更 -> diverged！
        var log = new KernelEventLog();
        log.Bind(refreshedSession.FilePath!);
        log.Append(new KernelEvent("message", Message: new PureAgentMessage(PureAgentRole.User, "我在 FuFuCode 里的续聊")));
        File.AppendAllLines(srcFile,
        [
            $"{{\"type\":\"user\",\"cwd\":{Quote(projectPath)},\"timestamp\":\"2026-12-01T10:10:00Z\",\"message\":{{\"role\":\"user\",\"content\":\"第三轮外部追问\"}}}}",
        ]);

        var scanDiverged = svc.Scan(layout, metadata, new HostImportScanArgs(Sources: ["claude"], FromPaths: [claudeDir]));
        Check(scanDiverged.Candidates.Single().SyncStatus == ImportSyncStatuses.Diverged,
            "本机已续聊且外部再更新时准确判定为 diverged");

        var blockedUpdate = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"], FromPaths: [claudeDir], OnConflict: "update"));
        Check(blockedUpdate.Updated == 0 && blockedUpdate.Skipped == 1 &&
              blockedUpdate.Entries[0].Detail!.Contains("分叉", StringComparison.Ordinal),
            "diverged 状态即使传 --on-conflict update 也拒绝覆盖保护本机续聊");

        var dupRun = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"], FromPaths: [claudeDir], OnConflict: "duplicate"));
        Check(dupRun.Imported == 1 && dupRun.Entries[0].SessionId != sid,
            "diverged 状态使用 --on-conflict duplicate 另存为独立新会话");
    }

    private static void TestScopeFoldingDedupeAndDryRun(string runDir)
    {
        var scratch = Path.Combine(runDir, "scope");
        var layout = new AppDataLayout(Path.Combine(scratch, "data"));
        var projectA = Path.Combine(scratch, "proj-a");
        var projectB = Path.Combine(scratch, "proj-b");
        Directory.CreateDirectory(projectA);
        Directory.CreateDirectory(projectB);

        var dirA = Path.Combine(scratch, "src-a");
        var dirB = Path.Combine(scratch, "src-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        // 1) 同 ID 出现两份，择优导大的一份
        File.WriteAllLines(Path.Combine(dirA, "dup-id-12345678.jsonl"),
            [$"{{\"type\":\"user\",\"cwd\":{Quote(projectA)},\"message\":{{\"role\":\"user\",\"content\":\"短版本\"}}}}"]);
        File.WriteAllLines(Path.Combine(dirB, "dup-id-12345678.jsonl"),
        [
            $"{{\"type\":\"user\",\"cwd\":{Quote(projectA)},\"message\":{{\"role\":\"user\",\"content\":\"长版本\"}}}}",
            "{\"type\":\"assistant\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"完整答复正文\"}]}}",
        ]);

        // 2) 另一项目的会话在 ScopePath=projectA 下被过滤
        File.WriteAllLines(Path.Combine(dirA, "other-proj-9999.jsonl"),
            [$"{{\"type\":\"user\",\"cwd\":{Quote(projectB)},\"message\":{{\"role\":\"user\",\"content\":\"别家项目\"}}}}"]);

        // 3) 消失 worktree 目录向上折叠至 projectA
        var deadWorktree = Path.Combine(projectA, "gone", "wt1");
        File.WriteAllLines(Path.Combine(dirA, "dead-wt-8888.jsonl"),
            [$"{{\"type\":\"user\",\"cwd\":{Quote(deadWorktree)},\"message\":{{\"role\":\"user\",\"content\":\"旧 worktree 会话\"}}}}"]);

        var metadata = new DesktopMetadataStore(layout);
        var svc = new SessionImportService();

        // DryRun 零写盘（同时传 ScopePath + ProjectPath 时，ScopePath 仍严格按源 cwd 过滤，不被 ProjectPath 绕过）
        var dry = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"], FromPaths: [dirA, dirB], ScopePath: projectA, ProjectPath: projectA, DryRun: true));
        Check(dry.Imported == 2 && dry.Skipped == 1 && metadata.ListAllSessions().Count == 0,
            "DryRun 精确统计 2 条可导入 + 1 条范围外跳过且零落盘（ScopePath 不被 ProjectPath 绕过）");

        var real = svc.Run(layout, metadata, new HostImportRunArgs(
            Sources: ["claude"], FromPaths: [dirA, dirB], ScopePath: projectA));
        Check(real.Imported == 2 && real.Skipped == 1, "实际导入 2 条、跳过 1 条范围外");
        var dupEntry = real.Entries.Single(e => e.ExternalId == "dup-id-12345678");
        var dupMsgs = ContextRenderer.Transcript(ReadEvents(metadata.GetSession(dupEntry.SessionId!).FilePath!));
        Check(dupMsgs.Count == 2 && dupMsgs[1].Content == "完整答复正文", "重复 externalId 择优导入更完整版本");
        var foldedEntry = real.Entries.Single(e => e.ExternalId == "dead-wt-8888");
        Check(PlatformFs.PathComparer.Equals(foldedEntry.ProjectPath!, Path.GetFullPath(projectA)) &&
              foldedEntry.Detail?.Contains("折叠", StringComparison.Ordinal) == true,
            "消失 worktree 自动折叠到现存上级项目并如实报告");
    }

    private static async Task TestEndToEndEngineResumeAndHostRpcAsync(string runDir)
    {
        _ = runDir;
        await using var fixture = await Fixture.CreateAsync().ConfigureAwait(false);
        var layout = fixture.Layout;
        var projectPath = Path.Combine(fixture.Root, "workspace");
        Directory.CreateDirectory(projectPath);
        var codexDir = Path.Combine(fixture.Root, "codex");
        Directory.CreateDirectory(codexDir);

        var extId = "33333333-4444-5555-6666-777777777777";
        var bigOut = "FIRST_LINE\n" + new string('Z', 900) + "\nSECRET_NEEDLE_42\nLAST_LINE";
        var codexFile = Path.Combine(codexDir, $"rollout-2026-12-28T11-00-00-{extId}.jsonl");
        File.WriteAllLines(codexFile,
        [
            $"{{\"timestamp\":\"2026-12-28T11:00:00Z\",\"type\":\"session_meta\",\"payload\":{{\"session_id\":{Quote(extId)},\"cwd\":{Quote(projectPath)}}}}}",
            "{\"timestamp\":\"2026-12-28T11:00:01Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"检查登录模块\"}]}}",
            "{\"timestamp\":\"2026-12-28T11:00:02Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"call_id\":\"c_bash\",\"name\":\"exec_command\",\"arguments\":\"{\\\"cmd\\\":\\\"cat auth.log\\\"}\"}}",
            $"{{\"timestamp\":\"2026-12-28T11:00:03Z\",\"type\":\"response_item\",\"payload\":{{\"type\":\"function_call_output\",\"call_id\":\"c_bash\",\"output\":{Quote(bigOut)}}}}}",
            "{\"timestamp\":\"2026-12-28T11:00:04Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"已读取 auth.log。\"}]}}",
            "{\"timestamp\":\"2026-12-28T11:00:05Z\",\"type\":\"token_usage_record\",\"payload\":{\"usage\":{\"input_tokens\":5000,\"output_tokens\":200,\"total_tokens\":5200}}}",
        ]);

        // 1) 通过真实进程内 FumoHost (Fixture) + RemoteHostClient 走完 sources / scan / preview / run / sessions.list 全链路！
        var remoteOpts = fixture.RemoteOptions("import-e2e-test");
        var client = new RemoteHostClient(remoteOpts);

        var sources = await client.ImportSourcesAsync().ConfigureAwait(false);
        Check(sources.Count >= 4 &&
              new[] { "claude", "codex", "kimicode", "fufucode" }.All(id => sources.Any(s => s.Id == id)),
            "FumoHost imports.sources 返回四大首批导入源");

        var scan = await client.ImportScanAsync(new HostImportScanArgs(
            Sources: ["codex"], FromPaths: [codexDir], ScopePath: projectPath)).ConfigureAwait(false);
        Check(scan.Candidates.Count == 1 && scan.Candidates[0].SyncStatus == ImportSyncStatuses.New,
            "FumoHost imports.scan 返回待导入候选");

        var preview = await client.ImportPreviewAsync(new HostImportPreviewArgs(
            SourceId: "codex", SourcePath: codexFile)).ConfigureAwait(false);
        Check(preview.TotalMessages >= 2 && preview.ToolCalls == 1 && preview.HeadMessages.Count > 0,
            "FumoHost imports.preview 返回首末轮摘要与工具计数");

        // 1b) CLI 在线走 FumoHost 执行 scan 与 import --dry-run，验证单写者通路与 JSON 契约。
        var cliScanOut = new StringWriter();
        var cliScanCode = await CliImportCommands.RunAsync(layout, projectPath, projectSpecified: true, json: true,
            ["import", "scan", "--source", "codex", "--from", codexDir], cliScanOut, CancellationToken.None).ConfigureAwait(false);
        Check(cliScanCode == 0 && cliScanOut.ToString().Contains(extId, StringComparison.Ordinal),
            "CLI sessions import scan 在线经 FumoHost 返回候选 JSON");

        var run = await client.ImportRunAsync(new HostImportRunArgs(
            Sources: ["codex"], FromPaths: [codexDir], ScopePath: projectPath, Mode: "standard")).ConfigureAwait(false);
        Check(run.Imported == 1 && run.Failed == 0, "FumoHost imports.run 成功原子导入");
        var sessionId = run.Entries[0].SessionId!;

        var listed = await RemoteSession.QueryAsync<IReadOnlyList<HostSessionInfo>>(
            remoteOpts, HostProtocol.Ops.List, new HostListArgs(projectPath)).ConfigureAwait(false);
        Check(listed.Any(s => s.Id == sessionId && s.SourceAgent == "codex"),
            "FumoHost sessions.list 透出导入会话的 SourceAgent=codex");

        // 2) 用 PureCSharpAgentEngine 打开导入产出的 .jsonl 并实际运行一轮续聊：
        // 验证：首轮自动安装本机 System 前缀、不发送任何异构 tool_use/tool 消息、带隔离注记、可经事件日志按 recall 坐标取回原文、旧用量不计新账！
        var metadata = new DesktopMetadataStore(layout);
        var sessionFile = metadata.GetSession(sessionId).FilePath!;
        PureModelRequest? capturedRequest = null;
        var mockClient = new CapturingModelClient(req =>
        {
            capturedRequest = req;
            return new PureModelResponse("已在 FuFuCode 中接续处理。", [], "stop",
                new PureUsage(InputTokens: 300, OutputTokens: 40, TotalTokens: 340));
        });

        var engine = new PureCSharpAgentEngine(modelClient: mockClient);
        engine.Events.Bind(sessionFile);
        engine.RefreshView();

        var turnResult = await engine.RunTurnAsync(new PureModelRequest(
            Messages:
            [
                new PureAgentMessage(PureAgentRole.System, "FUMO 本机系统提示"),
                new PureAgentMessage(PureAgentRole.User, "继续帮我修登录问题"),
            ],
            ToolNames: ["read_file", "run_command"],
            ModelId: "test-model",
            ToolDefinitions:
            [
                new PureToolDefinition("read_file", "Read file", "{\"type\":\"object\"}"),
                new PureToolDefinition("run_command", "Run command", "{\"type\":\"object\"}"),
            ])).ConfigureAwait(false);

        Check(turnResult.Status == PureAgentTurnStatus.Completed && capturedRequest is not null,
            "导入会话在 PureCSharpAgentEngine 中直接续聊成功");
        Check(capturedRequest!.Messages[0].Role == PureAgentRole.System &&
              capturedRequest.Messages[0].Content == "FUMO 本机系统提示",
            "续聊首轮自动在导入历史之前安装本机 [0] System 前缀");
        Check(!capturedRequest.Messages.Any(m => m.Role == PureAgentRole.Tool || m.ToolCalls is { Count: > 0 }),
            "续聊发往模型的请求中零异构 ToolCalls/Tool 消息，四协议零拒收风险");
        Check(capturedRequest.Messages.Any(m => PromptSectionEngine.IsKernelNote(m) &&
                                                m.Content.StartsWith("【外部会话导入】", StringComparison.Ordinal)),
            "续聊发往模型的请求中携带标准【外部会话导入】隔离注记");
        Check(capturedRequest.Messages[^1].Role == PureAgentRole.User &&
              capturedRequest.Messages[^1].Content == "继续帮我修登录问题",
            "新用户输入无缝衔接在导入背景之后");

        // 3) 四大真实线协议序列化冒烟（Anthropic Messages / OpenAI Responses / OpenAI Chat / Google Gemini）：
        // 直接把续聊时的真实 PureModelRequest 交给四家线协议客户端发往脚本化 HttpMessageHandler，确认线缆 JSON 合法且零异构工具块！
        await VerifyAllFourWireProtocolsAsync(capturedRequest).ConfigureAwait(false);

        // 4) 验证 recall 坐标可无损找回原始巨型工具输出中的 SECRET_NEEDLE_42
        var fullDiskEvents = engine.Events.ReadFull();
        Check(fullDiskEvents.Any(e => e.Kind == "message" && e.Message?.Role == PureAgentRole.Tool &&
                                      e.Message.Content.Contains("SECRET_NEEDLE_42", StringComparison.Ordinal)),
            "事件日志完整保留原始工具输出，支持 recall 按序号无损捞回");

        // 5) 验证计费账本只计续聊新增的 340 tokens，绝不包含原 Codex 的 5200 tokens！
        var (billableAfterResume, _) = engine.Events.CountBillableUsageAfter(0);
        Check(billableAfterResume == 340,
            $"续聊后计费账本仅计入新增 340 tokens（实际={billableAfterResume}），不计入原 Codex 5200 tokens");
    }

    private static async Task VerifyAllFourWireProtocolsAsync(PureModelRequest request)
    {
        static bool JsonContainsText(JsonElement el, string needle)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString()?.Contains(needle, StringComparison.Ordinal) == true;
                case JsonValueKind.Array:
                    foreach (var item in el.EnumerateArray())
                        if (JsonContainsText(item, needle)) return true;
                    return false;
                case JsonValueKind.Object:
                    foreach (var prop in el.EnumerateObject())
                        if (JsonContainsText(prop.Value, needle)) return true;
                    return false;
                default:
                    return false;
            }
        }

        // A) Anthropic Messages
        var anthropicHandler = new StubHttpHandler(
            """{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"text","text":"ok-anthropic"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":5}}""");
        using (var c = new AnthropicMessagesModelClient("https://api.anthropic.com", "k", "claude-sonnet-4-5", new HttpClient(anthropicHandler)) { MaxAttempts = 1 })
        {
            var r = await c.GenerateAsync(request with { ModelId = "claude-sonnet-4-5" }).ConfigureAwait(false);
            var body = anthropicHandler.LastBody!;
            using var doc = JsonDocument.Parse(body);
            Check(r.Text == "ok-anthropic" && JsonContainsText(doc.RootElement, "【外部会话导入】") &&
                  !body.Contains("\"tool_use\"", StringComparison.Ordinal) && !body.Contains("\"tool_result\"", StringComparison.Ordinal),
                "Anthropic Messages 线协议序列化导入续聊请求成功且零异构工具块");
        }

        // B) OpenAI Responses
        var responsesHandler = new StubHttpHandler(
            """{"id":"resp_1","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"ok-responses"}]}],"usage":{"input_tokens":10,"output_tokens":5,"total_tokens":15}}""");
        using (var c = new OpenAiResponsesModelClient("https://api.openai.com/v1", "k", "gpt-5", new HttpClient(responsesHandler)) { MaxAttempts = 1 })
        {
            var r = await c.GenerateAsync(request with { ModelId = "gpt-5" }).ConfigureAwait(false);
            var body = responsesHandler.LastBody!;
            using var doc = JsonDocument.Parse(body);
            Check(r.Text == "ok-responses" && JsonContainsText(doc.RootElement, "【外部会话导入】") &&
                  !body.Contains("\"function_call\"", StringComparison.Ordinal) && !body.Contains("\"function_call_output\"", StringComparison.Ordinal),
                "OpenAI Responses 线协议序列化导入续聊请求成功且零异构工具块");
        }

        // C) OpenAI Chat Completions
        var chatHandler = new StubHttpHandler(
            """{"id":"cmpl_1","choices":[{"message":{"role":"assistant","content":"ok-chat"},"finish_reason":"stop"}],"usage":{"prompt_tokens":10,"completion_tokens":5,"total_tokens":15}}""");
        using (var c = new OpenAiCompatibleModelClient("https://api.openai.com/v1", "k", "gpt-5", new HttpClient(chatHandler)))
        {
            var r = await c.GenerateAsync(request with { ModelId = "gpt-5" }).ConfigureAwait(false);
            var body = chatHandler.LastBody!;
            using var doc = JsonDocument.Parse(body);
            Check(r.Text == "ok-chat" && JsonContainsText(doc.RootElement, "【外部会话导入】") &&
                  !body.Contains("\"tool_calls\"", StringComparison.Ordinal) && !body.Contains("\"role\":\"tool\"", StringComparison.Ordinal),
                "OpenAI Chat Completions 线协议序列化导入续聊请求成功且零异构工具块");
        }

        // D) Google Gemini
        var geminiHandler = new StubHttpHandler(
            """{"candidates":[{"content":{"role":"model","parts":[{"text":"ok-gemini"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":5,"totalTokenCount":15}}""");
        using (var c = new GoogleGeminiModelClient("https://generativelanguage.googleapis.com", "k", "gemini-2.5-pro", new HttpClient(geminiHandler)) { MaxAttempts = 1 })
        {
            var r = await c.GenerateAsync(request with { ModelId = "gemini-2.5-pro" }).ConfigureAwait(false);
            var body = geminiHandler.LastBody!;
            using var doc = JsonDocument.Parse(body);
            Check(r.Text == "ok-gemini" && JsonContainsText(doc.RootElement, "【外部会话导入】") &&
                  !body.Contains("\"functionCall\"", StringComparison.Ordinal) && !body.Contains("\"functionResponse\"", StringComparison.Ordinal),
                "Google Gemini 线协议序列化导入续聊请求成功且零异构工具块");
        }
    }

    private sealed class CapturingModelClient(Func<PureModelRequest, PureModelResponse> responder) : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubHttpHandler(string responseJson) : HttpMessageHandler
    {
        public string? LastBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastBody = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json"),
            };
        }
    }
}
