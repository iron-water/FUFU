using System.Globalization;
using System.Text;
using Fumo.Kernel;

namespace Amadeus.Mind;

/// <summary>
/// 组装每一代的系统前缀：
/// - Ring 0（Kernel）：锁死的人设与台词样例，任何丢弃或篡改它们的渲染器都会被 FUMO 拒收；
/// - Ring 1（Workspace）：本代开始时间、一直记得的事、惦记着的事、最近 3 份不可变交接。
/// </summary>
public static class PersonaPromptBuilder
{
    public const string SectionIdPersona = "amadeus:persona";
    public const string SectionIdVoices = "amadeus:voices";
    public const string SectionIdGeneration = "amadeus:generation";
    public const string SectionIdAlwaysRemember = "amadeus:always_remember";
    public const string SectionIdPendingReminders = "amadeus:pending_reminders";
    public const string SectionIdHandovers = "amadeus:handovers";
    public const string SectionIdSolitude = "amadeus:solitude";

    public static PureAgentMessage BuildConversationPrefix(
        PersonaBundle persona,
        DateTimeOffset generationStartedAt,
        IReadOnlyList<MindNote> alwaysRemember,
        IReadOnlyList<MindNote> pendingReminders,
        IReadOnlyList<HandoverRecord> recentHandovers,
        string? extraWorkspaceNote = null)
    {
        ArgumentNullException.ThrowIfNull(persona);
        var sections = new List<PromptSection>
        {
            new(SectionIdPersona, persona.PersonaText, PromptTrustRing.Kernel, PromptSectionPhase.Prefix, DisplayTitle: "人设"),
        };

        var voicesText = FormatVoices(persona.Voices);
        if (!string.IsNullOrEmpty(voicesText))
            sections.Add(new(SectionIdVoices, voicesText, PromptTrustRing.Kernel, PromptSectionPhase.Prefix, DisplayTitle: "台词样例"));

        var genInfo = new StringBuilder();
        genInfo.Append("这一代开始于 ").Append(generationStartedAt.ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture)).AppendLine("。");
        genInfo.AppendLine("需要多步工具操作时派给 dispatch_hand（手），对话里只保留你自己会说的结果。");
        genInfo.Append("想长期记住或惦记某件事用 note 工具逐条增改；想翻旧事用 remember 搜原文序号，再用 recall 展开前后文。");
        if (!string.IsNullOrWhiteSpace(extraWorkspaceNote))
            genInfo.AppendLine().Append(extraWorkspaceNote.Trim());
        sections.Add(new(SectionIdGeneration, genInfo.ToString(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "当前代"));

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

    public static PureAgentMessage BuildSolitudePrefix(
        PersonaBundle persona,
        DateTimeOffset now,
        IReadOnlyList<MindNote> alwaysRemember,
        IReadOnlyList<MindNote> pendingReminders,
        TimeSpan currentAlarmInterval,
        AlarmBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(persona);
        var sections = new List<PromptSection>
        {
            new(SectionIdPersona, persona.PersonaText, PromptTrustRing.Kernel, PromptSectionPhase.Prefix, DisplayTitle: "人设"),
        };

        var voicesText = FormatVoices(persona.Voices);
        if (!string.IsNullOrEmpty(voicesText))
            sections.Add(new(SectionIdVoices, voicesText, PromptTrustRing.Kernel, PromptSectionPhase.Prefix, DisplayTitle: "台词样例"));

        var solitudeGuide = new StringBuilder();
        solitudeGuide.Append("现在是独处时间（").Append(now.ToString("yyyy年M月d日 HH:mm", CultureInfo.InvariantCulture)).AppendLine("），没有人找你说话。");
        solitudeGuide.AppendLine("你可以看眼前的材料、记 note、派 dispatch_hand 干活，或用 set_alarm 调整下次醒来间隔。");
        solitudeGuide.AppendLine($"当前闹钟间隔：{(int)Math.Round(currentAlarmInterval.TotalMinutes)} 分钟（允许范围 {(int)Math.Ceiling(bounds.Minimum.TotalMinutes)}–{(int)Math.Floor(bounds.Maximum.TotalMinutes)} 分钟）。");
        solitudeGuide.Append("独处时不能直接发话；如果真有事想告诉他，把想说的话写在 <say> 里，系统会转交给对话通道；不想说什么就不写 <say>。");
        sections.Add(new(SectionIdSolitude, solitudeGuide.ToString(), PromptTrustRing.Workspace, PromptSectionPhase.Prefix, DisplayTitle: "独处"));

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
