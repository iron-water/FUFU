namespace FuFuCode.Core.Hosting;

/// <summary>Local FumoHost v3 request. The daemon maps actions to its paired phone connection.</summary>
public static class MobilePeerProtocol
{
    public const string Operation = "browserRelay.mobilePeer";
}

public sealed record MobilePeerRequest(string Action, string? DeviceId = null, string? PhoneHostId = null,
    string? SessionId = null, string? Text = null, string? ProjectPath = null, long? ConfirmForkCursor = null,
    long After = 0)
{
    public void Validate()
    {
        static bool ValidId(string? id) => id is { Length: > 0 and <= 128 } && id is not ("." or "..") &&
            id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

        if (Action is not ("list" or "overview" or "sessions" or "snapshot" or "send" or "stop" or
            "status" or "pull" or "read" or "fork")) throw new ArgumentException("未知的手机操作。");
        if (Action == "list" ? DeviceId != null || PhoneHostId != null : !ValidId(DeviceId) || !ValidId(PhoneHostId))
            throw new ArgumentException("请指定配对设备 ID 和手机宿主 ID。");
        if (Action is "list" or "overview" or "sessions" ? SessionId != null : !ValidId(SessionId))
            throw new ArgumentException("手机会话 ID 缺失或无效。");
        if (Action == "send" ? string.IsNullOrWhiteSpace(Text) : Text != null)
            throw new ArgumentException("只有 send 可携带非空消息正文。");
        if (After < 0 || (Action != "read" && After != 0)) throw new ArgumentException("镜像读取游标无效。");
        if (Action == "fork"
            ? string.IsNullOrWhiteSpace(ProjectPath) || !Path.IsPathFullyQualified(ProjectPath) || ConfirmForkCursor is not > 0
            : ProjectPath != null || ConfirmForkCursor != null)
            throw new ArgumentException("Fork 需要显式指定本机项目并确认已查看的镜像游标。");
    }
}
