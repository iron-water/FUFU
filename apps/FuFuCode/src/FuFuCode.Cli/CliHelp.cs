using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace FuFuCode.Cli;

/// <summary>
/// FuFuCode CLI 帮助系统唯一事实源：
/// 默认中文（支持 <c>--lang zh|en</c> 与 <c>FUFUCODE_LANG</c>），分层分类总览、人话子命令详情页、
/// 结构化 <c>--json</c> 输出，以及基于行输入（兼容中文输入法）的交互式帮助浏览器。
/// </summary>
internal static class CliHelp
{
    public const string Zh = "zh";
    public const string En = "en";

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
    };

    internal sealed record SubcommandDoc(
        string Syntax,
        string ZhDesc,
        string EnDesc);

    internal sealed record OptionDoc(
        string Flags,
        string ZhDesc,
        string EnDesc);

    internal sealed record ExampleDoc(
        string Command,
        string ZhDesc,
        string EnDesc,
        string[]? SafeRunArgs = null);

    internal sealed record CommandDoc(
        string Name,
        string CategoryId,
        string[] Aliases,
        string ZhShort,
        string EnShort,
        string ZhSummary,
        string EnSummary,
        SubcommandDoc[] Subcommands,
        OptionDoc[] Options,
        ExampleDoc[] Examples,
        string[] ZhNotes,
        string[] EnNotes);

    internal sealed record CategoryDoc(
        string Id,
        string ZhTitle,
        string EnTitle,
        string ZhHint,
        string EnHint);

    internal sealed record HelpArgs(
        string? Topic,
        bool? Interactive,
        bool ShowArgsError = false);

    public static string NormalizeLanguage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ResolveDefaultLanguage();
        var trimmed = raw.Trim().ToLowerInvariant();
        if (trimmed is "zh" or "zh-cn" or "zh-hans" or "zh-tw" or "zh-hant" or "cn" or "chinese")
            return Zh;
        if (trimmed is "en" or "en-us" or "en-gb" or "english")
            return En;
        throw new ArgumentException($"不支持的语言 '{raw}'；请使用 --lang zh 或 --lang en。");
    }

    public static string ResolveDefaultLanguage()
    {
        var env = Environment.GetEnvironmentVariable("FUFUCODE_LANG");
        if (!string.IsNullOrWhiteSpace(env))
        {
            var trimmed = env.Trim().ToLowerInvariant();
            if (trimmed.StartsWith("en", StringComparison.Ordinal)) return En;
            if (trimmed.StartsWith("zh", StringComparison.Ordinal)) return Zh;
        }
        return Zh;
    }

    public static string ResolveLanguage(string? explicitLang) =>
        string.IsNullOrWhiteSpace(explicitLang) ? ResolveDefaultLanguage() : NormalizeLanguage(explicitLang);

    private static bool IsEn(string lang) => string.Equals(lang, En, StringComparison.OrdinalIgnoreCase);

    private static string T(string lang, string zh, string en) => IsEn(lang) ? en : zh;

    internal static readonly CategoryDoc[] Categories =
    [
        new("control", "总控与监控", "Overview & Control", "一眼看清各端进度、在线客户端与待处理事项", "Monitor FumoHost, clients, and queues"),
        new("chat", "对话与会话", "Chat & Sessions", "直接提问、多轮对话、恢复/分叉/导出历史", "Prompt, resume, fork, export, and import sessions"),
        new("team", "多智能体与审批", "Teams & Approvals", "Labmem 协作团队调度、问答与工具授权", "Labmem team orchestration and human approvals"),
        new("host", "宿主与运维", "Host & Maintenance", "FumoHost 启停日志、自更新、工具链与诊断包", "Daemon lifecycle, updates, runtimes, and diagnostics"),
        new("config", "配置与项目", "Config & Project", "模型、思考档位、设置、项目信任与差异用量", "Models, settings, project trust, diffs, and usage"),
        new("ext", "扩展与界面", "Extensions & UI", "扩展启停、浏览器桥接、桌面端与无头 UI 控制", "Extensions, browser relay, desktop, and UI automation"),
    ];

    internal static readonly CommandDoc[] Commands =
    [
        new(
            Name: "top",
            CategoryId: "control",
            Aliases: [],
            ZhShort: "超级总控：实时或单次查看各端与团队进度",
            EnShort: "Super-commander: live or one-shot FumoHost overview",
            ZhSummary: "只读汇总 FumoHost 上各端（FUI / App / CLI / 浏览器 / 无头团队）的活会话进度、Labmem 团队状态、待审批/待问答和全局资源水位。不会自动拉起宿主。",
            EnSummary: "Read-only super-commander dashboard showing live sessions across FUI, App, CLI, browser, and headless teams, pending approvals/dialogs, Labmem team status, and resource watermarks. Never auto-starts FumoHost.",
            Subcommands: [],
            Options:
            [
                new("-w, --watch [秒]", "实时刷新（默认每 1 秒一次，Ctrl+C 退出）", "Continuously refresh every SEC seconds (default 1s)"),
                new("--interval <秒>", "指定刷新间隔（最小 0.2 秒，自动开启实时刷新）", "Refresh interval in seconds (min 0.2, implies --watch)"),
                new("--count <次数>", "刷新指定次数后自动退出（适合脚本）", "Stop after N rendered snapshots"),
                new("--client <名称>", "只看指定端会话（如 fui、app、cli、browser、headless）", "Filter sessions by client kind"),
                new("--project <路径>", "只看指定项目目录（默认显示全部项目）", "Filter to one project directory (default: all projects)"),
                new("--session <ID>", "下钻查看单个会话的计划、后台命令与时间线", "Zoom into one session (plan, bg commands, timeline)"),
                new("--team <ID>", "只看指定团队（支持前缀）", "Filter to one team (exact or prefix ID)"),
                new("--active", "隐藏空闲无待办的会话与团队", "Show only active/blocked/pending sessions and teams"),
                new("--all", "展开已结束或空闲的全部团队", "Include ended/idle teams in full list"),
                new("--json", "输出 JSON（配合 -w 时输出按变化去重的 NDJSON 流）", "Output JSON (change-deduplicated NDJSON stream in --watch)"),
            ],
            Examples:
            [
                new("fufucode top", "单次查看全部项目现状", "One-shot overview across all projects", ["top"]),
                new("fufucode top --active", "只看正在跑或等人工处理的任务", "Show only active or waiting items", ["top", "--active"]),
                new("fufucode top -w", "每秒实时刷新总控面板（按 Ctrl+C 退出）", "Live dashboard refreshing every 1s"),
                new("fufucode top -w 0.5 --client fui", "以 2Hz 盯住 FUI 挂着的会话", "Watch FUI-attached sessions at 2 Hz"),
                new("fufucode top --session <ID>", "下钻看某个会话的计划与运行摘要", "Inspect one session in detail"),
            ],
            ZhNotes:
            [
                "若运行中的 FumoHost 版本较旧，尚不支持 host.overview，会自动回退到 [兼容模式] 显示基础进度。",
                "在 REPL 内也可直接输入 /top 查看。",
            ],
            EnNotes:
            [
                "Falls back gracefully to compatibility mode against older running FumoHost versions without host.overview.",
                "Also available inside REPL as /top.",
            ]),

        new(
            Name: "status",
            CategoryId: "control",
            Aliases: [],
            ZhShort: "查看本机环境、模型端点、项目与会话摘要",
            EnShort: "Check local config, endpoint, project, and session summary",
            ZhSummary: "快速体检本机配置：当前默认模型端点是否配好、凭据是否可用、工具链与扩展状态、当前项目与会话概况。只读，不打开或抢占会话租约。",
            EnSummary: "Quick read-only health check of local endpoint, credentials, toolchains, extensions, and current project sessions without taking a session lease.",
            Subcommands: [],
            Options:
            [
                new("--project <路径>", "查看指定项目目录的状态（默认当前目录）", "Inspect another project directory"),
                new("--json", "输出机器可读 JSON", "Output machine-readable JSON"),
            ],
            Examples:
            [
                new("fufucode status", "一键体检当前环境与项目", "Inspect local environment and project", ["status"]),
                new("fufucode status --json", "以 JSON 输出状态给脚本用", "Output status as JSON", ["status", "--json"]),
            ],
            ZhNotes: ["想看 FumoHost 上跨端正在跑什么，用 `fufucode top`；想看本机配置齐不齐，用 `fufucode status`。"],
            EnNotes: ["Use `fufucode top` for live FumoHost progress; use `fufucode status` for local setup readiness."]),

        new(
            Name: "commands",
            CategoryId: "control",
            Aliases: [],
            ZhShort: "列出当前内核可用的工具面与内建命令",
            EnShort: "List available kernel tools and builtin commands",
            ZhSummary: "无需调用模型，直接列出当前可用的内建工具、计划工具与扩展能力清单。",
            EnSummary: "List builtin tools, plan tool, and active tool surface without making a model call.",
            Subcommands: [],
            Options:
            [
                new("--json", "输出 JSON 清单", "Output JSON list"),
            ],
            Examples:
            [
                new("fufucode commands", "查看当前会话可用的全部工具", "Show available tools", ["commands"]),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "chat",
            CategoryId: "chat",
            Aliases: [],
            ZhShort: "向 AI 提问或进入交互式 REPL（可省略 chat）",
            EnShort: "Send a prompt or enter interactive REPL (default command)",
            ZhSummary: "直接把问题发给 AI 执行，支持管道输入、后台提交、自动审批、计划模式和切换模型。不带参数直接运行 `fufucode` 会进入逐行交互式 REPL。",
            EnSummary: "Send a prompt directly to the AI (supports piped stdin, detached execution, auto-approve, plan mode, and model override). Running `fufucode` with no args starts the REPL.",
            Subcommands:
            [
                new("fufucode", "进入交互式逐行 REPL 对话", "Start interactive line REPL"),
                new("fufucode \"问题...\"", "单轮执行（可省略 chat 关键词）", "One-shot prompt (chat keyword optional)"),
                new("fufucode chat -- -xxx", "用 -- 发送以短横线开头的文本", "Use -- before prompts starting with '-'"),
            ],
            Options:
            [
                new("--new", "强制开新会话，不恢复旧对话", "Start a fresh conversation"),
                new("-c, --continue", "接着当前项目最近一条会话继续聊", "Continue the most recent session"),
                new("-r, --resume [ID]", "按 ID 恢复会话（不写 ID 等同 -c）", "Resume by session ID (or latest if omitted)"),
                new("-m, --model <模型>", "本次临时切换模型", "Override model for this run"),
                new("--thinking <档位>", "思考强度：off|minimal|low|medium|high|xhigh|max|ultra|persistent", "Thinking level override"),
                new("-y, --yes", "自动批准工具执行（脚本/非交互常用）", "Auto-approve tool execution"),
                new("-d, --detach", "提交后立即退出，让 FumoHost 在后台跑", "Submit turn to FumoHost and exit immediately"),
                new("--plan", "只读规划模式，不修改文件", "Read-only planning mode"),
                new("--permission-mode <模式>", "权限模式：default|manual|rules|plan|auto|full", "Execution permission mode"),
                new("--max-iterations <N>", "单轮最大迭代次数（默认不限）", "Optional per-turn iteration limit"),
                new("--checkpoints <auto|on|off>", "Starry 检查点开关（也可用 --no-checkpoints）", "Starry checkpoints override"),
                new("--project <路径>", "指定项目目录（默认当前目录）", "Project working directory"),
                new("--add-dir <规格>", "附加绑定额外目录（可重复；支持 [ro:|rw:][alias=]路径）", "Bind an additional directory (repeatable; supports [ro:|rw:][alias=]path)"),
                new("--session <ID>", "指定会话 ID", "Target a specific session ID"),
                new("--json", "输出结构化 JSON 行", "Output JSON events"),
            ],
            Examples:
            [
                new("fufucode \"总结一下当前仓库结构\"", "直接提问（不用敲 chat）", "Ask directly without typing 'chat'"),
                new("fufucode -c \"继续刚才的修改\"", "接着上一条会话往下做", "Continue the previous conversation"),
                new("git diff | fufucode \"审查这些改动\"", "把管道内容交给 AI 分析", "Analyze piped git diff"),
                new("fufucode -y -d \"跑完测试并修复报错\"", "自动审批并在后台执行", "Auto-approve and run in background"),
            ],
            ZhNotes:
            [
                "未知的普通英文单词会被当成聊天提示词，查命令请用 `fufucode help`。",
                "如果提示词后面要跟普通参数，用 `--` 分隔防止被误解析成选项。",
                "REPL 内置会话权限命令：`/mode [manual|rules|auto|full|plan]`、`/plan [on|off|toggle]`、`/perms [list|unlock <键>|set <键> <值>|revoke [<键>|all]]`。",
            ],
            EnNotes:
            [
                "Unknown plain words are treated as chat prompts; use `fufucode help` to discover commands.",
                "Use `--` before literal prompts that start with `-`.",
                "REPL session permission commands: `/mode [manual|rules|auto|full|plan]`, `/plan [on|off|toggle]`, `/perms [list|unlock <key>|set <key> <value>|revoke [<key>|all]]`.",
            ]),

        new(
            Name: "dirs",
            CategoryId: "chat",
            Aliases: [],
            ZhShort: "管理当前会话的主工作目录与附加目录（热切换主目录、热增删与只读标记）",
            EnShort: "Manage session primary workspace and additional directories",
            ZhSummary: "为单个会话热切换主工作目录（保留会话 ID、完整历史、计费与原项目独立检查点）或持久化绑定主目录之外的多个附加目录，实时同步至 CLI / FUI / App / Web。",
            EnSummary: "Hot-switch a session's primary workspace directory (preserving session ID, history, billing, and independent checkpoints) or bind/remove additional directories with rw/ro access control.",
            Subcommands:
            [
                new("dirs [list]", "查看当前会话的主目录与全部附加目录", "List primary and additional directories"),
                new("dirs switch [--keep-old] [--trust|--no-trust] <路径或别名>", "热切换当前会话的主工作目录（保留会话 ID、上下文与计费，重绑 Starry 检查点）", "Hot-switch the session's primary working directory"),
                new("dirs add [--ro|--rw] [--alias <名>] <路径>", "热绑定一个附加目录（默认 rw，可标 --ro）", "Bind an additional directory (rw by default, or --ro)"),
                new("dirs remove|rm <路径或别名>", "从当前会话解绑指定附加目录（不删除磁盘文件）", "Unbind an additional directory by path or alias"),
            ],
            Options:
            [
                new("--project <路径>", "指定主项目目录（默认当前目录）", "Primary project directory"),
                new("--session <ID>", "指定目标会话 ID", "Target session ID"),
                new("--keep-old", "切换主目录时将原主目录保留为附加目录", "Keep old primary directory as an additional directory when switching"),
                new("--trust / --no-trust", "切换至含受保护配置的目标项目时显式确认信任或不信任", "Explicitly trust or decline trust for target project protected resources"),
                new("--json", "输出结构化 JSON", "Output structured JSON"),
            ],
            Examples:
            [
                new("fufucode dirs", "查看当前会话绑定的全部目录", "List directories bound to current session"),
                new("fufucode dirs switch C:\\Projects\\Fufu", "热切换当前会话主工作区到 Fufu 仓库", "Hot-switch primary workspace to Fufu repo"),
                new("fufucode dirs switch --keep-old fufu", "将已绑定别名 fufu 升为主工作区并保留原主目录", "Promote bound alias fufu to primary and keep old primary"),
                new("fufucode dirs add ../shared-lib", "以默认 rw 模式热绑定兄弟目录", "Bind sibling directory in rw mode"),
                new("fufucode dirs add --ro --alias specs C:\\docs\\specs", "以只读模式和别名 specs 绑定文档目录", "Bind read-only directory with alias"),
                new("fufucode dirs rm specs", "按别名移除已绑定的附加目录", "Remove bound directory by alias"),
            ],
            ZhNotes:
            [
                "主工作区热切换与附加目录变更分别受 CapabilityRegistry（session.workspace / session.directories）双锁治理，未锁时 AI 可通过 workspace(action=\"switch\") 或 kernel(set_permission) 主动调整。",
                "切换主工作区后，原项目的 Starry ProjectStore 与检查点独立保留，随时可切回。",
            ],
            EnNotes:
            [
                "Primary workspace switching and additional directories are governed by CapabilityRegistry (session.workspace / session.directories).",
                "Original project Starry ProjectStore and checkpoints remain intact and can be switched back at any time.",
            ]),

        new(
            Name: "sessions",
            CategoryId: "chat",
            Aliases: [],
            ZhShort: "管理会话：列表、详情、分叉、导出、改名、删除与导入",
            EnShort: "Manage sessions: list, show, fork, export, rename, delete, import",
            ZhSummary: "查看和管理历史会话，默认只读离线操作，不会惊动或抢占正在跑的会话。",
            EnSummary: "Inspect and manage saved sessions. Defaults to safe offline reads without taking a live lease.",
            Subcommands:
            [
                new("sessions list [--all]", "列出当前项目（或 --all 全部项目）会话", "List project sessions (or --all)"),
                new("sessions show <ID> [--live|--offline]", "查看会话消息与元信息（默认离线）", "Show session entries and settings (offline default)"),
                new("sessions fork <ID> <条目ID>", "从历史某条消息分叉出新会话", "Fork conversation from an entry ID"),
                new("sessions handover <源ID> <目标项目路径> [--target ID] [--name 名称] [--goal 目标] [--trust]", "原房间留档跨项目交接思维上下文（源历史留在原地，按目标项目 locks.json 重算权限）", "Leave-archive cross-project mind handover (keeps source intact; enforces target locks.json)"),
                new("sessions export <ID> [--format md|json] [-o 路径]", "导出为 Markdown 或 JSON", "Export session as Markdown or JSON"),
                new("sessions rename <ID> <新名称>", "给会话改名", "Rename a session"),
                new("sessions delete <ID>", "删除会话历史（拒绝删除正在运行中的会话）", "Delete a closed session"),
                new("sessions import [sources|scan|preview] [选项]", "统一导入外部 Agent 会话历史（支持 claude / codex / kimicode / fufucode，支持双层保真与增量同步）", "Import external agent sessions (claude, codex, kimicode, fufucode) with dual-layer fidelity & incremental sync"),
            ],
            Options:
            [
                new("--all", "list / import 时涵盖全部项目", "Include all projects"),
                new("--source <id>", "import 指定源：auto / claude / codex / kimicode / fufucode", "Import source: auto / claude / codex / kimicode / fufucode"),
                new("--mode <档位>", "import 保真档位：standard（默认双层保真）或 transcript-only", "Import fidelity: standard (default) or transcript-only"),
                new("--on-conflict <策略>", "import 冲突策略：skip（默认）/ update（刷新未续聊副本）/ duplicate（另存新会话）", "Conflict policy: skip (default), update, or duplicate"),
                new("--live / --offline", "show 时选择直连宿主或离线读盘", "Read live host state or offline disk"),
                new("--format <md|json>", "export 输出格式", "Export format"),
                new("-o <路径>", "export 写入指定新文件", "Write export to a new file"),
                new("--project <路径>", "指定项目目录", "Project working directory"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode sessions list", "列出当前项目的会话", "List sessions in current project", ["sessions", "list"]),
                new("fufucode sessions list --all", "列出本机全部项目会话", "List sessions across all projects", ["sessions", "list", "--all"]),
                new("fufucode sessions show <ID>", "离线查看某个会话内容", "Inspect a session offline"),
                new("fufucode sessions export <ID> -o out.md", "导出会话为 Markdown 文件", "Export a session to Markdown"),
            ],
            ZhNotes: ["在 REPL 中 `/sessions fork <条目ID>` 可省略当前会话 ID。",
                "workspace try 用 tasks 并行探索，用 id 和 winner 选定结果。workspace rewind 用 sequence 和 reason 回退模型视图和文件状态，保留历史记录并列出外部影响。"],
            EnNotes: ["In REPL, `/sessions fork <entryId>` omits the current session ID.",
                "workspace try starts parallel tasks and selects a winner by batch id. workspace rewind restores the model view and file state using sequence and reason, retaining history and listing external effects."]),

        new(
            Name: "projects",
            CategoryId: "chat",
            Aliases: ["project"],
            ZhShort: "查看已登记项目，或在目录改名/挪盘后无损重定位全部老会话与检查点",
            EnShort: "List registered projects and atomically relocate sessions/checkpoints after folder rename or move",
            ZhSummary: "列出本机 FuFuCode 索引中已登记的全部项目（含磁盘已缺失的孤儿项目），并支持在项目目录重命名或挪盘后一键无损重定位：同步更新会话索引、附加目录引用、信任状态、最近项目列表、Starry 工作区检查点库与安全策略。",
            EnSummary: "List registered projects (including missing/orphaned paths) and atomically relocate all sessions, additional directory bindings, trust decisions, recent projects, workspace checkpoint stores, and security policy entries after renaming or moving a folder.",
            Subcommands:
            [
                new("projects [list] [--missing]", "列出全部已登记项目（--missing 仅显示磁盘已不存在的路径）", "List registered projects (--missing filters to missing directories)"),
                new("projects relocate <旧路径或ID> <新路径>", "将旧项目无损重定位到新路径（支持 --dry-run 预演、--merge 合并到已有会话的目标项目）", "Relocate a project to a new path (--dry-run to preview, --merge to merge into an existing target)"),
            ],
            Options:
            [
                new("--missing", "list 时仅显示磁盘上已不存在的旧项目路径", "Filter list to projects whose directory no longer exists on disk"),
                new("--dry-run", "relocate 时仅预演变更清单，不改动数据库与磁盘文件", "Preview relocation plan without mutating DB or files"),
                new("--merge", "目标路径已存在会话时显式允许将旧项目会话合并过去", "Explicitly merge sessions when target path already has sessions"),
                new("--app-data <目录>", "指定独立数据根", "Use an alternate data root"),
                new("--json", "输出结构化 JSON", "Output structured JSON"),
            ],
            Examples:
            [
                new("fufucode projects list --missing", "找出目录已改名或删除的孤儿项目", "Find projects whose folder no longer exists", ["projects", "list", "--missing"]),
                new("fufucode projects relocate C:\\Projects\\Old C:\\Projects\\New --dry-run", "预演改名后的无损迁移清单", "Preview relocation after renaming a directory"),
                new("fufucode projects relocate C:\\Projects\\Old C:\\Projects\\New", "正式将全部老会话与检查点迁移至新路径", "Relocate all sessions and checkpoints to the new path"),
                new("fufucode projects relocate <旧项目ID> C:\\Projects\\New --merge", "将旧项目会话合并到已在使用的目标项目", "Merge old project sessions into an active target project"),
            ],
            ZhNotes:
            [
                "若在重定位前已在新目录打开过一次 FuFuCode（生成了 0 会话空占位），relocate 会自动吸收该空占位，无需 --merge。",
                "若 FumoHost 正在运行，会自动检查受影响会话的在线状态，拒绝覆盖正在打开/运行的会话并自动卸载零订阅空闲会话。",
            ],
            EnNotes:
            [
                "If FuFuCode already created an empty 0-session placeholder at the new path, relocate absorbs it automatically without --merge.",
                "When FumoHost is running, relocation routes through the daemon to refuse active/subscribed sessions and safely unload idle ones.",
            ]),

        new(
            Name: "team",
            CategoryId: "team",
            Aliases: [],
            ZhShort: "Labmem 多智能体团队：派发、观察、通信、策略与 MCP",
            EnShort: "Labmem multi-agent teams: summon, observe, steer, policy, MCP",
            ZhSummary: "管理多智能体协作团队（Labmem）：查列表/状态/账单、派发新团队、发指令、改模型、回答成员提问、调整权限策略、提交或审批提案、导出工作区或启动 MCP 服务。",
            EnSummary: "Orchestrate Labmem multi-agent teams: inspect status/bills, summon teams, send/steer members, swap models, reply to questions, patch policies, submit or approve proposals, export changes, or expose MCP stdio.",
            Subcommands:
            [
                new("team list", "列出所有团队", "List all teams"),
                new("team status <team>", "查看成员进度、未提交改动和待审批提案", "Show progress, unsubmitted changes and pending proposals"),
                new("team bill <team>", "查看 Token / 耗时 / 冲突 / 提案账单", "Show token, wall-time, conflict, and proposal bill"),
                new("team observe <team>", "单次抓取团队实时观测快照", "Capture one team observation snapshot"),
                new("team summon [--session ID] [--wait [--timeout 秒]] <目标...>", "派发新团队或成员（--wait 等全部返回）", "Summon a team/member (optional --wait)"),
                new("team send|steer <team> <member> <文本...>", "向指定成员发消息或中途纠偏", "Send a message or steer a member"),
                new("team reply <team> <回执ID> <文本...>", "人工回答成员提出的阻塞问题", "Reply to a member's question"),
                new("team model <team> <member> [--model M] [--effort E]", "原地切换空闲/失败成员的模型或思考档位", "Switch idle/failed member model or effort in place"),
                new("team policy <team> <member> [--override]", "从 stdin 读 TeamPolicy JSON 补丁（--override 实时放开/收紧）", "Apply TeamPolicy JSON patch from stdin"),
                new("team wait <team> [member] [超时秒]", "等待团队或成员完成", "Wait for team or member completion"),
                new("team read_result <team> [member]", "读取成员结算结果", "Read member result text"),
                new("team stop <team> <member>", "停止指定成员", "Stop a running member"),
                new("team retire <team> <member>", "退役空闲非根成员", "Retire an idle non-root member"),
                new("team detach <team> <member>", "将空闲且工作区已结清的非根成员脱离为普通独立会话（不杀下属并向上改挂父节点）", "Detach an idle clean non-root member into a standalone session (re-parents children upward)"),
                new("team propose <team> <member> [--summary TEXT] [--ref REF]", "封存成员当前状态并提交提案，默认目标为当前协作域", "Submit the member's current state to the default scope or a specified ref"),
                new("team approve-proposal <team> <member> <noticeId> <generation>", "按待审批通知 ID 与完整候选代批准提案", "Approve the proposal using its notice ID and full candidate generation"),
                new("team export <teamId> [memberId]", "导出已通过干净槽位验证的状态到 Git", "Export a clean-verified state to Git"),
                new("team export <teamId> [memberId] --check-only", "在干净槽位验证团队根引用的当前状态，显示 StateId。仅限人类，不写入 Git", "Verify the current root ref in a clean slot and show its StateId. Human only. Leaves Git unchanged."),
                new("team board list|read|post ...", "查看、阅读或发布团队事实板条目", "List, read, or post team board entries"),
                new("team connect <team> <m1> <m2> [--timeout 秒]", "介绍两名成员建立协作通信", "Introduce two members to message each other"),
                new("team attach <team> <sessionId> [ownerId]", "把团队挂载到会话", "Attach a team to a session"),
                new("team lifetime <team> auto|finish|suspend|cancel", "调整团队生命周期状态", "Set team lifetime mode"),
                new("team batch <team> <member>", "从 stdin 读 PowerShell 步骤数组（仅限人工/Windows）", "Run PowerShell step array from stdin (human only)"),
                new("team invoke [--session ID] [--wait [--timeout 秒]]", "从 stdin 读完整 TeamCommand JSON 调用", "Invoke raw TeamCommand JSON from stdin"),
                new("team mcp [--project PATH]", "以 MCP stdio 暴露团队协作给外部 Agent", "Expose team collaboration over MCP stdio"),
                new("team delete <teamId>", "删除整个团队（不能只删单个成员）", "Delete an entire team"),
            ],
            Options:
            [
                new("--session <ID>", "summon / invoke 指定起源会话（省略则无头创建）", "Origin session ID (headless if omitted)"),
                new("--wait [--timeout 秒]", "仅 summon/invoke 可用：等待新成员返回，超时只停止等待不杀成员", "Wait for new members; timeout stops waiting only"),
                new("--model / --effort", "team model 指定新模型与思考档位", "Model and effort for `team model`"),
                new("--override", "team policy 允许人工动态放开或收紧权限", "Allow human live override on `team policy`"),
                new("--json", "输出紧凑 JSON", "Output compact JSON"),
            ],
            Examples:
            [
                new("fufucode team list", "列出全部 Labmem 团队", "List all Labmem teams", ["team", "list"]),
                new("fufucode team status <teamId>", "看某团队的成员运行状态", "Check a team's live progress"),
                new("fufucode team model <team> <member> --model codex/gpt-6.3-astra --effort xhigh", "原地切换成员模型（保留上下文）", "Switch member model in place"),
                new("fufucode team reply <team> <callId> \"继续\"", "回答成员的阻塞提问", "Answer a member's question"),
            ],
            ZhNotes:
            [
                "成员工作区权限为 none、ro 或 rw。宿主自动送达已推进的改动。",
                "分工记住两条：`team reply` 用于回答成员提问；`approve --session <member> accept|reject <id>` 用于批工具权限。",
                "`team invoke` 示例：`{\"action\":\"summon\",\"goal\":\"review\",\"tasks\":[{\"prompt\":\"读代码\"}]}`。",
                "`team policy` 示例：`{\"requirePublishCheck\":true,\"transferable\":\"Publish, Introduce\"}`。",
                "`--wait --json` 返回 `{teamId,members:[{id,name,state,result,outputWarning}]}`；`batch` 仅限 Windows 人工从 stdin 传入完整 PowerShell 7 脚本数组。",
            ],
            EnNotes:
            [
                "Member workspace access is none, ro or rw. The host delivers accepted changes automatically.",
                "Use `team reply` for member questions; use `approve --session <member> accept|reject <id>` for tool approvals.",
                "`team invoke` example: `{\"action\":\"summon\",\"goal\":\"review\",\"tasks\":[{\"prompt\":\"read parser\"}]}`.",
                "`team policy` example: `{\"requirePublishCheck\":true,\"transferable\":\"Publish, Introduce\"}`.",
                "`--wait --json` returns `{teamId,members:[{id,name,state,result,outputWarning}]}`; `batch` runs PowerShell 7 steps from stdin (human opt-in, Windows).",
            ]),

        new(
            Name: "approve",
            CategoryId: "team",
            Aliases: [],
            ZhShort: "查看并处理待人工审批的工具确认与提问",
            EnShort: "List, accept, or reject pending approvals and dialogs",
            ZhSummary: "管理 FumoHost 上挂起的人工审批请求与交互确认（可按 --session 精确指定会话或团队成员）。",
            EnSummary: "Inspect and respond to pending tool approvals and interactive confirmation requests on FumoHost.",
            Subcommands:
            [
                new("approve list", "列出待审批/待确认请求", "List pending requests"),
                new("approve accept <ID> [值]", "批准请求（如越界目录确认可传 session；ask_user 可传选项）", "Approve a request (optional value, e.g. session grant)"),
                new("approve reject <ID>", "拒绝或取消请求", "Reject a request"),
            ],
            Options:
            [
                new("--session <ID>", "限定某个会话或团队成员 ID", "Target a specific session or team member"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode approve list", "查看当前待审批清单", "List pending approvals", ["approve", "list"]),
                new("fufucode approve --session <ID> accept <reqId>", "批准某个会话的请求", "Approve a session's request"),
            ],
            ZhNotes: ["先跑 `fufucode top` 可以一眼看到哪个会话有 `[待批]` 或 `[待答]`，再进来处理。"],
            EnNotes: ["Run `fufucode top` first to spot sessions with pending approvals or dialogs."]),

        new(
            Name: "host",
            CategoryId: "host",
            Aliases: [],
            ZhShort: "管理 FumoHost 后台宿主：状态、启停、重启、日志、自启",
            EnShort: "Manage FumoHost daemon: status, start, stop, restart, log, autostart",
            ZhSummary: "控制本机常驻内核宿主 FumoHost。平时不带 `--force` 的 `stop/restart` 会保护正在运行的任务，不会强杀。",
            EnSummary: "Control the local background FumoHost daemon. `stop`/`restart` without `--force` protects running tasks.",
            Subcommands:
            [
                new("host status", "查看宿主是否在跑、PID、端口、版本与协议", "Show running state, PID, port, and epoch"),
                new("host start", "启动后台 FumoHost", "Start background FumoHost"),
                new("host stop [--force]", "停止宿主（有任务在跑时默认拒绝，加 --force 才强停）", "Stop host (--force stops busy tasks)"),
                new("host restart [--force]", "重启宿主以切换到新部署版本", "Restart host (e.g. after hot-staging a new build)"),
                new("host log [--lines <N>]", "查看宿主运行日志尾部", "Tail host log"),
                new("host autostart status|enable|disable", "管理开机自启（enable 可带 --exe <路径>）", "Manage login autostart"),
            ],
            Options:
            [
                new("--force", "stop / restart 时强制中断在途任务", "Force stop/restart even when busy"),
                new("--lines <N>", "log 显示行数", "Number of log lines"),
                new("--app-data <目录>", "指定独立数据根", "Use an alternate data root"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode host status", "看 FumoHost 是否在线", "Check if FumoHost is running", ["host", "status"]),
                new("fufucode host log --lines 50", "看最近 50 行宿主日志", "Show last 50 log lines", ["host", "log", "--lines", "50"]),
                new("fufucode host restart", "任务空闲后平滑切换到新版宿主", "Smoothly restart into staged version"),
            ],
            ZhNotes: ["若 `host` 目录部署了新版本但旧进程仍忙，任务结束后运行 `fufucode host restart` 即可切入新版。"],
            EnNotes: ["After hot-staging a new host version while busy, run `fufucode host restart` once idle."]),

        new(
            Name: "update",
            CategoryId: "host",
            Aliases: [],
            ZhShort: "检查或应用 FuFuCode 自更新（支持原子热切换）",
            EnShort: "Check or apply FuFuCode self-updates with atomic hot-swap",
            ZhSummary: "从 GitHub 发布或本地归档检查/应用更新。Windows 下 app/、fui/、host/ 走版本目录 + current.txt 原子热切换，不打断运行中的窗口与宿主。",
            EnSummary: "Check or apply updates from GitHub Releases or a local archive. On Windows, app/, fui/, and host/ hot-swap atomically via version directories and current.txt.",
            Subcommands:
            [
                new("update check", "只检查有没有新版本，不下载不安装", "Check for available updates"),
                new("update", "下载并应用最新更新", "Download and apply latest update"),
                new("update apply --from <文件或URL>", "从本地归档或指定 URL 应用更新", "Apply update from local archive or URL"),
            ],
            Options:
            [
                new("--component <范围>", "all | fui | host | cli | app（默认 all）", "Target component scope"),
                new("--from <zip|tar.gz|url>", "指定本地归档或下载地址", "Local archive or URL source"),
                new("--sha256 <hex>", "显式校验归档 SHA-256", "Expected SHA-256 digest"),
                new("--repo <owner/repo>", "指定 GitHub 仓库", "Override GitHub repository"),
                new("--prerelease", "包含预发布/测试版", "Include prereleases"),
                new("--installer", "改走独立安装器", "Use standalone installer"),
                new("--force", "强制执行", "Force update"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode update check", "检查有没有新版本", "Check for updates", ["update", "check"]),
                new("fufucode update --component cli", "只更新 CLI", "Update CLI only"),
            ],
            ZhNotes: [
                "本地开发构建（channel=local）默认不自动连 GitHub 覆盖；需要时显式传 --from 或 --repo。",
                "旧平铺布局归档若遇桌面端运行中会自动跳过 app/，避免破坏窗口。",
            ],
            EnNotes: [
                "Local builds (channel=local) do not auto-overwrite from GitHub unless --from or --repo is explicit.",
                "Legacy flat archives skip app/ while the desktop window is running.",
            ]),

        new(
            Name: "runtime",
            CategoryId: "host",
            Aliases: [],
            ZhShort: "管理托管工具链运行时（node / bun / python / git-bash）",
            EnShort: "Manage hosted toolchain runtimes (node, bun, python, git-bash)",
            ZhSummary: "探测系统已有工具链，缺失时可安装到 FuFuCode 自管的 runtime 目录，供三端统一调用。",
            EnSummary: "Detect system toolchains or install/remove managed copies under FuFuCode's runtime directory.",
            Subcommands:
            [
                new("runtime status [id]", "查看全部或指定工具链探测结果", "Inspect all or one toolchain"),
                new("runtime install <id> --from <zip|url> [--sha256 HEX]", "安装指定工具链压缩包", "Install a toolchain archive"),
                new("runtime remove <id>", "移除已托管的工具链", "Remove a managed toolchain"),
            ],
            Options:
            [
                new("--from <zip|url>", "install 压缩包来源", "Archive path or URL"),
                new("--sha256 <hex>", "install 校验摘要", "Expected SHA-256"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode runtime status", "查看工具链是否齐备", "Check toolchain availability", ["runtime", "status"]),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "diag",
            CategoryId: "host",
            Aliases: [],
            ZhShort: "导出诊断日志包（JSONL）或执行离线安全审计（ACL/ADS）",
            EnShort: "Export diagnostic logs or run offline security audit (ACL/ADS)",
            ZhSummary: "汇总导出本机 FuFuCode 诊断日志，或按需对目标路径执行 Windows 只读离线安全审计（Owner/Group/DACL 与命名数据流 ADS）。",
            EnSummary: "Export diagnostic records to JSONL or run an explicit, read-only Windows ACL/ADS security audit.",
            Subcommands:
            [
                new("diag export [路径]", "导出诊断日志（不填路径则写到默认 exports 目录）", "Export logs to a new path or default exports folder"),
                new("diag audit-security [路径]", "按需离线审计目录/文件的 Windows ACL 与命名数据流（仅 Windows，绝不进入热路径）", "Explicit read-only Windows ACL/ADS audit (never runs on clone/checkpoint hot paths)"),
            ],
            Options:
            [
                new("--app-data <目录>", "指定数据根（diag export）", "Alternate data root (diag export)"),
                new("--max-entries <N>", "安全审计条目上限（默认 1000000）", "Max entries for audit-security (default 1000000)"),
                new("--max-depth <N>", "安全审计最大深度（默认 128）", "Max directory depth for audit-security (default 128)"),
                new("--max-sd-bytes <N>", "单个安全描述符最大字节数（默认 65536）", "Max security descriptor bytes (default 65536)"),
                new("--max-stream-bytes <N>", "命名数据流枚举缓冲上限（默认 65536）", "Max named stream buffer bytes (default 65536)"),
                new("--json", "输出结构化 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode diag export", "导出诊断日志到默认目录", "Export diagnostics to default folder"),
                new("fufucode diag audit-security . --json", "离线审计当前项目 ACL 与 ADS（JSON）", "Audit current project ACLs and ADS as JSON"),
            ],
            ZhNotes: [
                "对外分享诊断包前请先复核是否包含敏感信息。目标文件若已存在会拒绝覆盖。",
                "audit-security 只读元数据且绝不跟随重解析点；任何截断、拒绝访问或重解析点都会令 complete/clean 为 false。",
            ],
            EnNotes: [
                "Review exported logs for sensitive data before sharing. Existing files are never overwritten.",
                "audit-security reads metadata only without following reparse points; any truncation, denial, or link keeps complete/clean false.",
            ]),

        new(
            Name: "models",
            CategoryId: "config",
            Aliases: [],
            ZhShort: "查看或设置默认模型与思考强度",
            EnShort: "List or set model and thinking level",
            ZhSummary: "列出可用模型，或切换默认模型与思考档位。团队成员各自保持会话级设置。",
            EnSummary: "List available models or update model and thinking level. Team members keep session-local settings.",
            Subcommands:
            [
                new("models list", "列出可用模型", "List available models"),
                new("models set <模型> [思考档位]", "设置默认模型（可同时指定思考档位）", "Set default model and optional thinking level"),
                new("models thinking [档位]", "查看或修改思考档位", "Get or set thinking level"),
            ],
            Options:
            [
                new("--project <路径>", "按项目作用域读写", "Scope to a project"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode models list", "看有哪些模型可用", "List available models", ["models", "list"]),
                new("fufucode models thinking", "看当前思考档位", "Show current thinking level", ["models", "thinking"]),
            ],
            ZhNotes: ["修改某个 Labmem 团队成员的模型请用 `fufucode team model`。"],
            EnNotes: ["To change a Labmem team member's model, use `fufucode team model`."]),

        new(
            Name: "shells",
            CategoryId: "config",
            Aliases: ["shell"],
            ZhShort: "查看、注册、测试与切换 run_command 命令解释器后端（支持自定义 Shell）",
            EnShort: "List, register, test, and select run_command shell backends (including custom shells)",
            ZhSummary: "管理 FUMO run_command 可用的命令解释器后端（内建预设 + 用户声明的自定义 Shell，如 shirobako/srbk、nushell、fish、zsh 等）。注册后自动接入 run_command 工具 Schema、按需语法手册、fumo.shell 与三端设置页。",
            EnSummary: "Manage FUMO run_command shell backends (built-ins + declarative custom shells such as shirobako/srbk, nushell, fish, zsh). Registered shells automatically flow into run_command schema, on-demand syntax guides, fumo.shell, and UI settings.",
            Subcommands:
            [
                new("shells [list]", "列出全部内建与自定义解释器、别名、安装状态与当前默认项", "List all built-in and custom shell backends with resolved paths"),
                new("shells show <ID或别名>", "查看单个解释器的完整规格与可执行文件路径", "Show full configuration and resolved path of a shell backend"),
                new("shells add <id> <executable> [选项]", "注册或更新一个自定义 Shell 后端（持久化至 settings.json → fumo.customShells）", "Register or update a custom shell backend in settings.json"),
                new("shells use <ID|别名|auto>", "切换默认命令解释器（fumo.shell）", "Set default run_command shell (or auto)"),
                new("shells remove|rm <ID或别名>", "移除自定义 Shell 后端（若为当前默认则自动回退 auto）", "Remove a custom shell backend"),
                new("shells test <ID或别名> <命令>", "经由 FUMO run_command 管线实跑一条验证命令", "Smoke-test a shell backend through FUMO's run_command pipeline"),
            ],
            Options:
            [
                new("--name <显示名>", "add 时指定可读展示名", "Human-readable display name"),
                new("--alias <别名>", "add 时追加短别名（可重复或逗号分隔，如 --alias srbk --alias sb）", "Short alias (repeatable or comma-separated)"),
                new("--family <家族>", "语法家族提示：custom（默认）| powershell | posix | cmd", "Syntax family hint: custom | powershell | posix | cmd"),
                new("--arg <参数>", "内联命令参数模板（可重复，须含 {command}，默认 -c \"{command}\"）", "Inline command arg template (repeatable, must include {command})"),
                new("--file-arg <参数>", "脚本文件参数模板（可重复，须含 {script}；超长自动落盘或配 --temp-file 始终落盘）", "Temp-script arg template (repeatable, must include {script})"),
                new("--profile-arg / --no-profile-arg <参数>", "按 fumo.shell-profile 开关前置附加的参数", "Prefix args when LoadShellProfile is true / false"),
                new("--ext <.扩展名>", "临时脚本扩展名（如 .sb / .nu / .ps1）", "Temp script file extension (e.g. .sb)"),
                new("--temp-file / --max-inline <N> / --bom", "始终走临时脚本 / 自动落盘阈值 / UTF-8 BOM", "Always use temp file / inline char threshold / UTF-8 BOM"),
                new("--hint <文本> / --hint-file <路径>", "给模型的精简语法提示（按需注入 run_command 手册，零前置 Token 税）", "Concise syntax hint injected on-demand into run_command guide"),
                new("--env <KEY=VALUE>", "仅对该 Shell 进程生效的附加环境变量（可重复）", "Extra environment variable for this shell (repeatable)"),
                new("--default", "add 成功后同时设为默认 fumo.shell", "Also set as default fumo.shell"),
                new("--json", "输出结构化 JSON", "Output structured JSON"),
            ],
            Examples:
            [
                new("fufucode shells list", "查看本机全部内建与自定义解释器", "List all shell backends", ["shells", "list"]),
                new("fufucode shells add shirobako srbk --name Shirobako --alias srbk,sb --family powershell --arg -c --arg \"{command}\" --file-arg -f --file-arg \"{script}\" --ext .sb", "注册 pwsh 风味的 Shirobako 后端", "Register a custom Shirobako shell backend"),
                new("fufucode shells test sb \"echo ok\"", "用别名 sb 实测执行一条命令", "Smoke-test via alias sb"),
                new("fufucode shells use shirobako", "将默认命令解释器切到 shirobako", "Switch default shell to shirobako"),
            ],
            ZhNotes:
            [
                "自定义后端也可直接编辑 settings.json 中的 fumo.customShells 数组，保存后自动热生效。",
                "若在开发中尚未编出独立 .exe，可直接配 --arg 转发给 dotnet/python/bun（如 executable 填 python，--arg srbk.py --arg -c --arg \"{command}\"）。",
            ],
            EnNotes:
            [
                "Custom shells can also be edited directly under fumo.customShells in settings.json and reload automatically.",
                "During interpreter development, executable can point to a runner (e.g., python/dotnet) with wrapper args before {command}.",
            ]),

        new(
            Name: "settings",
            CategoryId: "config",
            Aliases: [],
            ZhShort: "读取或修改 FuFuCode 配置项与权限锁",
            EnShort: "Read or update FuFuCode settings and permission locks",
            ZhSummary: "直接查看或写入配置项（如端点、selectedModel、团队策略、安全策略与权限锁），不启动模型。",
            EnSummary: "Get or set configuration keys (endpoint, selectedModel, team policy, security/permission locks) without starting the model.",
            Subcommands:
            [
                new("settings get [键名]", "读取全部或单个配置项", "Read all or one setting key"),
                new("settings set <键名> <值>", "写入配置项（可选值传 null 表示清空）", "Set a setting value (literal null clears optional values)"),
            ],
            Options:
            [
                new("--project [路径]", "指定项目作用域", "Target project scope"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode settings get", "查看当前全部设置", "Show all settings", ["settings", "get"]),
                new("fufucode settings get selectedModel", "查看默认模型", "Read selectedModel", ["settings", "get", "selectedModel"]),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "trust",
            CategoryId: "config",
            Aliases: [],
            ZhShort: "标记项目为信任或不信任（创建会话前裁决）",
            EnShort: "Record project trust decision before opening sessions",
            ZhSummary: "显式保存某个项目目录的信任决定，请求 FumoHost 裁决，不直接打开会话也不离线偷改信任库。",
            EnSummary: "Record an explicit trusted/untrusted decision via FumoHost before opening a session.",
            Subcommands:
            [
                new("trust trusted", "标记项目为信任", "Trust the project"),
                new("trust untrusted", "标记项目为不信任", "Mark project untrusted"),
            ],
            Options:
            [
                new("--project <路径>", "目标项目目录（默认当前目录）", "Target project directory"),
                new("--app-data <目录>", "指定数据根", "Alternate data root"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode trust trusted --project C:\\path\\to\\repo", "显式信任某个仓库", "Trust a repository"),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "changes",
            CategoryId: "config",
            Aliases: [],
            ZhShort: "只读查看工作区或会话写入的文件改动与 diff",
            EnShort: "Read-only workspace or session file changes and diffs",
            ZhSummary: "不暂存、不回滚，只读列出工作区 Git 改动或某次会话实际写入过的文件，并支持查看单文件 diff。",
            EnSummary: "List workspace or session-written file changes and inspect unified diffs without staging or modifying files.",
            Subcommands:
            [
                new("changes list [--scope workspace|session]", "列出变动文件（默认工作区）", "List changed files (default: workspace)"),
                new("changes diff <路径> [--context N]", "查看单个文件的统一 diff", "Show unified diff for one file"),
            ],
            Options:
            [
                new("--scope <workspace|session>", "选择工作区 Git 改动或会话写入记录", "Choose workspace or session scope"),
                new("--context <N>", "diff 上下文行数", "Context lines for diff"),
                new("--project <路径>", "指定项目目录", "Project directory"),
                new("--session <ID>", "session 范围时指定会话", "Session ID for session scope"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode changes list", "查看当前工作区改动文件", "List workspace changes", ["changes", "list"]),
                new("fufucode changes diff README.md", "查看某个文件的 diff", "View diff for README.md"),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "usage",
            CategoryId: "config",
            Aliases: [],
            ZhShort: "只读查询会话 Token 用量统计",
            EnShort: "Read-only session token usage query",
            ZhSummary: "离线统计会话各轮及总计的 Token 消耗，不伪造缺失字段，也不累加重复查询。",
            EnSummary: "Offline per-turn and session token usage report; unknown counters stay explicit.",
            Subcommands:
            [
                new("usage show", "展示当前项目或指定会话的 Token 用量", "Show token usage summary"),
            ],
            Options:
            [
                new("--project <路径>", "指定项目目录", "Project directory"),
                new("--session <ID>", "指定会话 ID", "Target session ID"),
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode usage show", "查看最近会话的 Token 用量", "Show token usage", ["usage", "show"]),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "extensions",
            CategoryId: "ext",
            Aliases: ["ext"],
            ZhShort: "查看扩展列表并启停、锁定或重置（别名：ext）",
            EnShort: "List, enable, disable, lock, unlock, or reset extensions (alias: ext)",
            ZhSummary: "管理安装根 ext/ 下的扩展包。若 FumoHost 正在运行，变更会经宿主 RPC 实时生效。",
            EnSummary: "Manage extensions under ext/. Updates apply live via FumoHost RPC when running.",
            Subcommands:
            [
                new("extensions [status]", "查看所有扩展状态（是否启用/锁定）", "Show extension states"),
                new("extensions enable <id>", "启用扩展", "Enable an extension"),
                new("extensions disable <id>", "禁用扩展", "Disable an extension"),
                new("extensions lock <id>", "锁定扩展状态", "Lock an extension state"),
                new("extensions unlock <id>", "解锁扩展状态", "Unlock an extension state"),
                new("extensions reset <id>", "重置为默认状态", "Reset extension state to default"),
            ],
            Options:
            [
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode ext status", "查看扩展状态（用短别名 ext）", "List extension states", ["extensions", "status"]),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "browser-relay",
            CategoryId: "ext",
            Aliases: [],
            ZhShort: "浏览器扩展桥接、手机共享会话与本地镜像",
            EnShort: "Browser relay, shared phone sessions and local mirrors",
            ZhSummary: "通过 FumoHost 管理浏览器网关，访问已配对手机在线共享的会话。",
            EnSummary: "Manage the Chrome/Edge gateway and access sessions shared by paired phones through FumoHost.",
            Subcommands:
            [
                new("browser-relay status", "查看浏览器中继与连接状态", "Check relay and browser connection status"),
                new("browser-relay install|sync [选项]", "安装或同步 native-host（支持 --id/--source/--no-copy/--no-register）", "Install or sync native-host"),
                new("browser-relay pair", "生成浏览器配对码", "Generate pairing code"),
                new("browser-relay devices list | revoke <deviceId>", "列出或吊销已配对设备", "List or revoke paired devices"),
                new("browser-relay mobile list", "查看在线手机的设备 ID、宿主 ID 和权限", "List online phone device IDs, host IDs and capabilities"),
                new("browser-relay mobile overview|sessions <device> <host>", "查看手机概况或当前共享的项目、会话", "Show phone overview or shared projects and sessions"),
                new("browser-relay mobile snapshot|status <device> <host> <session>", "查看会话快照或只读设备状态", "Inspect a session or read device status"),
                new("browser-relay mobile send <device> <host> <session> -- <text>", "向手机会话发送一条消息", "Send one message to the phone session"),
                new("browser-relay mobile stop <device> <host> <session>", "停止手机会话的当前回合", "Stop the current turn on the phone"),
                new("browser-relay mobile pull <device> <host> <session>", "按游标拉取事件与附件到本机", "Pull events and attachments incrementally"),
                new("browser-relay mobile read <device> <host> <session> [--after N]", "离线只读查看镜像，使用 next 翻页", "Read the offline mirror and pass next to page forward"),
                new("browser-relay mobile fork <device> <host> <session> --project <path> --confirm-fork <cursor>", "明确确认后从镜像新建独立桌面会话", "Confirm the mirror cursor and create an independent desktop session"),
                new("browser-relay serve [--no-pair]", "仅运行 FumoHost 网关", "Run FumoHost gateway only"),
                new("browser-relay native-host [--data-root <目录>]", "供浏览器拉起的 stdio native-host", "Stdio native-host spawned by browser"),
            ],
            Options:
            [
                new("--json", "输出 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode browser-relay status", "检查浏览器扩展是否连上", "Check browser relay status", ["browser-relay", "status"]),
                new("fufucode browser-relay devices list", "查看已配对浏览器", "List paired browsers", ["browser-relay", "devices", "list"]),
                new("fufucode browser-relay mobile list", "查看已授权的在线手机", "List authorized online phones", ["browser-relay", "mobile", "list"]),
            ],
            ZhNotes: ["mobile 连接当前本机 FumoHost。先执行 list，再用 deviceId、phoneHostId 和 sessions 返回的会话 ID 指定来源。",
                "Fork 前先 pull 并 read 检查镜像正文，确认 cursor。请单独审查并信任目标本机项目。新会话不会执行手机工具或自动发送消息。"],
            EnNotes: ["mobile uses the running local FumoHost. Use deviceId and phoneHostId from list and a session ID from sessions.",
                "Run pull and read before confirming the cursor. Review and trust the local project separately. Fork never runs phone tools or sends a message."]),

        new(
            Name: "open",
            CategoryId: "ext",
            Aliases: [],
            ZhShort: "拉起 FuFuCode 桌面端窗口",
            EnShort: "Launch the FuFuCode desktop app",
            ZhSummary: "打开桌面端 App（可指定项目路径或直接定位到某条会话）。",
            EnSummary: "Launch the desktop App, optionally targeting a project path or session ID.",
            Subcommands:
            [
                new("open [路径] [--session ID]", "打开桌面端窗口", "Launch desktop app"),
            ],
            Options:
            [
                new("--session <ID>", "打开时直接定位到该会话", "Focus a session on launch"),
                new("--json", "输出启动结果 JSON", "Output JSON"),
            ],
            Examples:
            [
                new("fufucode open", "打开当前项目桌面端", "Open desktop app for current project"),
            ],
            ZhNotes: [],
            EnNotes: []),

        new(
            Name: "ui",
            CategoryId: "ext",
            Aliases: [],
            ZhShort: "无头 UI 自动化检查与截图（需安装 headless-ui 扩展）",
            EnShort: "Headless UI inspection and screenshots (requires headless-ui extension)",
            ZhSummary: "通过可选扩展提供的无头 UI 宿主读取控件树、截图或执行动作。一切业务/控件操作必须显式加 `--allow-action`。",
            EnSummary: "Inspect desktop controls, take screenshots, or run actions via the optional headless-ui extension. Mutating actions require `--allow-action`.",
            Subcommands:
            [
                new("ui snapshot", "导出控件树快照", "Capture UI control snapshot"),
                new("ui screenshot <新文件.png>", "截取界面 PNG", "Capture screenshot PNG"),
                new("ui invoke <动作> --allow-action", "执行界面动作", "Invoke a UI action"),
                new("ui click|focus|toggle <控件ID> --allow-action", "点击/聚焦/切换控件", "Click, focus, or toggle a control"),
                new("ui set <控件ID> <值> --allow-action", "修改控件值", "Set a control value"),
            ],
            Options:
            [
                new("--allow-action", "显式允许执行控件/业务动作", "Allow mutating UI actions"),
                new("--page <chat|settings>", "指定页面", "Select page"),
                new("--skin / --theme <名称>", "指定皮肤或主题", "Select skin or theme"),
                new("--settings-category / --settings-page <ID>", "定位设置分类或子页", "Target settings category/page"),
                new("--settings-scroll <N> / --settings-anchor <文本>", "设置页滚动位置或锚点", "Scroll or anchor inside settings"),
                new("--shortcuts-group <文本>", "快捷键分组筛选", "Filter shortcuts group"),
                new("--results <目录> / --timeout <秒> / --ui-host <路径>", "输出目录、超时与宿主覆盖", "Results dir, timeout, or ui-host override"),
            ],
            Examples:
            [
                new("fufucode ui snapshot --page chat", "抓取聊天页控件快照", "Snapshot chat page controls"),
                new("fufucode ui screenshot out.png --page settings", "截取设置页截图", "Screenshot settings page"),
            ],
            ZhNotes: ["测试实跑时务必传隔离的 `--app-data` 或 `FUFUCODE_DATA_ROOT`，不要打开真实用户会话。"],
            EnNotes: ["Always isolate `--app-data` / `FUFUCODE_DATA_ROOT` during automated UI tests."]),

        new(
            Name: "help",
            CategoryId: "control",
            Aliases: [],
            ZhShort: "打开中文交互式帮助浏览器，或查看指定命令说明",
            EnShort: "Open interactive help browser or show one command",
            ZhSummary: "不带参数在终端运行会进入交互式帮助浏览器：按分类看、直接搜中文/英文关键词、切中英文、直接回车试跑安全只读命令。",
            EnSummary: "Opens an interactive help browser in a terminal: browse categories, search zh/en keywords, switch language, and run safe read-only examples.",
            Subcommands:
            [
                new("help", "终端下打开交互式帮助；重定向时打印清晰总览", "Interactive help in TTY; readable overview when redirected"),
                new("help <命令>", "查看指定命令的人话详情页", "Show detailed help for one command"),
                new("help -i / --interactive", "强制进入交互式帮助浏览器", "Force interactive help mode"),
                new("help --no-interactive", "只打印总览并立即退出", "Print overview and exit immediately"),
            ],
            Options:
            [
                new("--lang <zh|en>", "切换帮助语言（默认中文，也可设环境变量 FUFUCODE_LANG）", "Language: zh or en (default zh; or FUFUCODE_LANG)"),
                new("-i, --interactive", "强制进入交互式浏览", "Force interactive mode"),
                new("--no-interactive", "禁用交互式浏览", "Disable interactive mode"),
                new("--json", "输出结构化命令清单 JSON", "Output structured JSON catalog"),
            ],
            Examples:
            [
                new("fufucode help", "打开交互式中文帮助浏览器", "Open interactive help browser"),
                new("fufucode help top", "看超级总控 top 的中文说明", "Read help for `top`"),
                new("fufucode help --lang en", "切到英文总览", "View English overview"),
                new("fufucode help --json", "导出全部命令元数据 JSON", "Dump JSON command metadata"),
            ],
            ZhNotes: ["交互模式下直接输入中文关键词（如「审批」「实时」「模型」「更新」）即可模糊搜索。"],
            EnNotes: ["In interactive mode, type any Chinese or English keyword to search across all commands."]),
    ];

    public static CommandDoc? FindCommand(string name) =>
        Commands.FirstOrDefault(c =>
            string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase) ||
            c.Aliases.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase)));

    public static HelpArgs ParseHelpArgs(IReadOnlyList<string> args)
    {
        string? topic = null;
        bool? interactive = null;

        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            switch (token.ToLowerInvariant())
            {
                case "-i" or "--interactive":
                    interactive = true;
                    break;
                case "--no-interactive":
                    interactive = false;
                    break;
                default:
                    if (token.StartsWith('-'))
                        throw new ArgumentException($"未知 help 参数 '{token}'。运行 'fufucode help --no-interactive' 查看用法。");
                    if (topic is not null)
                        throw new ArgumentException("用法：fufucode help [命令] [-i|--no-interactive] [--lang zh|en] [--json]");
                    topic = token;
                    break;
            }
        }

        if (topic is not null && FindCommand(topic) is null)
            throw new ArgumentException($"未知命令 '{topic}'。运行 'fufucode help' 查看全部命令。");

        return new HelpArgs(topic, interactive);
    }

    public static string RenderOverview(string? lang = null, bool useAnsi = false, bool showInteractiveTip = true)
    {
        var l = ResolveLanguage(lang);
        var sb = new StringBuilder();
        var title = T(l, "FuFuCode CLI · 超级总控与命令行助手", "FuFuCode CLI · Super-Commander & Command Line");
        sb.AppendLine(Style(title, "1;36", useAnsi));
        sb.AppendLine(T(l,
            "提示：直接运行 `fufucode` 进入对话 REPL；本帮助默认中文，可加 `--lang en` 切换英文。",
            "Tip: run `fufucode` to start the REPL; pass `--lang zh` for Chinese."));
        sb.AppendLine();

        sb.AppendLine(Style(T(l, "最常用的 4 条命令", "Quick Start"), "1;33", useAnsi));
        sb.AppendLine($"  {Pad("fufucode top -w", 30)}{T(l, "实时总控：盯住各端与团队进度（不自动启宿主）", "Live dashboard across clients & teams")}");
        sb.AppendLine($"  {Pad("fufucode \"帮我解释这段代码\"", 30)}{T(l, "直接向 AI 提问（可配合管道 git diff | fufucode ...）", "Ask AI directly (supports piped input)")}");
        sb.AppendLine($"  {Pad("fufucode -c \"继续\"", 30)}{T(l, "接着当前项目上一条会话继续聊", "Continue the latest project session")}");
        sb.AppendLine($"  {Pad("fufucode help", 30)}{T(l, "打开交互式帮助：分类浏览、搜索关键词、试跑只读命令", "Open interactive help browser")}");
        sb.AppendLine();

        foreach (var cat in Categories)
        {
            sb.AppendLine(Style($"[{T(l, cat.ZhTitle, cat.EnTitle)}]", "1;32", useAnsi) +
                          Style($"  {T(l, cat.ZhHint, cat.EnHint)}", "90", useAnsi));
            foreach (var cmd in Commands.Where(c => c.CategoryId == cat.Id))
            {
                var label = cmd.Aliases.Length > 0 ? $"{cmd.Name} ({string.Join('/', cmd.Aliases)})" : cmd.Name;
                sb.AppendLine($"  {Pad(label, 20)}{T(l, cmd.ZhShort, cmd.EnShort)}");
            }
            sb.AppendLine();
        }

        sb.AppendLine(Style(T(l, "常用全局参数", "Common Flags"), "1;33", useAnsi));
        sb.AppendLine($"  {Pad("--new / -c / -r [ID]", 26)}{T(l, "新建 / 继续最近 / 按 ID 恢复会话", "Fresh / continue / resume session")}");
        sb.AppendLine($"  {Pad("-m <模型>  --thinking <档位>", 26)}{T(l, "临时切换模型与思考强度", "Override model and thinking level")}");
        sb.AppendLine($"  {Pad("-y  -d  --plan", 26)}{T(l, "自动审批 / 后台提交 / 只读规划模式", "Auto-approve / detach / read-only plan")}");
        sb.AppendLine($"  {Pad("--project <路径>  --json", 26)}{T(l, "指定项目目录 / 输出机器可读 JSON", "Project directory / JSON output")}");
        sb.AppendLine($"  {Pad("--lang <zh|en>  -h", 26)}{T(l, "切换帮助语言 / 查看当前帮助", "Help language / show help")}");
        sb.AppendLine();

        sb.AppendLine(Style(T(l, "REPL 斜杠命令", "REPL Slash Commands"), "1;33", useAnsi));
        sb.AppendLine("  /top  /status  /sessions  /approve  /team  /host  /models  /settings");
        sb.AppendLine("  /changes  /usage  /ext  /runtime  /diag  /update  /trust  /browser-relay");
        sb.AppendLine("  /open  /ui  /commands  /help  /exit  /quit");
        if (showInteractiveTip)
        {
            sb.AppendLine();
            sb.AppendLine(Style(T(l,
                "查看某个命令详情：`fufucode help <命令>`（如 `fufucode help top`）；交互式菜单：`fufucode help` 或 `fufucode help -i`。",
                "Details: `fufucode help <command>` (e.g. `fufucode help top`); interactive menu: `fufucode help` or `fufucode help -i`."),
                "90", useAnsi));
        }

        return sb.ToString().TrimEnd();
    }

    public static string RenderTopic(string? topic, string? lang = null, bool useAnsi = false)
    {
        if (string.IsNullOrWhiteSpace(topic))
            return RenderOverview(lang, useAnsi);

        var l = ResolveLanguage(lang);
        var doc = FindCommand(topic);
        if (doc is null)
            return RenderOverview(l, useAnsi);

        var sb = new StringBuilder();
        var aliasText = doc.Aliases.Length > 0 ? T(l, $"（别名：{string.Join(", ", doc.Aliases)}）", $" (alias: {string.Join(", ", doc.Aliases)})") : "";
        sb.AppendLine(Style($"fufucode {doc.Name}{aliasText}", "1;36", useAnsi) + "  —  " + T(l, doc.ZhShort, doc.EnShort));
        sb.AppendLine(T(l, doc.ZhSummary, doc.EnSummary));

        if (doc.Examples.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Style(T(l, "常用示例", "Examples"), "1;33", useAnsi));
            for (var i = 0; i < doc.Examples.Length; i++)
            {
                var ex = doc.Examples[i];
                var tag = ex.SafeRunArgs is not null ? Style(T(l, " [只读可试跑]", " [read-only]"), "32", useAnsi) : "";
                sb.AppendLine($"  {i + 1}. {ex.Command}");
                sb.AppendLine($"     {Style(T(l, ex.ZhDesc, ex.EnDesc), "90", useAnsi)}{tag}");
            }
        }

        if (doc.Subcommands.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Style(T(l, "子命令", "Subcommands"), "1;33", useAnsi));
            foreach (var sub in doc.Subcommands)
                sb.AppendLine($"  {Pad(sub.Syntax, 48)}{T(l, sub.ZhDesc, sub.EnDesc)}");
        }

        if (doc.Options.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Style(T(l, "常用参数", "Options"), "1;33", useAnsi));
            foreach (var opt in doc.Options)
                sb.AppendLine($"  {Pad(opt.Flags, 34)}{T(l, opt.ZhDesc, opt.EnDesc)}");
        }

        var notes = IsEn(l) ? doc.EnNotes : doc.ZhNotes;
        if (notes.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine(Style(T(l, "注意事项", "Notes"), "1;33", useAnsi));
            foreach (var note in notes)
                sb.AppendLine($"  - {note}");
        }

        return sb.ToString().TrimEnd();
    }

    public static string RenderJson(string? topic, string? lang = null)
    {
        var l = ResolveLanguage(lang);
        if (!string.IsNullOrWhiteSpace(topic))
        {
            var doc = FindCommand(topic) ?? throw new ArgumentException($"未知命令 '{topic}'。");
            return JsonSerializer.Serialize(new { language = l, command = doc }, PrettyJson);
        }
        return JsonSerializer.Serialize(new
        {
            language = l,
            categories = Categories,
            commands = Commands,
        }, PrettyJson);
    }

    public static async Task<int> RunInteractiveAsync(
        Func<CancellationToken, ValueTask<string?>> readLine,
        TextWriter output,
        string? initialTopic = null,
        string? initialLang = null,
        bool useAnsi = false,
        Func<IReadOnlyList<string>, TextWriter, CancellationToken, Task<int>>? runSafeExample = null,
        CancellationToken cancellationToken = default)
    {
        var lang = ResolveLanguage(initialLang);
        string? currentTopic = initialTopic is null ? null : FindCommand(initialTopic)?.Name;
        string? currentCategory = null;
        string? lastNotice = null;
        List<CommandDoc>? searchResults = null;
        string? searchQuery = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (currentTopic is not null)
            {
                var doc = FindCommand(currentTopic)!;
                await output.WriteLineAsync().ConfigureAwait(false);
                await output.WriteLineAsync(RenderTopic(doc.Name, lang, useAnsi)).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(lastNotice))
                {
                    await output.WriteLineAsync(Style(lastNotice, "33", useAnsi)).ConfigureAwait(false);
                    lastNotice = null;
                }
                await output.WriteLineAsync().ConfigureAwait(false);
                var hasRunnable = runSafeExample is not null && doc.Examples.Any(e => e.SafeRunArgs is not null);
                await output.WriteLineAsync(Style(T(lang,
                    hasRunnable
                        ? "操作：r <编号> 直接试跑只读示例 | 输入命令名/关键词继续查 | l 切中英文 | b 返回 | q 退出"
                        : "操作：输入命令名/关键词继续查 | l 切中英文 | b 返回 | q 退出",
                    hasRunnable
                        ? "Keys: r <num> run read-only example | command/keyword to search | l toggle lang | b back | q quit"
                        : "Keys: command/keyword to search | l toggle lang | b back | q quit"), "90", useAnsi)).ConfigureAwait(false);
                await output.WriteAsync("help> ").ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);

                var raw = await readLine(cancellationToken).ConfigureAwait(false);
                if (raw is null) return 0;
                var input = raw.Trim();
                if (IsQuit(input)) return 0;
                if (IsLangToggle(input)) { lang = Toggle(lang); continue; }
                if (input.Length == 0 || IsBack(input))
                {
                    currentTopic = null;
                    continue;
                }
                if (TryParseRunExample(input, out var exNum))
                {
                    var idx = exNum - 1;
                    if (runSafeExample is null || idx < 0 || idx >= doc.Examples.Length)
                    {
                        lastNotice = T(lang, $"没有编号为 {exNum} 的示例。", $"No example numbered {exNum}.");
                        continue;
                    }
                    var ex = doc.Examples[idx];
                    if (ex.SafeRunArgs is null)
                    {
                        lastNotice = T(lang,
                            $"示例 {exNum} 会改动状态或持续刷屏，请手动复制运行：{ex.Command}",
                            $"Example {exNum} mutates state or runs continuously. Copy and run manually: {ex.Command}");
                        continue;
                    }
                    await output.WriteLineAsync(Style($"$ {ex.Command}", "1;32", useAnsi)).ConfigureAwait(false);
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var code = await runSafeExample(ex.SafeRunArgs, output, cancellationToken).ConfigureAwait(false);
                        lastNotice = T(lang, $"[试跑完成，退出码={code}]", $"[Done, exit code={code}]");
                    }
                    catch (Exception exErr) when (exErr is not OperationCanceledException)
                    {
                        lastNotice = T(lang, $"[试跑失败：{exErr.Message}]", $"[Run failed: {exErr.Message}]");
                    }
                    continue;
                }
                if (TryDirectJump(input, out var jump))
                {
                    currentTopic = jump;
                    currentCategory = null;
                    searchResults = null;
                    continue;
                }
                searchQuery = input;
                searchResults = Search(input);
                currentTopic = null;
                currentCategory = null;
                continue;
            }

            if (searchResults is not null)
            {
                await output.WriteLineAsync().ConfigureAwait(false);
                await output.WriteLineAsync(Style(T(lang,
                    $"搜索「{searchQuery}」找到 {searchResults.Count} 条命令：",
                    $"Search '{searchQuery}' matched {searchResults.Count} command(s):"), "1;36", useAnsi)).ConfigureAwait(false);
                if (searchResults.Count == 0)
                {
                    await output.WriteLineAsync(T(lang, "  没有匹配项，换个词试试（如：审批、团队、实时、模型、更新、diff）。", "  No matches. Try another keyword (e.g. top, team, approve, diff).")).ConfigureAwait(false);
                }
                else
                {
                    for (var i = 0; i < searchResults.Count; i++)
                    {
                        var c = searchResults[i];
                        await output.WriteLineAsync($"  {i + 1}. {Pad(c.Name, 16)}{T(lang, c.ZhShort, c.EnShort)}").ConfigureAwait(false);
                    }
                }
                await output.WriteLineAsync(Style(T(lang,
                    "输入编号或命令名打开详情 | 直接输入新关键词搜索 | l 切中英文 | b 返回首页 | q 退出",
                    "Number/name to open | new keyword to search | l toggle lang | b home | q quit"), "90", useAnsi)).ConfigureAwait(false);
                await output.WriteAsync("help> ").ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);

                var raw = await readLine(cancellationToken).ConfigureAwait(false);
                if (raw is null) return 0;
                var input = raw.Trim();
                if (IsQuit(input)) return 0;
                if (IsLangToggle(input)) { lang = Toggle(lang); continue; }
                if (input.Length == 0 || IsBack(input))
                {
                    searchResults = null;
                    searchQuery = null;
                    continue;
                }
                if (int.TryParse(input, out var pick) && pick >= 1 && pick <= searchResults.Count)
                {
                    currentTopic = searchResults[pick - 1].Name;
                    continue;
                }
                if (TryDirectJump(input, out var jump))
                {
                    currentTopic = jump;
                    continue;
                }
                searchQuery = input;
                searchResults = Search(input);
                continue;
            }

            if (currentCategory is not null)
            {
                var cat = Categories.First(c => c.Id == currentCategory);
                var items = Commands.Where(c => c.CategoryId == cat.Id).ToArray();
                await output.WriteLineAsync().ConfigureAwait(false);
                await output.WriteLineAsync(Style($"[{T(lang, cat.ZhTitle, cat.EnTitle)}] — {T(lang, cat.ZhHint, cat.EnHint)}", "1;32", useAnsi)).ConfigureAwait(false);
                for (var i = 0; i < items.Length; i++)
                {
                    var c = items[i];
                    var label = c.Aliases.Length > 0 ? $"{c.Name} ({string.Join('/', c.Aliases)})" : c.Name;
                    await output.WriteLineAsync($"  {i + 1}. {Pad(label, 20)}{T(lang, c.ZhShort, c.EnShort)}").ConfigureAwait(false);
                }
                await output.WriteLineAsync(Style(T(lang,
                    "输入编号或命令名打开详情 | 输入关键词搜索 | l 切中英文 | b 返回首页 | q 退出",
                    "Number/name to open | keyword to search | l toggle lang | b home | q quit"), "90", useAnsi)).ConfigureAwait(false);
                await output.WriteAsync("help> ").ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);

                var raw = await readLine(cancellationToken).ConfigureAwait(false);
                if (raw is null) return 0;
                var input = raw.Trim();
                if (IsQuit(input)) return 0;
                if (IsLangToggle(input)) { lang = Toggle(lang); continue; }
                if (input.Length == 0 || IsBack(input))
                {
                    currentCategory = null;
                    continue;
                }
                if (int.TryParse(input, out var pick) && pick >= 1 && pick <= items.Length)
                {
                    currentTopic = items[pick - 1].Name;
                    continue;
                }
                if (TryDirectJump(input, out var jump))
                {
                    currentTopic = jump;
                    continue;
                }
                searchQuery = input;
                searchResults = Search(input);
                currentCategory = null;
                continue;
            }

            // 首页：分类菜单 + 关键词直搜
            await output.WriteLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync(Style(T(lang,
                "FuFuCode 交互式帮助（支持中文关键词搜索）",
                "FuFuCode Interactive Help"), "1;36", useAnsi)).ConfigureAwait(false);
            for (var i = 0; i < Categories.Length; i++)
            {
                var cat = Categories[i];
                var count = Commands.Count(c => c.CategoryId == cat.Id);
                await output.WriteLineAsync($"  {i + 1}. {Pad(T(lang, cat.ZhTitle, cat.EnTitle), 18)}{T(lang, cat.ZhHint, cat.EnHint)} ({count})").ConfigureAwait(false);
            }
            await output.WriteLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync(Style(T(lang,
                "操作：输 1~6 选分类 | 输命令名直达（如 top/team）| 输任意中英文词搜索 | l 切中英文 | q 退出",
                "Keys: 1-6 category | command name (e.g. top/team) | keyword search | l toggle lang | q quit"), "90", useAnsi)).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(lastNotice))
            {
                await output.WriteLineAsync(Style(lastNotice, "33", useAnsi)).ConfigureAwait(false);
                lastNotice = null;
            }
            await output.WriteAsync("help> ").ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);

            var homeRaw = await readLine(cancellationToken).ConfigureAwait(false);
            if (homeRaw is null) return 0;
            var homeInput = homeRaw.Trim();
            if (homeInput.Length == 0 || IsQuit(homeInput)) return 0;
            if (IsLangToggle(homeInput)) { lang = Toggle(lang); continue; }
            if (homeInput == "?")
            {
                lastNotice = T(lang,
                    "示例：输入 1 进入总控与监控；输入「审批」搜审批命令；输入 top 看实时总控用法。",
                    "Try: 1 for Overview; type 'approve' to search; type 'top' to open its page.");
                continue;
            }
            if (int.TryParse(homeInput, out var catIndex) && catIndex >= 1 && catIndex <= Categories.Length)
            {
                currentCategory = Categories[catIndex - 1].Id;
                continue;
            }
            if (TryDirectJump(homeInput, out var direct))
            {
                currentTopic = direct;
                continue;
            }
            searchQuery = homeInput;
            searchResults = Search(homeInput);
        }
    }

    internal static List<CommandDoc> Search(string query)
    {
        var q = query.Trim();
        if (q.Length == 0) return [.. Commands];
        if (q.StartsWith('/')) q = q[1..].Trim();
        if (q.Length == 0) return [.. Commands];

        return Commands
            .Select(cmd => (Cmd: cmd, Score: Score(cmd, q)))
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Cmd.Name, StringComparer.Ordinal)
            .Select(item => item.Cmd)
            .ToList();
    }

    private static int Score(CommandDoc cmd, string query)
    {
        if (string.Equals(cmd.Name, query, StringComparison.OrdinalIgnoreCase) ||
            cmd.Aliases.Any(a => string.Equals(a, query, StringComparison.OrdinalIgnoreCase)))
            return 100;
        var score = 0;
        if (cmd.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 60;
        if (cmd.ZhShort.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            cmd.EnShort.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 45;
        if (cmd.ZhSummary.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            cmd.EnSummary.Contains(query, StringComparison.OrdinalIgnoreCase)) score += 30;
        if (cmd.Subcommands.Any(s =>
                s.Syntax.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.ZhDesc.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                s.EnDesc.Contains(query, StringComparison.OrdinalIgnoreCase))) score += 20;
        if (cmd.Options.Any(o =>
                o.Flags.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                o.ZhDesc.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                o.EnDesc.Contains(query, StringComparison.OrdinalIgnoreCase))) score += 15;
        if (cmd.Examples.Any(e =>
                e.Command.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                e.ZhDesc.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                e.EnDesc.Contains(query, StringComparison.OrdinalIgnoreCase))) score += 10;
        return score;
    }

    private static bool TryDirectJump(string input, out string commandName)
    {
        var token = input.StartsWith('/') ? input[1..] : input;
        var doc = FindCommand(token);
        if (doc is not null)
        {
            commandName = doc.Name;
            return true;
        }
        commandName = "";
        return false;
    }

    private static bool TryParseRunExample(string input, out int number)
    {
        number = 0;
        var parts = input.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 &&
               parts[0].Equals("r", StringComparison.OrdinalIgnoreCase) &&
               int.TryParse(parts[1], out number);
    }

    private static bool IsQuit(string input) =>
        input.Equals("q", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("quit", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("exit", StringComparison.OrdinalIgnoreCase);

    private static bool IsBack(string input) =>
        input.Equals("b", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("back", StringComparison.OrdinalIgnoreCase);

    private static bool IsLangToggle(string input) =>
        input.Equals("l", StringComparison.OrdinalIgnoreCase) ||
        input.Equals("lang", StringComparison.OrdinalIgnoreCase);

    private static string Toggle(string lang) => IsEn(lang) ? Zh : En;

    private static string Style(string text, string code, bool useAnsi) =>
        useAnsi ? $"\x1b[{code}m{text}\x1b[0m" : text;

    internal static string Pad(string text, int displayWidth)
    {
        var width = 0;
        foreach (var ch in text)
        {
            var c = (int)ch;
            width += c >= 0x1100 && (
                c <= 0x115F || c is >= 0x2E80 and <= 0xA4CF ||
                c is >= 0xAC00 and <= 0xD7A3 || c is >= 0xF900 and <= 0xFAFF ||
                c is >= 0xFE10 and <= 0xFE6F || c is >= 0xFF00 and <= 0xFF60 ||
                c is >= 0xFFE0 and <= 0xFFE6) ? 2 : 1;
        }
        return width >= displayWidth ? text + "  " : text + new string(' ', displayWidth - width);
    }
}
