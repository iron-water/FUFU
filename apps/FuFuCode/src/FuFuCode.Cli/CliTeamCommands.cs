using Fumo.Kernel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static partial class CliTeamCommands
{
    internal static string Usage => CliHelp.RenderTopic("team");

    private const string DeleteUsage = "Usage: fufucode team delete <teamId>. Only whole teams can be deleted; do not specify a member or session.";
    private const string BatchUsage = "Usage: fufucode team batch <team> <member>. Read a JSON array of complete PowerShell step scripts from stdin.";

    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<Fumo.Kernel.MemberSchemaMode>() },
        PropertyNameCaseInsensitive = false
    };

    private static readonly JsonSerializerOptions Pretty = new(Wire)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    internal static TeamCommand Parse(IReadOnlyList<string> args, string? json = null) => ParseCall(args, json).Command;

    internal static (TeamCommand Command, bool Wait) ParseCall(IReadOnlyList<string> args, string? json = null, bool literal = false)
    {
        var wait = false;
        int? timeout = null;
        if (args is ["invoke", ..] || !literal && args is ["summon", ..])
            args = ExtractWaitOptions(args, out wait, out timeout);
        string Text(int start) => string.Join(' ', args.Skip(start));
        static bool MissingId(string? value) => string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal);
        try
        {
            var command = args switch
            {
                ["list"] => new TeamCommand("list"),
                ["status" or "bill" or "observe", var team] => new TeamCommand(args[0], team),
                ["read_result" or "export" or "delete", var team] => new TeamCommand(args[0], team),
                ["delete", ..] => throw new ArgumentException(DeleteUsage),
                ["export", var team, "--check-only"] => new TeamCommand("export", team) { CheckOnly = true },
                ["export", var team, var member, "--check-only"] => new TeamCommand("export", team, member) { CheckOnly = true },
                ["read_result" or "export", var team, var member] => new TeamCommand(args[0], team, member),
                ["wait", var team] => new TeamCommand("wait", team),
                ["wait", var team, var arg] when int.TryParse(arg, out var secs) =>
                    new TeamCommand("wait", team, TimeoutSeconds: secs),
                ["wait", var team, var member] => new TeamCommand("wait", team, member),
                ["wait", var team, var member, var duration] when int.TryParse(duration, out var secs) && secs > 0 =>
                    new TeamCommand("wait", team, member, TimeoutSeconds: secs),
                ["summon", _, ..] => new TeamCommand("summon", Goal: Text(1)),
                ["send" or "steer", var team, var member, _, ..] => new TeamCommand(args[0], team, member, Body: Text(3)),
                ["propose", var team, var member, ..] => ParseProposal(team, member, args.Skip(3).ToArray()),
                ["approve-proposal", var team, var member, var notice, var generation] =>
                    new TeamCommand("approve_proposal", team, member, Id: notice, VerifiedGeneration: generation),
                ["batch", var team, var member] when json != null =>
                    new TeamCommand("batch", team, member) { Steps = ParseBatchSteps(json) },
                ["stop" or "retire" or "detach", var team, var member] => new TeamCommand(args[0], team, member),
                ["attach", var team, var session] => new TeamCommand("attach", team, session),
                ["attach", var team, var session, var owner] => new TeamCommand("attach", team, session, OtherId: owner),
                ["connect", var team, var a, var b] => new TeamCommand("connect", team, a, OtherId: b),
                ["connect", var team, var a, var b, "--timeout", var lifetime] =>
                    new TeamCommand("connect", team, a, OtherId: b, TimeoutSeconds: PositiveSeconds(lifetime)),
                ["policy", var team, var member] when json != null =>
                    new TeamCommand("policy", team, member, Policy: JsonSerializer.Deserialize<TeamPolicy>(json, PolicyPatch)),
                ["policy", var team, var member, "--override"] when json != null =>
                    new TeamCommand("policy", team, member, Policy: JsonSerializer.Deserialize<TeamPolicy>(json, PolicyPatch) is { } p ? p with { Override = true } : null),
                ["model", var team, var member, ..] => ParseModelSwitch(team, member, args.Skip(3).ToArray()),
                ["board", "list", var team] => new TeamCommand("board_list", team),
                ["board", "read", var team, var id] => new TeamCommand("read", team, Id: id),
                ["board", "post", var team, var title, _, ..] => new TeamCommand("post", team, Title: title, Body: Text(4)),
                ["lifetime", var team, "finish" or "suspend" or "cancel" or "auto"] => new TeamCommand("lifetime", team, Body: args[2]),
                ["reply", var team, var call, _, ..] => new TeamCommand("reply", team, Body: Text(3), InReplyTo: call),
                ["invoke"] when json != null => ParseInvocation(json),
                _ => null
            };
            if (command is null || string.IsNullOrWhiteSpace(command.Action)) throw new ArgumentException(Usage);
            if (command.Action == "delete" && (string.IsNullOrWhiteSpace(command.TeamId) || command.MemberId != null))
                throw new ArgumentException(DeleteUsage);
            if (command.Action == "export" && (MissingId(command.TeamId) || command.MemberId != null && MissingId(command.MemberId)) ||
                command.Action != "export" && command.CheckOnly)
                throw new ArgumentException(Usage);
            if (command.Action is "publish" or "sync" or "resolve_conflict" ||
                command.Action != "propose" && (command.Summary != null || command.Ref != null) ||
                command.Action != "approve_proposal" && command.VerifiedGeneration != null)
                throw new ArgumentException(Usage);
            if (command.Action == "propose" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                command.Id != null || command.Ref is { } target && MissingId(target)))
                throw new ArgumentException("Usage: fufucode team propose <team> <member> [--summary TEXT] [--ref REF]");
            if (command.Action == "approve_proposal" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                MissingId(command.Id) || MissingId(command.VerifiedGeneration)))
                throw new ArgumentException("Usage: fufucode team approve-proposal <team> <member> <noticeId> <generation>");
            if (command.Workspace is not (null or "none" or "ro" or "rw") ||
                command.Policy?.Workspace is not (null or "none" or "ro" or "rw") ||
                command.Tasks?.Any(task => task?.Workspace is not (null or "none" or "ro" or "rw")) == true)
                throw new ArgumentException("Workspace must be none, ro or rw.");
            if (command.Action == "batch" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                command.Steps is not { Length: > 0 } batchSteps || batchSteps.Any(string.IsNullOrWhiteSpace)))
                throw new ArgumentException(BatchUsage);
            if (command.Action == "connect" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                MissingId(command.OtherId) || command.MemberId == command.OtherId))
                throw new ArgumentException("Expected a team ID and two different member IDs.");
            if (command.Action == "policy" && (MissingId(command.TeamId) || MissingId(command.MemberId) ||
                command.Policy == null || command.Policy == new TeamPolicy() ||
                command.Policy with { Override = false } == new TeamPolicy()))
                throw new ArgumentException("Expected a team ID, a member ID and a non-empty policy patch.");
            if (wait && command.Action != "summon") throw new ArgumentException("--wait requires a summon command.");
            if (timeout != null && command.TimeoutSeconds != null)
                throw new ArgumentException("Specify the timeout only once.");
            if (timeout != null) command = command with { TimeoutSeconds = timeout };
            if (!wait && command is { Action: "summon", TimeoutSeconds: not null })
                throw new ArgumentException("A summon timeout requires --wait.");
            if (command is { Action: "wait" or "connect" or "summon", TimeoutSeconds: <= 0 })
                throw new ArgumentException("timeoutSeconds must be positive when specified.");
            if (command.Action == "summon" && (command.Tasks is [] || command.Tasks == null && string.IsNullOrWhiteSpace(command.Goal) ||
                command.Tasks?.Any(task => task is null || string.IsNullOrWhiteSpace(task.Prompt)) == true))
                throw new ArgumentException("Expected a goal or non-empty task prompts.");
            return (command, wait);
        }
        catch (JsonException e) { throw new ArgumentException(e.Message, e); }
    }

    // Let humans name permission flags in commands without changing the existing JSON output format.
    private static readonly JsonSerializerOptions Invocation = new(Wire) { Converters = { new JsonStringEnumConverter() } };
    private static readonly JsonSerializerOptions PolicyPatch = new(Wire)
    {
        NumberHandling = JsonNumberHandling.Strict,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private static TeamCommand? ParseInvocation(string json)
    {
        var input = JsonSerializer.Deserialize<JsonElement>(json, Wire);
        var command = input.Deserialize<TeamCommand>(Invocation);
        // Reject even a null memberId: a missing member variable must never broaden deletion to a whole team.
        if (command?.Action == "delete" && input.EnumerateObject().Any(p => p.Name is not ("action" or "teamId")))
            throw new ArgumentException(DeleteUsage);
        return command;
    }

    private static TeamCommand ParseProposal(string team, string member, string[] options)
    {
        string? summary = null;
        string? target = null;
        for (var i = 0; i < options.Length; i += 2)
        {
            if (i + 1 == options.Length || string.IsNullOrWhiteSpace(options[i + 1]) ||
                options[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException("Expected a value for --summary or --ref.");
            switch (options[i])
            {
                case "--summary" when summary == null: summary = options[i + 1]; break;
                case "--ref" when target == null: target = options[i + 1]; break;
                default: throw new ArgumentException("Specify --summary and --ref at most once each.");
            }
        }
        return new("propose", team, member) { Summary = summary, Ref = target };
    }

    private static TeamCommand ParseModelSwitch(string team, string member, string[] rest)
    {
        if (string.IsNullOrWhiteSpace(team) || team.StartsWith("--", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(member) || member.StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("Usage: fufucode team model <team> <member> [--model M] [--effort E]");
        string? model = null;
        string? effort = null;
        for (var i = 0; i < rest.Length; i++)
        {
            var token = rest[i];
            if (token == "--model" && i + 1 < rest.Length && model == null)
            {
                model = rest[++i];
            }
            else if (token.StartsWith("--model=", StringComparison.Ordinal) && model == null)
            {
                model = token["--model=".Length..];
                if (string.IsNullOrWhiteSpace(model))
                    throw new ArgumentException("Usage: fufucode team model <team> <member> [--model M] [--effort E]");
            }
            else if (token == "--effort" && i + 1 < rest.Length && effort == null)
            {
                effort = rest[++i];
            }
            else if (token.StartsWith("--effort=", StringComparison.Ordinal) && effort == null)
            {
                effort = token["--effort=".Length..];
                if (string.IsNullOrWhiteSpace(effort))
                    throw new ArgumentException("Usage: fufucode team model <team> <member> [--model M] [--effort E]");
            }
            else
            {
                throw new ArgumentException("Usage: fufucode team model <team> <member> [--model M] [--effort E]");
            }
        }
        if (string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(effort))
            throw new ArgumentException("Usage: fufucode team model <team> <member> [--model M] [--effort E]");
        return new TeamCommand("model", team, member) { Model = model, Effort = effort };
    }

    // One explicit list of complete PowerShell steps from the human; nothing is split or merged.
    private static string[] ParseBatchSteps(string json)
    {
        var steps = JsonSerializer.Deserialize<string[]>(json, Invocation) ?? [];
        if (steps.Length == 0 || steps.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("batch 需要 stdin 中的非空 PowerShell 步骤数组。");
        return steps;
    }

    public static async Task<int> RunAsync(CliOptions options, string? active, TextWriter output, CancellationToken ct,
        TextReader? input = null)
    {
        var args = options.Arguments;
        if (args is [] or ["help"])
        {
            await output.WriteLineAsync(Usage);
            return 0;
        }
        bool mcp = args is ["mcp"];
        bool memberMcp = args is ["mcp", "--member"];
        if ((mcp || memberMcp) && (options.SessionId != null || active != null || options.AutoApprove || options.PermissionMode != null))
            throw new ArgumentException("Start team mcp outside a session, without permission or approval overrides.");
        if (memberMcp)
        {
            var pipeName = Environment.GetEnvironmentVariable(LabmemMemberPipe.PipeEnvVar);
            var memberToken = Environment.GetEnvironmentVariable(LabmemMemberPipe.TokenEnvVar);
            if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(memberToken))
                throw new ArgumentException($"team mcp --member requires {LabmemMemberPipe.PipeEnvVar} and {LabmemMemberPipe.TokenEnvVar} set by FumoHost.");
            var memberUtf8 = new UTF8Encoding(false);
            using var memberReader = new StreamReader(Console.OpenStandardInput(), memberUtf8, leaveOpen: true);
            await using var memberWriter = new StreamWriter(Console.OpenStandardOutput(), memberUtf8, leaveOpen: true);
            await LabmemMemberMcpServer.RunAsync(memberReader, memberWriter,
                (tool, request, token) => LabmemMemberPipe.InvokeAsync(pipeName, memberToken, tool, request, token), ct);
            return 0;
        }
        TeamCommand? command = null;
        var wait = false;
        if (!mcp)
        {
            var json = args is ["invoke", ..] or ["policy", _, _] or ["policy", _, _, "--override"] or ["batch", _, _] ? await (input ?? Console.In).ReadToEndAsync(ct) : null;
            (command, wait) = ParseCall(args, json, options.LiteralArguments);
            if (command.Action == "model" && options.ModelOverride is not null)
                throw new ArgumentException("Place '--model <model>' after 'fufucode team model <team> <member>'.");
            if (command.Action == "delete" && options.SessionId != null) throw new ArgumentException(DeleteUsage);
            if (command.Action == "summon")
            {
                var selected = options.SessionId ?? active;
                if (command.MemberId is { } origin && (string.IsNullOrWhiteSpace(origin) || selected != null && selected != origin))
                    throw new ArgumentException("The summon memberId must match the selected session.");
                command = command with { MemberId = selected ?? command.MemberId };
                if (command.TeamId != null && (string.IsNullOrWhiteSpace(command.TeamId) || command.MemberId == null))
                    throw new ArgumentException("Summoning into a team requires its ID and an existing origin session.");
            }
        }
        var layout = new AppDataLayout(options.AppDataRoot);
        string clientName = mcp ? "labmem-mcp" : "cli-team";
        await using var client = Program.StartHostForTesting
            ? await HostLauncher.ConnectOrStartAsync(layout, clientName, cancellationToken: ct)
            : await FumoHostClient.ConnectAsync(layout, clientName, ct);

        async Task<TeamCommand> WithOriginAsync(TeamCommand request, CancellationToken token)
        {
            if (request.Action != "summon" || !mcp && request.MemberId != null) return request;
            try
            {
                var info = await client.RequestAsync<HostSessionInfo>(HostProtocol.Ops.Create,
                    new HostCreateArgs(AppDataLayout.NormalizeProjectPath(options.ProjectPath),
                        CheckpointsMode: options.CheckpointsMode, MaxIterations: options.MaxIterations), token);
                return request with { MemberId = info.Id };
            }
            catch (HostRequestException ex) when (ex.Error == "project-trust-required")
            {
                throw new InvalidOperationException(mcp
                    ? "该项目需要人类先确认信任。MCP 不能代为授权。"
                    : CliTrustCommands.RequiredMessage, ex);
            }
        }

        if (mcp)
        {
            var utf8 = new UTF8Encoding(false);
            using var reader = new StreamReader(Console.OpenStandardInput(), utf8, leaveOpen: true);
            await using var writer = new StreamWriter(Console.OpenStandardOutput(), utf8, leaveOpen: true);
            // The external RPC is connection-scoped. Never fall back to the human channel on error.
            await LabmemMcpServer.RunAsync(reader, writer, async (request, token) =>
                await client.TeamExternalAsync(await WithOriginAsync(request, token), token), ct);
            return 0;
        }

        command = await WithOriginAsync(command!, ct);
        var result = await client.TeamAsync(wait ? command with { TimeoutSeconds = null } : command, ct);
        if (wait) return await WriteSummonResultsAsync(command, result, client.TeamAsync, options.Json, output, ct);
        await output.WriteLineAsync(JsonSerializer.Serialize(result, options.Json ? Wire : Pretty));
        return 0;
    }
}
