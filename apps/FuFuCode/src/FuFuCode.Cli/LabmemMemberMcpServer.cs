using Fumo.Kernel;
using System.Text.Json;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

/// <summary>
/// 受限成员作用域的 Labmem MCP stdio 服务。
/// 身份完全由宿主签发的短期令牌（经环境变量传入的命名管道）绑定；
/// 客户端不能伪造 memberId/actor/teamId，也不能执行审批、override、delete、attach 或 policy 修改。
/// </summary>
internal static class LabmemMemberMcpServer
{
    private sealed record TaskInput(
        string Prompt,
        string? Name = null,
        string? Workspace = null,
        string? Template = null,
        string? OutputSchema = null,
        string? SchemaMode = null,
        string? Model = null,
        string? Effort = null,
        string? Backend = null);

    private sealed record ToolArgs(
        string Action,
        string? TeamId = null,
        string? MemberId = null,
        string? Goal = null,
        string? Body = null,
        string? Title = null,
        string? Id = null,
        string? InReplyTo = null,
        string? OtherId = null,
        string[]? Refs = null,
        string[]? Tags = null,
        string[]? Supersedes = null,
        TaskInput[]? Tasks = null,
        string? Workspace = null,
        string? DoneWhen = null,
        bool? Blocking = null,
        int? TimeoutSeconds = null,
        string? Summary = null,
        string? Ref = null,
        string? VerifiedGeneration = null);

    private static readonly string[] Workspaces = ["none", "ro", "rw"];
    private static readonly object WorkspaceSchema = new { type = "string", @enum = Workspaces };

    private static readonly object[] Tools =
    [
        new
        {
            name = "team",
            description = "Member-scoped Labmem team tool. Inspect status/bill/results, send/steer/stop/retire direct children, " +
                "wait for children (blocks inside this call), summon children if authorized, propose your current state with optional summary and target ref, connect or reply. " +
                "Approve a direct child's proposal using the host's notice ID and candidate generation when authorized.",
            inputSchema = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "list", "status", "observe", "bill", "read_result", "wait", "send", "steer", "stop", "retire", "summon", "propose", "approve_proposal", "connect", "reply" } },
                    teamId = new { type = "string" },
                    memberId = new { type = "string" },
                    goal = new { type = "string" },
                    summary = new { type = "string" },
                    @ref = new { type = "string" },
                    id = new { type = "string", description = "Host proposal approval notice ID" },
                    verifiedGeneration = new { type = "string", description = "Full candidate generation from the notice" },
                    body = new { type = "string" },
                    inReplyTo = new { type = "string" },
                    otherId = new { type = "string" },
                    workspace = WorkspaceSchema,
                    doneWhen = new { type = "string" },
                    timeoutSeconds = new { type = "integer", minimum = 1 },
                    refs = new { type = "array", items = new { type = "string" } },
                    tasks = new
                    {
                        type = "array",
                        minItems = 1,
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "prompt" },
                            properties = new
                            {
                                prompt = new { type = "string" },
                                name = new { type = "string" },
                                workspace = WorkspaceSchema,
                                template = new { type = "string" },
                                outputSchema = new { type = "string" },
                                schemaMode = new { type = "string", @enum = new[] { "Strict", "Permissive" } },
                                model = new { type = "string" },
                                effort = new { type = "string" },
                                backend = new { type = "string" }
                            }
                        }
                    }
                }
            }
        },
        new
        {
            name = "msg",
            description = "Member-scoped messaging along authorized team edges. Blocking ask waits inside this call until answered or failed.",
            inputSchema = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "send", "ask", "reply" } },
                    teamId = new { type = "string" },
                    memberId = new { type = "string" },
                    body = new { type = "string" },
                    inReplyTo = new { type = "string" },
                    blocking = new { type = "boolean" },
                    timeoutSeconds = new { type = "integer", minimum = 1 },
                    refs = new { type = "array", items = new { type = "string" } }
                }
            }
        },
        new
        {
            name = "board",
            description = "Member-scoped shared fact board. post appends a fact without waking members; list shows titles; read fetches full content by id.",
            inputSchema = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "action" },
                properties = new
                {
                    action = new { type = "string", @enum = new[] { "post", "list", "read" } },
                    teamId = new { type = "string" },
                    title = new { type = "string" },
                    body = new { type = "string" },
                    id = new { type = "string" },
                    refs = new { type = "array", items = new { type = "string" } },
                    tags = new { type = "array", items = new { type = "string" } },
                    supersedes = new { type = "array", items = new { type = "string" } }
                }
            }
        }
    ];

    internal static Task RunAsync(
        TextReader input,
        TextWriter output,
        Func<string, TeamCommand, CancellationToken, Task<TeamResult>> execute,
        CancellationToken ct) =>
        LabmemMcpTransport.RunAsync(input, output, "fufucode-labmem-member", "1.0.0", Tools,
            async (toolName, argsEl, token) =>
            {
                if (toolName is not ("team" or "msg" or "board"))
                    return (-32602, $"Unknown Labmem member tool: {toolName}", null);

                ToolArgs? args;
                try { args = argsEl.Deserialize<ToolArgs>(CliTeamCommands.Wire); }
                catch (JsonException ex) { return (-32602, $"Invalid arguments: {ex.Message}", null); }
                if (args is null || ToCommand(toolName, args) is not { } command)
                    return (-32602, $"Invalid action or arguments for {toolName}", null);

                try
                {
                    var result = await execute(toolName, command, token).ConfigureAwait(false);
                    return (null, null, new LabmemMcpTransport.ToolCallResult(JsonSerializer.Serialize(result, CliTeamCommands.Wire)));
                }
                catch (Exception error) when (error is InvalidOperationException or UnauthorizedAccessException
                    or ArgumentException or KeyNotFoundException or TimeoutException or IOException or InvalidDataException)
                {
                    return (null, null, new LabmemMcpTransport.ToolCallResult(error.Message, IsError: true));
                }
            }, ct);

    private static TeamCommand? ToCommand(string tool, ToolArgs args)
    {
        if (string.IsNullOrWhiteSpace(args.Action)) return null;
        if (args.TimeoutSeconds is <= 0) return null;
        if ((tool != "team" || args.Action != "propose") && (args.Summary != null || args.Ref != null)) return null;
        if ((tool != "team" || args.Action != "approve_proposal") && args.VerifiedGeneration != null) return null;

        if (tool == "board")
        {
            if (args.MemberId != null || args.Goal != null || args.Tasks != null || args.Workspace != null ||
                args.DoneWhen != null || args.InReplyTo != null || args.OtherId != null || args.Blocking != null ||
                args.TimeoutSeconds != null)
                return null;
            return args.Action switch
            {
                "list" when args.Title == null && args.Body == null && args.Id == null
                    => new("board_list", args.TeamId),
                "read" when !string.IsNullOrWhiteSpace(args.Id) && args.Title == null && args.Body == null
                    => new("read", args.TeamId, Id: args.Id),
                "post" when !string.IsNullOrWhiteSpace(args.Title) && !string.IsNullOrWhiteSpace(args.Body) && args.Id == null
                    => new("post", args.TeamId, Title: args.Title, Body: args.Body,
                        Refs: args.Refs, Tags: args.Tags, Supersedes: args.Supersedes),
                _ => null
            };
        }

        if (tool == "msg")
        {
            if (args.Goal != null || args.Title != null || args.Id != null || args.OtherId != null ||
                args.Tasks != null || args.Workspace != null || args.DoneWhen != null ||
                args.Tags != null || args.Supersedes != null)
                return null;
            return args.Action switch
            {
                "send" when !string.IsNullOrWhiteSpace(args.MemberId) && !string.IsNullOrWhiteSpace(args.Body) &&
                    args.InReplyTo == null && args.Blocking == null && args.TimeoutSeconds == null
                    => new("send", args.TeamId, args.MemberId, Body: args.Body, Refs: args.Refs),
                "ask" when !string.IsNullOrWhiteSpace(args.MemberId) && !string.IsNullOrWhiteSpace(args.Body) &&
                    args.InReplyTo == null
                    => new("ask", args.TeamId, args.MemberId, Body: args.Body, Refs: args.Refs,
                        Blocking: args.Blocking ?? true, TimeoutSeconds: args.TimeoutSeconds),
                "reply" when !string.IsNullOrWhiteSpace(args.InReplyTo) && !string.IsNullOrWhiteSpace(args.Body) &&
                    args.Blocking == null && args.TimeoutSeconds == null
                    => new("reply", args.TeamId, args.MemberId, Body: args.Body, InReplyTo: args.InReplyTo, Refs: args.Refs),
                _ => null
            };
        }

        // tool == "team"
        if (args.Title != null || args.Id != null && args.Action != "approve_proposal" ||
            args.Tags != null || args.Supersedes != null || args.Blocking != null)
            return null;
        if (args.Action == "summon")
        {
            if (args.MemberId != null || args.Body != null || args.InReplyTo != null || args.OtherId != null ||
                args.TimeoutSeconds != null || string.IsNullOrWhiteSpace(args.Goal) ||
                !ValidWorkspace(args.Workspace) ||
                args.Tasks is [] ||
                args.Tasks?.Any(t => t == null || string.IsNullOrWhiteSpace(t.Prompt) || !ValidWorkspace(t.Workspace) ||
                    t.SchemaMode is not (null or "Strict" or "Permissive")) == true)
                return null;
            var tasks = args.Tasks?.Select(t => new TeamTask(t.Prompt, t.Name, t.Workspace, t.Template, t.OutputSchema,
                t.SchemaMode == null ? null : Enum.Parse<Fumo.Kernel.MemberSchemaMode>(t.SchemaMode), t.Model, t.Effort)
            {
                Backend = string.IsNullOrWhiteSpace(t.Backend) ? null : t.Backend.Trim()
            }).ToArray();
            return new("summon", args.TeamId, Goal: args.Goal, Tasks: tasks, Workspace: args.Workspace, DoneWhen: args.DoneWhen);
        }

        if (args.Goal != null || args.Tasks != null || args.Workspace != null || args.DoneWhen != null)
            return null;
        return args.Action switch
        {
            "list" or "status" or "observe" or "bill" when args.Body == null && args.InReplyTo == null && args.OtherId == null && args.TimeoutSeconds == null
                => new(args.Action, args.TeamId, args.MemberId),
            "read_result" when args.Body == null && args.InReplyTo == null && args.OtherId == null && args.TimeoutSeconds == null
                => new("read_result", args.TeamId, args.MemberId),
            "wait" when args.Body == null && args.InReplyTo == null && args.OtherId == null
                => new("wait", args.TeamId, args.MemberId, TimeoutSeconds: args.TimeoutSeconds),
            "send" or "steer" when !string.IsNullOrWhiteSpace(args.MemberId) && !string.IsNullOrWhiteSpace(args.Body) &&
                args.InReplyTo == null && args.OtherId == null && args.TimeoutSeconds == null
                => new(args.Action, args.TeamId, args.MemberId, Body: args.Body, Refs: args.Refs),
            "stop" when args.Body == null && args.InReplyTo == null && args.OtherId == null && args.TimeoutSeconds == null
                => new("stop", args.TeamId, args.MemberId),
            "propose" when args.MemberId == null && args.Body == null && args.InReplyTo == null &&
                args.OtherId == null && args.TimeoutSeconds == null && args.Refs == null &&
                (args.Ref == null || !string.IsNullOrWhiteSpace(args.Ref))
                => new("propose", args.TeamId) { Summary = args.Summary, Ref = args.Ref },
            "approve_proposal" when !string.IsNullOrWhiteSpace(args.MemberId) && !string.IsNullOrWhiteSpace(args.Id) &&
                !string.IsNullOrWhiteSpace(args.VerifiedGeneration) && args.Body == null && args.InReplyTo == null &&
                args.OtherId == null && args.TimeoutSeconds == null && args.Refs == null
                => new("approve_proposal", args.TeamId, args.MemberId, Id: args.Id, VerifiedGeneration: args.VerifiedGeneration),
            "retire" when !string.IsNullOrWhiteSpace(args.MemberId) &&
                args.Body == null && args.InReplyTo == null && args.OtherId == null && args.TimeoutSeconds == null
                => new(args.Action, args.TeamId, args.MemberId),
            "connect" when !string.IsNullOrWhiteSpace(args.MemberId) && !string.IsNullOrWhiteSpace(args.OtherId) &&
                args.Body == null && args.InReplyTo == null
                => new("connect", args.TeamId, args.MemberId, OtherId: args.OtherId, TimeoutSeconds: args.TimeoutSeconds),
            "reply" when !string.IsNullOrWhiteSpace(args.InReplyTo) && !string.IsNullOrWhiteSpace(args.Body) &&
                args.OtherId == null && args.TimeoutSeconds == null
                => new("reply", args.TeamId, args.MemberId, Body: args.Body, InReplyTo: args.InReplyTo, Refs: args.Refs),
            _ => null
        };
    }

    private static bool ValidWorkspace(string? value) => value is null || Workspaces.Contains(value);
}
