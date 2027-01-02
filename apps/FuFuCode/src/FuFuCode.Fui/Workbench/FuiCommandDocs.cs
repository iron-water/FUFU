using System.Text;

namespace FuFuCode.Fui;

/// <summary>
/// Structured concise-then-detailed documentation shown in the scrollable right pane of the
/// <c>/</c> slash completion popup and <c>/commands</c> palette.
/// </summary>
internal static class FuiCommandDocs
{
    private sealed record DocEntry(
        string Summary,
        string Usage,
        string[] Details,
        string[] Examples,
        string? Aliases = null,
        string? Shortcut = null,
        string? Tip = null);

    private static readonly Dictionary<string, DocEntry> Docs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["commands"] = new(
            "打开可模糊搜索的全部斜杠命令面板，支持按中文说明或命令名快速筛选执行。",
            "/commands",
            [
                "输入关键词即可模糊匹配命令 ID、中文标题或功能分组。",
                "支持使用 ↑ / ↓ 选择命令、Enter 执行或填入输入框、Esc 关闭。",
                "在右侧面板可滚动查看所选命令的完整用法与示例。"
            ],
            ["/commands"],
            Shortcut: "Ctrl+P",
            Tip: "平时直接输入 / 即可实时弹出带右侧说明屏的斜杠命令提示。"),

        ["dir"] = new(
            "管理当前会话的主工作目录与附加目录（支持热切换主工作区、跨项目留档交接、运行期热增删、rw/ro 切换与短别名）。",
            "/dir [switch [--keep-old] [--trust] <路径或别名> | handover [--goal 目标] <路径或别名> | add [--ro|--rw] [--alias 名称] <路径> | rm <路径或别名> | toggle <路径或别名> | clear]",
            [
                "不带参数：打开目录管理面板，查看主目录与全部附加目录，支持设为主工作区、跨项目留档交接、切换 rw/ro 或移除。",
                "switch <路径或别名>：保留当前会话 ID、完整上下文、历史与计费，热切换主工作目录并重载项目约定、权限与 Starry 检查点（原项目检查点独立保留可切回；--keep-old 将原主目录保留为附加目录）。",
                "handover <路径或别名>：等价于 /handover；源会话完整留在原项目不动，仅把便携思维上下文交接至目标项目的新会话或指定空闲会话。",
                "add <路径>：热绑定一个附加目录（默认 rw 可读写，支持 --ro 只读、--alias 短别名或 ro:alias=path 写法）。",
                "rm <路径或别名>：从当前会话解绑指定附加目录（不会删除磁盘文件）。",
                "toggle <路径或别名>：在 rw（可读写）与 ro（只读）之间切换指定附加目录。",
                "变更会持久化并实时同步至 CLI / FUI / App / Web，无需重启 FUI 或宿主。"
            ],
            ["/dir", "/dir switch C:\\Projects\\Fufu", "/dir handover --goal 联调接口 C:\\Projects\\RepoB", "/dir add --ro --alias specs C:\\docs\\specs", "/dir rm specs"],
            Aliases: "/add-dir、/dirs",
            Tip: "AI 也可在未锁定 session.workspace 时通过 workspace(action=\"switch\") 主动热切换主工作区。"),

        ["handover"] = new(
            "原房间留档跨项目交接：原会话历史、文件与检查点完整留在原项目，仅把便携思维上下文交接至目标项目会话。",
            "/handover [--target <会话ID>] [--name <名称>] [--goal <交接目标>] [--stay] [--trust] <目标目录路径或别名>",
            [
                "与 /dir switch 不同：源会话不会被搬走，原项目的聊天记录、文件工作区与检查点完整留档。",
                "默认在目标项目新建一条独立原生会话接纳思维上下文，并在新标签页中打开（原标签页保留不动）。",
                "--target <会话ID>：改为向目标项目中指定的空闲原生会话交接，而非新建会话。",
                "--name <名称> / --goal <目标>：自定义目标会话名称，或在交接摘要中附带本次跨项目协作目标。",
                "--stay：仅完成交接，不自动新开标签页切到目标会话。",
                "安全边界：目标会话按目标项目的 locks.json 重新计算权限，绝不继承源会话的临时提权；若当前会话属于 Labmem 团队，需先执行 team detach 脱离。"
            ],
            [
                "/handover C:\\Projects\\RepoB",
                "/handover --goal 继续排查网关超时 --name 网关排查 C:\\Projects\\Gateway",
                "/handover --target sess_abc123 --stay C:\\Projects\\RepoB"
            ],
            Tip: "已通过 /dir add 绑定的附加目录可直接写短别名（如 /handover specs），或在 /dir 面板中一键选择「跨项目留档交接」。"),

        ["projects"] = new(
            "查看本机已登记项目，或在项目目录改名/挪盘后一键无损重定位全部老会话、附加目录引用与检查点。",
            "/projects [list | missing | relocate <旧路径或ID> <新路径> [--merge] [--dry-run]]",
            [
                "不带参数或 list：列出本机全部已登记项目、会话数、附加目录引用数、检查点与信任状态。",
                "missing（或 list --missing）：仅筛选磁盘目录已缺失（改名/挪盘/删除）的旧项目。",
                "relocate <旧路径或ID> <新路径>：原子更新数据库索引、project.json、最近项目、安全策略与检查点库。",
                "--dry-run：仅预演迁移影响与预检提示，不修改任何数据库或磁盘文件。",
                "--merge：当目标路径已存在独立会话时，显式将旧项目会话合并过去（空占位目标会自动吸收，无需 --merge）。"
            ],
            [
                "/projects",
                "/projects missing",
                "/projects relocate C:\\Projects\\Old C:\\Projects\\New --dry-run",
                "/projects relocate C:\\Projects\\Old C:\\Projects\\New"
            ],
            Aliases: "/project",
            Tip: "带空格的路径请用双引号包裹；正式迁移前请先关闭旧项目上已打开或正在运行的会话窗口。"),

        ["help"] = new(
            "打开 FUI 快捷键与编辑操作速查屏（不包含斜杠命令列表）。",
            "/help",
            [
                "以双栏宽敞排版展示发送控制、编辑剪贴板、视图侧栏与快捷前缀。",
                "快捷键会根据当前 Enter 方案与自定义键位动态更新。",
                "按 Esc / ? / F1 / Enter 或任意打字即可关闭；直接按 / 可立即转入斜杠命令提示屏。"
            ],
            ["/help"],
            Shortcut: "空输入框按 ? 或任意时刻按 F1"),

        ["tab"] = new(
            "管理 FUI 多会话标签页：新建、克隆、切换或关闭标签页。",
            "/tab [clone|new|close|next|prev|1..9|ID]",
            [
                "不带参数：打开标签页选择器，浏览并切换所有已打开的标签页。",
                "new：打开一个新标签页并创建空白会话。",
                "clone：以当前会话状态/项目克隆一个新标签页。",
                "close：关闭当前标签页（若仅剩一个标签页则按退出策略处理）。",
                "next / prev：切换到下一个或上一个标签页。",
                "1..9 或 ID：按序号或标签 ID 直接跳转到目标标签页。"
            ],
            ["/tab", "/tab new", "/tab clone", "/tab 2", "/tab close"],
            Aliases: "/tabs"),

        ["panel"] = new(
            "开关、聚焦、缩放或切换左右侧栏页签与会话刻度布局。",
            "/panel [l|r] [toggle|focus|zoom|timeline|layout|页签名称]",
            [
                "不带参数：打开侧栏与布局选择器。",
                "l / r：指定操作左侧栏或右侧栏（省略时默认操作当前活动侧栏或左侧栏）。",
                "toggle / focus / zoom：开关侧栏、移动键盘焦点到侧栏、或最大化/还原侧栏宽度。",
                "timeline：切换侧栏中的 1:1 会话时间刻度预览。",
                "页签名称：直接切到 信息(info) / 计划(plan) / 作业(jobs) / 上下文(context) 等页签。"
            ],
            ["/panel", "/panel l toggle", "/panel r info", "/panel l timeline", "/panel zoom"],
            Shortcut: "Ctrl+Alt+L（左侧栏）· Ctrl+Alt+R（右侧栏）· Ctrl+L（聚焦）"),

        ["quit"] = new(
            "退出当前 FUI 会话界面（若有运行中任务则遵循退出策略）。",
            "/quit",
            [
                "如果当前没有运行中的模型回合或后台作业，立即干净退出并恢复终端屏幕。",
                "若存在运行中任务，会按 settings 中的 exitWhileRunning 策略询问、转入后台或停止后退出。"
            ],
            ["/quit", "/exit", "/q"],
            Aliases: "/exit、/q",
            Shortcut: "空输入框按 Ctrl+C 或 Ctrl+D"),

        ["settings"] = new(
            "打开 12 分区统一设置中心，或用命令行快速查询、修改、锁定、导出与重载配置。",
            "/settings [分区|关键词|render <预设>|show|path|set <键> <值> [--project]|reload|export|reset [confirm]|...]",
            [
                "不带参数：打开与桌面端同构的 12 分区设置中心（基础：外观、键盘快捷键、安全防护、智能体、团队；大功能：扩展总览、浏览器、终端；其他：通知、后台与托盘、配置文件、会话与消息）；直接打字即跨区全局搜索。",
                "权限锁热键：选中可锁定项按 Ctrl+L 切换全局人工锁、Alt+L 切换当前项目锁、Ctrl+B 设置范围/枚举边界锁。",
                "render [max|balanced|minimal]：一键切换渲染能力预设（全部解锁 / 平衡推荐 / 纯文本轻量）。",
                "set <键> <值> [--project]：直接写入单项设置或权限锁（支持 FUI、FUMO、团队汇报、安全防护、浏览器、动态界面与权限锁键）。",
                "show / path / reload / export / reset confirm：查看生效配置、路径、热重载、导出注释模板或重置 FUI 前端默认项。",
                "快捷子命令：theme、border-color、keys、title-model、vim、thoughts、math-syntax、math-size、checkpoints。"
            ],
            [
                "/settings",
                "/settings agent",
                "/settings render max",
                "/settings set border-color yellow",
                "/settings set session.workspace.locked true --project"
            ],
            Aliases: "/config",
            Shortcut: "Ctrl+Alt+S"),

        ["math-syntax"] = new(
            "切换行内与块级数学公式的默认解析语法（LaTeX 或 Typst）。",
            "/math-syntax [latex|typst]",
            [
                "不带参数：打开公式语法选择器。",
                "latex：按标准 LaTeX ($...$ / $$...$$ / \\(...\\) / \\[...\\]) 解析公式。",
                "typst：将 $...$ 与 ```math 代码块按 Typst 数学语法渲染。"
            ],
            ["/math-syntax", "/math-syntax latex", "/math-syntax typst"],
            Aliases: "/math"),

        ["math-size"] = new(
            "调节终端内渲染数学公式与 TikZ/Typst 图形的缩放倍率。",
            "/math-size [0.4..2.5|40%..250%|xs|sm|md|lg|xl|+|-|reset]",
            [
                "不带参数：打开公式字号档位选择器。",
                "数字或百分比：如 1.25 或 125%，范围 0.4–2.5（40%–250%）。",
                "预设档位：xs (0.7) / sm (0.85) / md (1.0) / lg (1.25) / xl (1.5)。",
                "+ / - / reset：步进放大、步进缩小或恢复默认倍率 1.0。"
            ],
            ["/math-size lg", "/math-size 120%", "/math-size +", "/math-size reset"],
            Aliases: "/math-scale"),

        ["extensions"] = new(
            "浏览、启用、停用、锁定或重扫已安装的 FuFuCode 扩展（按名称字母顺序平铺列表）。",
            "/extensions [关键词|enable|disable|lock|unlock|reset|retry|rescan|info] [id]",
            [
                "不带参数：直接打开按名称字母排序的「已安装的扩展」单列列表（无状态分组头）。",
                "快捷键：Space 启停（搜索框为空时）· Ctrl+L 锁定/解锁 · F5 重扫 · Enter 打开详情。",
                "enable/disable/lock/unlock/reset/retry <id>：直接执行对应生命周期操作。",
                "info <id>：查看单个扩展的详细信息、设置项与数据面板。",
                "rescan：重新扫描扩展目录（默认 <安装目录>/ext/<扩展目录>/manifest.json）。",
                "更多全局 MCP、技能、脚本与当前项目配置请在 /settings 扩展 中查看。"
            ],
            ["/extensions", "/extensions enable example.renderer", "/extensions rescan", "/ext info example.renderer"],
            Aliases: "/ext"),

        ["doctor"] = new(
            "运行终端能力与本地运行环境诊断报告。",
            "/doctor [terminal]",
            [
                "不带参数：检查终端协议、颜色深度、Sixel 图形握手、本机工具链（Typst/TeX/图表扩展）与会话宿主状态。",
                "terminal：聚焦输出当前终端的实时探针结果（键盘协议、鼠标、TrueColor、Sixel、超链接、通知）。"
            ],
            ["/doctor", "/doctor terminal"]),

        ["host"] = new(
            "查看 FumoHost 宿主权限状态（普通用户 / 管理员）并支持一键重启对齐当前终端权限。",
            "/host [status|restart [force]]",
            [
                "不带参数或 status：弹出宿主权限面板，对比当前终端权限与后台 FumoHost 权限、PID 与活跃回合数。",
                "restart：平滑重启 FumoHost，使新拉起的宿主继承当前终端权限（运行中有活跃回合时拒绝平滑重启）。",
                "restart force：强制重启 FumoHost（会中断所有正在运行的回合，随后所有打开的标签页自动重连）。",
                "提示：AI 工具执行继承 FumoHost 权限；输入框手敲 ! / !! 命令继承当前终端权限。"
            ],
            ["/host", "/host status", "/host restart", "/host restart force"],
            Tip: "当顶栏出现「⚠ 宿主普通权限」或「⚠ 宿主管理员」徽章时，直接鼠标点击即可打开本面板。"),

        ["update"] = new(
            "检查 GitHub 新版本、原地热切换安装目录，并在当前终端原地重附着到新版 FUI。",
            "/update [check|apply|relaunch] [--from <归档>] [--sha256 <hex>] [--component <all|fui|host|cli|app>] [--repo <owner/repo>] [--force]",
            [
                "不带参数：若磁盘上的 fui/current.txt 已经指向新版本，直接原地重附着切换；否则自动检查 GitHub Release、校验下载、热切换版本目录并原地重启 FUI。",
                "check：只检查当前构建渠道、已就绪热切换状态与远端最新版本，不做修改。",
                "relaunch：立即以当前项目与会话 ID 原地重附着到磁盘最新版 FUI（若后台连接 FumoHost，正在运行的回合不会中断）。",
                "--from <路径|URL>：从本地 zip / tar.gz 或指定地址原地热更新（支持本机离线测试）。"
            ],
            ["/update", "/update check", "/update relaunch", "/update --from out/FuFuCodeNative.zip"],
            Tip: "外部终端执行 fufucode update 或本机部署脚本更新 FUI 后，直接在已有 FUI 窗口输入 /update relaunch 即可无缝切到新版。"),

        ["new"] = new(
            "在当前项目目录开启一条全新的空白对话会话。",
            "/new",
            [
                "立即创建并切换到新会话，保留当前项目目录、模型与偏好设置。",
                "原会话记录自动保留在历史中，随时可用 /resume 恢复。"
            ],
            ["/new", "/clear"],
            Aliases: "/clear",
            Shortcut: "Ctrl+Alt+N"),

        ["team"] = new(
            "在工作区中央打开 Labmem 协作拓扑（同构复用顶栏与左右侧栏，收件箱与通知独立在右侧栏「收件箱」面板）。",
            "/team [summon 目标 | detach [团队ID] [成员ID]]",
            ["F6 随时在对话与拓扑间切换；Ctrl+F1 隐藏或恢复拓扑命令栏（支持置顶 / 置底并持久保存）。",
             "↑↓←→ 在 2D 拓扑中按行列移动节点焦点（→ 可自动展开折叠子团队），Shift+方向键或空白画布拖拽 2D 平移画布；触控板/滚轮支持上下与左右 2D 滑动（或 Alt+滚轮横向滑动）。",
             "[ / ] 或 Alt+←/→ 切换团队，Enter 打开/跟随成员浮动详情卡，Space 折叠或展开子团队，E/C 全部展开/收起。",
             "-/+ 缩放画布（50%–150%），0 适应视口，点击小地图定位，按住拖动预览节点；B 浮动查看统计与验收。",
             "I 或 Tab 打开右侧栏「收件箱」处理提问回复、权限审批、提案审批与冲突提示，并可一键回到拓扑高亮对应成员。",
             "N 调集，F 跟随，S 发送，T 插话，P 提交提案，G 放开/收紧权限，U 脱离为普通独立会话（不杀下属并向上改挂），K 退役，X 再按一次确认停止，R 刷新，F2 新对话。",
             "L 选择整队存活策略，A 接入当前普通会话，D 删除整队；高风险操作均需在浮动确认卡复核后按 Y 确认。",
             "Esc 按层级依次关闭：确认卡 → 存活选择 → 折叠菜单 → 统计卡 → 成员详情卡 → 返回对话。"],
            ["/team", "/team summon 检查本项目的测试覆盖", "/team detach"],
            Shortcut: "F6（切换拓扑）· Ctrl+F1（命令栏显隐）"),

        ["resume"] = new(
            "跨项目搜索并恢复历史会话。",
            "/resume [ID|all]",
            [
                "不带参数：优先列出当前项目，隐藏空会话、不可读记录及未直接对话过的团队成员，按标题、消息预览、路径或 ID 模糊搜索。",
                "all：也列出空会话、不可读记录与未直接对话过的团队成员；可在选择器中按 Tab 切换。",
                "ID：直接按会话 ID（或前缀）恢复目标会话。"
            ],
            ["/resume", "/resume all"],
            Shortcut: "Ctrl+Alt+O"),

        ["import"] = new(
            "扫描并导入外部 Agent 会话历史（Claude Code / Codex CLI / Kimi Code / FuFuCode 老会话）到当前 FuFuCode。",
            "/import [sources | claude | codex | kimicode | fufucode | --all | --from <路径> | --mode <standard|transcript-only> | --on-conflict <skip|update|duplicate>]",
            [
                "不带参数：打开交互式双栏会话导入面板，自动通过 FumoHost 扫描本机来源并在右侧懒加载对话预览。",
                "快捷键：Space 勾选/取消 · Tab 切换来源 · F2 切换当前项目/全部项目 · F3 切换保真模式 · F4 切换冲突策略 · F5 重扫 · Alt+A/F6 全选可导入 · F7 切换是否统一归入当前项目 · Enter 执行导入。",
                "sources：列出本机探测到的全部外部会话来源目录与估算会话数。",
                "--from <路径>：直接扫描指定外部会话文件或目录（支持 .jsonl / .jsonl.zst / .json / .zip）。",
                "导入完成后可在结果面板按 Enter 立即打开目标会话，外部源文件全程只读不改。"
            ],
            ["/import", "/import --all", "/import claude", "/import sources", "/import --from C:\\backup\\session.zip"],
            Tip: "也可在命令行使用 fufucode sessions import 执行批处理或 --dry-run 预演。"),

        ["fork"] = new(
            "从当前会话的某条历史消息分叉出一条新分支继续探索。",
            "/fork [节点]",
            [
                "不带参数：打开消息节点选择器，选定任意历史消息作为分叉起点。",
                "节点：按节点 ID 直接分叉。",
                "分叉后原分支保持不变，可随时用 /resume 在分支之间来回切换。"
            ],
            ["/fork"]),

        ["rename"] = new(
            "重命名当前会话标题，或让 AI 根据对话自动总结标题。",
            "/rename [名称|auto|manual]",
            [
                "不带参数：按当前设置的命名模式弹出操作菜单或重命名输入框。",
                "名称：直接把当前会话手动命名为指定标题（手动标题不会被自动命名覆盖）。",
                "auto / ai / 总结：立即调用标题模型总结当前对话并刷新会话标题与终端标题栏。",
                "manual：打开手动重命名输入框。"
            ],
            ["/rename", "/rename 重构附件卡片布局", "/rename auto"]),

        ["compact"] = new(
            "手动压缩当前会话的上下文历史，释放 token 窗口空间。",
            "/compact [force]",
            [
                "不带参数：将较早的对话轮次汇总为结构化上下文摘要，保留关键结论与计划快照。",
                "force：即使上下文占用尚未达到默认阈值，也强制执行一次压缩。"
            ],
            ["/compact", "/compact force"]),

        ["kernel"] = new(
            "热重载或回退底层 FUMO 内核运行代，无需关闭整个终端会话。",
            "/kernel [reload|rollback]",
            [
                "不带参数：查看当前内核代状态或弹出操作选项。",
                "reload：加载最新部署的 FUMO 内核版本并平滑接管会话。",
                "rollback：回退到上一个已验证可用的内核代。"
            ],
            ["/kernel", "/kernel reload", "/kernel rollback"]),

        ["model"] = new(
            "切换当前对话使用的模型，并支持同时指定或点选推理强度（Effort）。",
            "/model [模型 ID] [思考档位]",
            [
                "不带参数：打开模型选择器，支持模糊搜索模型名、查看上下文窗口与当前推理档位。",
                "在选择器内按 ← / → 或点击右侧 EFFORT 选项（含滚动页）可直接预览并切换推理档位；按 Enter 可进入 effort 列表用 ↑↓/←→ 选择。",
                "模型 ID：直接切换到指定模型；可追加第二个参数一次指定思考档位（支持英文与中文别名，如 persistent / 持续 / high / off）。"
            ],
            ["/model", "/model group/gpt-6.3-astra", "/model group/gpt-6.3-astra persistent"],
            Shortcut: "Ctrl+Alt+M"),

        ["connect"] = new(
            "向导式配置或切换模型 API 提供商、端点地址与凭据。",
            "/connect [magpie|preset|URL]",
            [
                "不带参数：打开提供商连接选择器，可选择内置预设、本地网关或自定义 OpenAI/Anthropic 兼容端点。",
                "magpie / preset / URL：快速跳转到对应提供商或直接输入接口基址。"
            ],
            ["/connect", "/connect https://api.openai.com/v1"]),

        ["thinking"] = new(
            "调整当前模型的思考 / 推理深度等级。",
            "/thinking [等级]",
            [
                "不带参数：打开当前模型支持的推理强度列表（如 off / low / medium / high / max）。",
                "等级：直接设置目标推理强度；可用等级取决于当前所选模型的能力声明。"
            ],
            ["/thinking", "/thinking high", "/thinking off"],
            Aliases: "/effort",
            Shortcut: "Alt+T"),

        ["capabilities"] = new(
            "查看当前会话能力目录，或跳转全局 MCP / 扩展静态配置。",
            "/capabilities [skills|mcp|关键词]",
            [
                "不带参数：打开会话能力总览，Tab 筛选来源，Shift+Tab 筛选类型。",
                "skills：查看本会话技能，按 Enter 插入 /skill:<名称>；动态条目可按 F2 管理。",
                "mcp：有会话 MCP 事实时展示会话视图并提供跳转「设置 › 扩展 › MCP 服务器（全局配置）」；无会话源时直接打开全局 MCP 配置。",
                "全局静态配置（已安装的扩展、MCP 服务器、技能、脚本与工具、当前项目配置）均在 /settings 扩展；也可直接用 /ext 打开扩展列表。",
                "关键词：按名称或描述筛选能力条目。"
            ],
            ["/capabilities", "/capabilities skills", "/capabilities mcp"]),

        ["mode"] = new(
            "切换当前会话的审批档位（实时生效，运行中可随时切）。",
            "/mode [manual|rules|auto|full|plan]",
            [
                "不带参数：打开审批档位选择器。",
                "四档审批：manual（人工确认）/ rules（规则放行）/ auto（自动审批）/ full（完全访问）。",
                "按 Shift+Tab 可在四档之间实时循环切换；只读规划用 /plan on|off 独立开关。"
            ],
            ["/mode", "/mode rules", "/mode full"],
            Shortcut: "Shift+Tab"),

        ["perms"] = new(
            "查看或主动调整当前会话的临时权限覆写（不修改全局磁盘）。",
            "/perms [list|unlock <键>|set <键> <值>|revoke <键>]",
            [
                "不带参数：打开当前会话权限面板，可一键本会话解锁锁定项、提升只读子成员权限或撤回已生效的本会话覆写。",
                "unlock <键>：仅在当前会话解锁指定锁定权限项。",
                "set <键> <值>：仅在当前会话覆写指定权限项的值。",
                "revoke <键>：撤回指定键的本会话覆写（不传键或传 all 时清空全部本会话覆写）。"
            ],
            ["/perms", "/perms unlock fumo.native-web-search", "/perms revoke all"],
            Aliases: "/perm、/permissions"),

        ["steer"] = new(
            "在模型运行回合或等待协作成员时实时插话，立即引导方向（等待协作时会自动把等待转入后台而不杀子成员）。",
            "/steer [文本]",
            [
                "运行中插话会在下一次工具调用边界立即注入正在进行的回合，无需等待整轮结束。",
                "若主代理正在阻塞等待其他协作成员（team wait），插话或直接发送会自动把该协作等待无损转入后台，子成员继续工作，主代理立刻执行人类新指令。",
                "运行中或等待协作时直接按插队快捷键（默认 Ctrl+Enter）可免输入 /steer 直接插话。"
            ],
            ["/steer 先别改测试文件，只修复 Layout"]),

        ["queue"] = new(
            "查看当前待发队列，或追加一条将在本轮/当前协作等待结束后自动发送的跟进消息。",
            "/queue [文本]",
            [
                "不带参数：查看当前待发队列中的消息列表。",
                "文本：把消息加入待发队列，等当前回合或协作等待回复汇总完成后按顺序自动发出；等待协作时入队不会打断子成员。",
                "快捷语法：在输入框以 -> 或 => 开头也可直接排队；按 Alt+↑ 可取回排队消息重新编辑。"
            ],
            ["/queue 完成后顺便跑一下 Release 回归测试"],
            Shortcut: "运行/等待中 Shift+Enter 加入 · Alt+↑ 取回"),

        ["bg"] = new(
            "将阻塞中的 Labmem 协作等待无损转入后台（不中止任何运行中的子成员），若未处于协作等待则打开后台作业面板。",
            "/bg",
            [
                "当主代理处于 team wait 等协作等待时，执行 /bg 或按 Ctrl+B 会把等待转入后台继续监听，主代理立即恢复空闲供人类继续交互。",
                "若此时已有排队中的人类消息，转入后台后会自动开始执行第一条排队消息。",
                "子成员的后续完成汇报仍会作为非阻塞投递送回主代理，不会丢失。",
                "当前没有可转入后台的协作等待时，打开后台 Shell 作业面板。"
            ],
            ["/bg"],
            Shortcut: "Ctrl+B（等待协作时）"),

        ["stop"] = new(
            "立即中断当前正在生成的回复或正在执行的工具回合。",
            "/stop",
            [
                "向运行中的模型流与工具调用发出取消信号，保留已生成的部分内容。",
                "输入框中的草稿内容不会被清空。"
            ],
            ["/stop"],
            Shortcut: "Esc 或 Ctrl+C（运行中）"),

        ["retry"] = new(
            "重新发送上一条用户消息，让模型重新生成本轮回复。",
            "/retry",
            [
                "在遇到网络中断、限流、临时报错或对上一轮结果不满意时使用。",
                "仅在会话空闲时执行，自动复用上一条用户输入上下文。"
            ],
            ["/retry"]),

        ["jobs"] = new(
            "查看当前会话中正在运行的后台 Shell 命令。",
            "/jobs [命令 ID]",
            [
                "输入关键词搜索，按 Enter 查看命令详情与已运行时间。",
                "当当前会话没有阻塞中的 Labmem 协作等待时，执行 /bg 也会直接打开本后台作业面板。"
            ],
            ["/jobs", "/jobs bg-1"]),

        ["plan"] = new(
            "切换当前会话的只读规划模式，或控制待办清单底栏显示状态。",
            "/plan [on|off|toggle|expand|collapse|hide|show]",
            [
                "on / off / toggle：独立开关只读规划模式（不覆盖当前审批档位，实时生效）。",
                "不带参数：打开计划步骤列表。",
                "expand / collapse / show / hide：控制输入框上方的待办底栏。"
            ],
            ["/plan on", "/plan off", "/plan expand", "/plan hide"],
            Shortcut: "Ctrl+Alt+P"),

        ["context"] = new(
            "检查当前会话的上下文 token 统计、缓存命中、已附加文件，或导出完整对话。",
            "/context [export [文件]|usage|stats|info]",
            [
                "不带参数 / info：打开上下文工作台，查看 token 占用、缓存命中率与全部附件。",
                "usage / stats：快速查看本会话的 token 与轮次统计。",
                "export [文件]：将当前会话导出为可读 Markdown 文件（省略文件名时自动生成路径）。"
            ],
            ["/context", "/context stats", "/context export notes.md"]),

        ["attach"] = new(
            "浏览并附加项目文件或图片到下一条消息，也可预览或移除现有附件。",
            "/attach [路径|preview [路径]|detach [路径]]",
            [
                "不带参数：打开项目文件浏览器（支持模糊搜索与目录钻入）。",
                "路径：直接附加指定文件、图片或目录切片（支持 :起始行-结束行）。",
                "preview [路径]：预览已附加文件内容或图片。",
                "detach [路径]：移除指定附件（不带路径时打开移除选择列表；也可直接点击卡片右上角 ×）。"
            ],
            ["/attach", "/attach src/Program.cs:1-50", "/attach detach"],
            Tip: "在输入框中直接输入 @ 也可快速触发文件附加补全。"),

        ["paste"] = new(
            "读取系统剪贴板中的图片并作为附件添加到当前消息。",
            "/paste",
            [
                "自动识别 Windows 剪贴板中的 PNG / DIB 位图并转为高质量 PNG 附件。",
                "在输入框中直接按 Alt+V 可立即粘贴图片；若在 Windows Terminal 中 Ctrl+V 被终端快捷键拦截，请使用 Alt+V 或 /paste（或在 WT 设置中取消 ctrl+v 的 Terminal.PasteFromClipboard 绑定）。"
            ],
            ["/paste"],
            Shortcut: "Alt+V（或在非拦截终端按 Ctrl+V）"),

        ["diff"] = new(
            "查看当前 Git 工作区的变更文件列表与详细代码差异。",
            "/diff [路径|review]",
            [
                "不带参数：打开工作区 Git 变更文件选择器，在右侧查看带语法高亮的差异内容。",
                "路径：直接查看指定文件或子目录的 Git diff。",
                "review：将工作区变更汇总整理为代码审查上下文视图。"
            ],
            ["/diff", "/diff src/FuFuCode.Fui", "/diff review"]),

        ["transcript"] = new(
            "打开全文对话浏览器，按关键词或角色快速搜索并跳转到历史消息。",
            "/transcript [关键词]",
            [
                "不带参数：列出当前会话的所有消息条目，右侧显示完整正文。",
                "关键词：打开时自动按关键词过滤消息（支持搜索正文、工具输出与错误信息）。",
                "在浏览器中按 Tab / Shift+Tab 可在 全部 / 用户 / 助手 / 工具 / 错误 角色之间循环过滤，按 Enter 立即定位到对话对应位置。"
            ],
            ["/transcript", "/transcript NullReference"],
            Shortcut: "Ctrl+F"),

        ["copy"] = new(
            "打开复制选择器，一键复制历史消息、代码块或对话中的链接。",
            "/copy",
            [
                "自动索引当前对话中的所有消息正文、围栏代码块与 URL 链接。",
                "支持按内容模糊搜索，按 Enter 立即写入系统剪贴板（并兼容 OSC 52 终端复制）。"
            ],
            ["/copy"],
            Tip: "也可直接用鼠标在对话区拖选文字，再按 Ctrl+Shift+C 或右键复制。"),

        ["tools"] = new(
            "切换对话中工具调用卡片的默认展开粒度。",
            "/tools [collapsed|compact|detailed]",
            [
                "不带参数：在折叠与展开之间快速切换。",
                "collapsed：仅保留工具名称、状态与耗时摘要，阅读最清爽。",
                "compact：显示精简预览片段，兼顾信息量与屏幕空间。",
                "detailed：完整展开工具参数、输出与嵌入图片。"
            ],
            ["/tools", "/tools compact", "/tools detailed"],
            Shortcut: "Alt+H（紧凑视图）· Ctrl+O（详细视图）"),

        ["history"] = new(
            "搜索并找回跨会话保存的历史输入草稿（含折叠粘贴与附件结构）。",
            "/history [关键词]",
            [
                "不带参数：按最近使用顺序浏览历史输入，支持模糊搜索。",
                "关键词：打开时直接按关键词过滤历史记录。",
                "选中按 Enter 会将原草稿回填到输入框中继续编辑。"
            ],
            ["/history", "/history deploy"],
            Shortcut: "Ctrl+R")
    };

    internal static FuiChoice BuildSlashChoice(FuiCommand command) =>
        new(
            command.Id,
            "/" + command.Id + "  " + command.Label,
            BuildDetail(command),
            SearchText: BuildSearchText(command));

    internal static string BuildDetail(FuiCommand command)
    {
        var sb = new StringBuilder(384);
        if (Docs.TryGetValue(command.Id, out var doc))
        {
            sb.AppendLine("简介");
            sb.AppendLine(doc.Summary);
            sb.AppendLine();
            sb.AppendLine("用法");
            sb.AppendLine(doc.Usage);
            if (doc.Details.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("详细说明");
                foreach (var line in doc.Details)
                    sb.Append("· ").AppendLine(line);
            }
            if (doc.Examples.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("示例");
                foreach (var ex in doc.Examples)
                    sb.Append("  ").AppendLine(ex);
            }
            sb.AppendLine();
            sb.AppendLine("信息与提示");
            sb.Append("分类：").Append(command.Group);
            if (!string.IsNullOrEmpty(doc.Aliases))
                sb.Append(" · 别名：").Append(doc.Aliases);
            sb.AppendLine();
            if (!string.IsNullOrEmpty(doc.Shortcut))
                sb.Append("快捷键：").AppendLine(doc.Shortcut);
            if (!string.IsNullOrEmpty(doc.Tip))
                sb.Append("提示：").AppendLine(doc.Tip);
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine("简介");
        sb.AppendLine(command.Label);
        sb.AppendLine();
        sb.AppendLine("用法");
        sb.Append('/').Append(command.Id);
        if (command.Argument.Length > 0) sb.Append(' ').Append(command.Argument);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("信息与提示");
        sb.Append("分类：").Append(command.Group);
        return sb.ToString().TrimEnd();
    }

    private static string BuildSearchText(FuiCommand command)
    {
        if (!Docs.TryGetValue(command.Id, out var doc))
            return $"{command.Id} {command.Label} {command.Group} {command.Argument}";
        return $"{command.Id} {command.Label} {command.Group} {doc.Summary} {doc.Aliases ?? ""} {command.Argument}";
    }
}
