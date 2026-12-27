using System.Text.Json;
using Fumo.Security;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private string? _auditReturnQuery;
    private string? _auditReturnCategory;

    private void RunSessionPermsCommand(string argument)
    {
        if (_active is not IFuiSessionPermissionsSession permSession)
        {
            Error("当前会话不支持会话级权限管理。");
            return;
        }
        var trimmed = argument.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            OpenSessionPermsPicker(permSession);
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        switch (verb)
        {
            case "unlock" when parts.Length >= 2:
                ApplySessionPermOverride(permSession, parts[1], "unlock", null, reopenPicker: false);
                return;
            case "set" when parts.Length >= 3:
                ApplySessionPermOverride(permSession, parts[1], "set", ParseLooseJsonValue(parts[2]), reopenPicker: false);
                return;
            case "revoke":
                var key = parts.Length >= 2 && !parts[1].Equals("all", StringComparison.OrdinalIgnoreCase) ? parts[1] : "*";
                ApplySessionPermOverride(permSession, key, "revoke", null, reopenPicker: false);
                return;
            default:
                Error("用法：/perms [list | unlock <键> | set <键> <值> | revoke [<键>|all]]");
                return;
        }
    }

    private void OpenSessionPermsPicker(IFuiSessionPermissionsSession permSession, string? selectedValue = null)
    {
        Begin("session-perms", async ct =>
        {
            var snap = await permSession.ListPermissionsAsync(ct).ConfigureAwait(false);
            return new Result(
                Choices: BuildSessionPermsChoices(snap),
                Title: "当前会话权限（不写全局磁盘）",
                SelectedValue: selectedValue,
                Footer: "Enter 执行 · Shift+Tab 切审批 · Esc 关闭");
        }, cancellable: true);
    }

    private static IReadOnlyList<FuiChoice> BuildSessionPermsChoices(HostSessionPermissionsSnapshot snap)
    {
        var list = new List<FuiChoice>(snap.Entries.Count + snap.Overrides.Count + 8);
        list.Add(FuiChoiceGroups.Header($"运行状态 · {FuiPermissionModes.Label(snap.ApprovalLevel)} · 规划 {(snap.IsPlanMode ? "开" : "关")}"));
        list.Add(new(
            "toggle-plan",
            snap.IsPlanMode ? "● 只读规划模式：开（Enter 关闭）" : "○ 只读规划模式：关（Enter 开启）",
            "与审批档位正交；实时生效，不改动审批级别。"));

        if (snap.IsSubordinate)
        {
            list.Add(new(
                "elevate-subordinate",
                "▸ 升级此子成员为完全读写权限（仅本会话）",
                $"当前工作区：{snap.MemberWorkspace ?? "-"} · 效果：{snap.MemberEffects ?? "-"}"));
        }

        if (snap.Overrides.Count > 0)
        {
            list.Add(FuiChoiceGroups.Header($"本会话临时覆写 · {snap.Overrides.Count}（Enter 撤回）"));
            foreach (var ov in snap.Overrides)
            {
                var desc = ov.Value is { } v ? $"{ov.Action ?? ov.Kind} = {v}" : (ov.Action ?? ov.Kind);
                list.Add(new(
                    "revoke:" + ov.Key,
                    $"× {ov.Key} · {desc}",
                    $"来源：{ov.SetBy ?? "human"} · 时间：{(ov.At is { } at ? at.ToLocalTime().ToString("HH:mm:ss") : "-")}\n按 Enter 撤回此项本会话覆写。"));
            }
            list.Add(new("revoke:*", "▸ 撤回全部本会话覆写", "恢复为全局/项目配置与原始锁状态。"));
        }

        var lockedEntries = snap.Entries
            .Where(e => e.Locked || e.Bound is not null)
            .OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        list.Add(FuiChoiceGroups.Header($"当前锁定/受限项 · {lockedEntries.Length}（Enter 仅本会话解锁）"));
        if (lockedEntries.Length == 0)
        {
            list.Add(new("info:none-locked", "○ （当前无锁定权限项）", "所有权限项当前处于自由状态。"));
        }
        else
        {
            foreach (var e in lockedEntries)
            {
                var state = e.Locked ? "已锁" : "受限";
                list.Add(new(
                    "unlock:" + e.Key,
                    $"▸ {e.Label}  [{e.Key}] · {state}",
                    $"当前值：{e.Value}\n锁层：{e.LockLayer ?? "global"}/{e.LockSetBy ?? "human"}\n按 Enter 仅在本次会话临时解锁（不写全局磁盘）。",
                    SearchText: $"{e.Key} {e.Label} {e.Category} lock"));
            }
        }

        return list;
    }

    private void AcceptSessionPermsChoice(FuiChoice choice)
    {
        if (_active is not IFuiSessionPermissionsSession permSession) return;
        if (choice.Value == "toggle-plan")
        {
            Begin("session-perms", async ct =>
            {
                await permSession.SetPlanAsync(!permSession.IsPlanMode, ct).ConfigureAwait(false);
                var snap = await permSession.ListPermissionsAsync(ct).ConfigureAwait(false);
                return new Result(
                    Action: new(snap.IsPlanMode ? "只读规划模式：已开启" : "只读规划模式：已关闭"),
                    Choices: BuildSessionPermsChoices(snap),
                    Title: "当前会话权限（不写全局磁盘）",
                    SelectedValue: "toggle-plan",
                    Footer: "Enter 执行 · Shift+Tab 切审批 · Esc 关闭");
            });
            return;
        }
        if (choice.Value == "elevate-subordinate")
        {
            Begin("session-perms", async ct =>
            {
                var r1 = await permSession.OverridePermissionAsync(
                    CapabilityRegistry.AgentWorkspace, "set", JsonSerializer.SerializeToElement("shared_rw"), null, ct).ConfigureAwait(false);
                var r2 = await permSession.OverridePermissionAsync(
                    CapabilityRegistry.AgentEffects, "set", JsonSerializer.SerializeToElement("Read, Write, Execute, Network, Session, Spawn"), null, ct).ConfigureAwait(false);
                var snap = r2.Snapshot ?? r1.Snapshot ?? await permSession.ListPermissionsAsync(ct).ConfigureAwait(false);
                return new Result(
                    Action: new(r1.Success && r2.Success ? "已将此子成员提升为完全读写权限（仅本会话）" : $"{r1.Message} / {r2.Message}"),
                    Choices: BuildSessionPermsChoices(snap),
                    Title: "当前会话权限（不写全局磁盘）",
                    Footer: "Enter 执行 · Shift+Tab 切审批 · Esc 关闭");
            });
            return;
        }
        if (choice.Value.StartsWith("revoke:", StringComparison.Ordinal))
        {
            var key = choice.Value["revoke:".Length..];
            ApplySessionPermOverride(permSession, key, "revoke", null, reopenPicker: true);
            return;
        }
        if (choice.Value.StartsWith("unlock:", StringComparison.Ordinal))
        {
            var key = choice.Value["unlock:".Length..];
            ApplySessionPermOverride(permSession, key, "unlock", null, reopenPicker: true);
            return;
        }
        if (choice.Value.StartsWith("info:", StringComparison.Ordinal))
            OpenSessionPermsPicker(permSession, choice.Value);
    }

    private void ApplySessionPermOverride(
        IFuiSessionPermissionsSession permSession,
        string key,
        string action,
        JsonElement? value,
        bool reopenPicker)
    {
        Begin("session-perms", async ct =>
        {
            var res = await permSession.OverridePermissionAsync(key, action, value, null, ct).ConfigureAwait(false);
            if (!reopenPicker)
                return new Result(Action: res.Success ? new(res.Message) : null, Error: res.Success ? null : res.Message);
            var snap = res.Snapshot ?? await permSession.ListPermissionsAsync(ct).ConfigureAwait(false);
            return new Result(
                Action: res.Success ? new(res.Message) : null,
                Choices: BuildSessionPermsChoices(snap),
                Title: "当前会话权限（不写全局磁盘）",
                Footer: "Enter 执行 · Shift+Tab 切审批 · Esc 关闭",
                Error: res.Success ? null : res.Message);
        });
    }

    private void OpenSecurityAuditPicker(string query, string? categoryId)
    {
        _auditReturnQuery = query;
        _auditReturnCategory = categoryId;
        var root = EffectiveDataRoot();
        var entries = string.IsNullOrWhiteSpace(root)
            ? []
            : new SecurityAuditStore(root).ReadRecent(40);
        var choices = new List<FuiChoice>(entries.Count + 2)
        {
            new("back", "← 返回安全防护")
        };
        if (entries.Count == 0)
        {
            choices.Add(new("info:empty", "○ （暂无审计记录）", "权限提权、锁变更、安全规则命中与 Full 自动放行将记录在此。"));
        }
        else
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var time = e.At.ToLocalTime().ToString("MM-dd HH:mm:ss");
                var fullTag = e.BypassedByFull == true ? " [Full放行]" : "";
                var scopeTag = !string.IsNullOrWhiteSpace(e.Scope) ? $" [{e.Scope}]" : "";
                var detailLines = new List<string>
                {
                    $"时间  {e.At.ToLocalTime():yyyy-MM-dd HH:mm:ss}",
                    $"类别  {e.Category} · 动作  {e.Action}"
                };
                if (!string.IsNullOrWhiteSpace(e.Mode)) detailLines.Add($"模式  {e.Mode}{(e.BypassedByFull == true ? "（Full 自动放行）" : "")}");
                if (!string.IsNullOrWhiteSpace(e.Actor)) detailLines.Add($"执行者  {e.Actor}");
                if (!string.IsNullOrWhiteSpace(e.Key)) detailLines.Add($"权限键  {e.Key}{(e.Scope is { Length: > 0 } s ? $" ({s})" : "")}");
                if (!string.IsNullOrWhiteSpace(e.Tool)) detailLines.Add($"工具  {e.Tool}");
                if (!string.IsNullOrWhiteSpace(e.Target)) detailLines.Add($"目标  {e.Target}");
                if (!string.IsNullOrWhiteSpace(e.SessionId)) detailLines.Add($"会话  {e.SessionId}");
                detailLines.Add($"摘要  {e.Summary}");
                choices.Add(new(
                    $"audit:{i}",
                    $"{time}  {e.Category}/{e.Action}{scopeTag}{fullTag}  {TerminalText.SingleLine(e.Summary)}",
                    string.Join('\n', detailLines),
                    SearchText: $"{e.Category} {e.Action} {e.Key} {e.Tool} {e.Target} {e.Mode} {e.Summary}"));
            }
        }
        OpenPicker("security-audit", "安全防护 › 审计账本", choices,
            options: new FuiPickerOptions(
                Detail: c => c.Detail,
                PreserveOrder: true,
                Footer: "↑↓ 浏览 · 输入筛选 · Enter 返回/详情 · Esc 返回"));
    }

    private void AcceptSecurityAuditChoice(FuiChoice choice)
    {
        if (choice.Value == "back")
        {
            OpenSettings(_auditReturnQuery ?? "", _auditReturnCategory);
            return;
        }
        Info(choice.Detail ?? choice.Label);
        OpenSecurityAuditPicker(_auditReturnQuery ?? "", _auditReturnCategory);
    }

    private static JsonElement ParseLooseJsonValue(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase)) return JsonSerializer.SerializeToElement(true);
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase)) return JsonSerializer.SerializeToElement(false);
        if (trimmed.Equals("null", StringComparison.OrdinalIgnoreCase)) return JsonDocument.Parse("null").RootElement.Clone();
        if (long.TryParse(trimmed, out var l)) return JsonSerializer.SerializeToElement(l);
        if (trimmed.StartsWith('[') || trimmed.StartsWith('{'))
        {
            try { return JsonDocument.Parse(trimmed).RootElement.Clone(); }
            catch (JsonException) { }
        }
        return JsonSerializer.SerializeToElement(trimmed);
    }
}
