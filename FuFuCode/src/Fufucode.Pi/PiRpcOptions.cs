namespace Fufucode.Pi;

public sealed record PiRpcOptions(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    int MaxRecordBytes = 8 * 1024 * 1024,
    int EventCapacity = 1024,
    TimeSpan? StartupTimeout = null,
    TimeSpan? ShutdownTimeout = null);
