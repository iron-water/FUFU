using Fumo.Kernel;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private (string TargetPath, bool KeepOld)? _pendingDirSwitchTrust;
    private (string TargetPath, string? TargetSessionId, string? Name, string? Goal, bool Stay)? _pendingHandoverTrust;

    private IReadOnlyList<SessionDirectoryBinding> CurrentAdditionalDirectories =>
        (_active as IFuiDirectoriesSession)?.AdditionalDirectories ?? [];

    private void SyncFilesAdditionalDirectories()
    {
        _files?.SetAdditionalDirectories(CurrentAdditionalDirectories);
        _completionPaths = null;
    }

    private void ResetFilesForProjectChange()
    {
        _files = null;
        _completionPaths = null;
    }

    private void RunDirCommand(string argument)
    {
        if (_active is not IFuiDirectoriesSession dirs)
        {
            Error("当前会话不支持多目录绑定。");
            return;
        }
        var trimmed = argument.Trim();
        if (trimmed.Length == 0 || trimmed.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            OpenDirPicker();
            return;
        }

        var tokens = SplitDirTokens(trimmed);
        if (tokens.Count == 0)
        {
            OpenDirPicker();
            return;
        }

        var verb = tokens[0].ToLowerInvariant();
        if (verb is "switch" or "primary")
        {
            var keepOld = false;
            var trust = false;
            var targetTokens = new List<string>();
            for (var i = 1; i < tokens.Count; i++)
            {
                var t = tokens[i];
                if (t.Equals("--keep-old", StringComparison.OrdinalIgnoreCase) || t.Equals("--keep", StringComparison.OrdinalIgnoreCase))
                    keepOld = true;
                else if (t.Equals("--trust", StringComparison.OrdinalIgnoreCase))
                    trust = true;
                else
                    targetTokens.Add(t);
            }
            var target = string.Join(' ', targetTokens).Trim().Trim('"', '\'');
            if (target.Length == 0)
            {
                Error("用法：/dir switch [--keep-old] [--trust] <目录路径或附加目录别名>");
                return;
            }
            ExecuteDirSwitch(dirs, target, keepOld, trust);
            return;
        }

        if (verb == "handover")
        {
            var rest = trimmed.Length > verb.Length ? trimmed[verb.Length..].Trim() : "";
            RunHandoverCommand(rest);
            return;
        }

        if (verb is "rm" or "remove" or "del" or "delete")
        {
            if (tokens.Count < 2)
            {
                Error("用法：/dir rm <路径或别名>");
                return;
            }
            var target = string.Join(' ', tokens.Skip(1));
            Begin("dir", async ct =>
            {
                var updated = await dirs.RemoveDirectoryAsync(target, ct).ConfigureAwait(false);
                return new Result(Message: $"已移除附加目录（当前剩余 {updated.Count} 个附加目录）。");
            });
            return;
        }

        if (verb == "clear")
        {
            Begin("dir", async ct =>
            {
                await dirs.SetDirectoriesAsync([], ct).ConfigureAwait(false);
                return new Result(Message: "已清空全部附加目录。");
            });
            return;
        }

        if (verb == "toggle")
        {
            if (tokens.Count < 2)
            {
                Error("用法：/dir toggle <路径或别名>");
                return;
            }
            var target = string.Join(' ', tokens.Skip(1));
            var existing = FindBoundDirectory(dirs.AdditionalDirectories, target);
            if (existing is null)
            {
                Error($"未找到已绑定的附加目录：{target}");
                return;
            }
            var nextAccess = existing.IsReadOnly ? SessionDirectoryAccess.ReadWrite : SessionDirectoryAccess.ReadOnly;
            Begin("dir", async ct =>
            {
                await dirs.AddDirectoryAsync(existing.Path, nextAccess, existing.Alias, ct).ConfigureAwait(false);
                return new Result(Message: $"已将 [{existing.DisplayName}] 切换为 {(nextAccess == SessionDirectoryAccess.ReadOnly ? "ro（只读）" : "rw（可读写）")}。");
            });
            return;
        }

        // 支持 `/dir add [--ro|--rw] [--alias <名>] <路径>` 以及省略 `add` 的快捷写法 `/dir <路径>`
        var startIdx = verb == "add" ? 1 : 0;
        SessionDirectoryAccess? explicitAccess = null;
        string? explicitAlias = null;
        var pathTokens = new List<string>();
        for (var i = startIdx; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.Equals("--ro", StringComparison.OrdinalIgnoreCase))
                explicitAccess = SessionDirectoryAccess.ReadOnly;
            else if (t.Equals("--rw", StringComparison.OrdinalIgnoreCase))
                explicitAccess = SessionDirectoryAccess.ReadWrite;
            else if (t.Equals("--alias", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
                explicitAlias = tokens[++i];
            else if (t.StartsWith("--alias=", StringComparison.OrdinalIgnoreCase))
                explicitAlias = t["--alias=".Length..];
            else
                pathTokens.Add(t);
        }

        var rawSpec = string.Join(' ', pathTokens).Trim().Trim('"', '\'');
        if (rawSpec.Length == 0)
        {
            Error("用法：/dir add [--ro|--rw] [--alias <名称>] <目录路径>");
            return;
        }

        if (!SessionDirectoryBinding.TryParseSpec(rawSpec, _active.Project, out var parsed, out var error))
        {
            Error(error);
            return;
        }

        var access = explicitAccess ?? parsed!.Access;
        var alias = explicitAlias ?? parsed!.Alias;
        Begin("dir", async ct =>
        {
            var updated = await dirs.AddDirectoryAsync(parsed!.Path, access, alias, ct).ConfigureAwait(false);
            var added = updated.FirstOrDefault(d => string.Equals(d.Path, parsed.Path, PlatformFs.PathComparison))
                ?? new SessionDirectoryBinding(parsed.Path, access, alias);
            return new Result(Message: $"已绑定附加目录：[{added.DisplayName}] {added.Path} ({added.AccessCode}) · 共 {updated.Count} 项");
        });
    }

    private void ExecuteDirSwitch(IFuiDirectoriesSession dirs, string target, bool keepOld, bool trust)
    {
        Begin("dir-switch", async ct =>
        {
            try
            {
                var result = await dirs.SwitchDirectoryAsync(target, keepOld, trust, ct).ConfigureAwait(false);
                if (!result.Changed)
                    return new Result(Message: $"当前主工作区已经是 {result.NewProjectPath}，无需切换。");

                var cpText = result.CheckpointsAvailable
                    ? $"检查点已就绪（{result.CheckpointsNote ?? "Starry"}）"
                    : $"检查点不可用（{result.CheckpointsNote ?? "当前目录不支持"}）";
                var keepText = keepOld ? " · 原主目录已保留为附加目录" : " · 原项目检查点已独立保留可随时切回";
                return new Result(Message: $"主工作区已热切换：{result.PreviousProjectPath} → {result.NewProjectPath}（{cpText}{keepText}）");
            }
            catch (ProjectTrustDecisionRequiredException ex)
            {
                _pendingDirSwitchTrust = (ex.Status.ProjectPath, keepOld);
                var resources = ex.Status.ProtectedResources.Count == 0
                    ? "项目受保护配置"
                    : string.Join("、", ex.Status.ProtectedResources.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
                return new Result(
                    Title: $"目标项目信任确认：{TerminalText.ProjectLabel(ex.Status.ProjectPath)}",
                    Choices:
                    [
                        new("trust", "信任该项目并切换主工作区", $"启用项目级规则/MCP/技能（检测到：{resources}）"),
                        new("deny", "不信任（禁用项目受保护配置）并切换", $"保留目录切换，但禁用 {resources}"),
                        new("cancel", "取消切换", "保持原主工作区不变")
                    ],
                    Footer: "Enter 确认 · Esc 取消");
            }
        });
    }

    private void AcceptDirSwitchTrustChoice(FuiChoice choice)
    {
        var pending = _pendingDirSwitchTrust;
        _pendingDirSwitchTrust = null;
        if (pending is null || choice.Value == "cancel" || _active is not IFuiDirectoriesSession dirs)
        {
            _status = "已取消切换主工作区";
            return;
        }
        var decision = choice.Value == "trust" ? ProjectTrustDecision.Trust : ProjectTrustDecision.DoNotTrust;
        Begin("dir-switch", async ct =>
        {
            await dirs.SaveProjectTrustAsync(pending.Value.TargetPath, decision, ct).ConfigureAwait(false);
            var result = await dirs.SwitchDirectoryAsync(pending.Value.TargetPath, pending.Value.KeepOld, trust: false, ct).ConfigureAwait(false);
            var cpText = result.CheckpointsAvailable
                ? $"检查点已就绪（{result.CheckpointsNote ?? "Starry"}）"
                : $"检查点不可用（{result.CheckpointsNote ?? "当前目录不支持"}）";
            var trustLabel = decision == ProjectTrustDecision.Trust ? "已信任" : "不信任模式";
            return new Result(Message: $"主工作区已热切换（{trustLabel}）：{result.PreviousProjectPath} → {result.NewProjectPath}（{cpText}）");
        });
    }

    private void RunHandoverCommand(string argument)
    {
        if (_active is not IFuiDirectoriesSession dirs)
        {
            Error("当前会话不支持跨项目留档交接。");
            return;
        }
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            Error("用法：/handover [--target <会话ID>] [--name <名称>] [--goal <目标>] [--stay] [--trust] <目标目录路径或别名>");
            return;
        }

        var tokens = SplitDirTokens(trimmed);
        string? targetSessionId = null;
        string? name = null;
        string? goal = null;
        var stay = false;
        var trust = false;
        var pathTokens = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if ((t.Equals("--target", StringComparison.OrdinalIgnoreCase) || t.Equals("--to", StringComparison.OrdinalIgnoreCase)) && i + 1 < tokens.Count)
                targetSessionId = tokens[++i];
            else if (t.StartsWith("--target=", StringComparison.OrdinalIgnoreCase))
                targetSessionId = t["--target=".Length..];
            else if (t.Equals("--name", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
                name = tokens[++i];
            else if (t.StartsWith("--name=", StringComparison.OrdinalIgnoreCase))
                name = t["--name=".Length..];
            else if (t.Equals("--goal", StringComparison.OrdinalIgnoreCase) && i + 1 < tokens.Count)
                goal = tokens[++i];
            else if (t.StartsWith("--goal=", StringComparison.OrdinalIgnoreCase))
                goal = t["--goal=".Length..];
            else if (t.Equals("--stay", StringComparison.OrdinalIgnoreCase) || t.Equals("--no-open", StringComparison.OrdinalIgnoreCase))
                stay = true;
            else if (t.Equals("--trust", StringComparison.OrdinalIgnoreCase))
                trust = true;
            else
                pathTokens.Add(t);
        }

        var target = string.Join(' ', pathTokens).Trim().Trim('"', '\'');
        if (target.Length == 0)
        {
            Error("用法：/handover [--target <会话ID>] [--name <名称>] [--goal <目标>] [--stay] [--trust] <目标目录路径或别名>");
            return;
        }
        if (FindBoundDirectory(dirs.AdditionalDirectories, target) is { } bound)
            target = bound.Path;

        ExecuteHandover(dirs, target, targetSessionId, name, goal, stay, trust);
    }

    private void ExecuteHandover(
        IFuiDirectoriesSession dirs,
        string target,
        string? targetSessionId,
        string? name,
        string? goal,
        bool stay,
        bool trust)
    {
        var openTabOwner = !stay ? _active as IFuiTabSession : null;
        var tabId = openTabOwner is not null ? NextControllerTabId() : null;
        Begin("dir-handover", async ct =>
        {
            try
            {
                var result = await dirs.HandoverSessionAsync(target, targetSessionId, name, goal, trust, ct).ConfigureAwait(false);
                return await CompleteHandoverResultAsync(result, openTabOwner, tabId, ct).ConfigureAwait(false);
            }
            catch (ProjectTrustDecisionRequiredException ex)
            {
                _pendingHandoverTrust = (ex.Status.ProjectPath, targetSessionId, name, goal, stay);
                var resources = ex.Status.ProtectedResources.Count == 0
                    ? "项目受保护配置"
                    : string.Join("、", ex.Status.ProtectedResources.Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Take(6));
                return new Result(
                    Title: $"目标项目信任确认：{TerminalText.ProjectLabel(ex.Status.ProjectPath)}",
                    Choices:
                    [
                        new("trust", "信任该项目并执行留档交接", $"启用项目级规则/MCP/技能（检测到：{resources}）"),
                        new("deny", "不信任（禁用项目受保护配置）并执行交接", $"完成跨项目交接，但禁用 {resources}"),
                        new("cancel", "取消交接", "不创建或修改目标项目会话")
                    ],
                    Footer: "Enter 确认 · Esc 取消");
            }
        });
    }

    private void AcceptHandoverTrustChoice(FuiChoice choice)
    {
        var pending = _pendingHandoverTrust;
        _pendingHandoverTrust = null;
        if (pending is null || choice.Value == "cancel" || _active is not IFuiDirectoriesSession dirs)
        {
            _status = "已取消跨项目留档交接";
            return;
        }
        var decision = choice.Value == "trust" ? ProjectTrustDecision.Trust : ProjectTrustDecision.DoNotTrust;
        var openTabOwner = !pending.Value.Stay ? _active as IFuiTabSession : null;
        var tabId = openTabOwner is not null ? NextControllerTabId() : null;
        Begin("dir-handover", async ct =>
        {
            await dirs.SaveProjectTrustAsync(pending.Value.TargetPath, decision, ct).ConfigureAwait(false);
            var result = await dirs.HandoverSessionAsync(
                pending.Value.TargetPath,
                pending.Value.TargetSessionId,
                pending.Value.Name,
                pending.Value.Goal,
                trust: false,
                ct).ConfigureAwait(false);
            var trustLabel = decision == ProjectTrustDecision.Trust ? "已信任" : "不信任模式";
            return await CompleteHandoverResultAsync(result, openTabOwner, tabId, ct, trustLabel).ConfigureAwait(false);
        });
    }

    private static async Task<Result> CompleteHandoverResultAsync(
        HostHandoverSessionResult result,
        IFuiTabSession? openTabOwner,
        string? tabId,
        CancellationToken ct,
        string? trustLabel = null)
    {
        var targetKind = result.CreatedTargetSession ? "新会话" : "既有会话";
        var shortTarget = ShortSessionId(result.TargetSession.Id);
        var targetIdLabel = shortTarget.Length > 0 ? "#" + shortTarget : result.TargetSession.Id;
        var lockSuffix = result.TargetApprovalLocked ? "，已锁定" : "";
        var trustPrefix = string.IsNullOrWhiteSpace(trustLabel) ? "" : $"（{trustLabel}）";
        var summary = $"已跨项目留档交接{trustPrefix}：{result.SourceProjectPath} → {result.TargetSession.ProjectPath} · 目标{targetKind} {targetIdLabel}（审批：{result.EffectiveTargetApproval}{lockSuffix}；原会话保留在原项目不动）";

        if (openTabOwner is not null && tabId is not null)
        {
            try
            {
                var openedTab = await openTabOwner.OpenTabAsync(tabId, result.TargetSession.Id, ct).ConfigureAwait(false);
                return new Result(NewTab: openedTab, NewTabId: tabId, Message: summary);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new Result(Message: $"{summary}（自动新开标签失败：{ex.GetBaseException().Message}；可用 /tab open {result.TargetSession.Id} 打开）");
            }
        }
        return new Result(Message: $"{summary} · 可用 /tab open {result.TargetSession.Id} 或 /resume {result.TargetSession.Id} 打开目标会话");
    }

    private void OpenDirPicker()
    {
        if (_active is not IFuiDirectoriesSession dirs)
        {
            Error("当前会话不支持多目录绑定。");
            return;
        }

        var current = dirs.AdditionalDirectories;
        var choices = new List<FuiChoice>(current.Count + 7)
        {
            FuiChoiceGroups.Header("主目录（默认 cwd、项目约定与 Starry 检查点锚点）"),
            new("primary", $"★ {TerminalText.ProjectLabel(_active.Project)}", _active.Project),
            new("switch", "⇄ 热切换主工作目录…", "输入 /dir switch [--keep-old] <路径或别名>（保留当前对话、历史与计费）"),
            new("handover", "↗ 跨项目留档交接…", "输入 /handover [--goal 目标] <路径或别名>（原会话留在原项目不动，仅交接思维上下文）"),
            FuiChoiceGroups.Header($"附加目录（{current.Count}/{SessionDirectorySet.MaxAdditionalDirectories}）"),
        };

        if (current.Count == 0)
        {
            choices.Add(new("add", "＋ 绑定附加目录…", "输入 /dir add [--ro] [--alias 名称] <目录路径>"));
        }
        else
        {
            foreach (var item in current)
            {
                var modeBadge = item.IsReadOnly ? "[ro]" : "[rw]";
                choices.Add(new(
                    "item:" + item.Path,
                    $"{modeBadge} {item.DisplayName}  {item.Path}",
                    $"访问级别：{(item.IsReadOnly ? "只读 (ro)" : "可读写 (rw)")} · 回车可设为主工作区、切换 rw/ro 或移除"));
            }
            choices.Add(new("add", "＋ 绑定新附加目录…", "输入 /dir add [--ro] [--alias 名称] <目录路径>"));
            choices.Add(new("clear", "✕ 清空全部附加目录", "仅保留主目录，不影响磁盘文件"));
        }

        OpenPicker("dir", "会话绑定目录", choices,
            options: new FuiPickerOptions(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: "Enter 管理/切换 · Esc 关闭 · 命令：/dir switch <路径或别名> | /dir add <路径> | /dir rm <路径>"));
    }

    private void AcceptDirPickerChoice(FuiChoice choice)
    {
        if (_active is not IFuiDirectoriesSession dirs) return;
        if (choice.Value == "primary")
        {
            _status = $"主目录：{_active.Project}";
            return;
        }
        if (choice.Value == "switch")
        {
            _composer.Replace("/dir switch ");
            _status = "请输入目标目录路径或附加目录别名（可加 --keep-old），Enter 热切换主工作区";
            Dirty = true;
            return;
        }
        if (choice.Value == "handover")
        {
            _composer.Replace("/handover ");
            _status = "请输入目标项目目录路径或附加目录别名（可选 --goal 目标 / --name 名称 / --stay），Enter 跨项目留档交接";
            Dirty = true;
            return;
        }
        if (choice.Value == "add")
        {
            _composer.Replace("/dir add ");
            _status = "请输入或粘贴目录路径（可加 --ro / --alias 名称），Enter 绑定";
            Dirty = true;
            return;
        }
        if (choice.Value == "clear")
        {
            RunDirCommand("clear");
            return;
        }
        if (choice.Value.StartsWith("item:", StringComparison.Ordinal))
        {
            var path = choice.Value["item:".Length..];
            var target = dirs.AdditionalDirectories.FirstOrDefault(d => string.Equals(d.Path, path, PlatformFs.PathComparison));
            if (target is null) return;
            var toggleLabel = target.IsReadOnly ? "切换为可读写 (rw)" : "切换为只读 (ro)";
            OpenPicker("dir-item", $"目录：[{target.DisplayName}]",
            [
                new("promote:" + target.Path, "★ 设为主工作区", "热切换为主目录并重载项目约定与 Starry 检查点（保留当前对话）"),
                new("promote-keep:" + target.Path, "★ 设为主工作区（保留原主目录为附加目录）", "切为主目录，同时将原主目录保留为附加目录"),
                new("handover:" + target.Path, "↗ 跨项目留档交接至此目录", "原会话完整留在原项目，仅将思维上下文交接至该目录的新会话"),
                new("toggle:" + target.Path, toggleLabel, target.Path),
                new("remove:" + target.Path, "移除此附加目录", "仅解绑会话引用，不删除磁盘文件"),
                new("back", "← 返回目录列表", "")
            ],
            options: new FuiPickerOptions(PreserveOrder: true, Footer: "Enter 执行 · Esc 关闭"));
            return;
        }
    }

    private void AcceptDirItemChoice(FuiChoice choice)
    {
        if (choice.Value == "back")
        {
            OpenDirPicker();
            return;
        }
        if (choice.Value.StartsWith("promote:", StringComparison.Ordinal))
        {
            var path = choice.Value["promote:".Length..];
            RunDirCommand("switch \"" + path + "\"");
            return;
        }
        if (choice.Value.StartsWith("promote-keep:", StringComparison.Ordinal))
        {
            var path = choice.Value["promote-keep:".Length..];
            RunDirCommand("switch --keep-old \"" + path + "\"");
            return;
        }
        if (choice.Value.StartsWith("handover:", StringComparison.Ordinal))
        {
            var path = choice.Value["handover:".Length..];
            RunHandoverCommand("\"" + path + "\"");
            return;
        }
        if (choice.Value.StartsWith("toggle:", StringComparison.Ordinal))
        {
            var path = choice.Value["toggle:".Length..];
            RunDirCommand("toggle \"" + path + "\"");
            return;
        }
        if (choice.Value.StartsWith("remove:", StringComparison.Ordinal))
        {
            var path = choice.Value["remove:".Length..];
            RunDirCommand("rm \"" + path + "\"");
        }
    }

    private static SessionDirectoryBinding? FindBoundDirectory(IReadOnlyList<SessionDirectoryBinding> dirs, string pathOrAlias)
    {
        var trimmed = pathOrAlias.Trim().Trim('"', '\'');
        foreach (var d in dirs)
        {
            if (!string.IsNullOrWhiteSpace(d.Alias) && string.Equals(d.Alias, trimmed, StringComparison.OrdinalIgnoreCase))
                return d;
            if (string.Equals(d.Path, trimmed, PlatformFs.PathComparison))
                return d;
            if (string.Equals(d.DisplayName, trimmed, PlatformFs.PathComparison))
                return d;
        }
        return null;
    }

    private static List<string> SplitDirTokens(string input)
    {
        var list = new List<string>();
        var current = new System.Text.StringBuilder();
        char? quote = null;
        foreach (var ch in input)
        {
            if (quote is not null)
            {
                if (ch == quote) quote = null;
                else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    list.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) list.Add(current.ToString());
        return list;
    }
}
