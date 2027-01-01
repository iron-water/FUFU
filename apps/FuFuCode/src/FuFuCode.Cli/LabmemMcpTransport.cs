using System.Text.Json;

namespace FuFuCode.Cli;

/// <summary>
/// Labmem 外部操作者与成员作用域共用的极简 JSON-RPC 2.0 stdio 传输循环（单一事实源，消除双服务端重复）。
/// </summary>
internal static class LabmemMcpTransport
{
    public const string ProtocolVersion = "2025-06-18";

    internal sealed record ToolCallResult(string Text, bool IsError = false);

    internal static async Task RunAsync(
        TextReader input,
        TextWriter output,
        string serverName,
        string serverVersion,
        object[] tools,
        Func<string, JsonElement, CancellationToken, Task<(int? RpcErrorCode, string? RpcErrorMessage, ToolCallResult? Result)>> handleToolCall,
        CancellationToken ct)
    {
        while (await input.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var response = await HandleAsync(line).ConfigureAwait(false);
            if (response is null) continue;
            await output.WriteLineAsync(JsonSerializer.Serialize(response, CliTeamCommands.Wire).AsMemory(), ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }

        async Task<object?> HandleAsync(string line)
        {
            JsonElement? id = null;
            object Error(int code, string message) => new { jsonrpc = "2.0", id, error = new { code, message } };
            object Result(object result) => new { jsonrpc = "2.0", id, result };

            JsonElement root;
            try { root = JsonSerializer.Deserialize<JsonElement>(line, CliTeamCommands.Wire); }
            catch (JsonException) { return Error(-32700, "Invalid JSON"); }
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("jsonrpc", out var version) || version.ToString() != "2.0" ||
                !root.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
                return Error(-32600, "Invalid request");
            if (!root.TryGetProperty("id", out var requestId)) return null;
            if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return Error(-32600, "Invalid ID");
            id = requestId;

            switch (method.GetString())
            {
                case "ping":
                    return Result(new { });
                case "initialize":
                    return Result(new
                    {
                        protocolVersion = ProtocolVersion,
                        capabilities = new { tools = new { } },
                        serverInfo = new { name = serverName, version = serverVersion }
                    });
                case "tools/list":
                    return Result(new { tools });
                case "tools/call":
                    break;
                default:
                    return Error(-32601, "Unknown method");
            }

            if (!root.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object ||
                !p.TryGetProperty("name", out var nameProp) || nameProp.ValueKind != JsonValueKind.String ||
                !p.TryGetProperty("arguments", out var argsEl) || argsEl.ValueKind != JsonValueKind.Object)
                return Error(-32602, "Expected tool name and arguments object");

            var (errCode, errMsg, callResult) = await handleToolCall(nameProp.GetString()!, argsEl, ct).ConfigureAwait(false);
            if (errCode is { } code)
                return Error(code, errMsg ?? "Invalid parameters");
            var payload = callResult ?? new ToolCallResult(string.Empty);
            return Result(new
            {
                content = new[] { new { type = "text", text = payload.Text } },
                isError = payload.IsError
            });
        }
    }
}
