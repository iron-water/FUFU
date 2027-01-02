using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fumo;

/// <summary>
/// Host-owned command target selection. The default is the existing native host path.
/// A trusted host explicitly pins <c>chrix-linux</c> in <c>&lt;dataRoot&gt;/chrix-task-exec.json</c>;
/// every request routed to that target goes to Chrix task-v1 <c>task.exec</c> and any failure is
/// returned without falling back to the host. The model/tool arguments cannot choose the target.
/// </summary>
public sealed record CommandTargetRoute
{
    public const string HostRuntime = "host";
    public const string ChrixLinuxRuntime = "chrix-linux";
    public const string ConfigFileName = "chrix-task-exec.json";
    public const int ConfigVersion = 1;
    public const int MaxTaskExecTimeoutSeconds = 240;
    public const int MaxInputFiles = 512;
    public const int MaxInputBytes = 160 * 1024;
    private const int MaxConfigBytes = 64 * 1024;
    private const int MaxContractBytes = 1024 * 1024;
    private const int MaxCliStdoutChars = 2 * 1024 * 1024;
    private const int MaxCliStderrChars = 64 * 1024;

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        MaxDepth = 16,
    };

    private static readonly JsonSerializerOptions StrictJson = new()
    {
        AllowDuplicateProperties = false,
        MaxDepth = 24,
    };

    private static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", ".fumo", ".vs", ".idea", ".ssh", ".aws", ".gnupg", ".kube", ".docker", ".azure",
        ".password-store", "bin", "obj", "node_modules", "__pycache__", ".gradle", ".next", "target",
    };

    private static readonly HashSet<string> TopLevelExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "tmp", "temp", "cache", ".cache",
    };

    private static readonly HashSet<string> CredentialNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git-credentials", ".netrc", ".npmrc", ".pypirc", ".pgpass", ".boto",
        "credentials", "credentials.json", "auth.json", "kubeconfig",
        "id_rsa", "id_dsa", "id_ecdsa", "id_ed25519", "id_ecdsa_sk", "id_ed25519_sk",
        "secrets.json", "secret.json", "token", "token.json", "access_token", "service-account.json",
    };

    private static readonly HashSet<string> CredentialExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pem", ".key", ".p12", ".pfx", ".jks", ".keystore", ".ppk", ".kdbx",
    };

    private static readonly HashSet<string> BusinessDataExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sqlite", ".sqlite3", ".sqlite-wal", ".sqlite-shm", ".db", ".db3", ".mdb", ".accdb",
        ".dump", ".rdb", ".aof", ".mdf", ".ldf",
    };

    private static readonly HashSet<string> TemporaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log", ".tmp", ".swp", ".swo",
    };

    public string Runtime { get; init; } = HostRuntime;
    public string? CliPath { get; init; }
    public string? ContractPath { get; init; }
    public string[]? Inputs { get; init; }
    public string? ConfigurationError { get; init; }

    [JsonIgnore] public bool IsHost => Runtime == HostRuntime;
    [JsonIgnore] public bool IsChrixLinux => Runtime == ChrixLinuxRuntime;
    [JsonIgnore] public bool IsValid => ConfigurationError is null;

    public static CommandTargetRoute Host { get; } = new();

    private sealed record ConfigDocument(
        int Version, string? Runtime, string? Cli, string? Contract, string[]? Inputs, bool? AllowHostFallback);

    private sealed record ContractInfo(string[] Argv, string AuthEnv, int MaxBytes);

    private static CommandTargetRoute Invalid(string error) =>
        new() { Runtime = ChrixLinuxRuntime, ConfigurationError = error };

    /// <summary>
    /// Reads the operator-owned target configuration from the host data directory. Missing file means
    /// the existing host target. A present but invalid file fails closed instead of silently using host.
    /// </summary>
    public static CommandTargetRoute Load(string? dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot)) return Host;
        string fullRoot;
        try { fullRoot = Path.GetFullPath(dataRoot); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        { return Invalid("data root is invalid"); }
        string path = Path.Combine(fullRoot, ConfigFileName);
        try
        {
            try
            {
                if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    return Invalid("target must be a regular file");
            }
            catch (FileNotFoundException) { return Host; }
            catch (DirectoryNotFoundException) { return Host; }
            var info = new FileInfo(path);
            if (info.Length is <= 0 or > MaxConfigBytes) return Invalid("configuration file size is invalid");
            byte[] bytes = File.ReadAllBytes(path);
            var doc = JsonSerializer.Deserialize<ConfigDocument>(bytes, Json)
                ?? throw new JsonException("missing configuration");
            if (doc.Version != ConfigVersion) return Invalid("unsupported configuration version");
            if (doc.AllowHostFallback == true) return Invalid("host fallback is forbidden");
            if (doc.Runtime == HostRuntime)
            {
                if (doc.Cli is not null || doc.Contract is not null || doc.Inputs is not null)
                    return Invalid("host configuration must not include Chrix fields");
                return Host;
            }
            if (doc.Runtime != ChrixLinuxRuntime) return Invalid("unsupported runtime target");
            if (!TryAbsolutePath(doc.Cli, out string cli)) return Invalid("cli must be a fully qualified path");
            if (!TryAbsolutePath(doc.Contract, out string contract)) return Invalid("contract must be a fully qualified path");
            string[]? inputs = null;
            if (doc.Inputs is { } declared)
            {
                if (declared.Length > MaxInputFiles) return Invalid("configured inputs exceed the file limit");
                var normalized = new SortedSet<string>(StringComparer.Ordinal);
                foreach (string raw in declared)
                {
                    if (!TryNormalizeInputPath(raw, out string canonical) || canonical != raw || IsSkippedPath(canonical))
                        return Invalid("configured input path is not a canonical safe relative path");
                    normalized.Add(canonical);
                }
                inputs = normalized.ToArray();
            }
            return new CommandTargetRoute { Runtime = ChrixLinuxRuntime, CliPath = cli, ContractPath = contract, Inputs = inputs };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or
            ArgumentException or NotSupportedException or PathTooLongException)
        { return Invalid("configuration file could not be read"); }
    }

    /// <summary>
    /// Builds a task.exec request from the command, selected workspace files, and the host deadline.
    /// No task credential value is ever placed in the request or arguments; the CLI reads it from the
    /// inherited environment variable named by contract transport.authEnv.
    /// </summary>
    public async Task<CommandTargetOutcome> ExecuteAsync(CommandTargetInvocation invocation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        if (!IsChrixLinux)
            return CommandTargetOutcome.Failure("targetInvalid", "The host target does not execute a Chrix task request.");
        if (ConfigurationError is not null)
            return CommandTargetOutcome.Failure("targetInvalid", ConfigurationError);
        if (CliPath is null || ContractPath is null)
            return CommandTargetOutcome.Failure("targetInvalid", "The Chrix task target is incomplete.");

        if (!TryBuildArgv(invocation.Command, invocation.RequestedShell, invocation.RelativeCwd,
                out string[] argv, out string argvCode, out string argvMessage))
            return CommandTargetOutcome.Failure(argvCode, argvMessage);
        if (invocation.TimeoutSeconds < 1)
            return CommandTargetOutcome.Failure("invalidValue", "timeoutSeconds must be positive.");
        int timeout = Math.Min(invocation.TimeoutSeconds, MaxTaskExecTimeoutSeconds);

        if (!TryLoadContract(out ContractInfo? contract, out string contractError))
            return CommandTargetOutcome.Failure("providerUnavailable", contractError);
        // Only check presence in the same environment the CLI will receive. The value is never copied
        // into the request, arguments, or messages.
        if (string.IsNullOrEmpty(Credential(invocation.Environment, contract!.AuthEnv)))
            return CommandTargetOutcome.Failure("accessDenied", "The Chrix task credential is not available to the trusted host.");

        if (!TryCollectFiles(invocation.WorkspaceRoot, Inputs, out Dictionary<string, string> files,
                out string filesCode, out string filesMessage))
            return CommandTargetOutcome.Failure(filesCode, filesMessage);

        string taskId = "fufu-" + Guid.NewGuid().ToString("N");
        byte[] request = BuildRequest(taskId, "start", argv, files, timeout);
        if (request.Length > contract.MaxBytes)
            return CommandTargetOutcome.Failure("inputLimit", "The Chrix task request exceeds the transport limit.");

        if (!File.Exists(CliPath))
            return CommandTargetOutcome.Failure("providerUnavailable", "The configured Chrix task CLI was not found.");

        var psi = new ProcessStartInfo
        {
            FileName = CliPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetTempPath(),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (string arg in contract.Argv) psi.ArgumentList.Add(arg);
        if (invocation.Environment is { } environment)
        {
            psi.Environment.Clear();
            foreach (var pair in environment) psi.Environment[pair.Key] = pair.Value;
        }
        Process? process;
        try { process = Process.Start(psi); }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        { return CommandTargetOutcome.Failure("providerUnavailable", "The configured Chrix task CLI could not be started."); }
        if (process is null)
            return CommandTargetOutcome.Failure("providerUnavailable", "The configured Chrix task CLI could not be started.");

        using (process)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(TimeSpan.FromSeconds(Math.Min(timeout + 30, 300)));
            Task<string?> stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxCliStdoutChars, linked.Token);
            Task<string?> stderrTask = ReadBoundedAsync(process.StandardError, MaxCliStderrChars, linked.Token);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(request, linked.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                string? stdout = await stdoutTask.ConfigureAwait(false);
                _ = await stderrTask.ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (stdout is null)
                    return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task CLI returned too much output.");
                if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(stdout))
                    return CommandTargetOutcome.Failure("providerUnavailable", "The Chrix task CLI exited without a receipt.");
                return ParseReceipt(stdout, process.ExitCode, taskId, HashSelectedInputs(files), HashArguments(argv));
            }
            catch (OperationCanceledException)
            {
                // An auto-started daemon may already be serving other clients. Disconnect only this RPC.
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException or InvalidOperationException) { }
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
                return CommandTargetOutcome.Failure("timedOut", "No receipt before the deadline. Inspect task " + taskId + " before resubmitting.");
            }
            catch (IOException)
            {
                // An auto-started daemon may already be serving other clients. Disconnect only this RPC.
                try { if (!process.HasExited) process.Kill(entireProcessTree: false); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or NotSupportedException) { }
                return CommandTargetOutcome.Failure("providerUnavailable", "Connection lost. Inspect task " + taskId + " before resubmitting.");
            }
        }
    }

    private static string? Credential(IReadOnlyDictionary<string, string>? environment, string name)
    {
        if (environment is null) return Environment.GetEnvironmentVariable(name);
        foreach (var pair in environment)
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) return pair.Value;
        return null;
    }
    private bool TryLoadContract(out ContractInfo? contract, out string error)
    {
        contract = null;
        error = "";
        try
        {
            var info = new FileInfo(ContractPath!);
            if (!info.Exists || info.Length is <= 0 or > MaxContractBytes)
            { error = "The Chrix task contract is missing or too large."; return false; }
            byte[] bytes = File.ReadAllBytes(ContractPath!);
            JsonElement root;
            try { root = JsonSerializer.Deserialize<JsonElement>(bytes, StrictJson); }
            catch (JsonException) { error = "The Chrix task contract is not valid JSON."; return false; }
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("protocol", out JsonElement protocol) || protocol.ValueKind != JsonValueKind.String ||
                protocol.GetString() != "chrix-task-v1")
            { error = "The Chrix task contract protocol is not chrix-task-v1."; return false; }
            if (!root.TryGetProperty("transport", out JsonElement transport) || transport.ValueKind != JsonValueKind.Object)
            { error = "The Chrix task contract has no transport section."; return false; }
            if (transport.TryGetProperty("encoding", out JsonElement encoding) &&
                (encoding.ValueKind != JsonValueKind.String || encoding.GetString() != "utf-8"))
            { error = "The Chrix task contract encoding is not utf-8."; return false; }
            if (!transport.TryGetProperty("argv", out JsonElement argvElement) || argvElement.ValueKind != JsonValueKind.Array)
            { error = "The Chrix task contract has no transport argv."; return false; }
            var argv = new List<string>();
            foreach (JsonElement item in argvElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) { error = "The Chrix task contract argv is invalid."; return false; }
                string value = item.GetString() ?? "";
                if (value.Length is 0 or > 256 || value.Any(c => c < 0x20 || c == 0x7f)) { error = "The Chrix task contract argv is invalid."; return false; }
                argv.Add(value);
            }
            if (argv.Count is 0 or > 16) { error = "The Chrix task contract argv count is invalid."; return false; }
            if (!transport.TryGetProperty("authEnv", out JsonElement authEnvElement) ||
                authEnvElement.ValueKind != JsonValueKind.String)
            { error = "The Chrix task contract has no credential variable name."; return false; }
            string authEnv = authEnvElement.GetString() ?? "";
            if (authEnv.Length is 0 or > 256 || authEnv.Contains('=') || authEnv.Any(c => c < 0x20 || c == 0x7f))
            { error = "The Chrix task contract credential variable name is invalid."; return false; }
            int maxBytes = 256 * 1024;
            if (transport.TryGetProperty("maxBytes", out JsonElement maxBytesElement))
            {
                if (maxBytesElement.ValueKind != JsonValueKind.Number || !maxBytesElement.TryGetInt32(out maxBytes) ||
                    maxBytes is < 1024 or > 4 * 1024 * 1024)
                { error = "The Chrix task contract maxBytes is invalid."; return false; }
            }
            contract = new ContractInfo(argv.ToArray(), authEnv, maxBytes);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        { error = "The Chrix task contract could not be read."; return false; }
    }

    internal static bool TryBuildArgv(string command, string? requestedShell, string? relativeCwd,
        out string[] argv, out string code, out string message)
    {
        argv = [];
        code = "";
        message = "";
        if (string.IsNullOrEmpty(command))
        { code = "invalidValue"; message = "command is empty"; return false; }
        if (command.Contains('\0'))
        { code = "invalidValue"; message = "Command contains a NUL character."; return false; }
        string shell = requestedShell switch
        {
            null or "" or "sh" => "/bin/sh",
            "bash" => "/bin/bash",
            "srbk" => "/usr/bin/srbk",
            _ => "",
        };
        if (shell.Length == 0)
        {
            code = "unsupportedShell";
            message = "Chrix supports only the guest sh, bash and srbk shells; no host fallback was attempted.";
            return false;
        }
        if (!TryNormalizeRelativeCwd(relativeCwd, out string cwd))
        {
            code = "cwdOutsideMapping";
            message = "The working directory is not a canonical workspace-relative path.";
            return false;
        }
        string effective = cwd.Length == 0 ? command : "cd -- " + QuotePosix(cwd) + " && " + command;
        argv = shell == "/usr/bin/srbk"
            ? cwd.Length == 0 ? [shell, "--state", "/tmp/srbk-state", "run", "-c", command]
                : ["/bin/sh", "-c", "cd -- \"$1\" && exec /usr/bin/srbk --state /tmp/srbk-state run -c \"$2\"", "sh", cwd, command]
            : [shell, "-c", effective];
        if (argv.Length > 256 || argv.Any(a => a.Length == 0 || a.Contains('\0')) ||
            Encoding.UTF8.GetByteCount(string.Join('\0', argv) + '\0') > 32768)
        {
            code = "inputLimit";
            message = "The command exceeds the Chrix task argv limit.";
            return false;
        }
        return true;
    }

    internal static bool TryNormalizeRelativeCwd(string? value, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(value)) return true;
        if (value.Any(c => c < 0x20 || c == 0x7f) || value.Contains('\0')) return false;
        string unified = value.Replace('\\', '/');
        if (unified.StartsWith('/')) return false;
        if (unified.Length >= 2 && unified[1] == ':') return false;
        var parts = new List<string>();
        foreach (string part in unified.Split('/'))
        {
            if (part.Length == 0 || part == ".") continue;
            if (part == "..") return false;
            parts.Add(part);
        }
        normalized = string.Join('/', parts);
        return true;
    }

    private static string QuotePosix(string value) => "'" + value.Replace("'", "'\\''") + "'";

    internal static bool TryNormalizeInputPath(string? path, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrEmpty(path) || path.Length > 1024) return false;
        if (path.Any(c => c < 0x20 || c == 0x7f)) return false;
        string unified = path.Replace('\\', '/');
        if (unified.StartsWith('/')) return false;
        if (unified.Length >= 2 && unified[1] == ':') return false;
        string[] segments = unified.Split('/');
        var builder = new StringBuilder(unified.Length);
        foreach (string segment in segments)
        {
            if (segment.Length is 0 or > 255 || segment is "." or ".." || Encoding.UTF8.GetByteCount(segment) > 255) return false;
            if (segment.IndexOfAny(new[] { '<', '>', ':', '"', '|', '?', '*' }) >= 0) return false;
            if (segment.EndsWith('.') || segment.EndsWith(' ')) return false;
            int dot = segment.IndexOf('.');
            string stem = dot >= 0 ? segment[..dot] : segment;
            if (IsReservedName(stem.TrimEnd(' '))) return false;
            if (builder.Length > 0) builder.Append('/');
            builder.Append(segment);
        }
        if (builder.Length is 0 or > 1024) return false;
        normalized = builder.ToString();
        return true;
    }

    private static bool IsReservedName(string stem)
    {
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)) return true;
        if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] is >= '1' and <= '9') return true;
        return false;
    }

    private static bool IsSkippedPath(string relative)
    {
        string[] segments = relative.Split('/');
        if (segments.Any(ExcludedDirectories.Contains)) return true;
        if (segments.Length > 0 && TopLevelExcludedDirectories.Contains(segments[0])) return true;
        return IsSkippedFileName(segments[^1]);
    }

    private static bool IsSkippedFileName(string name)
    {
        if (name.Equals(".env", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        if (CredentialNames.Contains(name)) return true;
        string extension = Path.GetExtension(name);
        return CredentialExtensions.Contains(extension) || BusinessDataExtensions.Contains(extension) || TemporaryExtensions.Contains(extension);
    }

    internal static bool TryCollectFiles(string root, string[]? explicitInputs,
        out Dictionary<string, string> files, out string code, out string message)
    {
        files = new(StringComparer.Ordinal);
        code = "";
        message = "";
        if (string.IsNullOrWhiteSpace(root))
        { code = "invalidValue"; message = "workspace root is missing"; return false; }
        string fullRoot;
        try { fullRoot = Path.GetFullPath(root); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        { code = "invalidValue"; message = "workspace root is invalid"; return false; }
        if (!Directory.Exists(fullRoot))
        { code = "invalidValue"; message = "workspace root does not exist"; return false; }
        var selected = new SortedDictionary<string, string>(StringComparer.Ordinal);
        long total = 0;
        string failureCode = "";
        string failureMessage = "";
        bool Add(string relative, string path)
        {
            if (selected.Count >= MaxInputFiles)
            { failureCode = "inputLimit"; failureMessage = "Too many input files for Chrix task.exec."; return false; }
            byte[] bytes;
            try
            {
                string component = fullRoot;
                foreach (string segment in relative.Split('/'))
                {
                    component = Path.Combine(component, segment);
                    if (File.GetAttributes(component).HasFlag(FileAttributes.ReparsePoint))
                    { failureCode = "invalidPath"; failureMessage = "Input path contains a link."; return false; }
                }
                using var stream = File.OpenRead(path);
                if (stream.Length > MaxInputBytes - total)
                { failureCode = "inputLimit"; failureMessage = "Input files exceed the Chrix task.exec byte limit."; return false; }
                bytes = new byte[checked((int)stream.Length)];
                stream.ReadExactly(bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
            { failureCode = "inputUnavailable"; failureMessage = "An input file could not be read."; return false; }
            total += bytes.Length;
            if (total > MaxInputBytes)
            { failureCode = "inputLimit"; failureMessage = "Input files exceed the Chrix task.exec byte limit."; return false; }
            selected[relative] = Convert.ToBase64String(bytes);
            return true;
        }
        if (explicitInputs is not null)
        {
            foreach (string relative in explicitInputs)
            {
                if (!TryNormalizeInputPath(relative, out string canonical) || canonical != relative || IsSkippedPath(relative))
                { code = "sensitiveInput"; message = "A configured input path is excluded or not canonical."; return false; }
                string path = Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!IsRegularFile(path))
                { code = "invalidPath"; message = "A configured input file is unavailable or not a regular file."; return false; }
                if (!Add(relative, path)) { code = failureCode; message = failureMessage; return false; }
            }
        }
        else
        {
            var pending = new Stack<(string Full, string Relative)>();
            pending.Push((fullRoot, ""));
            while (pending.Count > 0)
            {
                var (directory, relativeDirectory) = pending.Pop();
                string[] entries;
                try { entries = Directory.GetFileSystemEntries(directory); Array.Sort(entries, StringComparer.Ordinal); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                { code = "inputUnavailable"; message = "A workspace directory could not be read."; return false; }
                foreach (string entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    string relative = relativeDirectory.Length == 0 ? name : relativeDirectory + "/" + name;
                    FileAttributes attributes;
                    try { attributes = File.GetAttributes(entry); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
                    { code = "inputUnavailable"; message = "A workspace file could not be inspected."; return false; }
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (ExcludedDirectories.Contains(name) ||
                            relativeDirectory.Length == 0 && TopLevelExcludedDirectories.Contains(name)) continue;
                        pending.Push((entry, relative));
                        continue;
                    }
                    if (IsSkippedFileName(name)) continue;
                    if (!TryNormalizeInputPath(relative, out string canonical) || canonical != relative)
                    { code = "invalidPath"; message = "A workspace file name is not representable as a Chrix input path."; return false; }
                    if (IsSkippedPath(relative)) continue;
                    if (!Add(relative, entry)) { code = failureCode; message = failureMessage; return false; }
                }
            }
        }
        files = new Dictionary<string, string>(selected, StringComparer.Ordinal);
        return true;
    }
    private static bool IsRegularFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException) { return false; }
    }

    internal static byte[] BuildRequest(string taskId, string requestId, string[] argv,
        IReadOnlyDictionary<string, string> files, int timeoutSeconds)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("method", "task.exec");
            writer.WritePropertyName("params");
            writer.WriteStartObject();
            writer.WriteString("taskId", taskId);
            writer.WriteString("requestId", requestId);
            writer.WriteString("runtime", ChrixLinuxRuntime);
            writer.WritePropertyName("argv");
            writer.WriteStartArray();
            foreach (string arg in argv) writer.WriteStringValue(arg);
            writer.WriteEndArray();
            writer.WritePropertyName("files");
            writer.WriteStartObject();
            foreach (var pair in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                writer.WriteString(pair.Key, pair.Value);
            writer.WriteEndObject();
            writer.WriteNumber("timeoutSeconds", timeoutSeconds);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static async Task<string?> ReadBoundedAsync(StreamReader reader, int maxChars, CancellationToken ct)
    {
        var builder = new StringBuilder();
        char[] buffer = new char[8192];
        bool overflow = false;
        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0) return overflow ? null : builder.ToString();
            if (overflow) continue;
            if (builder.Length + read > maxChars) { overflow = true; builder.Clear(); continue; }
            builder.Append(buffer, 0, read);
        }
    }

    internal static string HashArguments(string[] argv) => HashUtf8(string.Join('\0', argv) + '\0');

    private static string HashUtf8(string text) => Convert.ToHexStringLower(
        System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    internal static string HashSelectedInputs(IReadOnlyDictionary<string, string> files)
    {
        // Paths have already been normalized and cannot contain quotes, backslashes or control
        // characters. Chrix canonicalizes the manifest in ordinal key order with raw UTF-8 names.
        var manifest = new StringBuilder("{");
        foreach (var pair in files.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (manifest.Length > 1) manifest.Append(',');
            string digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Convert.FromBase64String(pair.Value)));
            manifest.Append('"').Append(pair.Key).Append("\":\"").Append(digest).Append('"');
        }
        return HashUtf8(manifest.Append('}').ToString());
    }

    private static CommandTargetOutcome ParseReceipt(string stdout, int processExitCode, string taskId, string expectedInput, string expectedCommand)
    {
        JsonElement root;
        try { root = JsonSerializer.Deserialize<JsonElement>(stdout, StrictJson); }
        catch (JsonException) { return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task CLI returned invalid JSON."); }
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out JsonElement ok) ||
            ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task CLI returned an invalid receipt.");
        if (ok.ValueKind == JsonValueKind.False)
        {
            if (!root.TryGetProperty("error", out JsonElement error) || error.ValueKind != JsonValueKind.Object ||
                !TryText(error, "code", out string errorCode) || !TryText(error, "message", out string errorMessage))
                return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task CLI returned an invalid error receipt.");
            string safeCode = IsSafeToken(errorCode, 64) ? errorCode : "taskError";
            string safeMessage = Sanitize(errorMessage, 512);
            return CommandTargetOutcome.Failure(safeCode, safeMessage.Length == 0 ? safeCode : safeMessage);
        }
        if (processExitCode != 0)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task CLI returned success with a non-zero process exit.");
        if (!root.TryGetProperty("result", out JsonElement result) || result.ValueKind != JsonValueKind.Object)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task CLI returned an invalid result.");
        if (!TryText(result, "status", out string status))
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result has no status.");
        if (status != "completed")
        {
            string? reason = result.TryGetProperty("reason", out JsonElement reasonElement) &&
                reasonElement.ValueKind == JsonValueKind.String && IsSafeToken(reasonElement.GetString(), 64)
                    ? reasonElement.GetString() : null;
            string suffix = reason is null ? "" : " (" + reason + ")";
            return status switch
            {
                "timeout" => CommandTargetOutcome.Failure("timedOut", "Chrix task execution timed out." + suffix),
                "cancelled" => CommandTargetOutcome.Failure("cancelled", "Chrix task execution was cancelled." + suffix),
                "unknown" => CommandTargetOutcome.Failure("executionUnknown", "Chrix task execution outcome is unknown; do not retry automatically." + suffix),
                _ => CommandTargetOutcome.Failure("invalidReceipt", "Chrix task execution did not complete." + suffix),
            };
        }
        if (!TryText(result, "taskId", out string acceptedId) || acceptedId != taskId ||
            !TryText(result, "commandDigest", out string commandDigest) || commandDigest != expectedCommand)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix receipt is for another task or command.");
        if (!TryInt(result, "exitCode", out int exitCode) || exitCode is < 0 or > 255)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result has no valid exit code.");
        if (!TryText(result, "output", out string output) || output.Length > 128 * 1024)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result has no valid output.");
        if (!TryText(result, "executionId", out string executionId) || !IsSafeToken(executionId, 128))
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result has no valid execution id.");
        if (!TryText(result, "inputDigest", out string inputDigest) || !IsHex64(inputDigest) || inputDigest != expectedInput)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result has no valid input digest.");
        if (!TryText(result, "runtime", out string runtime) || runtime != ChrixLinuxRuntime)
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result runtime does not match chrix-linux.");
        if (!result.TryGetProperty("truncated", out JsonElement truncated) ||
            truncated.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return CommandTargetOutcome.Failure("invalidReceipt", "The Chrix task result has no valid truncation flag.");
        return new CommandTargetOutcome
        {
            Completed = true,
            ExitCode = exitCode,
            Output = output,
            Truncated = truncated.GetBoolean(),
            TaskId = taskId,
            ExecutionId = executionId,
            InputDigest = inputDigest,
            Runtime = runtime,
        };
    }

    private static bool TryText(JsonElement value, string property, out string text)
    {
        text = "";
        if (!value.TryGetProperty(property, out JsonElement item) || item.ValueKind != JsonValueKind.String) return false;
        text = item.GetString() ?? "";
        return true;
    }

    private static bool TryInt(JsonElement value, string property, out int number)
    {
        number = 0;
        return value.TryGetProperty(property, out JsonElement item) && item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out number);
    }

    private static bool IsHex64(string value) =>
        value.Length == 64 && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsSafeToken(string? value, int max)
    {
        if (value is not { Length: > 0 } || value.Length > max) return false;
        if (!char.IsAsciiLetterOrDigit(value[0])) return false;
        foreach (char c in value)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return false;
        return value[^1] != '.';
    }

    private static string Sanitize(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var builder = new StringBuilder(Math.Min(value.Length, max));
        foreach (char c in value)
        {
            if (builder.Length >= max) break;
            builder.Append(c < 0x20 || c == 0x7f ? ' ' : c);
        }
        return builder.ToString();
    }

    private static bool TryAbsolutePath(string? value, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => c < 0x20 || c == 0x7f) || !Path.IsPathFullyQualified(value))
            return false;
        try { full = Path.GetFullPath(value); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        return true;
    }
}

public sealed record CommandTargetInvocation
{
    public required string WorkspaceRoot { get; init; }
    public string? RelativeCwd { get; init; }
    public required string Command { get; init; }
    public string? RequestedShell { get; init; }
    public int TimeoutSeconds { get; init; }
    /// <summary>Tool process environment from the trusted host; null inherits the host process environment.</summary>
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
}

public sealed record CommandTargetOutcome
{
    public bool Completed { get; init; }
    public int ExitCode { get; init; }
    public string Output { get; init; } = "";
    public bool Truncated { get; init; }
    public string ExecutionId { get; init; } = "";
    public string TaskId { get; init; } = "";
    public string InputDigest { get; init; } = "";
    public string Runtime { get; init; } = "";
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    public bool Success => Completed && ErrorCode is null;

    public static CommandTargetOutcome Failure(string code, string message) =>
        new() { ErrorCode = code, ErrorMessage = message };
}