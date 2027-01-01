using System.Text;
using System.Text.Json;
using Fumo;
using Fumo.Kernel;
using Fumo.Shell;
using FuFuCode.Core;

namespace FuFuCode.Cli;

internal static class CliShellCommands
{
    private static readonly JsonSerializerOptions JsonOut = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal static string Usage => CliHelp.RenderTopic("shells");

    internal static async Task<int> RunAsync(CliOptions options, TextWriter output, CancellationToken ct)
    {
        var args = options.Arguments;
        if (args.Count > 0 && args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
        {
            await output.WriteLineAsync(Usage).ConfigureAwait(false);
            return 0;
        }

        var layout = new AppDataLayout(options.AppDataRoot);
        var store = new AppSettingsStore(layout);
        var sub = args.Count > 0 ? args[0].ToLowerInvariant() : "list";

        return sub switch
        {
            "list" => await ListAsync(store, options.Json, output).ConfigureAwait(false),
            "show" => await ShowAsync(store, args, options.Json, output).ConfigureAwait(false),
            "add" or "set" => await AddAsync(store, args, options.Json, output).ConfigureAwait(false),
            "use" or "default" => await UseAsync(store, args, options.Json, output).ConfigureAwait(false),
            "remove" or "rm" or "delete" or "del" => await RemoveAsync(store, args, options.Json, output).ConfigureAwait(false),
            "test" or "run" => await TestAsync(store, options, args, output, ct).ConfigureAwait(false),
            _ => throw new ArgumentException($"未知 shells 子命令：{args[0]}\n\n{Usage}"),
        };
    }

    private static async Task<int> ListAsync(AppSettingsStore store, bool json, TextWriter output)
    {
        var fumo = store.Current.Fumo ?? new FumoSettings();
        var custom = fumo.CustomShells;
        var resolvedDefault = CommandShells.Resolve(fumo.Shell, out var defaultError, custom);
        var entries = CommandShells.GetAll(custom).Select(kind =>
        {
            var spec = kind.IsCustom ? CommandShells.FindCustomSpec(kind.Id, custom) : null;
            var executable = CommandShells.FindExecutable(kind.Id, custom);
            var isEffectiveDefault = resolvedDefault is not null &&
                                     string.Equals(resolvedDefault.Kind.Id, kind.Id, StringComparison.OrdinalIgnoreCase);
            return new
            {
                id = kind.Id,
                displayName = kind.DisplayName,
                family = kind.Family.ToString().ToLowerInvariant(),
                custom = kind.IsCustom,
                aliases = kind.Aliases ?? [],
                configuredExecutable = spec?.Executable,
                resolvedExecutable = executable,
                available = executable is not null,
                isDefault = isEffectiveDefault,
                hasPromptHint = !string.IsNullOrWhiteSpace(kind.PromptHint),
                commandArgs = spec?.CommandArgs,
                fileArgs = spec?.FileArgs,
                scriptExtension = spec?.ScriptExtension,
            };
        }).ToArray();

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                configuredDefault = fumo.Shell ?? "auto",
                effectiveDefault = resolvedDefault?.Kind.Id,
                defaultError,
                shells = entries,
            }, JsonOut)).ConfigureAwait(false);
            return 0;
        }

        var sb = new StringBuilder();
        var configuredLabel = string.IsNullOrWhiteSpace(fumo.Shell) ? "auto" : fumo.Shell;
        var effectiveLabel = resolvedDefault is not null
            ? $"{resolvedDefault.Kind.Id} ({resolvedDefault.Executable})"
            : $"不可用：{defaultError}";
        sb.AppendLine($"命令解释器后端（共 {entries.Length} 个，配置默认：{configuredLabel}，当前生效：{effectiveLabel}）：");
        foreach (var e in entries)
        {
            var mark = e.isDefault ? "*" : " ";
            var tag = e.custom ? "[自定义]" : "[内建]  ";
            var status = e.available ? "可用" : "未找到";
            var aliasText = e.aliases.Count > 0 ? $" 别名: {string.Join('/', e.aliases)}" : "";
            sb.AppendLine($"  {mark} {tag} {e.id} ({e.displayName}){aliasText} — {status}");
            var exeLine = e.available ? e.resolvedExecutable : (e.configuredExecutable ?? "未在系统路径中找到");
            sb.AppendLine($"             可执行文件: {exeLine} · 家族: {e.family}" + (e.hasPromptHint ? " · 含语法提示" : ""));
        }
        await output.WriteLineAsync(sb.ToString().TrimEnd()).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> ShowAsync(AppSettingsStore store, IReadOnlyList<string> args, bool json, TextWriter output)
    {
        if (args.Count != 2)
            throw new ArgumentException("用法：fufucode shells show <ID或别名> [--json]");

        var fumo = store.Current.Fumo ?? new FumoSettings();
        var kind = CommandShells.Find(args[1], fumo.CustomShells)
            ?? throw new KeyNotFoundException($"未找到命令解释器：{args[1]}。");
        var spec = CommandShells.FindCustomSpec(kind.Id, fumo.CustomShells);
        var resolved = CommandShells.Resolve(kind.Id, out var resolveError, fumo.CustomShells);

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                id = kind.Id,
                displayName = kind.DisplayName,
                family = kind.Family.ToString().ToLowerInvariant(),
                custom = kind.IsCustom,
                aliases = kind.Aliases ?? [],
                available = resolved is not null,
                resolvedExecutable = resolved?.Executable,
                resolveError,
                spec,
            }, JsonOut)).ConfigureAwait(false);
            return 0;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"{kind.DisplayName} ({kind.Id})  [{(kind.IsCustom ? "自定义后端" : "内建后端")}]");
        if (kind.Aliases is { Count: > 0 })
            sb.AppendLine($"  别名：{string.Join(", ", kind.Aliases)}");
        sb.AppendLine($"  语法家族：{kind.Family}");
        sb.AppendLine($"  可执行文件：{(resolved is not null ? resolved.Executable : $"未找到（{resolveError}）")}");
        if (spec is not null)
        {
            sb.AppendLine($"  配置路径：{spec.Executable}");
            sb.AppendLine($"  命令参数：{FormatArgs(spec.CommandArgs ?? ["-c", CustomShellSpec.CommandPlaceholder])}");
            if (spec.FileArgs is { Count: > 0 })
                sb.AppendLine($"  脚本参数：{FormatArgs(spec.FileArgs)}（扩展名 {spec.ScriptExtension ?? ".txt"}，{(spec.AlwaysUseTempFile ? "始终落盘" : $"超 {spec.MaxInlineChars} 字符自动落盘")}，BOM={(spec.ScriptBom ? "开" : "关")}）");
            if (spec.ProfileArgs is { Count: > 0 })
                sb.AppendLine($"  加载配置参数：{FormatArgs(spec.ProfileArgs)}");
            if (spec.NoProfileArgs is { Count: > 0 })
                sb.AppendLine($"  跳过配置参数：{FormatArgs(spec.NoProfileArgs)}");
            if (spec.Environment is { Count: > 0 })
                sb.AppendLine($"  附加环境变量：{string.Join(", ", spec.Environment.Select(kv => $"{kv.Key}={kv.Value}"))}");
            if (!string.IsNullOrWhiteSpace(spec.PromptHint))
                sb.AppendLine($"  语法提示：{spec.PromptHint}");
        }
        await output.WriteLineAsync(sb.ToString().TrimEnd()).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> AddAsync(AppSettingsStore store, IReadOnlyList<string> args, bool json, TextWriter output)
    {
        var positionals = new List<string>(2);
        string? displayName = null;
        string? family = null;
        string? scriptExt = null;
        string? promptHint = null;
        var scriptBom = false;
        var alwaysTempFile = false;
        var makeDefault = false;
        var maxInline = CustomShellSpec.DefaultMaxInlineChars;
        var aliases = new List<string>();
        var commandArgs = new List<string>();
        var fileArgs = new List<string>();
        var profileArgs = new List<string>();
        var noProfileArgs = new List<string>();
        var env = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 1; i < args.Count; i++)
        {
            var token = args[i];
            if (TrySplitInline(token, out var opt, out var inlineVal))
            {
                ApplyOption(opt, inlineVal);
                continue;
            }
            switch (token)
            {
                case "--name" or "--display-name":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--alias":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--family":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--arg" or "--command-arg":
                    ApplyOption("--arg", NextValue(args, ref i)); break;
                case "--file-arg":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--profile-arg":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--no-profile-arg":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--ext" or "--script-ext":
                    ApplyOption("--ext", NextValue(args, ref i)); break;
                case "--max-inline":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--hint":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--hint-file":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--env":
                    ApplyOption(token, NextValue(args, ref i)); break;
                case "--bom":
                    scriptBom = true; break;
                case "--temp-file" or "--always-temp-file":
                    alwaysTempFile = true; break;
                case "--default" or "--use":
                    makeDefault = true; break;
                default:
                    if (token.StartsWith('-'))
                        throw new ArgumentException($"未知 shells add 选项：{token}\n\n{Usage}");
                    positionals.Add(token);
                    break;
            }
        }

        void ApplyOption(string name, string value)
        {
            switch (name)
            {
                case "--name" or "--display-name": displayName = value; break;
                case "--alias":
                    foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        aliases.Add(part);
                    break;
                case "--family": family = value; break;
                case "--arg" or "--command-arg": commandArgs.Add(value); break;
                case "--file-arg": fileArgs.Add(value); break;
                case "--profile-arg": profileArgs.Add(value); break;
                case "--no-profile-arg": noProfileArgs.Add(value); break;
                case "--ext" or "--script-ext": scriptExt = value; break;
                case "--max-inline":
                    if (!int.TryParse(value, out maxInline) || maxInline < 1 || maxInline > CustomShellSpec.MaxAllowedInlineChars)
                        throw new ArgumentException($"--max-inline 必须是 1–{CustomShellSpec.MaxAllowedInlineChars} 的整数。");
                    break;
                case "--hint": promptHint = value; break;
                case "--hint-file":
                    var hintPath = Path.GetFullPath(value);
                    if (!File.Exists(hintPath)) throw new FileNotFoundException($"找不到语法提示文件：{hintPath}", hintPath);
                    promptHint = File.ReadAllText(hintPath);
                    break;
                case "--env":
                    var eq = value.IndexOf('=');
                    if (eq <= 0) throw new ArgumentException($"--env 须使用 KEY=VALUE 格式：{value}");
                    env[value[..eq].Trim()] = value[(eq + 1)..];
                    break;
                default:
                    throw new ArgumentException($"未知 shells add 选项：{name}\n\n{Usage}");
            }
        }

        if (positionals.Count != 2)
            throw new ArgumentException("用法：fufucode shells add <id> <executable> [--name <显示名>] [--alias <别名>...] [--family <custom|powershell|posix|cmd>] [--arg <参数>...] [--file-arg <参数>...] [--ext <.sb>] [--hint <语法提示>] [--default]");

        var candidate = new CustomShellSpec(
            Id: positionals[0].Trim(),
            Executable: positionals[1].Trim(),
            DisplayName: displayName,
            Aliases: aliases.Count > 0 ? aliases.ToArray() : null,
            Family: family,
            CommandArgs: commandArgs.Count > 0 ? commandArgs.ToArray() : null,
            FileArgs: fileArgs.Count > 0 ? fileArgs.ToArray() : null,
            ProfileArgs: profileArgs.Count > 0 ? profileArgs.ToArray() : null,
            NoProfileArgs: noProfileArgs.Count > 0 ? noProfileArgs.ToArray() : null,
            ScriptExtension: scriptExt,
            ScriptBom: scriptBom,
            AlwaysUseTempFile: alwaysTempFile,
            MaxInlineChars: maxInline,
            PromptHint: promptHint,
            Environment: env.Count > 0 ? env : null);

        var replaced = false;
        CustomShellSpec savedSpec = candidate;
        var updated = store.Update(current =>
        {
            var fumo = current.Fumo ?? new FumoSettings();
            var list = new List<CustomShellSpec>();
            if (fumo.CustomShells is { Count: > 0 })
            {
                foreach (var existing in fumo.CustomShells)
                {
                    if (string.Equals(existing.Id, candidate.Id, StringComparison.OrdinalIgnoreCase))
                    {
                        replaced = true;
                        continue;
                    }
                    list.Add(existing);
                }
            }
            list.Add(candidate);
            var normalized = CustomShellSpec.ValidateAndNormalize(list, CommandShells.ReservedIds);
            savedSpec = normalized!.First(s => string.Equals(s.Id, candidate.Id, StringComparison.OrdinalIgnoreCase));
            var nextFumo = fumo with
            {
                CustomShells = normalized,
                Shell = makeDefault ? savedSpec.Id : fumo.Shell,
            };
            return current with { Fumo = nextFumo == new FumoSettings() ? null : nextFumo };
        });

        var resolvedPath = CommandShells.FindCustomExecutable(savedSpec.Executable);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                action = replaced ? "updated" : "added",
                spec = savedSpec,
                available = resolvedPath is not null,
                resolvedExecutable = resolvedPath,
                isDefault = string.Equals(updated.Fumo?.Shell, savedSpec.Id, StringComparison.OrdinalIgnoreCase),
            }, JsonOut)).ConfigureAwait(false);
            return 0;
        }

        var verb = replaced ? "已更新" : "已注册";
        var aliasInfo = savedSpec.Aliases is { Count: > 0 } ? $"（别名：{string.Join('/', savedSpec.Aliases)}）" : "";
        var sb = new StringBuilder();
        sb.AppendLine($"{verb}自定义 Shell 后端：{savedSpec.EffectiveDisplayName} [{savedSpec.Id}]{aliasInfo}");
        sb.AppendLine($"  可执行文件：{(resolvedPath is not null ? resolvedPath : $"{savedSpec.Executable}（当前未在磁盘/PATH 中找到，安装就位后自动可用）")}");
        if (makeDefault) sb.AppendLine($"  已设为默认解释器（fumo.shell={savedSpec.Id}）。");
        await output.WriteLineAsync(sb.ToString().TrimEnd()).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> UseAsync(AppSettingsStore store, IReadOnlyList<string> args, bool json, TextWriter output)
    {
        if (args.Count != 2)
            throw new ArgumentException("用法：fufucode shells use <ID|别名|auto> [--json]");

        var target = args[1].Trim();
        string? normalizedId = null;
        var updated = store.Update(current =>
        {
            var fumo = current.Fumo ?? new FumoSettings();
            if (target.Equals("auto", StringComparison.OrdinalIgnoreCase) || target.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                normalizedId = null;
            }
            else
            {
                var found = CommandShells.Find(target, fumo.CustomShells)
                    ?? throw new ArgumentException($"未知命令解释器：{target}。可选：auto、{string.Join("、", CommandShells.GetAll(fumo.CustomShells).Select(CommandShells.FormatKindToken))}。");
                normalizedId = found.Id;
            }
            var nextFumo = fumo with { Shell = normalizedId };
            return current with { Fumo = nextFumo == new FumoSettings() ? null : nextFumo };
        });

        var resolved = CommandShells.Resolve(updated.Fumo?.Shell, out var error, updated.Fumo?.CustomShells);
        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                configuredDefault = normalizedId ?? "auto",
                effectiveDefault = resolved?.Kind.Id,
                resolvedExecutable = resolved?.Executable,
                error,
            }, JsonOut)).ConfigureAwait(false);
            return 0;
        }

        var summary = resolved is not null
            ? $"默认命令解释器已切换为 {normalizedId ?? "auto"}（生效：{resolved.Kind.DisplayName} · {resolved.Executable}）。"
            : $"默认命令解释器已设为 {normalizedId ?? "auto"}（注意：{error}）。";
        await output.WriteLineAsync(summary).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RemoveAsync(AppSettingsStore store, IReadOnlyList<string> args, bool json, TextWriter output)
    {
        if (args.Count != 2)
            throw new ArgumentException("用法：fufucode shells remove <ID或别名> [--json]");

        var query = args[1].Trim();
        CustomShellSpec? removedSpec = null;
        var resetDefault = false;

        store.Update(current =>
        {
            var fumo = current.Fumo ?? new FumoSettings();
            var match = CommandShells.FindCustomSpec(query, fumo.CustomShells)
                ?? throw new KeyNotFoundException($"未找到自定义 Shell 后端：{query}（内建解释器不可移除）。");
            removedSpec = match;
            var remaining = fumo.CustomShells!
                .Where(s => !string.Equals(s.Id, match.Id, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            var nextShell = fumo.Shell;
            if (!string.IsNullOrWhiteSpace(nextShell) &&
                (string.Equals(nextShell, match.Id, StringComparison.OrdinalIgnoreCase) ||
                 (match.Aliases?.Any(a => string.Equals(a, nextShell, StringComparison.OrdinalIgnoreCase)) ?? false)))
            {
                nextShell = null;
                resetDefault = true;
            }
            var nextFumo = fumo with
            {
                Shell = nextShell,
                CustomShells = remaining.Length > 0 ? remaining : null,
            };
            return current with { Fumo = nextFumo == new FumoSettings() ? null : nextFumo };
        });

        if (json)
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                removed = removedSpec!.Id,
                resetDefaultToAuto = resetDefault,
            }, JsonOut)).ConfigureAwait(false);
            return 0;
        }

        var msg = $"已移除自定义 Shell 后端：{removedSpec!.Id}" + (resetDefault ? "（默认解释器已自动回退为 auto）。" : "。");
        await output.WriteLineAsync(msg).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> TestAsync(
        AppSettingsStore store, CliOptions options, IReadOnlyList<string> args, TextWriter output, CancellationToken ct)
    {
        if (args.Count < 3)
            throw new ArgumentException("用法：fufucode shells test <ID或别名> <命令> [--json]");

        var target = args[1].Trim();
        var command = string.Join(' ', args.Skip(2));
        var fumo = store.Current.Fumo ?? new FumoSettings();
        var resolved = CommandShells.Resolve(target, out var error, fumo.CustomShells)
            ?? throw new InvalidOperationException($"无法解析解释器 '{target}'：{error}");

        var dispatcher = new ProductionToolDispatcher(options.ProjectPath)
        {
            FumoSettingsProvider = () => fumo,
        };
        var call = new PureToolCall(
            "cli-shell-test",
            "run_command",
            JsonSerializer.Serialize(new { command, shell = resolved.Kind.Id }));
        var result = await dispatcher.DispatchAsync(call, ct).ConfigureAwait(false);

        if (json(options))
        {
            await output.WriteLineAsync(JsonSerializer.Serialize(new
            {
                shell = resolved.Kind.Id,
                displayName = resolved.Kind.DisplayName,
                executable = resolved.Executable,
                success = result.Success,
                exitCode = result.ExitCode,
                output = result.Content,
            }, JsonOut)).ConfigureAwait(false);
        }
        else
        {
            await output.WriteLineAsync($"[{resolved.Kind.DisplayName} · {resolved.Executable}]").ConfigureAwait(false);
            await output.WriteLineAsync(result.Content).ConfigureAwait(false);
        }
        return result.Success && result.ExitCode == 0 ? 0 : 1;

        static bool json(CliOptions o) => o.Json;
    }

    private static bool TrySplitInline(string token, out string name, out string value)
    {
        var eq = token.IndexOf('=');
        if (eq > 2 && token.StartsWith("--", StringComparison.Ordinal))
        {
            name = token[..eq];
            value = token[(eq + 1)..];
            return true;
        }
        name = "";
        value = "";
        return false;
    }

    private static string NextValue(IReadOnlyList<string> args, ref int index) =>
        ++index < args.Count ? args[index] : throw new ArgumentException($"选项 {args[index - 1]} 缺少参数值。");

    private static string FormatArgs(IReadOnlyList<string> args) =>
        string.Join(' ', args.Select(a => a.Any(char.IsWhiteSpace) ? $"\"{a}\"" : a));
}
