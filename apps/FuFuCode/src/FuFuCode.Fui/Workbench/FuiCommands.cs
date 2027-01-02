namespace FuFuCode.Fui;

internal enum CommandKind { Local, Session, Files }
internal sealed record FuiCommand(string Id, string Label, string Group, CommandKind Kind = CommandKind.Local,
    string Argument = "", bool Picker = false, bool NeedsText = false);

// Help, the searchable palette, slash completion and execution use the same registrations.
internal static class FuiCommands
{
    public static readonly FuiCommand[] All =
    [
        // 核心与界面（5）
        new("commands", "命令面板", "核心与界面"),
        new("help", "按键与命令", "核心与界面"),
        new("tab", "标签页", "核心与界面", Argument: "[clone|new|close|next|prev|1..9|ID]", Picker: true),
        new("panel", "左右侧栏与布局", "核心与界面", Argument: "[l|r] [toggle|focus|zoom|timeline|layout|名称]"),
        new("quit", "退出 FUI", "核心与界面"),
        // 系统与设置（7）
        new("settings", "设置与配置", "系统与设置", Argument: "[分类|关键词|render [max|balanced|minimal]|show|path|set <键> <值>|reload|export|reset [confirm]|theme [值]|border-color [值]|keys|title-model [值]|vim|thoughts|math-syntax [值]|math-size [值]]"),
        new("math-syntax", "切换公式语法 (LaTeX / Typst)", "系统与设置", Argument: "[latex|typst]", Picker: true),
        new("math-size", "调节公式渲染大小", "系统与设置", Argument: "[0.4..2.5|40%..250%|xs|sm|md|lg|xl|+|-|reset]", Picker: true),
        new("extensions", "扩展总览", "系统与设置", Argument: "[关键词|enable|disable|lock|unlock|reset|retry|rescan|info] [id]", Picker: true),
        new("doctor", "终端与系统诊断", "系统与设置", Argument: "[terminal]"),
        new("host", "FumoHost 宿主权限与重启", "系统与设置", Argument: "[status|restart [force]]"),
        new("update", "检查更新并热切换 FUI", "系统与设置", Argument: "[check|apply|relaunch|--from <归档>]"),
        // 会话与内核
        new("team", "Labmem 协作拓扑与收件箱", "会话与内核", CommandKind.Session, "[summon 目标|detach [团队ID] [成员ID]]"),
        new("new", "新建会话", "会话与内核", CommandKind.Session),
        new("resume", "恢复会话", "会话与内核", CommandKind.Session, "[ID|all]", Picker: true),
        new("import", "导入外部会话（Claude / Codex / Kimi / FuFu 老会话）", "会话与内核", CommandKind.Local, "[sources|claude|codex|kimicode|fufucode|--all|--from <路径>]", Picker: true),
        new("fork", "从历史消息分叉", "会话与内核", CommandKind.Session, "[节点]", Picker: true),
        new("rename", "重命名会话（按命名模式执行，或 /rename <名称> / /rename auto）", "会话与内核", CommandKind.Session, "[名称|auto|manual]"),
        new("dir", "管理会话绑定目录（热切换主目录 / 跨项目交接 / 附加目录）", "会话与内核", CommandKind.Local, "[switch [--keep-old] [--trust] <路径或别名>|handover [--goal 目标] <路径或别名>|add [--ro|--rw] [--alias 名] <路径>|rm <路径或别名>|toggle <路径或别名>|clear]", Picker: true),
        new("handover", "跨项目留档交接（原会话留原项目不动，仅交接思维上下文）", "会话与内核", CommandKind.Local, "[--target <会话ID>] [--name <名称>] [--goal <目标>] [--stay] [--trust] <目标目录路径或别名>"),
        new("projects", "查看已登记项目与无损重定位项目路径", "工作流、项目与阅读", Argument: "[list|missing|relocate <旧路径或ID> <新路径> [--merge] [--dry-run]]"),
        new("compact", "压缩会话上下文", "会话与内核", CommandKind.Session, "[force]"),
        new("kernel", "热重载或回退内核代", "会话与内核", CommandKind.Session, "[reload|rollback]"),
        // 模型与能力（4）
        new("model", "切换模型", "模型与能力", CommandKind.Session, "[模型 ID] [思考档位]", Picker: true),
        new("connect", "连接模型提供商", "模型与能力", Argument: "[magpie|preset|URL]", Picker: true),
        new("thinking", "思考等级", "模型与能力", CommandKind.Session, "[等级]", Picker: true),
        new("capabilities", "能力、技能与 MCP 目录", "模型与能力", Argument: "[skills|mcp|关键词]"),
        // 回合与作业（8）
        new("mode", "执行模式", "回合与作业", CommandKind.Session, "[manual|rules|auto|full|plan]", Picker: true),
        new("perms", "当前会话权限（临时解锁/提权/撤回）", "回合与作业", CommandKind.Session, "[list|unlock|set|revoke]", Picker: true),
        new("steer", "向运行中的回合插话", "回合与作业", CommandKind.Session, "[文本]"),
        new("queue", "查看或追加跟进消息", "回合与作业", CommandKind.Session, "[文本]"),
        new("stop", "停止回合", "回合与作业"),
        new("bg", "将协作等待转入后台或查看后台作业", "回合与作业"),
        new("retry", "重发上一条用户消息", "回合与作业"),
        new("jobs", "后台命令", "回合与作业", Argument: "[命令 ID]"),
        // 工作流、项目与阅读（9）
        new("plan", "只读规划模式与待办底栏", "工作流、项目与阅读", Argument: "[on|off|toggle|expand|collapse|hide|show]"),
        new("context", "上下文、统计与导出", "工作流、项目与阅读", Argument: "[export [文件]|usage|stats|info]"),
        new("attach", "附加文件与预览移除", "工作流、项目与阅读", CommandKind.Files, "[路径|preview [路径]|detach [路径]]", Picker: true),
        new("paste", "粘贴剪贴板图片", "工作流、项目与阅读", CommandKind.Files),
        new("diff", "工作区与文件 Git 差异", "工作流、项目与阅读", CommandKind.Files, "[路径|review]", Picker: true),
        new("transcript", "对话浏览与搜索", "工作流、项目与阅读", Argument: "[关键词]"),
        new("copy", "复制消息、代码与链接", "工作流、项目与阅读"),
        new("tools", "工具卡片显示模式", "工作流、项目与阅读", Argument: "[collapsed|compact|detailed]"),
        new("history", "找回输入历史", "工作流、项目与阅读", Argument: "[关键词]", Picker: true)
    ];
    private static readonly Dictionary<string, FuiCommand> Index = All.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["clear"] = "new",
        ["effort"] = "thinking",
        ["ext"] = "extensions",
        ["config"] = "settings",
        ["math"] = "math-syntax",
        ["math-scale"] = "math-size",
        ["tabs"] = "tab",
        ["add-dir"] = "dir",
        ["dirs"] = "dir",
        ["project"] = "projects",
        ["perm"] = "perms",
        ["permissions"] = "perms",
        ["exit"] = "quit",
        ["q"] = "quit"
    };

    public static FuiCommand? Get(string id)
    {
        if (Aliases.TryGetValue(id, out var canonical)) id = canonical;
        return Index.GetValueOrDefault(id);
    }

    public static FuiChoice Choice(FuiCommand c) => new(c.Id, "/" + c.Id, c.Label + " · " + c.Group);
    public static string Help => HelpFor(FuiSettings.Default);
    public static string HelpFor(FuiSettings settings) =>
        TuiController.KeyHelpFor(settings) + "\n\n快捷键\n" + FuiKeyBindingCatalog.Help(settings) +
        "\n\n设置\n" + FuiSettingCatalog.Help(settings) + "\n\n命令\n" +
        string.Join("\n", All.GroupBy(c => c.Group)
            .Select(g => g.Key + "  " + string.Join("  ", g.Select(c =>
                "/" + c.Id + (c.Argument == "" ? "" : " " + c.Argument)))));
}
