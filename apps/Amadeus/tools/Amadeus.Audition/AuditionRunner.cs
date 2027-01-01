using Amadeus.Mind;
using Fumo.Kernel;
using Fumo.Protocols;

namespace Amadeus.Audition;

/// <summary>试镜执行结果（含盲测视图、独立 key.json 对照表与输出文件路径）。</summary>
public sealed record AuditionRunOutput(
    IReadOnlyList<BlindSceneView> Scenes,
    AuditionKeyDocument Key,
    string HtmlPath,
    string KeyPath);

/// <summary>
/// 人设挑模型试镜 + 第 8 步长跑验收（--after &lt;events.jsonl&gt;）执行器：
/// - 提示词严格经由真正的 PersonaPromptBuilder.BuildPrefix 生成，绝不另写一份；
/// - 传入 --after 时以只读方式载入日志最后一代的前缀与历史，绝不回写日志，并对每个场景生成“刚醒来”与“长聊之后”两份盲测回答；
/// - 单个模型调用失败自动隔离并标记为“没答上来”，不影响其他模型。
/// </summary>
public sealed class AuditionRunner
{
    public const string FailedDisplayText = "没答上来";

    private readonly Func<AuditionModelSpec, IPureModelClient> _clientFactory;
    private readonly Func<DateTimeOffset> _now;

    public AuditionRunner(
        Func<AuditionModelSpec, IPureModelClient>? clientFactory = null,
        Func<DateTimeOffset>? now = null)
    {
        _clientFactory = clientFactory ?? CreateLiveClient;
        _now = now ?? (() => DateTimeOffset.Now);
    }

    public async Task<AuditionRunOutput> RunAsync(
        PersonaBundle persona,
        IReadOnlyList<AuditionScene> scenes,
        IReadOnlyList<AuditionModelSpec> models,
        string outputDir,
        string? afterLogPath = null,
        int? shuffleSeed = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(persona);
        ArgumentNullException.ThrowIfNull(scenes);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDir);
        if (scenes.Count == 0) throw new ArgumentException("至少需要一个场景。", nameof(scenes));
        if (models.Count == 0) throw new ArgumentException("至少需要一个模型。", nameof(models));

        var now = _now();
        var rng = shuffleSeed.HasValue ? new Random(shuffleSeed.Value) : Random.Shared;

        // 1. 若给了 --after <events.jsonl>，严格只读载入最后一代的前缀和对话上下文（绝不修改原文件）
        AfterLogSnapshot? afterSnapshot = null;
        if (!string.IsNullOrWhiteSpace(afterLogPath))
            afterSnapshot = LoadAfterLogReadOnly(afterLogPath, persona, now);

        // 2. 构造候选臂列表：未传 --after 时每个模型 1 个臂（fresh）；传 --after 时每个模型 2 个臂（fresh + after）
        var rawArms = new List<CandidateArm>();
        foreach (var spec in models)
        {
            rawArms.Add(new CandidateArm(spec, Source: "fresh", AfterSnapshot: null));
            if (afterSnapshot is not null)
                rawArms.Add(new CandidateArm(spec, Source: "after", AfterSnapshot: afterSnapshot));
        }

        // 给候选臂随机分配不透明盲测组编号（G1, G2, ...），避免组号顺序泄露谁是 fresh 谁是 after
        var shuffledArms = rawArms.ToList();
        Shuffle(shuffledArms, rng);
        var armWithGroup = new List<(CandidateArm Arm, string BlindGroupId)>(shuffledArms.Count);
        var keyGroups = new List<AuditionKeyGroup>(shuffledArms.Count);
        for (var i = 0; i < shuffledArms.Count; i++)
        {
            var groupId = $"G{i + 1}";
            armWithGroup.Add((shuffledArms[i], groupId));
            keyGroups.Add(new AuditionKeyGroup(groupId, shuffledArms[i].Spec.EffectiveName, shuffledArms[i].Spec.Model, shuffledArms[i].Source));
        }

        // 为每个模型构造一次客户端（失败延迟到调用阶段捕获，保证单模型配置异常也不影响其余模型）
        var clients = new Dictionary<AuditionModelSpec, (IPureModelClient? Client, string? InitError)>();
        foreach (var spec in models)
        {
            try
            {
                clients[spec] = (_clientFactory(spec), null);
            }
            catch (Exception ex)
            {
                clients[spec] = (null, ex.Message);
            }
        }

        // 3. 逐场景让每个候选臂独立作答，顺序在每个场景内再次打乱
        var sceneViews = new List<BlindSceneView>(scenes.Count);
        var keyOptions = new List<AuditionKeyOption>(scenes.Count * armWithGroup.Count);
        var ownerPlace = ChatPlaceRules.DefaultOwnerPlace;

        foreach (var scene in scenes)
        {
            var sceneOrder = armWithGroup.ToList();
            Shuffle(sceneOrder, rng);

            var optionViews = new List<BlindOptionView>(sceneOrder.Count);
            for (var idx = 0; idx < sceneOrder.Count; idx++)
            {
                var (arm, groupId) = sceneOrder[idx];
                var optionId = $"{scene.Id}-opt-{idx + 1}";
                var label = $"方案 {(char)('A' + (idx % 26))}{(idx >= 26 ? (idx / 26 + 1).ToString() : string.Empty)}";

                var (spoken, inner, failed, error) = await EvaluateCandidateAsync(
                    persona,
                    arm,
                    clients[arm.Spec],
                    scene,
                    ownerPlace,
                    now,
                    ct).ConfigureAwait(false);

                optionViews.Add(new BlindOptionView(optionId, groupId, label, spoken, inner, failed));
                keyOptions.Add(new AuditionKeyOption(
                    scene.Id,
                    optionId,
                    label,
                    groupId,
                    arm.Spec.EffectiveName,
                    arm.Spec.Model,
                    arm.Source,
                    failed,
                    error));
            }

            sceneViews.Add(new BlindSceneView(scene.Id, scene.Context, scene.Heard, optionViews));
        }

        var keyDoc = new AuditionKeyDocument(now, afterSnapshot is not null, keyGroups, keyOptions);
        Directory.CreateDirectory(outputDir);
        var htmlPath = Path.Combine(outputDir, "audition.html");
        var keyPath = Path.Combine(outputDir, "key.json");

        File.WriteAllText(htmlPath, AuditionHtmlRenderer.Render(sceneViews, keyGroups.Select(g => g.BlindGroupId).ToArray()));
        File.WriteAllText(keyPath, AuditionFiles.SerializeKey(keyDoc));

        return new AuditionRunOutput(sceneViews, keyDoc, htmlPath, keyPath);
    }

    private static async Task<(string Spoken, string Inner, bool Failed, string? Error)> EvaluateCandidateAsync(
        PersonaBundle persona,
        CandidateArm arm,
        (IPureModelClient? Client, string? InitError) clientSlot,
        AuditionScene scene,
        ChatPlace ownerPlace,
        DateTimeOffset now,
        CancellationToken ct)
    {
        if (clientSlot.Client is null)
            return (FailedDisplayText, string.Empty, true, clientSlot.InitError ?? "模型初始化失败");

        var messages = BuildMessagesForScene(persona, arm.AfterSnapshot, scene, ownerPlace, now);
        var request = new PureModelRequest(
            Messages: messages,
            ToolNames: [],
            ModelId: string.IsNullOrWhiteSpace(arm.Spec.Model) ? null : arm.Spec.Model);

        try
        {
            var response = await clientSlot.Client.GenerateAsync(request, ct).ConfigureAwait(false);
            var raw = response.Text ?? string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
                return (FailedDisplayText, string.Empty, true, "返回为空");

            var parsed = SayStreamParser.Parse(raw, defaultPlace: ownerPlace);
            var spoken = parsed.IsSilent ? "（保持沉默，没有说出口）" : parsed.SpokenText;
            return (spoken, parsed.InnerThought, false, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (FailedDisplayText, string.Empty, true, $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>始终通过真正的 PersonaPromptBuilder.BuildPrefix 组装系统前缀，确保试镜的就是真正的 Amadeus。</summary>
    internal static IReadOnlyList<PureAgentMessage> BuildMessagesForScene(
        PersonaBundle persona,
        AfterLogSnapshot? after,
        AuditionScene scene,
        ChatPlace ownerPlace,
        DateTimeOffset now)
    {
        var messages = new List<PureAgentMessage>();

        if (after is not null)
        {
            messages.Add(after.Prefix);
            messages.AddRange(after.HistoryWithoutSystem);
        }
        else
        {
            var alarm = new AlarmController(MindTuning.Default.ToAlarmBounds(), now);
            var prefix = PersonaPromptBuilder.BuildPrefix(
                persona,
                place: MindEnvironment.DescribeMachine(),
                scene: null,
                alarm: alarm,
                generationStartedAt: now,
                pinnedThings: [],
                dueSoonThings: [],
                recentThings: [],
                places: [ownerPlace]);
            messages.Add(prefix);
        }

        var noteLines = new List<string>();
        if (after is null)
            noteLines.Add(ChatPlaceRules.FormatEyeLine(ownerPlace));
        if (!string.IsNullOrWhiteSpace(scene.Context))
            noteLines.Add($"当前情境：{scene.Context}");
        if (noteLines.Count > 0)
        {
            messages.Add(new PureAgentMessage(PureAgentRole.User, string.Join("\n", noteLines))
            {
                Origin = PureAgentMessage.OriginKernelNote,
            });
        }

        if (!string.IsNullOrWhiteSpace(scene.Heard))
            messages.Add(new PureAgentMessage(PureAgentRole.User, scene.Heard));

        return messages;
    }

    /// <summary>
    /// 严格以只读方式解析日志并重建内存投影，绝不修改或回写原 events.jsonl 文件。
    /// </summary>
    internal static AfterLogSnapshot LoadAfterLogReadOnly(
        string eventsLogPath,
        PersonaBundle persona,
        DateTimeOffset fallbackNow,
        MindTuning? tuning = null,
        string? scene = null,
        IReadOnlyList<ChatPlace>? places = null)
    {
        if (!File.Exists(eventsLogPath))
            throw new FileNotFoundException($"找不到 --after 指定的日志文件：{eventsLogPath}", eventsLogPath);

        List<KernelEvent> allEvents;
        using (var fs = new FileStream(eventsLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            allEvents = KernelEventLog.Parse(fs);
        }

        // 装入纯内存 KernelEventLog（未绑定磁盘文件，绝不回写）并重建内存 MemoryStore
        var memLog = new KernelEventLog();
        foreach (var e in allEvents)
            memLog.Append(e with { Sequence = 0 });

        var cfg = tuning ?? MindTuning.Default;
        using var memStore = new MemoryStore(databasePath: null, tuning: cfg);
        memStore.RebuildFromLog(memLog);

        // 提取最后一代的状态与对话历史
        var lastGenIdx = allEvents.FindLastIndex(e => e.Kind == "generation");
        var lastGenEvents = lastGenIdx >= 0 ? allEvents.Skip(lastGenIdx).ToList() : allEvents;
        var state = lastGenIdx >= 0 ? MindState.FromPayload(allEvents[lastGenIdx].Payload) : null;
        var genStartedAt = state?.GenerationStartedAt
            ?? (lastGenIdx >= 0 ? allEvents[lastGenIdx].Timestamp : null)
            ?? allEvents.LastOrDefault()?.Timestamp
            ?? fallbackNow;

        var alarm = new AlarmController(cfg.ToAlarmBounds(), genStartedAt);
        if (state is not null) alarm.Restore(state.AlarmMinutes);
        foreach (var e in lastGenEvents) alarm.Replay(e);

        var effectivePlaces = places is { Count: > 0 } ? places : [ChatPlaceRules.DefaultOwnerPlace];
        var prefix = PersonaPromptBuilder.BuildPrefix(
            persona,
            place: MindEnvironment.DescribeMachine(),
            scene: scene,
            alarm: alarm,
            generationStartedAt: genStartedAt,
            pinnedThings: memStore.GetPinnedThings(),
            dueSoonThings: memStore.GetDueThingsWithin(genStartedAt, cfg.DueSoonHorizon),
            recentThings: memStore.GetThingsFromRecentGenerations(cfg.PrefixRecentGenerations),
            places: effectivePlaces,
            dueSoonHorizon: cfg.DueSoonHorizon,
            recentGenerations: cfg.PrefixRecentGenerations);

        var baseRenderer = new ContextRenderer();
        var rawRendered = baseRenderer.Render(lastGenEvents);
        var mindRenderer = new MindContextRenderer(cfg.CarryRecentTurnsOnSwitch);
        mindRenderer.PrepareNextSwitch(GenerationSwitchMode.RestoreCurrentGeneration);
        var rendered = mindRenderer.Render(new RenderContext("restore", prefix, rawRendered, lastGenEvents));
        var historyWithoutSystem = rendered
            .Where(m => m.Role != PureAgentRole.System)
            .ToArray();

        return new AfterLogSnapshot(prefix, historyWithoutSystem);
    }

    private static IPureModelClient CreateLiveClient(AuditionModelSpec spec)
    {
        if (string.IsNullOrWhiteSpace(spec.BaseUrl) || string.IsNullOrWhiteSpace(spec.Model))
            throw new InvalidOperationException($"模型配置缺少 baseUrl 或 model（{spec.EffectiveName}）。");
        var key = !string.IsNullOrWhiteSpace(spec.KeyEnv) ? Environment.GetEnvironmentVariable(spec.KeyEnv) : null;
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"缺少模型密钥环境变量：{spec.KeyEnv}");
        return ModelApi.CreateClient(spec.Api, spec.BaseUrl, key.Trim(), spec.Model);
    }

    private static void Shuffle<T>(List<T> items, Random rng)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = rng.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private sealed record CandidateArm(AuditionModelSpec Spec, string Source, AfterLogSnapshot? AfterSnapshot);

    internal sealed record AfterLogSnapshot(
        PureAgentMessage Prefix,
        IReadOnlyList<PureAgentMessage> HistoryWithoutSystem);
}
