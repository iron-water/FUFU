using System.Globalization;
using System.Text;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>
/// 组装每一代的系统前缀（严格按顺序）：
/// 1. Ring 0（Kernel）：人设、台词样例（任何丢弃或篡改它们的渲染器都会被 FUMO 拒收）；
/// 2. Ring 1（Workspace）：所在的地方、此刻、日常、钉住的事、24 小时内到期的事、最近三代的事。
/// 从私聊来的事统一标上“（私聊）”。
/// </summary>
public static class PersonaPromptBuilder
{
    public const string SectionIdPersona = "amadeus:persona";
    public const string SectionIdVoices = "amadeus:voices";
    public const string SectionIdGeneration = "amadeus:generation";
    public const string SectionIdPinned = "amadeus:pinned";
    public const string SectionIdDueSoon = "amadeus:due_soon";
    public const string SectionIdRecentThings = "amadeus:recent_things";

    public static PureAgentMessage BuildPrefix(
        PersonaBundle persona,
        string place,
        string? scene,
        AlarmController alarm,
        DateTimeOffset generationStartedAt,
        IReadOnlyList<Thing> pinnedThings,
        IReadOnlyList<Thing> dueSoonThings,
        IReadOnlyList<Thing> recentThings,
        IReadOnlyList<ChatPlace>? places = null,
        TimeSpan? dueSoonHorizon = null,
        int? recentGenerations = null)
    {
        ArgumentNullException.ThrowIfNull(persona);
        var horizon = dueSoonHorizon ?? MindTuning.Default.DueSoonHorizon;
        var recentGenCount = recentGenerations ?? MindTuning.Default.PrefixRecentGenerations;
        var sections = new List<PromptSection>
        {
            new(SectionIdPersona, persona.PersonaText, PromptTrustRing.Kernel, PromptSectionPhase.Prefix, DisplayTitle: "人设"),
        };

        var voicesText = FormatVoices(persona.Voices);
        if (!string.IsNullOrEmpty(voicesText))
            sections.Add(new(SectionIdVoices, voicesText, PromptTrustRing.Kernel, PromptSectionPhase.Prefix, DisplayTitle: "台词样例"));

        sections.Add(new(MindEnvironment.SectionIdPlace,
            $"{place.Trim()}\n这一代从 {generationStartedAt.ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture)} 开始。",
            PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "你所在的地方"));
        if (!string.IsNullOrWhiteSpace(scene))
            sections.Add(MindEnvironment.Scene(scene, PromptSectionPhase.Prefix));

        var genInfo = new StringBuilder();
        genInfo.AppendLine("要动手多步才能做完的事，派给 dispatch_hand（手）。它在后台做，做完会来告诉你，不用等。");
        genInfo.AppendLine("当场记下、钉住、放下、办完或改时间用 mark；翻旧事用 remember（按 level 1–3 逐层找，传 around 可展开原话）。");
        if (places is { Count: > 1 })
            genInfo.AppendLine($"说话用 <say> 发到眼前这个场合；发到别的场合写 <say to=\"名字\">。目前有：{string.Join("、", places.Select(p => p.Name))}。");
        genInfo.Append("没人说话时你也会醒来，眼前会放一样东西。想说就写在 <say> 里，不想说就不写。");
        genInfo.Append($"隔多久醒一次用 set_alarm 定（{alarm.Bounds.Minimum.TotalMinutes:0.##}–{alarm.Bounds.Maximum.TotalMinutes:0.##} 分钟，现在 {alarm.CurrentInterval.TotalMinutes:0.##} 分钟）。");
        sections.Add(new(SectionIdGeneration, genInfo.ToString(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "日常"));

        if (pinnedThings.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine("钉住的事：");
            foreach (var thing in pinnedThings)
                sb.AppendLine(FormatThingLine(thing, showDue: false));
            sections.Add(new(SectionIdPinned, sb.ToString().TrimEnd(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "钉住的事"));
        }

        if (dueSoonThings.Count > 0)
        {
            var dueLabel = FormatHorizonLabel(horizon);
            var sb = new StringBuilder();
            sb.AppendLine($"{dueLabel}内到期的事：");
            foreach (var thing in dueSoonThings)
                sb.AppendLine(FormatThingLine(thing, showDue: true));
            sections.Add(new(SectionIdDueSoon, sb.ToString().TrimEnd(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "即将到期"));
        }

        // 去重：已在钉住清单里的事不重复放进最近几代
        var pinnedIds = pinnedThings.Select(t => t.Id).ToHashSet();
        var filteredRecent = recentThings.Where(t => !pinnedIds.Contains(t.Id)).ToArray();
        if (filteredRecent.Length > 0)
        {
            var recentLabel = recentGenCount > 0 ? $"最近 {recentGenCount} 代的事：" : "最近的事：";
            var sb = new StringBuilder();
            sb.AppendLine(recentLabel);
            foreach (var thing in filteredRecent)
                sb.AppendLine(FormatThingLine(thing, showDue: thing.Due is not null));
            sections.Add(new(SectionIdRecentThings, sb.ToString().TrimEnd(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "最近的事"));
        }

        return PromptSectionEngine.BuildPrefixMessage(sections);
    }

    private static string FormatHorizonLabel(TimeSpan horizon)
    {
        if (horizon <= TimeSpan.Zero) return "已到期或此刻";
        if (horizon.TotalHours >= 24 && Math.Abs(horizon.TotalHours % 24) < 1e-6)
            return $"{(int)horizon.TotalDays} 天";
        if (horizon.TotalHours >= 1 && Math.Abs(horizon.TotalMinutes % 60) < 1e-6)
            return $"{(int)horizon.TotalHours} 小时";
        return $"{Math.Max(1, (int)Math.Round(horizon.TotalMinutes))} 分钟";
    }

    private static string FormatThingLine(Thing thing, bool showDue)
    {
        var sb = new StringBuilder();
        sb.Append("- [#").Append(thing.Id).Append("] ").Append(thing.What);
        var tags = new List<string>();
        if (thing.Place.Kind == PlaceKind.Private)
            tags.Add("私聊");
        if (thing.ByOwner)
            tags.Add("主人钉住");
        if (showDue && thing.Due is { } due)
            tags.Add($"到期：{due.ToLocalTime().ToString("M月d日 HH:mm", CultureInfo.InvariantCulture)}");
        if (tags.Count > 0)
            sb.Append('（').Append(string.Join("，", tags)).Append('）');
        return sb.ToString();
    }

    private static string FormatVoices(IReadOnlyList<VoiceExample> voices)
    {
        if (voices.Count == 0) return string.Empty;
        var formatted = voices
            .Select(v => v.FormatForPrompt())
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
        if (formatted.Length == 0) return string.Empty;
        return "说话样例：\n\n" + string.Join("\n\n---\n\n", formatted);
    }
}
