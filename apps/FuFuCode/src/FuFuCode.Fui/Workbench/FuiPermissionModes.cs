using Fumo.Kernel;

namespace FuFuCode.Fui;

internal static class FuiPermissionModes
{
    internal const string RequestEdit = "manual";
    internal const string Rules = "rules";
    internal const string AutoApprove = "auto";
    internal const string FullAccess = "full";
    internal const string Plan = "plan";

    internal static readonly string[] Cycle = [RequestEdit, Rules, AutoApprove, FullAccess];

    internal static string Next(string? current)
    {
        var index = Array.FindIndex(Cycle, mode => string.Equals(mode, current, StringComparison.OrdinalIgnoreCase));
        return Cycle[(index + 1 + Cycle.Length) % Cycle.Length];
    }

    internal static string FromApprovalLevel(ApprovalLevel level) => level switch
    {
        ApprovalLevel.Full => FullAccess,
        ApprovalLevel.Automatic => AutoApprove,
        ApprovalLevel.Rules => Rules,
        _ => RequestEdit
    };

    internal static string Label(string? mode) => mode?.ToLowerInvariant() switch
    {
        RequestEdit => "人工确认",
        Rules => "规则放行",
        AutoApprove => "自动审批",
        FullAccess => "完全访问",
        Plan => "只读规划",
        { Length: > 0 } value => value,
        _ => "未知"
    };
}
