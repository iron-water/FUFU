using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Fumo.Kernel.Diagnostics;

namespace Fumo.Kernel;

/// <summary>显式上下文压缩的结构化结果（区分真实无需压缩与失败原因）。</summary>
public sealed record CompactionOutcome(
    bool Compacted,
    int BeforeMessages,
    int AfterMessages,
    long BeforeChars,
    long AfterChars,
    string? FailureReason = null);

public sealed partial class PureCSharpAgentEngine
{
    private const int AutoCompactionFailureCircuitBreaker = 3;
    private const int SummarizerMaxTransientRetries = 2;
    private const int ToolPruneMinChars = 1_200;
    private const int ToolPruneMinFreedChars = 4_000;
    private const string PrunedToolPrefix = "[早先工具输出已折叠：";

    private const string SummarySectionsPrompt =
        "必须按以下标题输出，信息不足时写“无”，不要编造；整份摘要正文尽量控制在 3,500 字以内，大段代码或日志只写文件路径、符号/行号或 recall 区间，不粘贴长原文。\n" +
        "若早先历史已包含旧的 [上下文摘要]，必须直接输出合并更新后的单份精简摘要（更新最新进展与验证状态、压缩或标注已过期的旧阶段为 [已废止]），严禁把旧摘要照抄叠加。\n" +
        "## 1. 用户目标与硬约束\n逐条列出，用户明确给出的路径/命名/格式/禁止事项保留原文；若后续用户指令纠正或覆盖了早先目标，以最新用户指令为准，明确标出当前有效目标与已废止的旧范围。\n" +
        "## 2. 已完成工作\n已创建/修改/删除的文件，以及每个文件的关键改动点。\n" +
        "## 3. 关键决策与理由\n选择了什么方案，放弃了什么，为什么。\n" +
        "## 4. 错误与修复\n遇到的报错、失败命令、被拒绝的工具调用，以及是否已修复。\n" +
        "## 5. 验证状态\n实际运行过的测试/命令及结果；未验证项必须明确标注。\n" +
        "## 6. 待办与下一步\n按优先级列出未完成项与下一步动作，必须与最新有效用户目标直接对齐。\n" +
        "## 7. 关键事实\n继续工作所需的符号名、行号、接口签名、数据形状；只写已经确认过的事实。\n" +
        "只输出摘要，不要评论，不要使用代码块包裹整个答复。";

    /// <summary>主动触发一次上下文压缩（供 /compact 等显式命令使用）。</summary>
    public async Task<(bool Compacted, int BeforeMessages, int AfterMessages, long BeforeChars, long AfterChars)> CompactNowAsync(
        string? modelId = null,
        bool aggressive = false,
        CancellationToken cancellationToken = default)
    {
        var outcome = await CompactNowDetailedAsync(modelId, aggressive, cancellationToken).ConfigureAwait(false);
        return (outcome.Compacted, outcome.BeforeMessages, outcome.AfterMessages, outcome.BeforeChars, outcome.AfterChars);
    }

    /// <summary>
    /// 主动触发一次上下文压缩并返回结构化结果（区分“无需压缩”与失败原因）。
    /// 正常会话直接复用当前代前缀缓存单次完成全段压缩，不再切碎重写成无缓存新对话。
    /// </summary>
    public async Task<CompactionOutcome> CompactNowDetailedAsync(
        string? modelId = null,
        bool aggressive = false,
        CancellationToken cancellationToken = default)
    {
        await _turnGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var effectiveModel = modelId ?? _modelId;
            await ResolveContextTokensAsync(effectiveModel, cancellationToken).ConfigureAwait(false);
            var beforeMessages = _history.Count;
            var beforeChars = TotalChars(_history);
            var step = await CompactCoreAsync(
                _history, effectiveModel, cancellationToken,
                force: true, aggressive: aggressive, fromOverflow: false,
                allowToolPruneFirst: false).ConfigureAwait(false);
            if (step.Compacted)
            {
                _compactionDeferred = true;
                _consecutiveAutoCompactionFailures = 0;
            }
            return new CompactionOutcome(
                step.Compacted,
                beforeMessages,
                _history.Count,
                beforeChars,
                TotalChars(_history),
                step.Compacted ? null : step.FailureReason);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    /// <summary>
    /// 计算有效压缩触发阈值（tokens）：同时受 <see cref="CompactionThreshold"/> 与输出/余量保护约束，
    /// 无需新增外部配置项即可在大小窗口上自动留出安全余量。
    /// </summary>
    public long ComputeEffectiveTriggerTokens(long contextLimit)
    {
        var ratioTarget = (long)(contextLimit * CompactionThreshold);
        var reserve = contextLimit >= 16_384
            ? Math.Clamp((long)(contextLimit * 0.12), 4_096, 32_768)
            : Math.Min(contextLimit / 8, 32_768);
        var reserveTarget = Math.Max(1, contextLimit - reserve);
        return Math.Max(1, Math.Min(ratioTarget, reserveTarget));
    }

    /// <summary>
    /// 请求前准备：按“模型真实窗口 × 有效触发阈值”判断是否需要压缩。
    /// 窗口未知时才退回到物理字符保护；自动压缩连续失败达熔断阈值后本回合暂缓重试，避免每步反复卡顿。
    /// </summary>
    private async Task PrepareRequestAsync(string? modelId, CancellationToken cancellationToken)
    {
        RefreshToolFrameIfChanged();
        if (_compactionDeferred) return;
        if (_consecutiveAutoCompactionFailures >= AutoCompactionFailureCircuitBreaker) return;

        var limit = await ResolveContextTokensAsync(modelId, cancellationToken).ConfigureAwait(false);
        if (limit is > 0)
        {
            // 真实窗口来自模型目录解析；只上报已知值，未知时保持无标签。
            using var windowSpan = PerfTracer.Step("context.window", "tokens", PerfTracer.Invariant(limit.Value));
        }
        var chars = TotalChars(_history);
        bool needed;
        if (limit is > 0)
        {
            // 已知窗口：优先用上一次真实 usage。恢复的历史或刚切换模型时没有 usage，
            // 用 chars/2 的保守估算（中英混排下不会低估太多），宁可提前压缩也不让新模型首请求超限。
            var estimate = _lastPromptTokens > 0 ? _lastPromptTokens : chars / 2;
            needed = estimate >= ComputeEffectiveTriggerTokens(limit.Value);
        }
        else
        {
            needed = chars >= PhysicalHistoryChars;
        }

        if (!needed) return;
        var step = await CompactCoreAsync(
            _history, modelId, cancellationToken,
            force: true, aggressive: false, fromOverflow: false,
            allowToolPruneFirst: true).ConfigureAwait(false);
        if (step.Compacted)
        {
            _compactionDeferred = true;
            _consecutiveAutoCompactionFailures = 0;
        }
        else if (!string.IsNullOrWhiteSpace(step.FailureReason))
        {
            _consecutiveAutoCompactionFailures++;
        }
    }

    /// <summary>
    /// 回合末自然边界预压缩：当本轮刚结束且真实 prompt tokens 已逼近自动压缩线（≥ 92%）时，
    /// 趁当前没有半截推理链被打断，优先做零 LLM 成本的 L1 工具结果裁剪（仍超线再走 L2 增量摘要）。
    /// 任何非取消异常静默忽略，绝不影响已完成的回合终态。
    /// </summary>
    private async Task TryPostTurnPreCompactAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (_compactionDeferred) return;
        if (_consecutiveAutoCompactionFailures >= AutoCompactionFailureCircuitBreaker) return;
        if (_lastPromptTokens <= 0) return;

        var limit = _contextResolved && string.Equals(_resolvedContextModel, modelId, StringComparison.Ordinal)
            ? _resolvedContextTokens
            : null;
        if (limit is not > 0) return;

        var postTurnThreshold = (long)(ComputeEffectiveTriggerTokens(limit.Value) * 0.92);
        if (_lastPromptTokens < postTurnThreshold) return;

        try
        {
            var step = await CompactCoreAsync(
                _history, modelId, cancellationToken,
                force: true, aggressive: false, fromOverflow: false,
                allowToolPruneFirst: true).ConfigureAwait(false);
            if (step.Compacted)
            {
                _compactionDeferred = true;
                _consecutiveAutoCompactionFailures = 0;
            }
            else if (!string.IsNullOrWhiteSpace(step.FailureReason))
            {
                _consecutiveAutoCompactionFailures++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            _consecutiveAutoCompactionFailures++;
        }
    }

    private void OnModelUsage(PureUsage usage)
    {
        _lastPromptTokens = usage.InputTokens
                            ?? (usage.TotalTokens is { } total && usage.OutputTokens is { } output
                                ? total - output
                                : 0);
        _compactionDeferred = false;
    }

    private async Task<long?> ResolveContextTokensAsync(string? modelId, CancellationToken cancellationToken)
    {
        if (ContextLengthResolver is null) return null;
        if (_contextResolved && string.Equals(_resolvedContextModel, modelId, StringComparison.Ordinal))
            return _resolvedContextTokens;

        try
        {
            _resolvedContextTokens = await ContextLengthResolver(modelId, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 目录查询失败不应影响主回合；退回物理保护。
            _resolvedContextTokens = null;
        }
        _resolvedContextModel = modelId;
        _contextResolved = true;
        return _resolvedContextTokens;
    }

    private async Task<bool> RecoverFromContextOverflowAsync(string? modelId, CancellationToken cancellationToken)
    {
        var beforeChars = TotalChars(_history);
        CompactionPassResult result;
        try
        {
            // 已经触发上游 context_length_exceeded：完整前缀无法入窗，直接走截断转录兜底。
            result = await CompactCoreAsync(_history, modelId, cancellationToken,
                force: true, aggressive: true, fromOverflow: true,
                allowToolPruneFirst: false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
        if (!result.Compacted) return false;
        // Require a real byte reduction before retrying the request so overflow cannot spin.
        var afterChars = TotalChars(_history);
        _compactionDeferred = true;
        _consecutiveAutoCompactionFailures = 0;
        return afterChars < beforeChars;
    }

    private static long TotalChars(IReadOnlyList<PureAgentMessage> history)
    {
        long total = 0;
        foreach (var message in history) total += SizeOf(message);
        return total;
    }

    private async Task<bool> CompactIfNeededAsync(List<PureAgentMessage> history, string? modelId,
        CancellationToken cancellationToken, bool force = false, bool aggressive = false)
    {
        var result = await CompactCoreAsync(
            history, modelId, cancellationToken,
            force: force, aggressive: aggressive, fromOverflow: false,
            allowToolPruneFirst: false).ConfigureAwait(false);
        return result.Compacted;
    }

    private readonly record struct CompactionPassResult(bool Compacted, string? FailureReason = null);

    private readonly record struct PrefixForkOutcome(
        string? Summary,
        bool FallbackToTranscript,
        string? FailureReason = null);

    private sealed record LedgerCapture(
        List<string> WrittenFiles,
        List<string> ReadFiles,
        List<string> InvokedSkills,
        List<(string Command, string? ExitCode)> Commands,
        int FailedTools)
    {
        public IEnumerable<string> AllFiles => WrittenFiles.Concat(ReadFiles);
    }

    private async Task<CompactionPassResult> CompactCoreAsync(List<PureAgentMessage> history, string? modelId,
        CancellationToken cancellationToken, bool force, bool aggressive, bool fromOverflow,
        bool allowToolPruneFirst)
    {
        var limit = _contextResolved ? _resolvedContextTokens : null;
        var keepRecent = aggressive ? Math.Max(1, Parameters.RecentMessages / 2) : Parameters.RecentMessages;
        // 窗口已知时按真实窗口比例并封顶 ~24k tokens（72k chars），不再因 1 批并行工具调用直接撞满 8 条消息；
        // 窗口未知时保持原有字符/条数保护语义。
        var keepRecentChars = limit is { } context
            ? Math.Min((long)(context * (aggressive ? 0.08 : 0.15) * 3), aggressive ? 30_000L : 72_000L)
            : (aggressive ? 30_000L : 120_000L);

        List<PureAgentMessage> snapshot;
        int snapshotCount;
        lock (_gate)
        {
            snapshot = history.ToList();
            snapshotCount = snapshot.Count;
        }

        var total = TotalChars(snapshot);
        if (snapshot.Count <= keepRecent + 1) return new(false);
        if (!force && total <= PhysicalHistoryChars) return new(false);

        var system = snapshot.Count > 0 && snapshot[0].Role == PureAgentRole.System ? snapshot[0] : null;
        var start = system is null ? 0 : 1;

        var groups = NativeHistoryGroups.Enumerate(snapshot, start);
        if (groups.Count < 2) return new(false);
        if (groups.Any(group => !group.Complete))
            return new(false, "历史中存在未配对的工具调用记录，暂无法安全压缩。");

        // 至少保留最新完整组；该组自身超预算时也不拆开工具配对。
        // 窗口已知时按“组数 + 字符预算”倒推，避免单批并行 7 个工具占满 8 条消息导致尾窗口骤缩。
        var firstRecentGroup = groups.Count - 1;
        long recentChars = groups[firstRecentGroup].Characters;
        var recentCount = groups[firstRecentGroup].End - groups[firstRecentGroup].Start;
        var recentGroups = 1;
        while (firstRecentGroup > 1)
        {
            var previous = groups[firstRecentGroup - 1];
            var overCount = limit is not null
                ? recentGroups + 1 > keepRecent
                : recentCount + previous.End - previous.Start > keepRecent;
            if (overCount || recentChars + previous.Characters > keepRecentChars) break;
            firstRecentGroup--;
            recentChars += previous.Characters;
            recentCount += previous.End - previous.Start;
            recentGroups++;
        }

        var protectedEntries = Events.ProtectedEntries();
        var tailStart = groups[firstRecentGroup].Start;

        // L1 廉价确定性裁剪（Microcompact / Tool Pruner，严格只在换代边界执行，代内永不破坏前缀）：
        // 先在影子副本上折叠早先已消费的大段工具输出为带 recall 指针的拉式占位；
        // 只有能释放 ≥25% 体积并把占用降回安全线以下时才直接切新代，零 LLM 成本、零推理链丢失。
        // 若释放不足，则完全丢弃影子副本、原历史逐字节不动，让 L2 Prefix-Fork 吃满当前代 KV 缓存！
        if (allowToolPruneFirst && !fromOverflow && !aggressive && limit is > 0)
        {
            var triggerTokens = ComputeEffectiveTriggerTokens(limit.Value);
            if (TryCommitDeterministicToolPrune(
                    history, snapshot, snapshotCount, start, tailStart, total,
                    protectedEntries, triggerTokens))
            {
                return new(true);
            }
        }

        int coveredThrough = start;
        int omitted = 0;
        string? modelSummary = null;
        LedgerCapture? ledgerCapture = null;

        // L2 主机制：前缀复用压缩（Cache-Safe Prefix Fork）。
        // 保持与当前代逐字节一致的 System + Tools + Model + Reasoning + 完整历史前缀，
        // 仅在尾部追加一条压缩指令：命中供应商 KV 前缀缓存、一次消化全部早先完整组、避免冷预填充。
        if (!fromOverflow && TryGetReusableFrame(history, modelId, out var frame))
        {
            var fullCoveredThrough = groups[firstRecentGroup - 1].End;
            var fullOmitted = fullCoveredThrough - start;
            var fullCapture = CollectRangeLedger(snapshot, start, fullCoveredThrough);
            var fullFileHint = FormatFileHint(fullCapture);
            var previewLedger = BuildStateLedger(fullCapture, instructions: null, instructionSequences: null);
            var hasPriorSummary = HasExistingCompactionSummary(snapshot, start, fullCoveredThrough);
            var forkOutcome = await TrySummarizeWithPrefixForkAsync(
                snapshot, frame, modelId, fullOmitted, fullFileHint, previewLedger,
                hasPriorSummary, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(forkOutcome.Summary))
            {
                coveredThrough = fullCoveredThrough;
                omitted = fullOmitted;
                ledgerCapture = fullCapture;
                modelSummary = forkOutcome.Summary;
            }
            else if (!forkOutcome.FallbackToTranscript)
            {
                return new(false, $"上下文压缩失败：{forkOutcome.FailureReason ?? "摘要模型返回了空内容"}（历史未修改）。");
            }
        }

        // L2 兜底机制：截断转录摘要（仅在真实上下文超限、无可用代帧、换模型后首次压缩，
        // 或前缀复用请求超窗/误触发工具调用时启用）。
        if (modelSummary is null)
        {
            var transcriptOutcome = await TrySummarizeWithTranscriptAsync(
                snapshot, groups, start, firstRecentGroup, limit, modelId, cancellationToken).ConfigureAwait(false);
            if (!transcriptOutcome.Succeeded)
                return new(false, transcriptOutcome.FailureReason);
            coveredThrough = transcriptOutcome.CoveredThrough;
            omitted = coveredThrough - start;
            ledgerCapture = transcriptOutcome.Capture;
            modelSummary = transcriptOutcome.Summary;
        }

        var summary = $"[上下文摘要：早先 {omitted} 条消息已压缩]\n{modelSummary}";
        var ids = snapshot.Skip(start).Take(omitted).Select(m => m.EntryId).ToHashSet(StringComparer.Ordinal);
        var coveredEvents = Events.ReadWindow().Where(e => e.Message is { } m && ids.Contains(m.EntryId)).ToArray();
        if (coveredEvents.Length != 0)
            summary += $"\n[原文：recall from={coveredEvents[0].Sequence} to={coveredEvents[^1].Sequence}]";
        var note = new PureAgentMessage(PureAgentRole.Assistant, summary);

        // 计划是结构化待办，且不在对话文本里——摘要模型看不到它。
        var planSnapshot = CurrentPlanSnippet;
        var expectedCoveredIds = new string[coveredThrough - start];
        for (var i = 0; i < expectedCoveredIds.Length; i++)
            expectedCoveredIds[i] = snapshot[start + i].EntryId;

        // 历史是实时列表：提交前做区间稳定性（CAS）校验，并将异步摘要期间尾部新追加的消息一并保留，
        // 防止并发重入覆盖新历史或静默丢掉中途到达的 steer/inbound 消息。
        lock (_gate)
        {
            if (history.Count < coveredThrough)
                return new(false, "压缩期间会话历史已变更，已放弃过期摘要。");
            for (var i = 0; i < expectedCoveredIds.Length; i++)
            {
                if (!string.Equals(history[start + i].EntryId, expectedCoveredIds[i], StringComparison.Ordinal))
                    return new(false, "压缩期间被覆盖前缀已变更，已放弃过期摘要。");
            }

            // 未决请求、未获真实助手回执的答复及其所属完整批次原样保留；
            // 另附异步摘要期间在 snapshotCount 之后追加到尾部的新消息。
            var kept = new List<PureAgentMessage>();
            var liveProtected = Events.ProtectedEntries();
            if (liveProtected.Count != 0)
            {
                foreach (var group in groups.TakeWhile(g => g.End <= coveredThrough))
                {
                    if (liveProtected.Contains(snapshot[group.Start].EntryId))
                        kept.AddRange(snapshot.GetRange(group.Start, group.End - group.Start));
                }
            }
            kept.AddRange(snapshot.Skip(coveredThrough));
            if (history.Count > snapshotCount)
                kept.AddRange(history.Skip(snapshotCount));

            // 推拉式用户指令时间线：从不可变事件日志（优先，可自愈旧压缩残留）与被压缩前缀收集人类指令演变，
            // 排除已在 kept 中的当前活跃用户消息；按真实时间顺序置于 [上下文摘要] 之前（保留原 EntryId 与附件），
            // 彻底杜绝早先指令被倒置放到摘要之后充当“最新指令”，并在确定性台账中附带精简演进索引与 recall 指针。
            var keptEntryIds = new HashSet<string>(kept.Select(m => m.EntryId), StringComparer.Ordinal);
            var (pinnedInstructions, instructionSeqs) = CollectInstructionTimeline(snapshot, start, coveredThrough, keptEntryIds);
            var ledger = BuildStateLedger(ledgerCapture!, pinnedInstructions, instructionSeqs);

            history.Clear();
            if (system is not null) history.Add(GenerationPrefix?.Invoke() ?? system);
            history.AddRange(pinnedInstructions);
            history.Add(note);
            history.Add(new PureAgentMessage(PureAgentRole.Assistant, ledger));
            if (!string.IsNullOrWhiteSpace(planSnapshot))
                history.Add(new PureAgentMessage(PureAgentRole.Assistant,
                    $"[压缩时保留的计划快照]\n{planSnapshot}"));
            history.AddRange(kept);
            _lastPromptTokens = 0;
            ActivatePendingClient();
            NewGeneration("compact", history, BuildNextGenerationFrame(_requestedFrame ?? Events.Frame), modelSummary);
        }
        return new(true);
    }

    /// <summary>
    /// L1 确定性旧工具结果裁剪：只在影子副本上试算，释放足够空间并降回安全线才原子切新代。
    /// 严守前缀不破坏原则（代内不动历史；达线换代时才执行；释放不够则放弃副本，原历史完整交给 L2 Prefix-Fork）。
    /// </summary>
    private bool TryCommitDeterministicToolPrune(
        List<PureAgentMessage> liveHistory,
        List<PureAgentMessage> snapshot,
        int snapshotCount,
        int start,
        int tailStart,
        long beforeChars,
        HashSet<string> protectedEntries,
        long triggerTokens)
    {
        if (tailStart <= start || beforeChars <= 0) return false;

        // 预先构建 (batchEntryId, toolCallId) -> (toolName, target, eventSequence) 查找表，为被折叠项提供精确拉式指针。
        var callMeta = BuildToolCallMetadata(snapshot, start, tailStart);
        var (resultSeqs, messageSeqs) = BuildToolResultSequences();
        var batchEntryId = "";

        var pruned = new List<PureAgentMessage>(snapshot.Count);
        var prunedCount = 0;
        long freedChars = 0;

        for (var i = 0; i < snapshot.Count; i++)
        {
            var msg = snapshot[i];
            if (i < start || i >= tailStart)
            {
                pruned.Add(msg);
                continue;
            }
            if (msg.Role == PureAgentRole.Assistant)
            {
                batchEntryId = msg.EntryId;
                pruned.Add(msg);
                continue;
            }
            if (msg.Role != PureAgentRole.Tool ||
                protectedEntries.Contains(batchEntryId) ||
                protectedEntries.Contains(msg.EntryId))
            {
                pruned.Add(msg);
                continue;
            }

            var content = msg.Content ?? string.Empty;
            var hasImages = msg.Images is { Count: > 0 };
            if (content.StartsWith(PrunedToolPrefix, StringComparison.Ordinal) ||
                (content.Length <= ToolPruneMinChars && !hasImages))
            {
                pruned.Add(msg);
                continue;
            }

            var callId = msg.ToolCallId ?? "";
            var (toolName, target) = callMeta.TryGetValue((batchEntryId, callId), out var meta)
                ? meta
                : ("tool", "");
            var seq = resultSeqs.TryGetValue((batchEntryId, callId), out var exactSeq)
                ? exactSeq
                : (resultSeqs.TryGetValue(("", callId), out var fallbackSeq)
                    ? fallbackSeq
                    : (messageSeqs.TryGetValue(msg.EntryId, out var msgSeq) ? msgSeq : (long?)null));

            var label = string.IsNullOrWhiteSpace(target) ? toolName : $"{toolName}({target})";
            var imgNote = hasImages ? $" · 已折叠 {msg.Images!.Count} 张旧图片" : "";
            var exitCode = msg.ToolExitCode?.ToString() ?? TryReadExitCode(content);
            var exitNote = exitCode is not null ? $" · ExitCode {exitCode}" : (msg.ToolIsError == true ? " · 失败" : "");
            var pullHint = seq is { } s
                ? $"如需原文请调 recall from={s} to={s}"
                : "如需原文请用原工具按需重读";
            var placeholder = $"{PrunedToolPrefix}{label} · 原 {content.Length} 字符{imgNote}{exitNote}；{pullHint}]";

            if (placeholder.Length >= content.Length && !hasImages)
            {
                pruned.Add(msg);
                continue;
            }

            var folded = msg with { Content = placeholder, Images = null };
            freedChars += Math.Max(0, SizeOf(msg) - SizeOf(folded));
            prunedCount++;
            pruned.Add(folded);
        }

        if (prunedCount == 0 || freedChars < ToolPruneMinFreedChars) return false;
        if (freedChars * 4 < beforeChars) return false; // 至少释放 25% 才值得换代

        var afterChars = Math.Max(0, beforeChars - freedChars);
        var framingTokens = EstimateFramingTokens(pruned);
        var scaledTokens = _lastPromptTokens > 0
            ? (long)((double)_lastPromptTokens * afterChars / beforeChars)
            : afterChars / 2 + framingTokens;
        var afterEstTokens = Math.Max(afterChars / 3 + framingTokens, scaledTokens);
        if (afterEstTokens > (long)(triggerTokens * 0.78)) return false;

        lock (_gate)
        {
            if (liveHistory.Count < tailStart) return false;
            for (var i = start; i < tailStart; i++)
            {
                if (!string.Equals(liveHistory[i].EntryId, snapshot[i].EntryId, StringComparison.Ordinal))
                    return false;
            }
            if (liveHistory.Count > snapshotCount)
                pruned.AddRange(liveHistory.Skip(snapshotCount));

            if (pruned.Count > 0 && pruned[0].Role == PureAgentRole.System && GenerationPrefix?.Invoke() is { } freshPrefix)
                pruned[0] = freshPrefix;

            liveHistory.Clear();
            liveHistory.AddRange(pruned);
            _lastPromptTokens = 0;
            ActivatePendingClient();
            NewGeneration("compact", liveHistory, BuildNextGenerationFrame(_requestedFrame ?? Events.Frame));
        }
        return true;
    }

    private static long EstimateFramingTokens(IReadOnlyList<PureAgentMessage> messages)
    {
        long tokens = 0;
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            tokens += 32;
            if (m.Role == PureAgentRole.Tool) tokens += 16;
            if (m.ToolCalls is { Count: > 0 } calls) tokens += calls.Count * 24L;
        }
        return tokens;
    }

    private static Dictionary<(string BatchId, string CallId), (string Name, string Target)> BuildToolCallMetadata(
        List<PureAgentMessage> snapshot, int start, int endExclusive)
    {
        var map = new Dictionary<(string, string), (string, string)>();
        for (var i = start; i < endExclusive; i++)
        {
            var m = snapshot[i];
            if (m.Role != PureAgentRole.Assistant || m.ToolCalls is not { Count: > 0 } calls) continue;
            foreach (var call in calls)
                map[(m.EntryId, call.Id)] = (call.Name, SummarizeToolTarget(call));
        }
        return map;
    }

    private (Dictionary<(string BatchId, string CallId), long> Results, Dictionary<string, long> Messages) BuildToolResultSequences()
    {
        var results = new Dictionary<(string, string), long>();
        var messages = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var ev in Events.ReadWindow())
        {
            if (ev.Kind == "message" && ev.Message is { Role: PureAgentRole.Tool } toolMsg)
            {
                messages[toolMsg.EntryId] = ev.Sequence;
                continue;
            }
            if (ev.Kind != "result") continue;
            var callId = ev.Call?.Id ?? ev.Result?.Id;
            if (string.IsNullOrWhiteSpace(callId)) continue;
            if (!string.IsNullOrWhiteSpace(ev.BatchId))
                results[(ev.BatchId, callId)] = ev.Sequence;
            results[("", callId)] = ev.Sequence;
        }
        return (results, messages);
    }

    private static string SummarizeToolTarget(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(call.ArgumentsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return "";
            if (TryGetNonEmptyString(root, "path") is { } path) return ClipOneLine(path, 80);
            if (TryGetNonEmptyString(root, "file_path") is { } fp) return ClipOneLine(fp, 80);
            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                var names = new List<string>(3);
                var count = 0;
                foreach (var item in files.EnumerateArray())
                {
                    count++;
                    if (names.Count < 2 && TryExtractFilePath(item) is { } p) names.Add(p);
                }
                if (names.Count > 0)
                    return count > names.Count
                        ? ClipOneLine($"{string.Join(", ", names)} 等 {count} 个文件", 80)
                        : ClipOneLine(string.Join(", ", names), 80);
            }
            if (TryGetNonEmptyString(root, "command") is { } cmd) return ClipOneLine(cmd, 80);
            if (TryGetNonEmptyString(root, "pattern") is { } pat) return ClipOneLine(pat, 60);
            if (TryGetNonEmptyString(root, "query") is { } query) return ClipOneLine(query, 60);
            if (TryGetNonEmptyString(root, "action") is { } act) return ClipOneLine(act, 40);
        }
        catch
        {
            // 非法 JSON 不影响裁剪。
        }
        return "";
    }

    private static string ClipOneLine(string raw, int max)
    {
        var single = raw.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return single.Length <= max ? single : single[..max] + "…";
    }

    private static bool HasExistingCompactionSummary(List<PureAgentMessage> history, int start, int endExclusive)
    {
        for (var i = start; i < endExclusive && i < history.Count; i++)
        {
            var m = history[i];
            if (m.Role == PureAgentRole.Assistant &&
                m.Content is { Length: > 0 } c &&
                c.StartsWith("[上下文摘要", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private bool TryGetReusableFrame(List<PureAgentMessage> history, string? modelId, out GenerationFrame frame)
    {
        if (!ReferenceEquals(history, _history) || Events.Frame is not { } active)
        {
            frame = default!;
            return false;
        }
        var effective = string.IsNullOrWhiteSpace(modelId) ? _modelId : modelId;
        if (!string.IsNullOrWhiteSpace(effective) &&
            !string.IsNullOrWhiteSpace(active.Model) &&
            !string.Equals(effective, active.Model, StringComparison.Ordinal))
        {
            frame = default!;
            return false;
        }
        frame = active;
        return true;
    }

    private async Task<PrefixForkOutcome> TrySummarizeWithPrefixForkAsync(
        List<PureAgentMessage> history,
        GenerationFrame frame,
        string? modelId,
        int omitted,
        string fileHint,
        string ledger,
        bool hasPriorSummary,
        CancellationToken cancellationToken)
    {
        using var summarizeSpan = PerfTracer.Step("model.summarize", "mode", "prefix-fork");
        summarizeSpan.Tag("omittedMessages", omitted);
        var requestModel = frame.Model ?? modelId ?? _modelId;
        var baseMessages = ImageInput?.Invoke(requestModel) == false
            ? NativeAgentLoop.WithoutImages(history)
            : history.ToArray();
        var forkMessages = new PureAgentMessage[baseMessages.Length + 1];
        Array.Copy(baseMessages, forkMessages, baseMessages.Length);
        forkMessages[^1] = new PureAgentMessage(PureAgentRole.User,
            HandoverInstruction?.Invoke() ?? BuildPrefixForkPrompt(omitted, fileHint, ledger, hasPriorSummary));

        var forkRequest = new PureModelRequest(
            forkMessages,
            frame.Names,
            requestModel,
            frame.Tools,
            frame.Reasoning,
            NativeWebSearch: frame.NativeWebSearch);

        try
        {
            var response = await InvokeSummarizerAsync(forkRequest, cancellationToken).ConfigureAwait(false);
            TagSummarizeUsage(summarizeSpan, response.Usage);
            if (response.ToolCalls.Count > 0)
            {
                summarizeSpan.Tag("fallback", "tool-calls");
                return new(null, FallbackToTranscript: true);
            }
            if (!string.IsNullOrWhiteSpace(response.Text))
                return new(response.Text, FallbackToTranscript: false);
            return new(null, FallbackToTranscript: false, FailureReason: "摘要模型返回了空内容");
        }
        catch (OperationCanceledException)
        {
            summarizeSpan.Cancel();
            throw;
        }
        catch (ModelClientException ex) when (NativeAgentLoop.IsContextOverflow(ex))
        {
            summarizeSpan.Tag("fallback", "context-overflow");
            return new(null, FallbackToTranscript: true);
        }
        catch (Exception ex)
        {
            summarizeSpan.Fail(ex.GetType().Name);
            return new(null, FallbackToTranscript: false, FailureReason: SummarizeException(ex));
        }
    }

    private readonly record struct TranscriptSummaryOutcome(
        bool Succeeded,
        int CoveredThrough,
        string? Summary,
        LedgerCapture? Capture,
        string? FailureReason = null);

    private async Task<TranscriptSummaryOutcome> TrySummarizeWithTranscriptAsync(
        List<PureAgentMessage> history,
        IReadOnlyList<NativeHistoryGroups.Group> groups,
        int start,
        int firstRecentGroup,
        long? limit,
        string? modelId,
        CancellationToken cancellationToken)
    {
        var transcriptBudget = limit is { } contextBudget
            ? Math.Clamp((long)(contextBudget * 0.25 * 3), 30_000, 240_000)
            : 60_000;
        // 摘要输入必须逐条截断：单个超大工具结果若原样渲染，会永久挤不进 transcriptBudget，
        // 导致 coveredThrough 停在它之前、整个大组被原样保留，尾预算形同虚设。
        const int summaryContentChars = 6_000;
        const int summaryArgumentsChars = 800;

        // Summary coverage is a prefix of complete groups. A group is retired only when its
        // entire transcript fit the budget; an oversized group and every later message stay live.
        var coveredThrough = start;
        var transcript = new StringBuilder();
        var writtenFiles = new List<string>();
        var readFiles = new List<string>();
        var invokedSkills = new List<string>();
        var commands = new List<(string Command, string? ExitCode)>();
        var pendingCommands = new Dictionary<string, int>(StringComparer.Ordinal);
        var failedTools = 0;
        foreach (var group in groups.Take(firstRecentGroup))
        {
            // Cost the group before rendering so one oversized group cannot build an
            // unbounded string. The estimate and the renderer must count the same fields.
            long groupCost = 0;
            for (var i = group.Start; i < group.End; i++)
            {
                var message = history[i];
                groupCost += message.Role.ToString().Length + 2 +
                             ClipForSummary(message.Content ?? string.Empty, summaryContentChars).Length +
                             Environment.NewLine.Length;
                if (message.ToolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                        groupCost += "  [tool_call] ".Length + call.Name.Length + 1 +
                                     ClipForSummary(call.ArgumentsJson, summaryArgumentsChars).Length +
                                     Environment.NewLine.Length;
                }
            }
            if (transcript.Length + groupCost > transcriptBudget) break;

            for (var i = group.Start; i < group.End; i++)
            {
                var message = history[i];
                // ToolCallId is scoped to one assistant tool-call batch, not the whole history.
                if (message.Role != PureAgentRole.Tool) pendingCommands.Clear();
                transcript.Append(message.Role).Append(": ").AppendLine(
                    ClipForSummary(message.Content ?? string.Empty, summaryContentChars));
                if (message.ToolCalls is { Count: > 0 } calls)
                {
                    foreach (var call in calls)
                    {
                        CollectTouchedArtifacts(call, writtenFiles, readFiles, invokedSkills);
                        CollectCommand(call, commands, pendingCommands);
                        transcript.Append("  [tool_call] ").Append(call.Name).Append(' ')
                            .AppendLine(ClipForSummary(call.ArgumentsJson, summaryArgumentsChars));
                    }
                }
                if (message.Role == PureAgentRole.Tool && message.Content is { Length: > 0 } toolText)
                {
                    if (toolText.Contains("tool_use_error", StringComparison.Ordinal)) failedTools++;
                    if (message.ToolCallId is { } id && pendingCommands.Remove(id, out var commandIndex))
                        commands[commandIndex] = (commands[commandIndex].Command, TryReadExitCode(toolText));
                }
            }
            coveredThrough = group.End;
        }

        var omitted = coveredThrough - start;
        if (omitted == 0)
            return new(false, start, null, null, "最旧的消息组体积超过单次摘要预算，未修改历史。");

        var capture = new LedgerCapture(writtenFiles, readFiles, invokedSkills, commands, failedTools);
        var fileHint = FormatFileHint(capture);
        var previewLedger = BuildStateLedger(capture, instructions: null, instructionSequences: null);
        var hasPriorSummary = HasExistingCompactionSummary(history, start, coveredThrough);
        var mergeHint = hasPriorSummary
            ? "\n注意：对话开头已包含旧摘要，请直接输出合并更新后的单份精简摘要，不要重复粘贴旧摘要内容。"
            : "";

        using var summarizeSpan = PerfTracer.Step("model.summarize", "mode", "transcript");
        summarizeSpan.Tag("omittedMessages", omitted);
        try
        {
            var summaryRequest = new PureModelRequest(
                new[]
                {
                    new PureAgentMessage(PureAgentRole.System,
                        HandoverInstruction?.Invoke() ?? "你是编码 Agent 的上下文压缩器。把以下对话压缩为可继续工作的交接摘要。" +
                        SummarySectionsPrompt + mergeHint),
                    new PureAgentMessage(PureAgentRole.User,
                        $"{fileHint}\n{previewLedger}\n\n--- 对话记录 ---\n{transcript}")
                },
                Array.Empty<string>(), modelId);
            var response = await InvokeSummarizerAsync(summaryRequest, cancellationToken).ConfigureAwait(false);
            TagSummarizeUsage(summarizeSpan, response.Usage);
            if (string.IsNullOrWhiteSpace(response.Text))
                return new(false, start, null, null, "上下文压缩失败：摘要模型返回了空内容（历史未修改）。");
            return new(true, coveredThrough, response.Text, capture);
        }
        catch (OperationCanceledException)
        {
            summarizeSpan.Cancel();
            throw;
        }
        catch (Exception ex)
        {
            summarizeSpan.Fail(ex.GetType().Name);
            return new(false, start, null, null, $"上下文压缩失败：{SummarizeException(ex)}（历史未修改）。");
        }
    }

    private async Task<PureModelResponse> InvokeSummarizerAsync(PureModelRequest request, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return _modelClient is IStreamingModelClient streamingClient
                    ? await streamingClient.GenerateStreamingAsync(request, ModelStreamCallbacks.None, cancellationToken).ConfigureAwait(false)
                    : await _modelClient.GenerateAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt <= SummarizerMaxTransientRetries && ModelRetryPolicy.IsRetryable(ex))
            {
                await ModelRetryPolicy.DelayBeforeRetryAsync(attempt, ex, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void TagSummarizeUsage(PerfSpan span, PureUsage? usage)
    {
        if (usage is not { IsEmpty: false }) return;
        if (usage.InputTokens is { } input) span.Tag("promptTokens", input);
        if (usage.CacheReadTokens is { } cached) span.Tag("cachedTokens", cached);
        if (usage.OutputTokens is { } output) span.Tag("completionTokens", output);
    }

    private static string BuildPrefixForkPrompt(int omitted, string fileHint, string ledger, bool hasPriorSummary) =>
        $"[系统内部指令：上下文压缩]\n" +
        $"当前会话正在执行上下文压缩（将压缩早先 {omitted} 条消息并切换到新代继续工作）。\n" +
        "请直接基于以上完整对话历史输出一份可供继续工作的交接摘要。\n" +
        (hasPriorSummary ? "注意：对话前部已存在旧摘要，请直接合并更新成单份精简摘要，不要叠加照抄旧摘要。\n" : "") +
        "硬性要求：不要调用任何工具（工具声明仅为复用前缀缓存而保留），不要继续执行原任务，不要输出寒暄或解释，直接输出摘要正文。\n" +
        SummarySectionsPrompt + "\n\n" +
        "以下确定性事实供核对（压缩后会由内核一并保留）：\n" +
        fileHint + "\n" + ledger;

    private static LedgerCapture CollectRangeLedger(
        List<PureAgentMessage> history, int start, int coveredThrough)
    {
        var writtenFiles = new List<string>();
        var readFiles = new List<string>();
        var invokedSkills = new List<string>();
        var commands = new List<(string Command, string? ExitCode)>();
        var pendingCommands = new Dictionary<string, int>(StringComparer.Ordinal);
        var failedTools = 0;
        for (var i = start; i < coveredThrough; i++)
        {
            var message = history[i];
            // ToolCallId is scoped to one assistant tool-call batch, not the whole history.
            if (message.Role != PureAgentRole.Tool) pendingCommands.Clear();
            if (message.ToolCalls is { Count: > 0 } calls)
            {
                foreach (var call in calls)
                {
                    CollectTouchedArtifacts(call, writtenFiles, readFiles, invokedSkills);
                    CollectCommand(call, commands, pendingCommands);
                }
            }
            if (message.Role == PureAgentRole.Tool && message.Content is { Length: > 0 } toolText)
            {
                if (toolText.Contains("tool_use_error", StringComparison.Ordinal)) failedTools++;
                if (message.ToolCallId is { } id && pendingCommands.Remove(id, out var commandIndex))
                    commands[commandIndex] = (commands[commandIndex].Command, TryReadExitCode(toolText));
            }
        }
        return new LedgerCapture(writtenFiles, readFiles, invokedSkills, commands, failedTools);
    }

    private static string FormatFileHint(LedgerCapture capture)
    {
        var all = capture.AllFiles.Take(20).ToArray();
        return all.Length > 0
            ? $"涉及文件（按出现顺序，最多 20 个）：{string.Join(", ", all)}"
            : "涉及文件：未从工具调用中识别";
    }

    private static string SummarizeException(Exception ex)
    {
        var msg = ex.GetBaseException().Message?.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (string.IsNullOrWhiteSpace(msg)) return ex.GetType().Name;
        return msg.Length <= 180 ? msg : msg[..180] + "…";
    }

    /// <summary>
    /// 摘要输入逐条截断；标记显式给出省略字符数，成本估算与最终渲染共用同一结果。
    /// 只作用于将被摘要替换的前缀，保留尾组的原文不受影响。
    /// </summary>
    private static string ClipForSummary(string text, int max)
    {
        if (text.Length <= max) return text;
        return string.Concat(text.AsSpan(0, max), $"…[truncated {text.Length - max} chars]");
    }

    private static int SizeOf(PureAgentMessage message)
    {
        var size = (message.Content?.Length ?? 0) + (message.ReasoningContent?.Length ?? 0);
        if (message.ToolCalls is { Count: > 0 } calls)
            size += calls.Sum(call => call.ArgumentsJson.Length);
        return size;
    }

    /// <summary>
    /// 收集需要保留的用户指令（保持时间正序）。
    ///
    /// 总量在预算内时全部逐字保留；超出预算时，首轮指令最多占有限锚点配额，
    /// 剩余预算从最新往回分配，绝不允许一条携带大附件预览的首轮消息吃光预算、
    /// 把后续纠偏与最新目标全部挤掉。
    /// </summary>
    private List<PureAgentMessage> FindPinnedInstructions(List<PureAgentMessage> history, int start) =>
        FindPinnedInstructionsRange(history, start, history.Count, excludedEntryIds: null);

    private (List<PureAgentMessage> Instructions, Dictionary<string, long> Sequences) CollectInstructionTimeline(
        List<PureAgentMessage> snapshot,
        int start,
        int coveredThrough,
        HashSet<string> excludedEntryIds)
    {
        var seqByEntry = new Dictionary<string, long>(StringComparer.Ordinal);
        var fromEvents = new List<PureAgentMessage>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);

        // 优先从不可变事件日志重放自最近一次 reset 之后的全部真实人类指令（若前代旧压缩曾丢失纠偏指令，可在此自动自愈）；
        // 再补入仅存在于内存历史中尚未落盘的指令。
        var allEvents = Events.ReadWindow();
        var scanFrom = 0;
        for (var i = allEvents.Count - 1; i >= 0; i--)
        {
            if (allEvents[i].Kind == "generation" &&
                string.Equals(allEvents[i].Detail, "reset", StringComparison.Ordinal))
            {
                scanFrom = i + 1;
                break;
            }
        }
        for (var i = scanFrom; i < allEvents.Count; i++)
        {
            var ev = allEvents[i];
            if (ev.Kind != "message" || ev.Message is not { } msg) continue;
            seqByEntry[msg.EntryId] = ev.Sequence;
            if (!IsHumanInstructionMessage(msg, excludedEntryIds)) continue;
            if (seenIds.Add(msg.EntryId))
                fromEvents.Add(msg);
        }

        var limit = Math.Min(coveredThrough, snapshot.Count);
        for (var i = start; i < limit; i++)
        {
            var msg = snapshot[i];
            if (!IsHumanInstructionMessage(msg, excludedEntryIds)) continue;
            if (seenIds.Add(msg.EntryId))
                fromEvents.Add(msg);
        }

        var budgetChars = ComputeInstructionBudgetChars(_contextResolved ? _resolvedContextTokens : null);
        return (ApplyInstructionBudget(fromEvents, budgetChars), seqByEntry);
    }

    private List<PureAgentMessage> FindPinnedInstructionsRange(
        List<PureAgentMessage> history,
        int start,
        int endExclusive,
        HashSet<string>? excludedEntryIds)
    {
        var limit = Math.Min(endExclusive, history.Count);
        var candidates = new List<PureAgentMessage>();
        for (var i = start; i < limit; i++)
        {
            var message = history[i];
            if (IsHumanInstructionMessage(message, excludedEntryIds))
                candidates.Add(message);
        }
        return ApplyInstructionBudget(candidates, ComputeInstructionBudgetChars(_contextResolved ? _resolvedContextTokens : null));
    }

    private bool IsHumanInstructionMessage(PureAgentMessage message, HashSet<string>? excludedEntryIds)
    {
        if (message.Role != PureAgentRole.User) return false;
        if (excludedEntryIds is not null && excludedEntryIds.Contains(message.EntryId)) return false;
        if (message.Origin is PureAgentMessage.OriginKernelNote or PureAgentMessage.OriginBackgroundNotification)
            return false;
        if (string.IsNullOrWhiteSpace(message.Content)) return false;
        var content = message.Content;
        // 入站消息即使渲染为 User，也只有非外部的人类/操作者指令可以占用钉选预算。
        // 来源来自日志的接收与消费关联，不受正文、渲染风格或重载影响。
        var instruction = Events.InboundInstruction(message.EntryId);
        if (instruction == false) return false;
        if (message.Origin is null && instruction is null && (content.StartsWith("【", StringComparison.Ordinal) ||
            content.StartsWith("[上下文摘要", StringComparison.Ordinal) ||
            content.StartsWith("[压缩时保留的状态台账]", StringComparison.Ordinal) ||
            content.StartsWith("[预算提示]", StringComparison.Ordinal) ||
            content.StartsWith("[压缩时保留的计划快照]", StringComparison.Ordinal))) return false;
        return true;
    }

    /// <summary>
    /// 按模型真实上下文窗口比例计算历史指令保留字符预算（约 3.5% 窗口，封底 8,000、封顶 64,000 字符）；
    /// 窗口未知时回落 8,000 字符安全基线。
    /// </summary>
    internal static int ComputeInstructionBudgetChars(long? contextTokens) =>
        contextTokens is > 0
            ? (int)Math.Clamp((long)(contextTokens.Value * 3.5 * 0.035), 8_000L, 64_000L)
            : 8_000;

    internal static List<PureAgentMessage> ApplyInstructionBudget(List<PureAgentMessage> candidates, int budgetChars = 8_000)
    {
        budgetChars = Math.Max(1_000, budgetChars);
        var firstAnchorCap = Math.Max(1_500, budgetChars * 3 / 16);
        var latestCap = Math.Max(3_000, budgetChars * 3 / 8);
        var perRecentCap = Math.Max(1_500, budgetChars * 3 / 16);
        const int minFragmentChars = 200;

        if (candidates.Count == 0) return candidates;
        long totalChars = 0;
        for (var i = 0; i < candidates.Count; i++) totalChars += candidates[i].Content.Length;
        if (totalChars <= budgetChars) return candidates;
        if (candidates.Count == 1)
            return [ClipPinnedInstruction(candidates[0], budgetChars)];

        var firstAnchor = ClipPinnedInstruction(candidates[0], firstAnchorCap);
        var remaining = budgetChars - firstAnchor.Content.Length;

        long tailChars = 0;
        for (var i = 1; i < candidates.Count; i++) tailChars += candidates[i].Content.Length;
        if (tailChars <= remaining)
        {
            var all = new List<PureAgentMessage>(candidates.Count) { firstAnchor };
            for (var i = 1; i < candidates.Count; i++) all.Add(candidates[i]);
            return all;
        }

        // First pass: fill from latest backward with proportional per-message caps.
        var selectedIndices = new List<int>();
        var allocatedLengths = new List<int>();
        for (var i = candidates.Count - 1; i >= 1; i--)
        {
            if (remaining < minFragmentChars && selectedIndices.Count > 0) break;
            var cap = i == candidates.Count - 1
                ? Math.Min(latestCap, remaining)
                : Math.Min(perRecentCap, remaining);
            if (cap <= 0) break;
            var take = Math.Min(candidates[i].Content.Length, cap);
            selectedIndices.Add(i);
            allocatedLengths.Add(take);
            remaining -= take;
        }

        // Water-filling pass: if every recent candidate was visited and budget still remains,
        // give leftover chars to clipped recent messages (newest first) rather than wasting budget.
        for (var k = 0; k < selectedIndices.Count && remaining > 0; k++)
        {
            var fullLen = candidates[selectedIndices[k]].Content.Length;
            var deficit = fullLen - allocatedLengths[k];
            if (deficit <= 0) continue;
            var add = Math.Min(deficit, remaining);
            allocatedLengths[k] += add;
            remaining -= add;
        }

        var pinned = new List<PureAgentMessage>(1 + selectedIndices.Count) { firstAnchor };
        for (var k = selectedIndices.Count - 1; k >= 0; k--)
            pinned.Add(ClipPinnedInstruction(candidates[selectedIndices[k]], allocatedLengths[k]));
        return pinned;
    }

    private static PureAgentMessage ClipPinnedInstruction(PureAgentMessage message, int maxChars)
    {
        var content = message.Content ?? string.Empty;
        if (content.Length <= maxChars || maxChars <= 0) return message;
        const int maxSuffixReserve = 32;
        if (maxChars <= maxSuffixReserve)
        {
            var cut = Math.Max(1, maxChars);
            if (cut < content.Length && char.IsHighSurrogate(content[cut - 1])) cut--;
            return message with { Content = content[..Math.Max(1, cut)], Images = null };
        }

        var keep = Math.Max(1, maxChars - maxSuffixReserve);
        if (keep < content.Length && char.IsHighSurrogate(content[keep - 1])) keep--;
        var suffix = $"\n…[早先指令已截断 {content.Length - keep} 字符]";
        var extra = maxChars - (keep + suffix.Length);
        if (extra > 0 && keep + extra < content.Length)
        {
            var nextKeep = keep + extra;
            if (char.IsHighSurrogate(content[nextKeep - 1])) nextKeep--;
            if (nextKeep > keep)
            {
                var nextSuffix = $"\n…[早先指令已截断 {content.Length - nextKeep} 字符]";
                if (nextKeep + nextSuffix.Length <= maxChars)
                {
                    keep = nextKeep;
                    suffix = nextSuffix;
                }
            }
        }
        return message with { Content = string.Concat(content.AsSpan(0, keep), suffix), Images = null };
    }

    /// <summary>
    /// 构造推拉式确定性状态台账：用户指令演变时间线（标明以最新为准）、已写/已读文件（支持批量工具）、
    /// 已激活技能索引、执行过的命令与退出码、失败工具次数。
    /// 仅推送轻量索引与指针，长原文由模型按需经 recall / read_file 拉取。
    /// </summary>
    private static string BuildStateLedger(
        LedgerCapture capture,
        IReadOnlyList<PureAgentMessage>? instructions,
        IReadOnlyDictionary<string, long>? instructionSequences)
    {
        var builder = new StringBuilder();
        builder.AppendLine("[压缩时保留的状态台账]");

        if (instructions is { Count: > 0 })
        {
            builder.AppendLine("用户指令演变（按先后顺序；若后续指令纠正或覆盖早先范围，以最新一条为准，严禁退回已废止的旧范围）：");
            for (var i = 0; i < instructions.Count; i++)
            {
                var msg = instructions[i];
                var tag = instructions.Count == 1
                    ? "当前目标"
                    : i == instructions.Count - 1
                        ? "最新指令"
                        : i == 0
                            ? "早先首轮"
                            : "后续指令";
                var seqRef = instructionSequences is not null && instructionSequences.TryGetValue(msg.EntryId, out var seq)
                    ? $" (recall from={seq} to={seq})"
                    : "";
                builder.Append(i + 1).Append(". [").Append(tag).Append(']').Append(seqRef).Append(' ')
                    .AppendLine(ClipOneLine(msg.Content, 120));
            }
        }

        // 保持“已改文件：”字段名，优先列写/编辑文件；若未写入仅读取则列出读取文件并清晰区分。
        if (capture.WrittenFiles.Count > 0)
        {
            builder.Append("已改文件：").AppendLine(string.Join(", ", capture.WrittenFiles.Take(20)));
            var readOnly = capture.ReadFiles
                .Where(r => !capture.WrittenFiles.Contains(r, StringComparer.OrdinalIgnoreCase))
                .Take(12)
                .ToArray();
            if (readOnly.Length > 0)
                builder.Append("已读文件（按需 read_file 拉取）：").AppendLine(string.Join(", ", readOnly));
        }
        else if (capture.ReadFiles.Count > 0)
        {
            builder.Append("已改文件（仅涉及读取）：").AppendLine(string.Join(", ", capture.ReadFiles.Take(20)));
        }
        else
        {
            builder.AppendLine("已改文件：无（或未识别）");
        }

        if (capture.InvokedSkills.Count > 0)
            builder.Append("已激活技能（按需 skill 拉取）：").AppendLine(string.Join(", ", capture.InvokedSkills.Take(12)));

        if (capture.Commands.Count > 0)
        {
            builder.AppendLine("命令调用及退出码（最近 8 条；未知不代表已执行）：");
            var startIndex = Math.Max(0, capture.Commands.Count - 8);
            for (var i = startIndex; i < capture.Commands.Count; i++)
            {
                var code = capture.Commands[i].ExitCode ?? "未知";
                var value = capture.Commands[i].Command;
                var command = value.Length > 160 ? value[..160] + "…" : value;
                builder.Append("- `").Append(command).Append("` → ExitCode ").AppendLine(code);
            }
        }

        builder.Append("失败工具结果：").Append(capture.FailedTools).AppendLine(" 次");
        return builder.ToString().TrimEnd();
    }

    private static void CollectCommand(PureToolCall call,
        List<(string Command, string? ExitCode)> commands, Dictionary<string, int> pendingCommands)
    {
        if (!string.Equals(call.Name, "run_command", StringComparison.Ordinal)) return;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            if (document.RootElement.TryGetProperty("command", out var command) &&
                command.GetString() is { Length: > 0 } value)
            {
                pendingCommands[call.Id] = commands.Count;
                commands.Add((value.Replace('\n', ' '), null));
            }
        }
        catch
        {
            // 参数非法时跳过，不影响压缩。
        }
    }

    /// <summary>从 run_command 结果头部读取退出码（跳过写入隔离/超时横幅行后匹配 `ExitCode: N`）。</summary>
    private static string? TryReadExitCode(string content)
    {
        const string prefix = "ExitCode:";
        var pos = 0;
        for (var lineIndex = 0; lineIndex < 3 && pos < content.Length; lineIndex++)
        {
            var newline = content.IndexOf('\n', pos);
            var end = newline < 0 ? content.Length : newline;
            var line = content.AsSpan(pos, end - pos).TrimEnd('\r');
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                var value = line[prefix.Length..].Trim();
                return value.Length == 0 ? null : value.ToString();
            }
            if (!line.StartsWith("[此命令在写入隔离下执行]", StringComparison.Ordinal) &&
                !line.StartsWith("命令执行超时", StringComparison.Ordinal) &&
                !line.StartsWith("命令在启动阶段超时", StringComparison.Ordinal))
                return null;
            if (newline < 0) break;
            pos = newline + 1;
        }
        return null;
    }

    private static void CollectTouchedArtifacts(
        PureToolCall call,
        List<string> writtenFiles,
        List<string> readFiles,
        List<string> invokedSkills)
    {
        if (string.Equals(call.Name, "skill", StringComparison.Ordinal))
        {
            try
            {
                using var doc = JsonDocument.Parse(call.ArgumentsJson);
                var name = TryGetNonEmptyString(doc.RootElement, "name") ??
                           TryGetNonEmptyString(doc.RootElement, "skill");
                if (name is not null && !invokedSkills.Contains(name, StringComparer.OrdinalIgnoreCase))
                    invokedSkills.Add(name);
            }
            catch { }
            return;
        }

        var isWrite = call.Name is "write_file" or "edit_file";
        var isRead = call.Name is "read_file";
        if (!isWrite && !isRead) return;

        var target = isWrite ? writtenFiles : readFiles;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            AddUniquePath(target, TryGetNonEmptyString(root, "path"));
            AddUniquePath(target, TryGetNonEmptyString(root, "file_path"));
            if (root.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in files.EnumerateArray())
                    AddUniquePath(target, TryExtractFilePath(item));
            }
        }
        catch
        {
            // 参数不是合法 JSON 时只跳过文件名提取，不影响压缩本身。
        }
    }

    private static string? TryExtractFilePath(JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.String => item.GetString() is { Length: > 0 } s ? s : null,
        JsonValueKind.Object => TryGetNonEmptyString(item, "path") ?? TryGetNonEmptyString(item, "file_path"),
        _ => null,
    };

    private static string? TryGetNonEmptyString(JsonElement obj, string propertyName) =>
        obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(propertyName, out var prop) &&
        prop.ValueKind == JsonValueKind.String &&
        prop.GetString() is { Length: > 0 } value
            ? value
            : null;

    private static void AddUniquePath(List<string> target, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && !target.Contains(path, StringComparer.OrdinalIgnoreCase))
            target.Add(path);
    }

    /// <summary>未配置模型端点时的显式失败客户端；不伪造任何模型回复。</summary>
    private sealed class UnconfiguredModelClient : IPureModelClient
    {
        public Task<PureModelResponse> GenerateAsync(PureModelRequest request,
            CancellationToken cancellationToken = default) =>
            throw new ModelClientException(ModelClientErrorKind.InvalidRequest,
                "未配置模型端点：请在设置中填写 Base URL 与模型后再发送消息。");
    }
}
