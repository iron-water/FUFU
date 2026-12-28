using System.Text;
using System.Text.Json;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>独处时喂给她的单件外部材料（惦记的事、未读完的文章、电脑上的新变化等）。</summary>
public sealed record ExternalMaterial(
    string Source,
    string Title,
    string Content,
    DateTimeOffset Timestamp,
    string? Id = null);

public sealed record SolitudeMaterialRequest(
    DateTimeOffset Timestamp,
    IReadOnlyList<MindNote> AlwaysRemember,
    IReadOnlyList<MindNote> PendingReminders);

public interface ISolitudeMaterialProvider
{
    ValueTask<ExternalMaterial?> PickMaterialAsync(SolitudeMaterialRequest request, CancellationToken cancellationToken = default);
}

public sealed record SolitudeResult(
    long EventSequence,
    ExternalMaterial Material,
    string RawText,
    string InnerThought,
    string? MessageToHuman,
    TimeSpan NextAlarmInterval,
    PureUsage? Usage = null);

/// <summary>
/// 「独处」执行器：
/// - 每次醒来只用小上下文（人设 + 心里的事 + 一样外部材料），不携带完整对话历史；
/// - 必须给一样具体外部材料，避免空洞自省循环；
/// - 结果写入主事件日志（Kind = "solitude"），确保日后能回忆起独处时读过/做过的事；
/// - 独处不能直接对人类说话：若写出了 &lt;say&gt;，提取为 MessageToHuman 交由常驻循环转入对话通道。
/// </summary>
public sealed class SolitudeRunner
{
    public const string EventKind = "solitude";

    private readonly PersonaBundle _persona;
    private readonly IPureModelClient _modelClient;
    private readonly string? _modelId;
    private readonly KernelEventLog _mainLog;
    private readonly NoteStore _notes;
    private readonly AlarmController _alarm;
    private readonly MemorySearchIndex _searchIndex;
    private readonly HandRunner _hands;
    private readonly IMindClock _clock;

    public SolitudeRunner(
        PersonaBundle persona,
        IPureModelClient modelClient,
        string? modelId,
        KernelEventLog mainLog,
        NoteStore notes,
        AlarmController alarm,
        MemorySearchIndex searchIndex,
        HandRunner hands,
        IMindClock clock)
    {
        _persona = persona ?? throw new ArgumentNullException(nameof(persona));
        _modelClient = modelClient ?? throw new ArgumentNullException(nameof(modelClient));
        _modelId = modelId;
        _mainLog = mainLog ?? throw new ArgumentNullException(nameof(mainLog));
        _notes = notes ?? throw new ArgumentNullException(nameof(notes));
        _alarm = alarm ?? throw new ArgumentNullException(nameof(alarm));
        _searchIndex = searchIndex ?? throw new ArgumentNullException(nameof(searchIndex));
        _hands = hands ?? throw new ArgumentNullException(nameof(hands));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<SolitudeResult> RunAsync(
        ExternalMaterial material,
        DateTimeOffset? lastActivityTime,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(material);
        var now = _clock.Now;
        _notes.SyncFromLog(_mainLog);

        var capabilities = BuildCapabilities();
        var host = new KernelHost("amadeus-solitude", Environment.CurrentDirectory, ToolEffect.All);
        var bus = new CapabilityBus(() => capabilities, host);
        var defs = bus.Catalog().Select(d => d.Definition).ToArray();
        var names = defs.Select(d => d.Name).ToArray();

        // 独处使用独立小引擎（不带主对话完整历史），但工具直接作用于主日志/记忆/闹钟
        var engine = new PureCSharpAgentEngine(bus, _modelClient, maxIterations: 8);
        var prefix = PersonaPromptBuilder.BuildSolitudePrefix(
            _persona, now, _notes.AlwaysRemember, _notes.PendingReminders, _alarm.CurrentInterval, _alarm.Bounds);

        var timeLine = MindTimeFormatter.FormatInputTimeLine(now, lastActivityTime, someoneSpeaking: false);
        var materialBody = new StringBuilder();
        materialBody.Append("【眼前的材料 · ").Append(material.Source).Append("】").AppendLine(material.Title);
        materialBody.Append(material.Content.Trim());

        var turn = await engine.RunTurnAsync(new PureModelRequest(
            [
                prefix,
                new PureAgentMessage(PureAgentRole.User, timeLine) { Origin = PureAgentMessage.OriginKernelNote },
                new PureAgentMessage(PureAgentRole.User, materialBody.ToString()),
            ],
            names,
            _modelId,
            defs),
            cancellationToken).ConfigureAwait(false);

        var raw = turn.Response.Text ?? string.Empty;
        var parsed = SayStreamParser.Parse(raw);
        var toSay = parsed.IsSilent ? null : parsed.SpokenText;

        var detail = $"[独处 · {material.Source}：{material.Title}]\n{raw.Trim()}";
        var payload = JsonSerializer.SerializeToElement(new
        {
            source = material.Source,
            title = material.Title,
            materialId = material.Id,
            hasMessageToHuman = toSay is not null,
            nextAlarmMinutes = Math.Round(_alarm.CurrentInterval.TotalMinutes, 2),
        });
        var logged = _mainLog.Append(new(EventKind, Detail: detail)
        {
            Payload = payload,
            Usage = turn.Usage,
            Timestamp = now,
        });
        _searchIndex.SyncFromLog(_mainLog);

        return new SolitudeResult(
            logged.Sequence,
            material,
            raw,
            parsed.InnerThought,
            toSay,
            _alarm.CurrentInterval,
            turn.Usage);
    }

    private IReadOnlyList<Capability> BuildCapabilities() =>
    [
        _notes.CreateCapability(_mainLog, _clock),
        _searchIndex.CreateRememberCapability(_mainLog),
        RecallCapability.For(_mainLog),
        _alarm.CreateCapability(_mainLog),
        _hands.CreateCapability(_mainLog),
    ];
}
