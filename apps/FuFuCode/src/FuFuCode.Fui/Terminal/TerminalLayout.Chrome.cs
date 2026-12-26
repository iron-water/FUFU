using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    private static ScreenRow HeaderRow(TuiView view, int columns, out MouseZone[] zones)
    {
        zones = [];
        if (columns <= 0) return new("");
        const string brand = "FUI";
        var brandWidth = TerminalText.Width(brand);
        if (columns <= brandWidth)
        {
            zones = [new(0, columns, "commands")];
            return new(TerminalText.Clip(brand, columns), Ink.Header);
        }

        var project = TerminalText.ProjectLabel(view.Project) +
            (view.AdditionalDirectories is { Count: > 0 } extraDirs ? $" (+{extraDirs.Count})" : "");
        var title = string.IsNullOrWhiteSpace(view.SessionTitle) ? "" : TerminalText.SingleLine(view.SessionTitle);
        var session = SessionLabel(view.Session);
        var (elevationBadge, elevationInk) = ResolveHeaderElevationBadge(view, columns);
        var elevationWidth = TerminalText.Width(elevationBadge);
        var showPanelToggles = columns >= 60;
        var toggleWidth = showPanelToggles ? 8 : 0; // "拓扑 ◧ ◨"
        var rightReserve = toggleWidth + (elevationWidth > 0 ? elevationWidth + (showPanelToggles ? 2 : 1) : 0);
        var titleText = columns >= 52 && title.Length != 0 ? " · " + TerminalText.Clip(title, Math.Max(8, (columns - rightReserve) / 4)) : "";
        var sessionText = columns >= 72 && session.Length != 0 ? "  #" + session : "";
        var reserved = brandWidth + rightReserve +
            TerminalText.Width(titleText) + TerminalText.Width(sessionText) + (showPanelToggles ? 4 : 2);
        var pathLimit = Math.Max(1, columns - reserved);
        var path = TerminalText.Clip(project, pathLimit, tail: true);
        var left = brand + "  ▸ " + path + titleText + sessionText;
        var fill = Math.Max(1, columns - TerminalText.Width(left) - rightReserve);

        var zoneList = new List<MouseZone>(10);
        var spans = new List<StyledSpan>(14);
        var col = 0;

        void AddSpan(string part, Ink ink, string? action = null)
        {
            if (part.Length == 0 || col >= columns) return;
            var clipped = TerminalText.Clip(part, columns - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) zoneList.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        AddSpan(brand, Ink.Header, "commands");
        AddSpan("  ", Ink.Quiet);
        var projectStart = col;
        AddSpan("▸ ", Ink.Quiet);
        AddSpan(path, Ink.Info);
        if (col > projectStart) zoneList.Add(new(projectStart, col, "resume"));
        if (titleText.Length != 0) AddSpan(titleText, Ink.Header, "rename");
        if (sessionText.Length != 0)
        {
            AddSpan("  ", Ink.Quiet);
            AddSpan("#" + session, Ink.Quiet, "session-id");
        }
        if (elevationWidth > 0 || showPanelToggles)
        {
            AddSpan(new string(' ', fill), Ink.Quiet);
            if (elevationWidth > 0)
            {
                AddSpan(elevationBadge, elevationInk, "host-elevation");
                if (showPanelToggles) AddSpan("  ", Ink.Quiet);
            }
            if (showPanelToggles)
            {
                AddSpan("拓扑 ", view.Labmem is not null ? Ink.Header : Ink.Info, "team");
                AddSpan("◧", view.SidePanel is not null ? Ink.Header : Ink.Quiet, "panel-left");
                AddSpan(" ", Ink.Quiet);
                AddSpan("◨", view.RightPanel is not null ? Ink.Header : Ink.Quiet, "panel-right");
            }
        }

        zones = zoneList.ToArray();
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns),
            Ink.Header, Spans: fitted);
    }

    private static (string Badge, Ink Ink) ResolveHeaderElevationBadge(TuiView view, int columns)
    {
        if (columns < 36) return ("", Ink.Quiet);
        if (view.HostIsElevated is not { } hostElevated) return ("", Ink.Quiet);
        if (view.ClientIsElevated && !hostElevated)
            return (columns >= 74 ? "⚠ 宿主普通权限" : "⚠ 普通宿主", Ink.ToolWarn);
        if (!view.ClientIsElevated && hostElevated)
            return (columns >= 74 ? "⚠ 宿主管理员" : "⚠ 高权宿主", Ink.Error);
        if (view.ClientIsElevated && hostElevated)
            return ("⚡ 管理员", Ink.AlertTip);
        return ("", Ink.Quiet);
    }

    private static ScreenRow TabBarRow(IReadOnlyList<FuiTabInfo> tabs, int columns, out MouseZone[] zones)
    {
        zones = [];
        if (columns <= 0 || tabs.Count == 0) return new("");
        const string controls = " + ×";
        var showControls = columns >= 16;
        var budget = Math.Max(1, columns - (showControls ? TerminalText.Width(controls) : 0));
        var perTabMax = Math.Max(6, (budget - Math.Max(0, tabs.Count - 1)) / tabs.Count);
        var zoneList = new List<MouseZone>(tabs.Count + 2);
        var spans = new List<StyledSpan>(tabs.Count * 2 + 4);
        var col = 0;

        void Add(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0 || col >= columns) return;
            var clipped = TerminalText.Clip(text, columns - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) zoneList.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        for (var i = 0; i < tabs.Count && col < budget; i++)
        {
            if (i > 0) Add(" ", Ink.Quiet);
            if (col >= budget) break;
            var tab = tabs[i];
            var badge = tab.HasApproval ? " !" : tab.Busy ? " ●" : tab.UnseenCount > 0 ? $" +{Math.Min(tab.UnseenCount, 99)}" : "";
            var num = tab.Number.ToString(CultureInfo.InvariantCulture);
            var prefix = tab.Active ? "[" + num + " " : " " + num + " ";
            var suffix = tab.Active ? badge + "]" : badge + " ";
            var remaining = budget - col;
            var slot = Math.Min(perTabMax, remaining);
            var chromeW = TerminalText.Width(prefix) + TerminalText.Width(suffix);
            string piece;
            if (slot <= chromeW)
            {
                var compact = tab.Active ? $"[{num}{badge}]" : $"{num}{badge}";
                piece = TerminalText.Clip(compact, remaining);
            }
            else
            {
                var label = TerminalText.Clip(tab.Label, Math.Min(18, slot - chromeW));
                piece = prefix + label + suffix;
            }
            var ink = tab.HasApproval ? Ink.Approval : tab.Active ? Ink.Header : Ink.Quiet;
            Add(piece, ink, $"tab:{i}");
        }

        if (showControls && col + 4 <= columns)
        {
            var pad = columns - col - 4;
            if (pad > 0) Add(new string(' ', pad), Ink.Quiet);
            Add(" ", Ink.Quiet);
            Add("+", Ink.Info, "tab:clone");
            Add(" ", Ink.Quiet);
            Add("×", Ink.Quiet, "tab:close");
        }

        zones = zoneList.ToArray();
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns),
            Ink.Quiet, Spans: fitted);
    }

    private static ScreenRow PinnedPromptBar(string promptText, int columns)
    {
        if (columns <= 0) return new("");
        var preview = TerminalText.SingleLine(promptText).Trim();
        if (preview.Length == 0) preview = "(上一条提问)";
        const string prefix = "❯ ";
        var hint = columns >= 46 ? "  ↑ 跳转" : "";
        var budget = Math.Max(1, columns - TerminalText.Width(prefix) - TerminalText.Width(hint));
        var shown = TerminalText.Clip(preview, budget);
        var fill = Math.Max(0, columns - TerminalText.Width(prefix) - TerminalText.Width(shown) - TerminalText.Width(hint));
        var spans = new List<StyledSpan>
        {
            new(prefix, Ink.User),
            new(shown, Ink.Info)
        };
        if (fill > 0) spans.Add(new(new string(' ', fill), Ink.Quiet));
        if (hint.Length > 0) spans.Add(new(hint, Ink.Quiet));
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(prefix + shown + hint, columns), Ink.User, Spans: fitted);
    }

    private static ScreenRow JumpLatestBar(int unseenLines, int columns, out int startCol, out int endCol)
    {
        startCol = -1;
        endCol = -1;
        if (columns <= 0) return new("");
        var pill = unseenLines > 0
            ? $" ↓ 回到最新 · {unseenLines} 条新内容 "
            : " ↓ 回到最新 ";
        var clipped = TerminalText.Clip(pill, columns);
        var pillWidth = TerminalText.Width(clipped);
        var leftPad = Math.Max(0, (columns - pillWidth) / 2);
        startCol = leftPad;
        endCol = leftPad + pillWidth;
        var spans = new List<StyledSpan>(3);
        if (leftPad > 0) spans.Add(new(new string(' ', leftPad), Ink.Quiet));
        spans.Add(new(clipped, Ink.Selection));
        var rightPad = Math.Max(0, columns - endCol);
        if (rightPad > 0) spans.Add(new(new string(' ', rightPad), Ink.Quiet));
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? clipped, Ink.Selection, Spans: fitted);
    }

    private static ScreenRow StatusRow(TuiView view, int scroll, int columns, string shape, string leftHint)
    {
        if (columns <= 0) return new("");
        var status = TerminalText.SingleLine(view.Status);
        var speedText = view.Busy
            ? FuiTokenSpeedTracker.FormatSpeed(view.LiveTokensPerSecond)
            : FuiTokenSpeedTracker.FormatSpeed(view.LastTurnTokensPerSecond);
        var state = view.Approval is not null
            ? "! 等待许可"
            : view.Busy
                ? Spinner() + " " + status + (speedText is not null ? " · " + speedText : "")
                : ((status.Contains("失败", StringComparison.Ordinal) ? "× " :
                    status.Contains("中断", StringComparison.Ordinal) ? "■ " : "● ") + status +
                    (speedText is not null ? " · " + speedText : ""));
        var leftText = leftHint;
        if (scroll > 0) leftText = leftText.Length == 0 ? $"↑ {scroll}" : $"↑ {scroll}  {leftText}";
        if (columns < 8) return new(TerminalText.Clip(state, columns), Ink.Status);

        var isBox = shape == "box";
        var leftBorder = shape switch
        {
            "box" => "╭─",
            "band" => "▌ ",
            "rail" => "▏ ",
            _ => "  "
        };
        var rightBorder = isBox ? " ─╮" : "";
        var fillChar = isBox ? '─' : ' ';
        var available = Math.Max(0, columns - TerminalText.Width(leftBorder) - TerminalText.Width(rightBorder));
        var stateLimit = Math.Max(1, available - (leftText.Length == 0 ? (isBox ? 1 : 0) : 2));
        var shownState = TerminalText.Clip(state, stateLimit);
        var stateWidth = TerminalText.Width(shownState);
        var leadSpace = isBox && shownState.Length > 0 ? 1 : 0;
        var leftLimit = Math.Max(0, available - stateWidth - leadSpace - (leftText.Length > 0 ? (isBox ? 3 : 2) : 0));
        var shownLeft = leftLimit > 0 && leftText.Length > 0 ? TerminalText.Clip(leftText, leftLimit) : "";
        var leftPrefix = shownLeft.Length > 0 && isBox ? " " : "";
        var leftSuffix = shownLeft.Length > 0 ? (isBox ? " " : "  ") : "";
        var usedLeft = TerminalText.Width(leftPrefix) + TerminalText.Width(shownLeft) + TerminalText.Width(leftSuffix);
        var fillCount = Math.Max(0, available - usedLeft - leadSpace - stateWidth);
        var fill = new string(fillChar, fillCount);

        var spans = new List<StyledSpan>(7)
        {
            new(leftBorder, Ink.CodeFence)
        };
        if (shownLeft.Length != 0)
        {
            if (leftPrefix.Length != 0) spans.Add(new(leftPrefix, Ink.CodeFence));
            spans.Add(new(shownLeft, Ink.Quiet));
            if (leftSuffix.Length != 0) spans.Add(new(leftSuffix, isBox ? Ink.CodeFence : Ink.Quiet));
        }
        if (fill.Length != 0) spans.Add(new(fill, isBox ? Ink.CodeFence : Ink.Quiet));
        if (leadSpace != 0) spans.Add(new(" ", Ink.Status));
        if (shownState.Length != 0) spans.Add(new(shownState, Ink.Status));
        if (rightBorder.Length != 0) spans.Add(new(rightBorder, Ink.CodeFence));
        return new(TerminalText.Clip(string.Concat(spans.Select(span => span.Text)), columns), Ink.Status,
            Spans: FitSpans(spans, columns));
    }

    private static ScreenRow ComposerToolbarRow(TuiView view, string rawSegments, int columns, out MouseZone[] zones)
    {
        zones = [];
        if (columns <= 0) return new("");

        var modeLabel = string.IsNullOrWhiteSpace(view.ExecutionMode)
            ? "权限"
            : FuiPermissionModes.Label(view.ExecutionMode);

        // Extract non-redundant right-side live badges (queue, extension status, plus unified tool badges).
        var rightBadges = new List<(string Text, string? Action, Ink Ink)>(6);
        if (view.ToolBadges is { Count: > 0 } toolBadges)
        {
            foreach (var badge in toolBadges)
                rightBadges.Add((badge.Text, badge.Action, badge.Ink));
        }
        else if (view.ContextWindow is > 0)
        {
            var fallbackBadge = FuiToolStatusCatalog.RenderBadge("context", new FuiToolBadgeContext(
                view.ContextTokens, view.ContextWindow, view.CompactionThreshold ?? 0.85,
                "", null, null, null, null, 0, 0, 0, null, view.Busy, view.ClientIsElevated, view.HostIsElevated));
            rightBadges.Add((fallbackBadge.Text, fallbackBadge.Action, fallbackBadge.Ink));
        }
        if (!string.IsNullOrWhiteSpace(rawSegments))
        {
            var parts = rawSegments.Split(" · ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                if (part.StartsWith("⬢ ", StringComparison.Ordinal) ||
                    part.StartsWith("▸ ", StringComparison.Ordinal) ||
                    part.StartsWith("◒ ", StringComparison.Ordinal) ||
                    part.StartsWith("▣ ", StringComparison.Ordinal) ||
                    part.StartsWith("◫ ", StringComparison.Ordinal) ||
                    part.StartsWith("∑ ", StringComparison.Ordinal) ||
                    part.StartsWith("◇ ", StringComparison.Ordinal) ||
                    part.Equals("FUMO", StringComparison.Ordinal) ||
                    part is "⇥ 0")
                    continue;
                string? badgeAction = null;
                if (part.StartsWith("⇥ ", StringComparison.Ordinal)) badgeAction = "queue";
                rightBadges.Add((part, badgeAction, Ink.Quiet));
            }
        }

        const string sep = "  ";
        var sepW = TerminalText.Width(sep);
        var leftItems = new (string Text, string Action, Ink Ink)[]
        {
            (FuiGlyphs.Model + " 模型", "model", Ink.Assistant),
            (FuiGlyphs.Permission + " " + modeLabel, "mode", Ink.Info),
            (FuiGlyphs.Tools + " 工具", "tools-hub", Ink.Info),
            (FuiGlyphs.Settings + " 设置", "settings", Ink.Info)
        };

        var leadPad = " ";
        var spans = new List<StyledSpan>(16);
        var zoneList = new List<MouseZone>(10);
        var col = 0;

        void Append(string text, Ink ink, string? action = null)
        {
            if (text.Length == 0 || col >= columns) return;
            var clipped = TerminalText.Clip(text, columns - col);
            if (clipped.Length == 0) return;
            var w = TerminalText.Width(clipped);
            if (action is not null) zoneList.Add(new(col, col + w, action));
            spans.Add(new(clipped, ink));
            col += w;
        }

        Append(leadPad, Ink.Quiet);
        for (var i = 0; i < leftItems.Length; i++)
        {
            var item = leftItems[i];
            var needed = (i > 0 ? sepW : 0) + TerminalText.Width(item.Text);
            if (i > 0 && col + needed > columns) break;
            if (i > 0) Append(sep, Ink.Quiet);
            Append(item.Text, item.Ink, item.Action);
        }

        // Pack right-side live badges (⇥ queue, pinned tools, plugins), then place the active model
        // immediately to their left using remaining width so live metrics are never pushed off on narrow terminals.
        if (col + 4 < columns)
        {
            var fittedRight = new List<(string Text, string? Action, Ink Ink)>(rightBadges.Count + 1);
            var rightW = 0;
            var budget = columns - col - 2;
            foreach (var badge in rightBadges)
            {
                var w = TerminalText.Width(badge.Text) + (fittedRight.Count > 0 ? sepW : 0);
                if (rightW + w > budget) break;
                fittedRight.Add(badge);
                rightW += w;
            }

            var modelName = TerminalText.SingleLine(view.Model ?? "").Trim();
            if (modelName.Length > 0)
            {
                var modelBudget = budget - rightW - (fittedRight.Count > 0 ? sepW : 0);
                if (modelBudget >= 6)
                {
                    var effort = string.IsNullOrWhiteSpace(view.ThinkingLevel)
                        ? null
                        : FuiThinkingLevels.Normalize(view.ThinkingLevel);
                    var effortSuffix = effort is not null && !string.Equals(effort, "off", StringComparison.OrdinalIgnoreCase)
                        ? " · " + FuiThinkingLevels.ChineseLabel(effort)
                        : null;
                    var maxWithEffort = Math.Min(modelBudget, 38);
                    var maxModelOnly = Math.Min(modelBudget, 32);
                    string shownModel;
                    if (effortSuffix is not null && TerminalText.Width(modelName + effortSuffix) <= maxWithEffort)
                        shownModel = modelName + effortSuffix;
                    else if (TerminalText.Width(modelName) <= maxModelOnly)
                        shownModel = modelName;
                    else
                        shownModel = TerminalText.Clip(modelName, maxModelOnly, tail: true);

                    if (shownModel.Length > 0)
                    {
                        var modelInk = string.Equals(modelName, "未配置模型", StringComparison.Ordinal)
                            ? Ink.ToolWarn
                            : Ink.Info;
                        var modelW = TerminalText.Width(shownModel) + (fittedRight.Count > 0 ? sepW : 0);
                        if (rightW + modelW <= budget)
                        {
                            fittedRight.Insert(0, (shownModel, "model", modelInk));
                            rightW += modelW;
                        }
                    }
                }
            }

            if (fittedRight.Count > 0)
            {
                var gap = Math.Max(2, columns - col - rightW);
                Append(new string(' ', gap), Ink.Quiet);
                for (var i = 0; i < fittedRight.Count; i++)
                {
                    if (i > 0) Append(sep, Ink.Quiet);
                    Append(fittedRight[i].Text, fittedRight[i].Ink, fittedRight[i].Action);
                }
            }
        }

        zones = zoneList.ToArray();
        var fitted = FitSpans(spans, columns);
        return new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns),
            Ink.Quiet, Spans: fitted);
    }

    private static MouseZone[] StatusZones(string row)
    {
        if (row.Length == 0) return [];
        var zones = new List<MouseZone>(4);

        var pillStartChar = row.IndexOfAny(['●', '×', '■', '!', '⠋', '⠙', '⠹', '⠸', '⠼', '⠴', '⠦', '⠧']);
        if (pillStartChar >= 0)
        {
            var pillEndChar = row.IndexOfAny(['─', '╮'], pillStartChar);
            var slice = (pillEndChar >= 0 ? row[pillStartChar..pillEndChar] : row[pillStartChar..]).TrimEnd();
            if (slice.Length > 0)
            {
                var start = TerminalText.Width(row.AsSpan(0, pillStartChar));
                var end = start + TerminalText.Width(slice);
                if (end > start) zones.Add(new(start, end, "status-pill"));
            }
        }

        var (copyStart, copyEnd) = TextRange(row, "📋 复制");
        if (copyStart >= 0) zones.Add(new(copyStart, copyEnd, "copy-selection"));
        var (clearStart, clearEnd) = TextRange(row, "Esc 取消");
        if (clearStart >= 0) zones.Add(new(clearStart, clearEnd, "clear-selection"));

        var scrollArrow = row.IndexOf("↑ ", StringComparison.Ordinal);
        if (scrollArrow >= 0 && scrollArrow + 2 < row.Length && char.IsDigit(row[scrollArrow + 2]))
        {
            var endIdx = scrollArrow + 2;
            while (endIdx < row.Length && char.IsDigit(row[endIdx])) endIdx++;
            var start = TerminalText.Width(row.AsSpan(0, scrollArrow));
            var end = TerminalText.Width(row.AsSpan(0, endIdx));
            if (end > start) zones.Add(new(start, end, "jump-latest"));
        }
        return zones.ToArray();
    }

    internal static string SessionLabel(string value)
    {
        var session = TerminalText.SingleLine(value);
        if (session.Length <= 12) return session;
        return session[..12];
    }
}
