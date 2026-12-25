using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using FuFuCode.Core;
using FuFuCode.Core.Hosting;

namespace FuFuCode.Cli;

internal static class CliMobilePeerCommands
{
    // Keep Chinese readable, but never print untrusted control characters, bidi overrides or raw OSC/CSI.
    private static readonly JsonSerializerOptions Display = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.BasicLatin, UnicodeRanges.CjkUnifiedIdeographs,
            UnicodeRanges.CjkSymbolsandPunctuation, UnicodeRanges.HalfwidthandFullwidthForms),
        WriteIndented = true
    };

    internal static MobilePeerRequest Parse(CliOptions options)
    {
        static long Cursor(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : throw new ArgumentException("游标必须是非负整数。");
        if (options.SessionId != null || options.Continue || options.NewSession)
            throw new ArgumentException("请按顺序提供设备 ID、宿主 ID 和手机会话 ID。");
        MobilePeerRequest request = options.Arguments switch
        {
            ["mobile", "list"] => new("list"),
            ["mobile", var op, var device, var host] when op is "overview" or "sessions" => new(op, device, host),
            ["mobile", var op, var device, var host, var session] when op is "snapshot" or "stop" or "status" or "pull" or "read"
                => new(op, device, host, session),
            ["mobile", "send", var device, var host, var session, var text] => new("send", device, host, session, Text: text),
            ["mobile", "read", var device, var host, var session, "--after", var after]
                => new("read", device, host, session, After: Cursor(after)),
            ["mobile", "fork", var device, var host, var session, "--confirm-fork", var cursor] when options.ProjectSpecified
                => new("fork", device, host, session, ProjectPath: options.ProjectPath, ConfirmForkCursor: Cursor(cursor)),
            ["mobile", "fork", ..] => throw new ArgumentException("请先 read 核对镜像，然后传入 --project <本机路径> --confirm-fork <cursor>。"),
            _ => throw new ArgumentException("手机操作或参数无效，请参阅 fufucode browser-relay --help。")
        };
        request.Validate();
        return request;
    }

    internal static string Format(JsonElement value, bool json) =>
        JsonSerializer.Serialize(value, json ? JsonSerializerOptions.Default : Display);

    internal static async Task<int> RunAsync(AppDataLayout layout, CliOptions options, TextWriter output, CancellationToken ct)
    {
        var request = Parse(options);
        try
        {
            await using var client = await FumoHostClient.ConnectAsync(layout, "cli", ct);
            var result = await client.RequestAsync<JsonElement>(MobilePeerProtocol.Operation, request, ct);
            await output.WriteLineAsync(Format(result, options.Json));
            return request.Action == "status" && (!result.TryGetProperty("success", out var success) ||
                success.ValueKind != JsonValueKind.True) ? 1 : 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Daemon errors can include remote input. Main prints exception messages verbatim.
            throw new InvalidOperationException(JsonSerializer.Serialize(ex.Message, Display), ex);
        }
    }
}
