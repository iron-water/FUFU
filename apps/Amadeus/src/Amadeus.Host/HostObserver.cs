using Amadeus.Mind;
using Amadeus.Telegram;

namespace Amadeus.Host;

/// <summary>
/// 控制台旁观窗口：显示她的内心、浮现了什么、什么时候换代、用了多少 token 与运行提示。
/// 这些内容绝不发到 Telegram，且所有输出都经过令牌/敏感路径脱敏。
/// </summary>
public sealed class HostObserver
{
    private readonly Action<string> _writeLine;
    private readonly Lock _gate = new();

    public HostObserver(Action<string>? writeLine = null)
    {
        _writeLine = writeLine ?? Console.WriteLine;
    }

    public void Info(string message) => Emit("INFO", message);
    public void Warn(string message) => Emit("WARN", message);
    public void Error(string message, Exception? ex = null)
    {
        var text = ex is null
            ? message
            : $"{message} ({ex.GetType().Name}: {TelegramRedactor.Shared.Redact(ex.Message)})";
        Emit("ERROR", text);
    }

    public void LogTurn(MindTurnResult result, long dailyTokensUsed, long dailyTokenLimit)
    {
        var lines = new List<string>
        {
            $"--- 回合 {result.TurnId[..Math.Min(8, result.TurnId.Length)]} · 第 {result.Generation} 代 ---",
        };
        if (result.SurfacedMemory is { } surfaced)
            lines.Add($"[浮现] {surfaced.FormatAsSurfacing(DateTimeOffset.Now)}");
        if (!string.IsNullOrWhiteSpace(result.InnerThought))
            lines.Add($"[内心] {result.InnerThought}");
        foreach (var seg in result.SpokenSegments)
            lines.Add($"[说出 -> {seg.Place.Name}] {seg.Text}");
        if (result.IsSilent && result.Error is null)
            lines.Add("[沉默]");
        if (result.Error is not null)
            lines.Add($"[错误] {TelegramRedactor.Shared.Redact(result.Error)}");
        if (result.Usage is { } u)
        {
            var limitPart = dailyTokenLimit > 0 ? $" / 今日 {dailyTokensUsed}/{dailyTokenLimit}" : $" / 今日 {dailyTokensUsed}";
            lines.Add($"[Token] 输入 {u.InputTokens} · 输出 {u.OutputTokens}{limitPart}");
        }

        lock (_gate)
        {
            foreach (var line in lines)
                _writeLine(TelegramRedactor.Shared.Redact(line));
        }
    }

    public void LogGenerationSwitch(long fromGen, long toGen, string reason) =>
        Emit("GEN", $"换代：{fromGen} -> {toGen}（原因：{reason}）");

    private void Emit(string tag, string message)
    {
        var safe = TelegramRedactor.Shared.Redact(message);
        lock (_gate) _writeLine($"[{tag}] {safe}");
    }
}
