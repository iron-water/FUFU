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
        "编排与管理 Labmem 团队成员、模型、策略与候选提交（动作见 action 枚举）。",
        ["summon", "send", "steer", "wait", "stop", "retire", "detach", "status", "list", "read_result", "connect", "attach", "observe", "bill", "policy", "model", "reply", "propose", "approve_proposal"],
        ["memberId", "goal", "tasks", "workspace", "doneWhen", "body", "inReplyTo", "otherId", "timeoutSeconds", "refs", "policy", "model", "effort", "tier", "scope", "relation", "summary", "ref", "id", "verifiedGeneration"]);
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
                Snippet: surface == Team ? "团队召集、调度与候选提交" : null,
                GuideKey: "labmem",
                GuideTitle: "Labmem 协作（team / msg / board）",
                BuildGuide: ctx =>
                {
                    var roleNote = member ? "当前为团队成员（已具备 msg / board）" : "当前为普通/根会话（首次 team(summon) 后本回合即开放 msg / board）";
                    return $"{roleNote}。\n" +
                           "team：召集用 `summon` + `goal` 或 `tasks[]`（模型/档位/工作区/关系请在 `tasks[].model/effort/tier/workspace/relation/reportDelivery/idleWake` 指定，或单任务配顶层 `tier`/`relation`；可用 `tier` 或 `model: \"@档位名\"` 选用预设档位；`relation: \"peer\"` 创建平级协作者；Plan 模式须用 `ro` 或 `none`）；`list`/`status`/`observe`/`bill`/`read_result` 只读巡检（上级可跨层读取任意后代结果）；`send`/`steer` 通信，`wait` 等待（默认 `scope: \"direct\"` 直属下属，可设 `scope: \"subtree\"` 等整棵子树；建议省略 `timeoutSeconds` 阻塞等待或继续推进其他工作，切忌反复短超时轮询），`reply` 仅答复带 `ReplyRequested` 的 `ask`；`model` 可热切换空闲/失败/挂起下属的模型（支持 `tier` / `@档位名`）并保留上下文；`policy` 在授权界内调空闲下属未锁项（含 `reportDelivery`/`idleWake`）；改动自洽后用 `propose` 交付自己当前状态，`summary` 与目标 `ref` 可选；通过 `status` 获取待核验通知，上级用 `approve_proposal` 携 memberId、id 和 verifiedGeneration 批准；`stop`/`retire` 停止或退役回收，`detach` 将空闲已结清的非根成员安全脱离为普通独立会话（不杀下属并向上改挂至原上级）；`connect`/`attach` 建立连接或接入空闲会话。\n" +
                           "msg / board：`msg` 沿连接边通信（同级成员与祖先↔后代默认互通）——普通汇报或回复非 `ask` 消息请直接用 `send`，需要对方定向答复再用 `ask`（默认阻塞），`reply` 仅用于答复带 `ReplyRequested` 的 `ask`（传原 `inReplyTo`）；`board` 为共享事实板（`post`/`list`/`read`，命中高优标签可唤醒空闲根/平级/订阅协调者；`read` 的 `id` 须取 `board(action=\"list\")` 或新条目标注的真实条目 ID，勿填被动通知封套 `board:...`）。";
                },
                ShouldPrime: static ctx => ctx.HasActiveTeam),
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
        ["report_delivery"] = "reportDelivery",
        ["idle_wake"] = "idleWake",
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
                Summary = EmptyToNull(command.Summary),
                Ref = EmptyToNull(command.Ref),
                VerifiedGeneration = EmptyToNull(command.VerifiedGeneration),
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
                Tier = EmptyToNull(command.Tier),
                Scope = EmptyToNull(command.Scope),
                Relation = EmptyToNull(command.Relation),
                Refs = command.Refs is { Length: 0 } ? null : command.Refs,
                Tags = command.Tags is { Length: 0 } ? null : command.Tags,
                Supersedes = command.Supersedes is { Length: 0 } ? null : command.Supersedes,
                Tasks = command.Action != "summon" && command.Tasks is { Length: 0 } ? null : command.Tasks,
                TimeoutSeconds = command.TimeoutSeconds == 0 ? null : command.TimeoutSeconds,
            };

            if (command.TimeoutSeconds is <= 0) throw new ArgumentException("timeoutSeconds 必须为正整数。");
            if (command.Tasks is { } tasks && (tasks.Length == 0 || tasks.Any(t => string.IsNullOrWhiteSpace(t?.Prompt))))
                throw new ArgumentException("tasks 必须包含有效的 prompt。");
            if (command.Action != "propose" && (command.Summary != null || command.Ref != null))
                throw new ArgumentException("仅 propose 接受 summary 和 ref。");
            if (command.Action != "approve_proposal" && (command.VerifiedGeneration != null || surface == Team && command.Id != null))
                throw new ArgumentException("仅 approve_proposal 接受核验参数。");
            if (command.Action is "ask" or "wait")
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(call.Id);
                command = command with { Id = call.Id };
            }
            if (command.Action == "summon" && command.MemberId is not null)
                throw new ArgumentException("调集者由宿主确定。");
            if (command.Action != "model" && (command.Model is not null || command.Effort is not null))
                throw new ArgumentException("仅 model 动作可指定顶层 model/effort（summon 请在 tasks[] 内指定）。");
            if (command.Action is not ("model" or "summon") && command.Tier is not null)
                throw new ArgumentException("仅 summon / model 动作可指定 tier。");
            if (command.Action != "wait" && command.Scope is not null)
                throw new ArgumentException("仅 wait 动作可指定 scope（direct | subtree）。");
            if (command.Action != "summon" && command.Relation is not null)
                throw new ArgumentException("仅 summon 动作可指定 relation（subordinate | peer）。");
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
            "send" or "steer" or "ask" or "reply" or "propose" or "approve_proposal" or "retire" or "detach" or "model" => new { result.Message },
            "policy" => new { result.Policy },
            "status" or "observe" => new { result.Message, teams = result.Teams.Select(t => new
            {
                t.Id, t.Goal, t.DoneWhen, t.Edges, pending = t.Inbox.Where(n => n.Delivery is "proposal_check" or "basis_review" or "unproposed"), members = t.Members.Select(m => new
                {
                    m.Id, m.Name, m.State, m.Relation, m.Model, m.Effort, m.OperatorId, m.WaitingFor, m.WaitScope, m.WaitDeadline, m.BatchDoneWhen, m.Workspace, m.TargetRef, m.HasUnproposedChanges, m.Policy, m.PolicyPrefill,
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
        public PureToolDefinition Definition { get; } = new(name, description, Schema(name, actions, fields));

        private static string Schema(string surfaceName, string[] actions, string[] fields)
        {
            static object Flags<T>(string summary) where T : struct, Enum =>
                new { type = "string", description = $"{summary}（逗号分隔）：{string.Join(", ", Enum.GetNames<T>())}" };
            static object Toggle(string description) => new { type = "boolean", description };
            static object Positive(string description) => new { type = "integer", minimum = 1, description };
            static object Text(string description) => new { type = "string", description };
            static object TextArray(string description) => new { type = "array", items = new { type = "string" }, description };
            static object Workspace(string description) => new
            {
                type = "string",
                @enum = new[] { "none", "ro", "rw" },
                description,
            };

            var actionDesc = surfaceName switch
            {
                CapabilityNames.Team =>
                    "团队操作：summon 召集 | list/status/observe/bill/read_result 只读巡检 | send/steer 通信 | wait 等待 | reply 答复 ask | model 切换模型 | policy 调权限 | propose 封存候选 | approve_proposal 核验下属候选 | connect/attach 连接 | stop/retire 停/退役",
                CapabilityNames.Msg =>
                    "通信操作：send 普通发信（也用于回复普通消息）| ask 提问并等待对方 reply（默认阻塞）| reply 仅答复带 ReplyRequested 的 ask 提问",
                CapabilityNames.Board =>
                    "共享事实板操作（不唤醒成员）：post 发布 | list 列标题与条目 id | read 按条目 id 读全文",
                _ => "要执行的操作类型",
            };

            var properties = new Dictionary<string, object>
            {
                ["action"] = new { type = "string", @enum = actions, description = actionDesc },
                ["teamId"] = Text("可选团队 ID（单团队成员可省略，自动解析当前团队）"),
            };

            foreach (var field in fields)
                properties[field] = field switch
                {
                    "policy" => new
                    {
                        type = "object",
                        additionalProperties = false,
                        minProperties = 1,
                        description = "[policy] 下属成员权限补丁对象（仅 policy 动作可传，至少 1 项；禁止提交锁或传递掩码）",
                        properties = new
                        {
                            approval = new { type = "string", @enum = Enum.GetNames<ApprovalLevel>(), description = "审批档位：Automatic | Rules | Human" },
                            effects = Flags<ToolEffect>("允许的工具效应标志"),
                            grants = Flags<AgentGrants>("允许的协作授权标志"),
                            edges = Flags<AgentEdges>("允许的通信连接类型"),
                            modelGrants = Flags<ModelGrant>("允许的模型持久化/自进化授权"),
                            allowModelOverride = Toggle("是否允许该成员或其下属覆盖模型选择"),
                            defaultModel = Text("成员默认模型名"),
                            defaultEffort = Text("成员默认思考强度档位"),
                            allowedModels = TextArray("允许成员使用的模型白名单数组"),
                            maxTurnsCeiling = Positive("单回合最大工具迭代步数上限（>= 1）"),
                            restore = Text("恢复指定字段到宿主授权上限（逗号分隔 Tools, MaxDepth, MaxConcurrency, MaxBatchSize, MaxTurnsCeiling, DefaultModel, DefaultEffort）"),
                            workspaces = Flags<MemberWorkspaceFlags>("允许成员使用的工作区模式标志"),
                            tools = TextArray("允许成员使用的工具名白名单数组"),
                            enabled = Toggle("是否允许该成员继续向下派发子成员"),
                            allowAttach = Toggle("是否允许接入已有空闲会话"),
                            requirePublishCheck = Toggle("推进前是否额外要求批准"),
                            allowMcp = Toggle("是否允许成员使用 MCP 工具"),
                            allowSkills = Toggle("是否允许成员使用技能"),
                            allowScripts = Toggle("是否允许成员使用动态脚本"),
                            allowExtensions = Toggle("是否允许成员使用扩展工具"),
                            maxDepth = new { type = "integer", minimum = 0, description = "允许向下派发的最大层级深度（>= 0）" },
                            maxConcurrency = Positive("同时运行的下属成员数量上限（>= 1）"),
                            maxBatchSize = Positive("单次 summon 最多召集成员数（>= 1）"),
                            reportDelivery = new { type = "string", @enum = new[] { "pull", "passive", "followup" }, description = "该成员完成汇报投递方式：pull | passive | followup" },
                            idleWake = Toggle("该成员空闲时是否允许被下属汇报唤醒（false 表示免打扰被动投递）"),
                        },
                    },
                    "workspace" => Workspace("[summon] 单任务工作区模式（Plan 模式须用 ro 或 none）：none | ro | rw"),
                    "tasks" => new
                    {
                        type = "array",
                        minItems = 1,
                        description = "[summon] 批量召集任务列表（每项必填 prompt；模型、档位、关系与汇报偏好请在任务项内指定）",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "prompt" },
                            properties = new
                            {
                                prompt = Text("该成员的任务提示词（必填）"),
                                name = Text("可选成员显示名"),
                                workspace = Workspace("成员工作区模式：none 无工作区 | ro 只读（Plan 推荐）| rw 读写"),
                                template = Text("可选角色模板名（来自 .fumo/agents/）"),
                                model = Text("可选成员模型名或 @档位名（如 @strong / @fast）"),
                                effort = Text("可选思考强度档位（如 low/medium/high/xhigh/max）"),
                                tier = Text("可选预设模型档位别名（如 strong / fast，从 DispatchPolicy.ModelProfiles 解析）"),
                                relation = new { type = "string", @enum = new[] { "subordinate", "peer" }, description = "成员关系：subordinate（默认下属）| peer（平级协作者，全额对等权限且不阻塞发起者默认 wait）" },
                                reportDelivery = new { type = "string", @enum = new[] { "pull", "passive", "followup" }, description = "单成员完成汇报方式覆写：pull | passive | followup" },
                                idleWake = Toggle("该成员空闲时是否允许被下属汇报唤醒（peer 默认 false）"),
                                outputSchema = Text("可选结构化输出 JSON Schema 字符串"),
                                schemaMode = new { type = "string", @enum = new[] { "Permissive", "Strict" }, description = "outputSchema 校验模式：Permissive（宽容）| Strict（严格）" },
                            },
                        },
                    },
                    "memberId" => Text(surfaceName == CapabilityNames.Msg
                        ? "[send/ask] 目标成员 ID（必填）；[reply] 可选校验发问者 ID"
                        : "[send/steer/wait/stop/retire/status/observe/read_result/connect/attach/policy/model/approve_proposal] 目标成员 ID（非显示名）；summon 禁止填写；reply/stop 可省"),
                    "goal" => Text("[summon] 团队目标或单任务提示词（与 tasks[] 至少填一项）"),
                    "doneWhen" => Text("[summon] 可选完成判定条件说明"),
                    "body" => Text(surfaceName switch
                    {
                        CapabilityNames.Board => "[post] 事实板条目正文（必填）",
                        CapabilityNames.Msg => "[send/ask/reply] 消息正文（必填）",
                        _ => "[send/steer/reply] 消息正文（必填）",
                    }),
                    "inReplyTo" => Text("[reply] 原 ask 提问的调用编号或 receiptId（必填）；回复普通消息请改用 send"),
                    "otherId" => Text("[connect] 与 memberId 建立双向通信连接的另一位成员 ID"),
                    "timeoutSeconds" => Positive("[wait/connect] 正整数秒数：wait 最长等待时长；connect 临时连接有效期"),
                    "blocking" => Toggle("[ask] 是否阻塞等待对方 reply，默认 true（false 为非阻塞）"),
                    "title" => Text("[post] 单行标题（必填，不含换行）"),
                    "summary" => Text("[propose] 可选交付摘要"),
                    "ref" => Text("[propose] 宿主签发的目标引用，默认取当前协作域"),
                    "verifiedGeneration" => Text("[approve_proposal] 核验通知中的完整候选代"),
                    "id" => Text(surfaceName == CapabilityNames.Team ? "[approve_proposal] 核验通知 ID" : "[read] 事实板条目 ID（必填；请取 board(action=\"list\") 返回的条目 id，勿填被动通知封套 board:...）"),
                    "model" => Text("[model] 目标成员的新模型名或 @档位名（仅 model 动作可用；summon 请写在 tasks[].model）"),
                    "effort" => Text("[model] 目标成员的新思考强度档位（仅 model 动作可用；summon 请写在 tasks[].effort）"),
                    "tier" => Text("[summon/model] 预设模型档位别名（如 strong / fast，从 DispatchPolicy.ModelProfiles 解析）"),
                    "scope" => new { type = "string", @enum = new[] { "direct", "subtree" }, description = "[wait] 等待范围：direct（默认，仅直属非 peer 下属）| subtree（整棵后代子树）" },
                    "relation" => new { type = "string", @enum = new[] { "subordinate", "peer" }, description = "[summon] 默认成员关系：subordinate（树状下属）| peer（平级协作者）" },
                    "refs" => TextArray(surfaceName == CapabilityNames.Board
                        ? "[post] 可选关联文件、提交或事件引用列表"
                        : "[send/steer/ask/reply] 可选关联引用 ID 或路径列表"),
                    "tags" => TextArray("[post] 可选分类标签列表"),
                    "supersedes" => TextArray("[post] 可选被本条替代的旧事实板条目 ID 列表"),
                    _ => Text($"参数 {field}"),
                };
            return JsonSerializer.Serialize(new
            {
                type = "object",
                additionalProperties = false,
                properties,
                required = new[] { "action" },
            }, Json);
        }
    }
}
