using Fumo.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Security;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void SubmitCommand(string text)
    {
        var words = text.AsSpan(1).TrimEnd();
        var sep = words.IndexOfAny(" \t\r\n");
        var id = (sep < 0 ? words : words[..sep]).ToString();
        if (id.Length == 0) id = "commands";
        if (FuiCommands.Get(id) is not { } command) { Error($"未知命令 /{id}；按 Tab 补全，或用 // 发送以 / 开头的原文。"); return; }
        var argument = sep < 0 ? "" : words[(sep + 1)..].Trim().ToString();
        if (command.NeedsText && argument.Length == 0) { Error($"用法：/{command.Id} {command.Argument}"); return; }
        if (argument.Length != 0 && command.Argument.Length == 0) { Error($"/{command.Id} 不接受参数。"); return; }
        if (DeferSessionCommand(command, argument)) return;
        if (!CanRun(command, argument)) return;
        TakeComposerText(recordHistory: !command.Id.Equals("history", StringComparison.Ordinal));
        Run(command, argument);
    }

    private bool DeferSessionCommand(FuiCommand command, string argument)
    {
        var browsing = IsBrowsingSessionCommand(command, argument);
        if (browsing || _release is null || _job is not null || _busy || _send is not null || _stop is not null || _reply is not null)
            return false;
        var deferredSessionSwitch = command.Id is ("new" or "resume" or "fork" or "rename" or "model" or "thinking" or "compact" or "kernel")
            || (command.Id == "context" && IsContextExportArgument(argument));
        if (!deferredSessionSwitch)
            return false;
        _deferred = (command, argument);
        _status = "等待切换完成";
        TakeComposerText();
        Dirty = true;
        return true;
    }

    private bool CanRun(FuiCommand c, string argument = "")
    {
        if (c.Id is "stop" or "quit") return true;
        if (_job is not null) { Error("上一项操作尚未结束。"); return false; }
        var isSessionOp = c.Kind == CommandKind.Session || (c.Id == "context" && IsContextSessionSubcommand(argument));
        if (isSessionOp && _active is not IFuiWorkbenchSession) { Error("当前会话未提供此操作。"); return false; }
        if (c.Id == "steer" && argument.Length == 0 && !_busy && !IsWaitingForCollaborator) { Error("仅能向运行中或等待中的回合插话。"); return false; }
        var browsing = IsBrowsingSessionCommand(c, argument);
        if (!browsing && (c.Id is ("new" or "resume" or "fork" or "rename" or "model" or "thinking" or "compact" or "kernel")
            || (c.Id == "context" && IsContextExportArgument(argument))))
        {
            Observe(ref _release, () => { });
            if (_busy || _send is not null || _stop is not null || _reply is not null || _release is not null)
            { Error("请在回合和上次切换结束后再执行此操作。"); return false; }
        }
        return true;
    }

    private static bool IsBrowsingSessionCommand(FuiCommand command, string argument) =>
        command.Picker && command.Id != "fork" &&
        (argument.Length == 0 ||
         (command.Id == "resume" && argument.Equals("all", StringComparison.OrdinalIgnoreCase)));

    private static bool IsContextExportArgument(string argument)
    {
        var trimmed = argument.AsSpan().Trim();
        return trimmed.Equals("export", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("export ", StringComparison.OrdinalIgnoreCase) ||
               trimmed.StartsWith("export\t", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContextSessionSubcommand(string argument) =>
        IsContextExportArgument(argument) ||
        argument.Trim().Equals("usage", StringComparison.OrdinalIgnoreCase);

    private void Run(FuiCommand c, string argument)
    {
        RecordSlashCommandUsage(c.Id);
        if (c.Kind == CommandKind.Session)
        {
            if (c.Id == "team") { OpenLabmem(argument); return; }
            if (c.Id == "perms") { RunSessionPermsCommand(argument); return; }
            if (c.Id == "rename")
            {
                var renameArg = argument.Trim();
                if (renameArg.Length == 0)
                {
                    HandleBareRename(fromMouse: false);
                    return;
                }
                if (renameArg.Equals("auto", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("ai", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("总结", StringComparison.Ordinal))
                {
                    TriggerManualAiRename();
                    return;
                }
                if (renameArg.Equals("manual", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("edit", StringComparison.OrdinalIgnoreCase) ||
                    renameArg.Equals("手动", StringComparison.Ordinal))
                {
                    BeginRenameEdit();
                    return;
                }
            }
            if (c.Id == "steer" && argument.Length == 0)
            {
                BeginSteerEdit();
                return;
            }
            var backend = (IFuiWorkbenchSession)_active;
            if (c.Id == "resume")
            {
                if (argument.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("resume-all", async ct => new(Choices: await backend.ChoicesAsync("resume-all", ct),
                        Title: "恢复会话（含空会话与不可读记录）"), cancellable: true);
                    return;
                }
            }
            if (c.Id == "kernel")
            {
                var kernelArg = argument.Trim();
                if (kernelArg.Length == 0 || kernelArg.Equals("reload", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("kernel", async ct => new(Action: await backend.ExecuteAsync("reload", "", ct)));
                    return;
                }
                if (kernelArg.Equals("rollback", StringComparison.OrdinalIgnoreCase))
                {
                    Begin("kernel", async ct => new(Action: await backend.ExecuteAsync("kernel", "rollback", ct)));
                    return;
                }
                Error($"未知 /kernel 子命令：{kernelArg}。可选：reload、rollback。");
                return;
            }
            if (c.Picker && argument.Length == 0)
                Begin(c.Id, async ct => new(Choices: await backend.ChoicesAsync(c.Id, ct)), cancellable: true);
            else Begin(c.Id, async ct => new(Action: await backend.ExecuteAsync(c.Id, argument, ct)),
                cancellable: c.Id == "compact" || (c.Id == "queue" && argument.Length == 0));
            return;
        }
        if (c.Kind == CommandKind.Files)
        {
            if (c.Id == "paste")
            {
                Begin(c.Id, async ct => new Result(File: await Files().ReadClipboardImageAsync(ct)), cancellable: true);
                return;
            }
            if (c.Id == "attach")
            {
                RunAttachCommand(argument);
                return;
            }
            if (c.Id == "diff")
            {
                Diff(argument);
                return;
            }
            return;
        }
        switch (c.Id)
        {
            case "commands": Commands(); break;
            case "help": OpenHelpModal(); break;
            case "tab": RunTabCommand(argument); break;
            case "dir": RunDirCommand(argument); break;
            case "handover": RunHandoverCommand(argument); break;
            case "projects": RunProjectsCommand(argument); break;
            case "import": RunImportCommand(argument); break;
            case "panel": RunPanelCommand(argument); break;
            case "settings": RunSettingsCommand(argument); break;
            case "math-syntax": RunMathSyntaxCommand(argument); break;
            case "math-size": RunMathSizeCommand(argument); break;
            case "extensions": Extensions(argument); break;
            case "doctor": RunDoctorCommand(argument); break;
            case "host": RunHostCommand(argument); break;
            case "update": RunUpdateCommand(argument); break;
            case "connect": Connect(argument); break;
            case "capabilities": Capabilities(argument); break;
            case "bg":
                if (IsWaitingForCollaborator) BackgroundWait();
                else Jobs(argument.Trim());
                break;
            case "jobs": JobsCommand(argument); break;
            case "plan": HandlePlanCommand(argument); break;
            case "context": RunContextCommand(argument); break;
            case "transcript": OpenTranscript(argument); break;
            case "copy": OpenCopy(); break;
            case "tools": RunToolsCommand(argument); break;
            case "history": OpenPicker(c.Id, c.Label, BuildHistoryChoices(), argument,
                new FuiPickerOptions(PreserveOrder: true, Detail: item => item.Detail)); break;
            case "retry": Retry(); break;
            case "stop": Stop(); break;
            case "quit": RequestExit(); break;
        }
    }

    private void RunAttachCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Equals("preview", StringComparison.OrdinalIgnoreCase))
        {
            RunPreview("");
            return;
        }
        if (trimmed.StartsWith("preview ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("preview\t", StringComparison.OrdinalIgnoreCase))
        {
            RunPreview(trimmed[7..].TrimStart());
            return;
        }
        if (trimmed.Equals("detach", StringComparison.OrdinalIgnoreCase))
        {
            RunDetach("");
            return;
        }
        if (trimmed.StartsWith("detach ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("detach\t", StringComparison.OrdinalIgnoreCase))
        {
            RunDetach(trimmed[6..].TrimStart());
            return;
        }
        if (trimmed.Length == 0 || trimmed.EndsWith('/'))
        {
            Browse("attach", trimmed.Length == 0 ? "." : trimmed);
            return;
        }
        var path = StripQuotes(trimmed);
        Begin("attach", async ct => new Result(File: await Files().ReadAttachmentAsync(path, ct)), cancellable: true);
    }

    private void RunPreview(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0 || trimmed.EndsWith('/'))
        {
            Browse("preview", trimmed.Length == 0 ? "." : trimmed);
            return;
        }
        var path = StripQuotes(trimmed);
        Begin("preview", async ct =>
        {
            var file = await Files().ReadPreviewAsync(path, ct);
            if (file.MimeType is not null && file.ImageBytes is not null)
            {
                var header = $"{file.Path} · {file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType}";
                return new Result(Action: new(header), Images: [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 18)]);
            }
            return new Result(Action: new($"{file.Path}\n{file.Text}"));
        }, cancellable: true);
    }

    private void RunDetach(string argument)
    {
        var path = StripQuotes(argument.Trim());
        if (path.Length == 0)
        {
            if (_attachments.Count >= 2) OpenDetachMultiSelectDialog();
            else OpenPicker("detach", "移除草稿附件", _attachments.Select(a => new FuiChoice(a.Path, a.Path)).ToArray());
            return;
        }
        var match = _attachments.FirstOrDefault(a => SamePath(a.Path, path));
        if (match is not null)
        {
            DetachAttachment(match);
            Info($"已移除 {path}");
        }
        else Error("该文件不在当前草稿中。");
    }

    private void RunContextCommand(string argument)
    {
        var trimmed = argument.Trim();
        if (trimmed.Length == 0)
        {
            Context();
            return;
        }
        var parts = trimmed.Split([' ', '\t'], 2, StringSplitOptions.RemoveEmptyEntries);
        var verb = parts[0].ToLowerInvariant();
        var rest = parts.Length > 1 ? parts[1].Trim() : "";
        switch (verb)
        {
            case "export":
                if (_active is not IFuiWorkbenchSession exportBackend)
                { Error("当前会话未提供此操作。"); return; }
                Begin("export", async ct => new Result(Action: await exportBackend.ExecuteAsync("export", rest, ct)));
                return;
            case "usage" when rest.Length == 0:
                if (_active is not IFuiWorkbenchSession usageBackend)
                { Error("当前会话未提供此操作。"); return; }
                Begin("usage", async ct => new Result(Action: await usageBackend.ExecuteAsync("usage", "", ct)), cancellable: true);
                return;
            case "stats" when rest.Length == 0:
                Stats();
                return;
            case "info" when rest.Length == 0:
                OpenInfo();
                return;
            default:
                Error($"未知 /context 参数：{trimmed}。可选：留空或 export [文件]、usage、stats、info。");
                return;
        }
    }

    private void RunToolsCommand(string argument)
    {
        var arg = argument.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "":
                ToggleSetting("expand-tools");
                return;
            case "collapsed" or "collapse":
                ClearToolOverrides();
                SetSetting("expand-tools", "collapsed", announce: true, preserveScroll: true);
                return;
            case "compact":
                ClearToolOverrides();
                SetSetting("expand-tools", "compact", announce: true, preserveScroll: true);
                return;
            case "detailed" or "expand":
                ClearToolOverrides();
                SetSetting("expand-tools", "detailed", announce: true, preserveScroll: true);
                return;
            default:
                Error($"未知 /tools 模式：{argument}。可选：collapsed、compact、detailed。");
                return;
        }
    }

    private bool TriggerUiAction(string action, string argument = "")
    {
        if (_job is not null) return false;
        switch (action)
        {
            case "stats":
                Stats();
                return true;
            case "usage":
                if (_active is not IFuiWorkbenchSession usageBackend)
                {
                    Error("当前会话未提供此操作。");
                    return true;
                }
                Begin("usage", async ct => new Result(Action: await usageBackend.ExecuteAsync("usage", "", ct)), cancellable: true);
                return true;
            case "info":
                if (_active is IFuiSessionInspector) OpenInfo();
                else Context();
                return true;
            case "bg":
                if (IsWaitingForCollaborator) BackgroundWait();
                else Jobs();
                return true;
            case "jobs":
                Jobs();
                return true;
            case var jobAction when jobAction.StartsWith("job:", StringComparison.Ordinal):
                Jobs(jobAction[4..]);
                return true;
            case "changes":
                Diff(argument);
                return true;
            case "detach":
                RunDetach(argument);
                return true;
            case "preview":
                RunPreview(argument);
                return true;
            default:
                if (FuiCommands.Get(action) is { } cmd && CanRun(cmd, argument))
                {
                    Run(cmd, argument);
                    return true;
                }
                return false;
        }
    }

    private void Browse(string action, string folder, string filter = "")
    {
        _browseFilter = filter;
        var label = action == "preview" ? "预览项目文件" : FuiCommands.Get(action)?.Label ?? action;
        Begin(action, ct =>
        {
            var page = Files().List(folder, ct);
            return Task.FromResult(new Result(Choices: page.Items, Title: $"{label} · {page.Folder}"));
        }, cancellable: true);
    }

    private void RunComposerShellCommand(string rawText, string shellCommand, bool includeInContext)
    {
        if (_job is not null) { Error("上一项操作尚未结束。"); return; }
        var executionMode = (_active as IFuiStatusProvider)?.ExecutionMode ?? (_active as IFuiPlanSession)?.ExecutionMode;
        if (string.Equals(executionMode, FuiPermissionModes.Plan, StringComparison.OrdinalIgnoreCase))
        {
            Error("Plan 模式下禁止执行 ! / !! Shell 命令。");
            return;
        }
        var decision = Files().EvaluateShellCommand(shellCommand);
        if (decision.Action == SecurityAction.Deny)
        {
            Error($"安全防护阻止执行命令：{decision.Summary}");
            return;
        }
        if (decision.Action == SecurityAction.Ask &&
            !string.Equals(executionMode, FuiPermissionModes.FullAccess, StringComparison.OrdinalIgnoreCase))
        {
            Error($"当前权限模式（{FuiPermissionModes.Label(executionMode)}）禁止直接执行需确认的 Shell 命令（{decision.Summary}）；可按 Shift+Tab 切换到完全访问。");
            return;
        }
        TakeComposerText();
        AppendLine("user", rawText);
        _scroll = 0;
        _unseenLines = 0;
        _transcriptSelection = null;
        _selectingTranscript = false;
        MarkUserScrollChanged();
        var workingDir = _active.Project;
        lock (_shellDockGate)
        {
            _shellDockCommand = shellCommand;
            _shellDockStartedAt = DateTimeOffset.UtcNow;
            _shellDockIncludeInContext = includeInContext;
            _shellDockLines.Clear();
            _shellDockDirty = true;
        }
        Begin("shell", async ct =>
        {
            try
            {
                var shell = await ComposerInputExtractor.ExecuteShellStreamingAsync(
                    workingDir, shellCommand, includeInContext, line =>
                    {
                        lock (_shellDockGate)
                        {
                            _shellDockLines.Add(line);
                            if (_shellDockLines.Count > 12) _shellDockLines.RemoveAt(0);
                            _shellDockDirty = true;
                        }
                        _wake?.Invoke();
                    }, ct);
                var injected = false;
                if (shell.IncludeInContext && _active is IFuiContextNoteSession contextSession)
                {
                    var note = new StringBuilder();
                    note.Append("<shell_output command=\"").Append(shell.Command).Append("\" exit_code=\"")
                        .Append(shell.ExitCode).Append('"');
                    if (shell.TimedOut) note.Append(" timed_out=\"true\"");
                    note.Append(">\n").Append(string.IsNullOrEmpty(shell.Output) ? "(无输出)" : shell.Output).Append("\n</shell_output>");
                    contextSession.AddContextNote(note.ToString());
                    injected = true;
                }
                var mode = !shell.IncludeInContext ? "!! · 仅本地输出"
                    : injected ? "! · 已加入模型上下文"
                    : "! · 仅本地输出（当前会话不支持上下文注入）";
                var argsJson = JsonSerializer.Serialize(new { command = shell.Command, mode });
                var exitCode = shell.TimedOut ? -1 : shell.ExitCode;
                var structured = $"ExitCode: {exitCode}\nSTDOUT:\n{shell.Stdout}\nSTDERR:\n{shell.Stderr}";
                var status = shell.TimedOut || shell.ExitCode != 0 ? ToolCallStatus.Failed : ToolCallStatus.Completed;
                var statusText = shell.TimedOut ? "超时" : shell.ExitCode != 0 ? $"退出码 {shell.ExitCode}" : null;
                var tool = new ToolCallSnapshot(
                    Name: "run_command",
                    ArgumentsJson: argsJson,
                    Status: status,
                    StatusText: statusText,
                    Output: structured,
                    IsErrorOutput: status == ToolCallStatus.Failed,
                    DurationMs: shell.DurationMs);
                return new Result(Tool: tool);
            }
            finally
            {
                lock (_shellDockGate)
                {
                    _shellDockCommand = null;
                    _shellDockLines.Clear();
                    _shellDockDirty = true;
                }
                _wake?.Invoke();
            }
        }, cancellable: true);
    }

    private void HandlePlanCommand(string argument)
    {
        var arg = argument.Trim().ToLowerInvariant();
        if (arg.Length == 0)
        {
            Plan("plan");
            return;
        }
        switch (arg)
        {
            case "on" or "enable" or "enter" or "true":
                SetSessionPlanMode(true);
                break;
            case "off" or "disable" or "exit" or "false":
                SetSessionPlanMode(false);
                break;
            case "toggle":
                if (_active is IFuiSessionPermissionsSession permSession)
                    SetSessionPlanMode(!permSession.IsPlanMode);
                else
                    Error("当前会话不支持实时切换规划模式。");
                break;
            case "expand" or "expanded":
                SetSetting("plan-dock", "expanded", announce: false);
                _status = "待办底栏：已展开";
                Dirty = true;
                break;
            case "collapse" or "compact" or "show":
                SetSetting("plan-dock", "compact", announce: false);
                _status = "待办底栏：紧凑显示";
                Dirty = true;
                break;
            case "hide":
                SetSetting("plan-dock", "hide", announce: false);
                _status = "待办底栏：已隐藏";
                Dirty = true;
                break;
            default:
                Error($"未知 /plan 参数：{argument}。可选：on、off、toggle、expand、collapse、hide、show。");
                break;
        }
    }

    private void SetSessionPlanMode(bool enabled)
    {
        if (_active is not IFuiSessionPermissionsSession permSession)
        {
            Error("当前会话不支持实时切换只读规划模式。");
            return;
        }
        Begin("plan-mode", async ct =>
        {
            await permSession.SetPlanAsync(enabled, ct).ConfigureAwait(false);
            return new Result(Action: new(enabled ? "只读规划模式：已开启" : "只读规划模式：已关闭"));
        });
    }

    private void TryDequeueLastBusyPrompt()
    {
        if (_active is not IFuiQueueControlSession queueSession)
        {
            _status = "当前会话不支持撤回排队消息";
            Dirty = true;
            return;
        }
        Begin("dequeue-queue", async ct => new Result(Dequeued: await queueSession.DequeueLastAsync(ct)), cancellable: true);
    }

    private void RestoreDequeuedPrompt(FuiDequeuedPrompt dequeued)
    {
        PrepareComposerMutation();
        var existingDraft = _composer.ExportDraft();
        var prefix = dequeued.Text ?? "";
        var merged = existingDraft.Text.Length == 0 ? prefix
            : prefix.Length == 0 ? existingDraft.Text
            : prefix + "\n" + existingDraft.Text;
        _composer.ImportDraft(new(merged, prefix.Length, existingDraft.Atoms));
        if (dequeued.Images is { Count: > 0 } imgs)
        {
            for (var i = 0; i < imgs.Count; i++)
            {
                try
                {
                    var bytes = Convert.FromBase64String(imgs[i].Data);
                    var mime = string.IsNullOrWhiteSpace(imgs[i].MimeType) ? "image/png" : imgs[i].MimeType;
                    var ext = mime switch
                    {
                        "image/jpeg" => "jpg",
                        "image/webp" => "webp",
                        "image/gif" => "gif",
                        _ => "png"
                    };
                    ModelImage.TryInspect(bytes, mime, out var width, out var height, out var format, out var decoded);
                    var preview = decoded is not null
                        ? ProjectImage.CreatePreview(decoded)
                        : ProjectImage.CreatePreview(bytes, mime);
                    _attachments.Add(new($"queued-image-{i + 1}.{ext}", "", SHA256.HashData(bytes),
                        mime, bytes, width, height, format, Preview: preview, Payload: bytes,
                        Source: FileAttachmentSource.External, ByteCount: bytes.Length));
                }
                catch (FormatException)
                {
                }
            }
        }
        _status = dequeued.WasSteering ? "已取出最后一条插话" : "已取出最后一条排队消息";
        Dirty = true;
    }
}
