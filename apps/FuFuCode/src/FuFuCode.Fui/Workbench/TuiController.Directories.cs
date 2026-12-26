using Fumo.Kernel;
using FuFuCode.Core;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private IReadOnlyList<SessionDirectoryBinding> CurrentAdditionalDirectories =>
        (_active as IFuiDirectoriesSession)?.AdditionalDirectories ?? [];

    private void SyncFilesAdditionalDirectories()
    {
        _files?.SetAdditionalDirectories(CurrentAdditionalDirectories);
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

    private void OpenDirPicker()
    {
        if (_active is not IFuiDirectoriesSession dirs)
        {
            Error("当前会话不支持多目录绑定。");
            return;
        }

        var current = dirs.AdditionalDirectories;
        var choices = new List<FuiChoice>(current.Count + 4)
        {
            FuiChoiceGroups.Header("主目录（默认 cwd 与检查点锚点）"),
            new("primary", $"★ {TerminalText.ProjectLabel(_active.Project)}", _active.Project),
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
                    $"访问级别：{(item.IsReadOnly ? "只读 (ro)" : "可读写 (rw)")} · 回车可切换 rw/ro 或移除"));
            }
            choices.Add(new("add", "＋ 绑定新附加目录…", "输入 /dir add [--ro] [--alias 名称] <目录路径>"));
            choices.Add(new("clear", "✕ 清空全部附加目录", "仅保留主目录，不影响磁盘文件"));
        }

        OpenPicker("dir", "会话绑定目录", choices,
            options: new FuiPickerOptions(
                GroupHeader: FuiChoiceGroups.IsGroup,
                PreserveOrder: true,
                Footer: "Enter 管理/添加 · Esc 关闭 · 命令：/dir add [--ro] <路径> | /dir rm <路径或别名>"));
    }

    private void AcceptDirPickerChoice(FuiChoice choice)
    {
        if (_active is not IFuiDirectoriesSession dirs) return;
        if (choice.Value == "primary")
        {
            _status = $"主目录：{_active.Project}";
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
