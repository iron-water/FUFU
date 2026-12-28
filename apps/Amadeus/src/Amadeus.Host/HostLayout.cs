using Amadeus.Mind;

namespace Amadeus.Host;

/// <summary>
/// Amadeus.Host 本机数据目录布局（默认 %LOCALAPPDATA%\Amadeus，可用 AMADEUS_HOME 覆盖）。
/// 绝不写人设目录内的任何文件（persona.md / voices.jsonl 只读）。
/// </summary>
public sealed class HostLayout
{
    public const string HomeEnvVar = "AMADEUS_HOME";

    public string RootDir { get; }
    public string ConfigPath => Path.Combine(RootDir, "amadeus.json");
    public string PersonaDir => Path.Combine(RootDir, "persona");
    public string PersonaFilePath => Path.Combine(PersonaDir, "persona.md");
    public string VoicesFilePath => Path.Combine(PersonaDir, "voices.jsonl");
    public string MindDir => Path.Combine(RootDir, "mind");
    public string EventLogPath => Path.Combine(MindDir, "events.jsonl");
    public string MemoryDbPath => Path.Combine(MindDir, "memory.db");
    public string ImDir => Path.Combine(RootDir, "im");
    public string ArchiveDbPath => Path.Combine(ImDir, "archive.db");
    public string WorkspaceDir => Path.Combine(RootDir, "workspace");
    public string LockFilePath => Path.Combine(RootDir, "host.lock");

    public HostLayout(string? rootDir = null)
    {
        if (!string.IsNullOrWhiteSpace(rootDir))
        {
            RootDir = Path.GetFullPath(rootDir);
        }
        else
        {
            var env = Environment.GetEnvironmentVariable(HomeEnvVar);
            RootDir = !string.IsNullOrWhiteSpace(env)
                ? Path.GetFullPath(env)
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Amadeus");
        }
    }

    /// <summary>创建宿主自身需要的运行目录（绝不创建或修改人设文件）。</summary>
    public void EnsureRuntimeDirectories()
    {
        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(MindDir);
        Directory.CreateDirectory(ImDir);
        Directory.CreateDirectory(WorkspaceDir);
    }

    /// <summary>
    /// 只读加载人设：若 persona/persona.md 存在则读取；否则内存里回退到 PersonaBundle.DefaultPersonaDraft，
    /// 绝不自动写出人设文件。
    /// </summary>
    public PersonaBundle LoadPersonaReadOnly()
    {
        if (File.Exists(PersonaFilePath))
            return PersonaBundle.LoadFromDirectory(PersonaDir);

        IReadOnlyList<VoiceExample> voices = File.Exists(VoicesFilePath)
            ? PersonaBundle.ParseVoicesJsonl(File.ReadAllText(VoicesFilePath))
            : [];
        return PersonaBundle.FromText(PersonaBundle.DefaultPersonaDraft, voices);
    }

    /// <summary>获取同一数据目录的单实例文件锁，防止两个进程并发争抢同一份日志与 Telegram 轮询。</summary>
    public SingleInstanceLock AcquireInstanceLock()
    {
        EnsureRuntimeDirectories();
        return SingleInstanceLock.Acquire(LockFilePath);
    }
}

/// <summary>基于独占文件句柄的单实例锁。</summary>
public sealed class SingleInstanceLock : IDisposable
{
    private readonly FileStream _stream;
    private bool _disposed;

    private SingleInstanceLock(FileStream stream, string path)
    {
        _stream = stream;
        Path = path;
    }

    public string Path { get; }

    public static SingleInstanceLock Acquire(string lockFilePath)
    {
        try
        {
            var fs = new FileStream(lockFilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            fs.SetLength(0);
            var marker = System.Text.Encoding.UTF8.GetBytes($"pid={Environment.ProcessId}\n");
            fs.Write(marker, 0, marker.Length);
            fs.Flush(flushToDisk: true);
            return new SingleInstanceLock(fs, lockFilePath);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"同一数据目录已有另一个 Amadeus.Host 进程在运行（锁文件：{lockFilePath}）。", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }
}
