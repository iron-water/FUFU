using Fumo.Kernel;
using System.Text.Json;
using System.Text.Json.Serialization;
using FuFuCode.Core.Backend;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Daemon;

/// <summary>Authenticated model entry point. Only TeamRuntime resolves membership, edges and grants.</summary>
internal sealed class TeamTools(TeamRuntime runtime, string sessionId, bool member) : ICapabilityProvider
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    private static readonly Surface Team = new(CapabilityNames.Team,
        "编排与管理 Labmem 团队成员、模型、策略与工作区分叉（动作见 action 枚举）。",
        ["summon", "send", "steer", "wait", "stop", "retire", "status", "list", "read_result", "connect", "attach", "observe", "bill", "policy", "model", "reply", "publish", "sync"],
        ["memberId", "goal", "tasks", "workspace", "doneWhen", "body", "inReplyTo", "otherId", "timeoutSeconds", "refs", "policy", "model", "effort"]);
    private static readonly Surface Msg = new(CapabilityNames.Msg,
        "沿连接边与团队成员通信：send | ask | reply。",
        ["send", "ask", "reply"], ["memberId", "body", "inReplyTo", "blocking", "refs"]);
    private static readonly Surface Board = new(CapabilityNames.Board,
        "读写团队共享事实板（不唤醒成员）：post | list | read。",
        ["post", "list", "read"], ["title", "body", "id", "refs", "tags", "supersedes"]);

    public IEnumerable<Capability> Capabilities
    {
        get
        {
            yield return Bind(Team);
            if (!member) yield break;
            yield return Bind(Msg);
            yield return Bind(Board);
        }
    }

    internal static bool IsReadOnly(PureToolCall call)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("action", out var action) ||
                action.ValueKind != JsonValueKind.String)
                return false;
            var name = action.GetString()?.Trim();
            return call.Name switch
            {
                CapabilityNames.Team => name is "list" or "status" or "observe" or "bill" or "read_result",
                CapabilityNames.Board => name is "list" or "read",
                _ => false,
            };
        }
        catch (JsonException) { return false; }
    }

    private Capability Bind(Surface surface)
    {
        var descriptor = CapabilityDescriptor.Meta(surface.Definition, ToolEffect.Session, origin: "host:labmem") with
        {
            Suspendable = surface != Board,
            IsReadOnlyCall = IsReadOnly,
            CustomClaim = (call, _) => new("labmem:" + sessionId,
                IsReadOnly(call) ? ResourceAccess.Read : ResourceAccess.Exclusive),
            Prompt = new CapabilityPromptMetadata(
                Group: "labmem",
                GroupTitle: "多智能体协作（Labmem）",
                Snippet: surface == Team ? "团队召集、调度与工作区分叉" : null,
                GuideKey: "labmem",
                GuideTitle: "Labmem 协作（team / msg / board）",
                BuildGuide: ctx =>
                {
                    var roleNote = member ? "当前为团队成员（已具备 msg / board）" : "当前为普通/根会话（首次 team(summon) 后本回合即开放 msg / board）";
                    return $"{roleNote}。\n" +
                           "team：召集用 `summon` + `goal` 或 `tasks[]`（每项可指定 `workspace=shared_ro/fork/none`、`model`/`effort`；Plan 模式须用 `shared_ro` 或 `none`）；`list`/`status`/`observe`/`bill`/`read_result` 只读巡检；`send`/`steer` 通信，`wait` 等待（可设 `timeoutSeconds`），`reply` 需 `inReplyTo`；`model` 可热切换空闲/失败下属的模型并保留上下文；`policy` 在授权界内调空闲下属未锁项；`publish`/`sync` 管 fork 分支发布与同步；`stop`/`retire` 停止或退役回收；`connect`/`attach` 建立连接或接入空闲会话。\n" +
                           "msg / board：`msg` 沿连接边 `send`/`ask`(默认阻塞)/`reply`；`board` 为共享事实板（`post`/`list`/`read`，不唤醒成员）。";
                }),
        };
        return new(descriptor, async (call, token) =>
        {
            try
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
                var command = Parse(call, surface.Definition.Name);
                var result = await runtime.ExecuteAsync(command, sessionId, token).ConfigureAwait(false);
                return Render(call.Id, command, result);
            }
            catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException
                or UnauthorizedAccessException or KeyNotFoundException or NotSupportedException or TimeoutException)
            {
                return new(call.Id, false, e.Message);
            }
        });
    }

    private static readonly Dictionary<string, string> SnakeAliases = new(StringComparer.Ordinal)
    {
        ["team_id"] = "teamId",
        ["member_id"] = "memberId",
        ["in_reply_to"] = "inReplyTo",
        ["other_id"] = "otherId",
        ["timeout_seconds"] = "timeoutSeconds",
        ["done_when"] = "doneWhen",
    };

    internal static TeamCommand Parse(PureToolCall call, string expectedName)
    {
        if (call.Name != expectedName) throw new UnauthorizedAccessException("工具名与路由不符。");
        var surface = call.Name switch
        {
            CapabilityNames.Team => Team,
            CapabilityNames.Msg => Msg,
            CapabilityNames.Board => Board,
            _ => throw new UnauthorizedAccessException("未知协作工具。"),
        };
        // 先用 JsonDocumentOptions 禁止重复键（与 Json.AllowDuplicateProperties=false 一致），再归一化 snake_case 别名。
        using var doc = JsonDocument.Parse(call.ArgumentsJson, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("工具参数必须是 JSON 对象。");

        var hasAlias = false;
        var seenCanonical = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in doc.RootElement.EnumerateObject())
        {
            var canonical = SnakeAliases.TryGetValue(field.Name, out var mapped) && surface.Fields.Contains(mapped)
                ? mapped
                : field.Name;
            if (!surface.Fields.Contains(canonical)) throw new ArgumentException($"不允许的参数 {field.Name}。");
            if (!seenCanonical.Add(canonical)) throw new JsonException($"重复的参数 '{canonical}'。");
            if (!string.Equals(canonical, field.Name, StringComparison.Ordinal)) hasAlias = true;
        }

        JsonDocument? normalizedDoc = null;
        try
        {
            var sourceRoot = doc.RootElement;
            if (hasAlias)
            {
                var rewritten = new System.Text.Json.Nodes.JsonObject();
                foreach (var field in doc.RootElement.EnumerateObject())
                {
                    var canonical = SnakeAliases.TryGetValue(field.Name, out var mapped) && surface.Fields.Contains(mapped)
                        ? mapped
                        : field.Name;
                    rewritten[canonical] = System.Text.Json.Nodes.JsonNode.Parse(field.Value.GetRawText());
                }
                normalizedDoc = JsonDocument.Parse(rewritten.ToJsonString());
                sourceRoot = normalizedDoc.RootElement;
            }

            var command = sourceRoot.Deserialize<TeamCommand>(Json) ?? throw new JsonException();
            if (!surface.Actions.Contains(command.Action)) throw new ArgumentException("该工具不支持此动作。");
            if (sourceRoot.TryGetProperty("policy", out var policy) &&
                (policy.ValueKind != JsonValueKind.Object || policy.TryGetProperty("locks", out _) || policy.TryGetProperty("reset", out _) ||
                 policy.TryGetProperty("transferable", out _) || policy.TryGetProperty("nonTransferable", out _) ||
                 policy.TryGetProperty("override", out _) || policy.TryGetProperty("workspace", out _) ||
                 policy.TryGetProperty("tokenBudget", out _) ||
                 command.Policy is { } patch && (patch.Restore & AgentPolicyField.Transferable) != 0))
                throw new ArgumentException("模型不能提交锁、传递掩码、人类覆写、工作区/预算调整或重置预填值。");
            if ((command.Action == "policy") != (command.Policy != null) || command.Policy == new TeamPolicy())
                throw new ArgumentException("仅 policy 动作可提交非空的权限补丁。");

            // 严格 Schema 模型常对可选字段填 "" / [] / 0 占位：归一为 null，避免 43% 的虚假参数排异；
            // 有实际非空值（如 summon 传非空 memberId、非 reply 传非空 inReplyTo）仍照旧严格校验。
            static string? EmptyToNull(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            command = command with
            {
                TeamId = EmptyToNull(command.TeamId),
                MemberId = EmptyToNull(command.MemberId),
                InReplyTo = EmptyToNull(command.InReplyTo),
                OtherId = EmptyToNull(command.OtherId),
                Goal = EmptyToNull(command.Goal),
                Workspace = EmptyToNull(command.Workspace),
                DoneWhen = EmptyToNull(command.DoneWhen),
                Title = EmptyToNull(command.Title),
                Id = EmptyToNull(command.Id),
                Model = EmptyToNull(command.Model),
                Effort = EmptyToNull(command.Effort),
                Refs = command.Refs is { Length: 0 } ? null : command.Refs,
                Tags = command.Tags is { Length: 0 } ? null : command.Tags,
                Supersedes = command.Supersedes is { Length: 0 } ? null : command.Supersedes,
                Tasks = command.Action != "summon" && command.Tasks is { Length: 0 } ? null : command.Tasks,
                TimeoutSeconds = command.TimeoutSeconds == 0 ? null : command.TimeoutSeconds,
            };

            if (command.TimeoutSeconds is <= 0) throw new ArgumentException("timeoutSeconds 必须为正整数。");
            if (command.Tasks is { } tasks && (tasks.Length == 0 || tasks.Any(t => string.IsNullOrWhiteSpace(t?.Prompt))))
                throw new ArgumentException("tasks 必须包含有效的 prompt。");
            if (command.Action is "ask" or "wait")
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(call.Id);
                command = command with { Id = call.Id };
            }
            if (command.Action == "summon" && command.MemberId is not null)
                throw new ArgumentException("调集者由宿主确定。");
            if (command.Action != "model" && (command.Model is not null || command.Effort is not null))
                throw new ArgumentException("仅 model 动作可指定顶层 model/effort（summon 请在 tasks[] 内指定）。");
            return surface == Board && command.Action == "list" ? command with { Action = "board_list" } : command;
        }
        finally
        {
            normalizedDoc?.Dispose();
        }
    }

    internal static PureToolResult Render(string callId, TeamCommand command, TeamResult result)
    {
        if (command.Action is "ask" or "wait" && result.Message == "suspended")
            return new(callId, true, result.Message) { Suspension = new(command.MemberId ?? "team", command.Blocking) };
        // Avoid injecting every member's transcript, inbox and board bodies on a simple acknowledgement.
        object output = command.Action switch
        {
            "board_list" => result.Teams.SelectMany(t => t.Board).Select(e => e with { Body = null }),
            "post" or "read" => new { result.Entry, result.Message },
            "send" or "steer" or "ask" or "reply" or "publish" or "sync" or "retire" or "model" => new { result.Message },
            "policy" => new { result.Policy },
            "status" or "observe" => new { result.Message, teams = result.Teams.Select(t => new
            {
                t.Id, t.Goal, t.DoneWhen, t.Edges, members = t.Members.Select(m => new
                {
                    m.Id, m.Name, m.State, m.Model, m.Effort, m.OperatorId, m.WaitingFor, m.WaitDeadline, m.BatchDoneWhen, m.Policy, m.PolicyPrefill,
                }),
            }) },
            "bill" => result.Teams.Select(t => new { t.Id, t.Bill }),
            "list" => result.Teams.Select(t => new { t.Id, t.Goal, t.Updated }),
            "read_result" or "wait" => result.Teams.SelectMany(t => t.Members)
                .Where(m => command.MemberId is null || m.Id == command.MemberId)
                .Select(m => new { m.Id, m.Name, m.State, m.Model, m.Effort, m.Result, m.OutputWarning, m.Tokens, m.UnknownTokenMessages }),
            _ => new { result.Message, result.CreatedMemberIds, teams = result.Teams.Select(t => new
            {
                t.Id, t.Goal, t.Edges, members = t.Members.Select(m => new { m.Id, m.Name, m.State, m.Model, m.Effort, m.OperatorId, m.WaitingFor }),
            }) },
        };
        return new(callId, true, JsonSerializer.Serialize(output, Json));
    }

    // One field set drives both the advertised schema and the dispatch allowlist.
    private sealed class Surface(string name, string description, string[] actions, string[] fields)
    {
        public string[] Actions { get; } = actions;
        public HashSet<string> Fields { get; } = ["action", "teamId", .. fields];
        public PureToolDefinition Definition { get; } = new(name, description, Schema(actions, fields));

        private static string Schema(string[] actions, string[] fields)
        {
            static object Flags<T>() where T : struct, Enum => new { type = "string", description = string.Join(", ", Enum.GetNames<T>()) };
            var toggle = new { type = "boolean" };
            var positive = new { type = "integer", minimum = 1 };
            var text = new { type = "string" };
            var workspace = new { type = "string", @enum = new[] { "none", "shared_ro", "shared_rw", "fork" } };
            var properties = new Dictionary<string, object>
            {
                ["action"] = new { type = "string", @enum = actions }, ["teamId"] = text,
            };
            foreach (var field in fields)
                properties[field] = field switch
                {
                    "policy" => new
                    {
                        type = "object", additionalProperties = false, minProperties = 1,
                        properties = new
                        {
                            approval = new { type = "string", @enum = Enum.GetNames<ApprovalLevel>() },
                            effects = Flags<ToolEffect>(), grants = Flags<AgentGrants>(), edges = Flags<AgentEdges>(),
                            modelGrants = Flags<ModelGrant>(), allowModelOverride = toggle,
                            defaultModel = text, defaultEffort = text, allowedModels = new { type = "array", items = text },
                            maxTurnsCeiling = positive,
                            restore = new { type = "string", description = "恢复到宿主授权上限，可用逗号分隔 Tools, MaxDepth, MaxConcurrency, MaxBatchSize, MaxTurnsCeiling, DefaultModel, DefaultEffort" },
                            workspaces = Flags<MemberWorkspaceFlags>(), tools = new { type = "array", items = text },
                            enabled = toggle, allowAttach = toggle, allowFork = toggle, requirePublishCheck = toggle,
                            allowMcp = toggle, allowSkills = toggle, allowScripts = toggle, allowExtensions = toggle,
                            maxDepth = new { type = "integer", minimum = 0 }, maxConcurrency = positive, maxBatchSize = positive,
                        },
                    },
                    "workspace" => workspace,
                    "tasks" => new { type = "array", minItems = 1, items = new
                    {
                        type = "object", additionalProperties = false, required = new[] { "prompt" },
                        properties = new { prompt = text, name = text, workspace, template = text, model = text, effort = text,
                            outputSchema = text, schemaMode = new { type = "string", @enum = new[] { "Permissive", "Strict" } } },
                    } },
                    "blocking" => new { type = "boolean" },
                    "timeoutSeconds" => new { type = "integer", minimum = 1 },
                    "refs" or "tags" or "supersedes" => new { type = "array", items = text },
                    _ => text,
                };
            return JsonSerializer.Serialize(new { type = "object", additionalProperties = false, properties,
                required = new[] { "action" } }, Json);
        }
    }
}
