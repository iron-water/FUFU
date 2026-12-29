using System.Globalization;
using System.Text;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>
/// 组装每一代的系统前缀：
/// - Ring 0（Kernel）：锁死的人设与台词样例，任何丢弃或篡改它们的渲染器都会被 FUMO 拒收；
/// - Ring 1（Workspace）：她所在的地方、此刻、怎么过日子、一直记得的事、惦记着的事、最近几份不可变交接。
/// </summary>
public static class PersonaPromptBuilder
{
    public const string SectionIdPersona = "amadeus:persona";
    public const string SectionIdVoices = "amadeus:voices";
    public const string SectionIdGeneration = "amadeus:generation";
    public const string SectionIdAlwaysRemember = "amadeus:always_remember";
    public const string SectionIdPendingReminders = "amadeus:pending_reminders";
    public const string SectionIdHandovers = "amadeus:handovers";

    public static PureAgentMessage BuildPrefix(
        PersonaBundle persona,
        string place,
        string? scene,
        AlarmController alarm,
        DateTimeOffset generationStartedAt,
        IReadOnlyList<MindNote> alwaysRemember,
        IReadOnlyList<MindNote> pendingReminders,
        IReadOnlyList<HandoverRecord> recentHandovers,
        IReadOnlyList<ChatPlace>? places = null)
    {
        ArgumentNullException.ThrowIfNull(persona);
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
        genInfo.AppendLine("想记住或惦记的事用 note 逐条增改；翻旧事用 remember 搜，传 around 可展开前后原话。");
        if (places is { Count: > 1 })
            genInfo.AppendLine($"说话用 <say> 发到眼前这个场合；发到别的场合写 <say to=\"名字\">。目前有：{string.Join("、", places.Select(p => p.Name))}。");
        genInfo.Append("没人说话时你也会醒来，眼前会放一样东西。想说就写在 <say> 里，不想说就不写。");
        genInfo.Append($"隔多久醒一次用 set_alarm 定（{alarm.Bounds.Minimum.TotalMinutes:0.##}–{alarm.Bounds.Maximum.TotalMinutes:0.##} 分钟，现在 {alarm.CurrentInterval.TotalMinutes:0.##} 分钟）。");
        sections.Add(new(SectionIdGeneration, genInfo.ToString(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "日常"));

        if (alwaysRemember.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine("一直记得的事：");
            foreach (var note in alwaysRemember)
                sb.Append("- [").Append(note.Id).Append("] ").AppendLine(note.What);
            sections.Add(new(SectionIdAlwaysRemember, sb.ToString().TrimEnd(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "一直记得"));
        }

        if (pendingReminders.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine("惦记着的事：");
            foreach (var note in pendingReminders)
                sb.Append("- [").Append(note.Id).Append("]（").Append(note.When).Append("）").AppendLine(note.What);
            sections.Add(new(SectionIdPendingReminders, sb.ToString().TrimEnd(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "惦记着"));
        }

        if (recentHandovers.Count > 0)
        {
            var sb = new StringBuilder();
            sb.AppendLine("最近几次换代的交接（按时间顺序，不可改写）：");
            foreach (var h in recentHandovers)
            {
                sb.Append("### 第 ").Append(h.Generation).Append(" 代（")
                    .Append(h.Timestamp.ToString("M月d日 HH:mm", CultureInfo.InvariantCulture))
                    .Append("，#").Append(h.Sequence).AppendLine("）");
                sb.AppendLine(h.Text.Trim());
            }
            sections.Add(new(SectionIdHandovers, sb.ToString().TrimEnd(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "最近交接"));
        }

        return PromptSectionEngine.BuildPrefixMessage(sections);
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
