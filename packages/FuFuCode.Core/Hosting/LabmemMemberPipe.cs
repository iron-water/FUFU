using Fumo.Kernel;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FuFuCode.Core.Hosting;

/// <summary>成员作用域 MCP → FumoHost 的本机命名管道请求（仅 CurrentUserOnly，零开放 TCP 端口）。</summary>
public sealed record LabmemMemberPipeRequest(string Token, string Tool, TeamCommand Command);

public sealed record LabmemMemberPipeResponse(bool Ok, TeamResult? Result = null, string? Error = null);

public static class LabmemMemberPipe
{
    public const string PipeEnvVar = "FUFUCODE_LABMEM_PIPE";
    public const string TokenEnvVar = "FUFUCODE_LABMEM_TOKEN";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<Fumo.Kernel.MemberSchemaMode>() },
    };

    public static async Task<TeamResult> InvokeAsync(
        string pipeName,
        string token,
        string tool,
        TeamCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(tool);
        ArgumentNullException.ThrowIfNull(command);

        await using var pipe = new NamedPipeClientStream(
            ".",
            pipeName,
            PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(5000, cancellationToken).ConfigureAwait(false);

        var utf8 = new UTF8Encoding(false);
        using var writer = new StreamWriter(pipe, utf8, bufferSize: 4096, leaveOpen: true) { AutoFlush = false };
        using var reader = new StreamReader(pipe, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        var requestJson = JsonSerializer.Serialize(new LabmemMemberPipeRequest(token, tool, command), Json);
        await writer.WriteLineAsync(requestJson.AsMemory(), cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

        var responseLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(responseLine))
            throw new IOException("Labmem 成员通道已关闭。");
        var response = JsonSerializer.Deserialize<LabmemMemberPipeResponse>(responseLine, Json)
            ?? throw new InvalidDataException("Labmem 成员通道返回无效响应。");
        if (!response.Ok || response.Result is null)
            throw new InvalidOperationException(response.Error ?? "Labmem 成员操作被拒绝。");
        return response.Result;
    }
}
