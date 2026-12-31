using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Fumo.Kernel;

namespace FuFuCode.Extensions.Sdk;

public enum SoundPresetSource
{
    Builtin,
    CustomWav,
    CustomRecipe,
    CustomExternal
}

public sealed record SoundTimbreInfo(
    string Id,
    string Label,
    string Description,
    IReadOnlyList<string> Tags,
    SoundPresetSource Source,
    bool Playable,
    string? SourcePath = null,
    string? UnavailableReason = null);

public sealed record SoundPlayResult(
    bool Played,
    string Status,
    string? TimbreId,
    string? Label,
    string? Detail = null);

/// <summary>
/// 跨端共享的声音库、内存 PCM 合成器与零依赖本机播放器。
/// 统一承载内置预设与用户自定义音色目录（<c>&lt;dataRoot&gt;/sounds/</c> + <c>FUFUCODE_SOUNDS_DIR</c>），
/// 供 <c>tool.sound</c> 扩展与 FUI / 桌面端共用同一份音色真相源。
/// </summary>
public static partial class SoundLibrary
{
    public const string OffId = "off";
    public const string DefaultCompleteId = "chime";
    public const string DefaultAttentionId = "pulse";
    public const string DefaultErrorId = "alert";
    public const string DefaultBackgroundId = "ping";
    public const string CustomSoundsEnvironmentVariable = "FUFUCODE_SOUNDS_DIR";

    private const int SampleRate = 44100;
    private const uint SndSync = 0x0000;
    private const uint SndAsync = 0x0001;
    private const uint SndNoDefault = 0x0002;
    private const uint SndMemory = 0x0004;
    private const long MaxAudioFileBytes = 16L * 1024 * 1024;
    private const int MaxCustomTimbres = 256;
    private const int MaxRecipeNotes = 64;
    private const double MaxRecipeDurationSeconds = 5.0;
    private const int MaxCachedCustomWaves = 16;

    private static readonly string[] ExternalAudioExtensions = [".mp3", ".ogg", ".flac", ".m4a"];

    private sealed record BuiltinPresetSpec(
        SoundTimbreInfo Info,
        double DurationSeconds,
        SoundSynthNote[] Notes);

    private readonly record struct SoundSynthNote(
        double FreqHz,
        double StartSec,
        double DurationSec,
        double Gain,
        SoundWaveform Wave);

    private enum SoundWaveform
    {
        Sine,
        Triangle,
        Bell,
        Marimba,
        WarmAlert
    }

    private sealed record CustomCatalogEntry(
        SoundTimbreInfo Info,
        double? RecipeDurationSeconds = null,
        SoundSynthNote[]? RecipeNotes = null);

    private sealed record DirectorySnapshot(
        string Fingerprint,
        IReadOnlyList<CustomCatalogEntry> Entries);

    private sealed class PinnedWave
    {
        private readonly byte[] _pinnedBuffer;
        private readonly GCHandle _handle;

        public nint Pointer { get; }
        public long StampTicks { get; }

        private PinnedWave(byte[] wav, long stampTicks)
        {
            _pinnedBuffer = GC.AllocateArray<byte>(wav.Length, pinned: true);
            Buffer.BlockCopy(wav, 0, _pinnedBuffer, 0, wav.Length);
            _handle = GCHandle.Alloc(_pinnedBuffer, GCHandleType.Pinned);
            Pointer = _handle.AddrOfPinnedObject();
            StampTicks = stampTicks;
        }

        public static PinnedWave Create(byte[] wav, long stampTicks = 0) => new(wav, stampTicks);
    }

    private static readonly BuiltinPresetSpec[] BuiltinSpecs =
    [
        new(
            new("chime", "清脆风铃", "上行 C6→E6→G6 三音风铃，轻盈清脆（默认完成音）",
                ["complete", "positive", "bright"], SoundPresetSource.Builtin, Playable: true),
            0.40,
            [
                new(1046.50, 0.00, 0.18, 0.32, SoundWaveform.Bell),
                new(1318.51, 0.085, 0.20, 0.34, SoundWaveform.Bell),
                new(1567.98, 0.17, 0.22, 0.38, SoundWaveform.Bell)
            ]),
        new(
            new("marimba", "木琴双音", "温润木琴 G5→C6 五度双音，短促利落，适合轻快完成或确认",
                ["complete", "warm", "crisp"], SoundPresetSource.Builtin, Playable: true),
            0.34,
            [
                new(783.99, 0.00, 0.14, 0.42, SoundWaveform.Marimba),
                new(1046.50, 0.10, 0.22, 0.48, SoundWaveform.Marimba)
            ]),
        new(
            new("bell", "柔和铜铃", "清亮 A5 泛音铜铃，余韵悠长，适合重要节点或长任务收尾",
                ["milestone", "resonant", "calm"], SoundPresetSource.Builtin, Playable: true),
            0.46,
            [
                new(880.00, 0.00, 0.44, 0.40, SoundWaveform.Bell),
                new(1760.00, 0.00, 0.26, 0.14, SoundWaveform.Sine)
            ]),
        new(
            new("chord", "温暖和弦", "柔和 Fmaj7 琶音和弦，舒缓悦耳，适合大任务成功或喜讯",
                ["celebrate", "warm", "rich"], SoundPresetSource.Builtin, Playable: true),
            0.48,
            [
                new(698.46, 0.00, 0.42, 0.24, SoundWaveform.Sine),
                new(880.00, 0.04, 0.38, 0.22, SoundWaveform.Sine),
                new(1046.50, 0.08, 0.36, 0.22, SoundWaveform.Sine),
                new(1318.51, 0.12, 0.34, 0.20, SoundWaveform.Sine)
            ]),
        new(
            new("ping", "水滴轻鸣", "极简清透 E6→B6 单滴轻鸣，适合轻度进度或后台任务完成（默认后台任务音）",
                ["subtle", "progress", "background"], SoundPresetSource.Builtin, Playable: true),
            0.24,
            [
                new(1318.51, 0.00, 0.11, 0.34, SoundWaveform.Sine),
                new(1975.53, 0.055, 0.17, 0.24, SoundWaveform.Sine)
            ]),
        new(
            new("pulse", "双脉冲提示", "清晰 D5→A5 叩问双音，易于辨识需人工确认或介入（默认问答/审批音）",
                ["attention", "prompt", "decision"], SoundPresetSource.Builtin, Playable: true),
            0.36,
            [
                new(587.33, 0.00, 0.13, 0.40, SoundWaveform.Triangle),
                new(880.00, 0.15, 0.19, 0.44, SoundWaveform.Triangle)
            ]),
        new(
            new("glass", "水晶叩问", "明亮高音 B5→D#6 水晶双点提示，适合高优先级提醒或关键发现",
                ["attention", "urgent", "bright"], SoundPresetSource.Builtin, Playable: true),
            0.30,
            [
                new(987.77, 0.00, 0.11, 0.36, SoundWaveform.Bell),
                new(1244.51, 0.11, 0.18, 0.40, SoundWaveform.Bell)
            ]),
        new(
            new("alert", "低沉告警", "下行 E4→C4 沉稳双音，清晰提醒报错或异常（默认错误/崩溃音）",
                ["error", "warning", "low"], SoundPresetSource.Builtin, Playable: true),
            0.44,
            [
                new(329.63, 0.00, 0.18, 0.44, SoundWaveform.WarmAlert),
                new(261.63, 0.20, 0.22, 0.46, SoundWaveform.WarmAlert)
            ])
    ];

    public static readonly SoundTimbreInfo OffTimbre = new(
        OffId, "静音", "此事件不播放提示音", ["mute", "silent"], SoundPresetSource.Builtin, Playable: true);

    public static readonly IReadOnlyList<SoundTimbreInfo> BuiltinTimbres =
        BuiltinSpecs.Select(static s => s.Info).ToArray();

    public static readonly IReadOnlyList<SoundTimbreInfo> BuiltinPresetsWithOff =
        [.. BuiltinTimbres, OffTimbre];

    private static readonly Dictionary<string, BuiltinPresetSpec> BuiltinById =
        BuiltinSpecs.ToDictionary(static s => s.Info.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, PinnedWave> BuiltinWaveCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, PinnedWave> CustomWaveCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly ConcurrentDictionary<string, DirectorySnapshot> DirectoryCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>测试开关：抑制真实系统音频播放，避免自动化测试发声。</summary>
    public static bool SuppressPlaybackForTests { get; set; }

    /// <summary>可选测试回调：在抑制播放时或真实播放前捕获播放请求（参数为 timbreId, synchronous）。</summary>
    public static Action<string, bool>? TestPlaybackObserver { get; set; }

    public static bool IsSupported =>
        OperatingSystem.IsWindows() || (OperatingSystem.IsLinux() && ResolveLinuxWavPlayer() is not null);

    public static string DefaultCustomSoundsDirectory(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataRoot);
        return Path.Combine(Path.GetFullPath(dataRoot), "sounds");
    }

    public static IReadOnlyList<string> ResolveCustomSoundDirectories(string? dataRoot, string? envOverride = null)
    {
        var dirs = new List<string>(2);
        var seen = new HashSet<string>(PlatformFs.PathComparer);
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                var full = Path.GetFullPath(candidate.Trim());
                if (seen.Add(full)) dirs.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(dataRoot))
            Add(DefaultCustomSoundsDirectory(dataRoot));

        var extra = envOverride ?? Environment.GetEnvironmentVariable(CustomSoundsEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(extra))
        {
            var sep = OperatingSystem.IsWindows() ? ';' : Path.PathSeparator;
            foreach (var part in extra.Split([sep, ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                Add(part);
        }
        return dirs;
    }

    public static IReadOnlyList<SoundTimbreInfo> ListTimbres(string? dataRoot = null, bool includeOff = false,
        string? envOverride = null)
    {
        var merged = ResolveMergedCatalog(dataRoot, envOverride);
        var list = new List<SoundTimbreInfo>(merged.Count + (includeOff ? 1 : 0));
        foreach (var entry in merged)
            list.Add(entry.Info);
        if (includeOff)
            list.Add(OffTimbre);
        return list;
    }

    public static bool TryResolveTimbre(string? raw, out SoundTimbreInfo timbre, string? dataRoot = null,
        bool allowOff = true, string? envOverride = null)
    {
        timbre = OffTimbre;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        var norm = trimmed.ToLowerInvariant();
        if (allowOff && norm is OffId or "none" or "mute" or "silent" or "关闭" or "静音")
        {
            timbre = OffTimbre;
            return true;
        }
        foreach (var entry in ResolveMergedCatalog(dataRoot, envOverride))
        {
            if (string.Equals(entry.Info.Id, norm, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(entry.Info.Label, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                timbre = entry.Info;
                return true;
            }
        }
        return false;
    }

    public static string NormalizeId(string? raw, string fallback, string? dataRoot = null, string? envOverride = null)
    {
        if (TryResolveTimbre(raw, out var resolved, dataRoot, allowOff: true, envOverride: envOverride))
            return resolved.Id;
        return fallback;
    }

    public static bool TryNormalizeId(string? raw, out string normalized, string? dataRoot = null, string? envOverride = null)
    {
        if (TryResolveTimbre(raw, out var resolved, dataRoot, allowOff: true, envOverride: envOverride))
        {
            normalized = resolved.Id;
            return true;
        }
        normalized = "";
        return false;
    }

    public static string LabelFor(string? id, string? dataRoot = null, string? envOverride = null) =>
        TryResolveTimbre(id, out var resolved, dataRoot, allowOff: true, envOverride: envOverride)
            ? resolved.Label
            : (string.IsNullOrWhiteSpace(id) ? OffTimbre.Label : id.Trim());

    public static void InvalidateCache()
    {
        DirectoryCache.Clear();
    }

    /// <summary>生成示例自定义目录说明与示例配方文件（不覆盖已有文件）。</summary>
    public static string EnsureCustomSoundsDirectoryWithExample(string dataRoot)
    {
        var dir = DefaultCustomSoundsDirectory(dataRoot);
        Directory.CreateDirectory(dir);
        var samplePath = Path.Combine(dir, "example-recipe.json.sample");
        if (!File.Exists(samplePath))
        {
            const string sampleJson = """
                {
                  "id": "fanfare",
                  "label": "胜利号角",
                  "description": "明亮上行 C5→E5→G5→C6 四音，适合大任务或里程碑收尾",
                  "tags": ["celebrate", "milestone", "bright"],
                  "durationSec": 0.56,
                  "notes": [
                    { "note": "C5", "start": 0.00, "duration": 0.14, "gain": 0.34, "wave": "bell" },
                    { "note": "E5", "start": 0.10, "duration": 0.16, "gain": 0.34, "wave": "bell" },
                    { "note": "G5", "start": 0.20, "duration": 0.18, "gain": 0.36, "wave": "bell" },
                    { "note": "C6", "start": 0.30, "duration": 0.24, "gain": 0.42, "wave": "bell" }
                  ]
                }
                """;
            File.WriteAllText(samplePath, sampleJson, new UTF8Encoding(false));
        }
        return dir;
    }

    /// <summary>为内置预设或自定义 JSON 配方生成标准 16-bit 单声道 44.1 kHz PCM WAV 字节。</summary>
    public static byte[] SynthesizeWav(string timbreId, string? dataRoot = null, string? envOverride = null)
    {
        if (TryFindCustomEntry(timbreId, dataRoot, envOverride, out var custom) &&
            custom.Info.Source == SoundPresetSource.CustomRecipe &&
            custom.RecipeNotes is { Length: > 0 } recipeNotes &&
            custom.RecipeDurationSeconds is { } recipeDuration)
        {
            return EncodePcm16Wav(RenderNotes(recipeDuration, recipeNotes));
        }

        var id = NormalizeId(timbreId, DefaultCompleteId, dataRoot, envOverride);
        if (!BuiltinById.TryGetValue(id, out var spec))
            spec = BuiltinById[DefaultCompleteId];
        return EncodePcm16Wav(RenderNotes(spec.DurationSeconds, spec.Notes));
    }

    /// <summary>播放指定音色（内置合成 / 自定义配方 / 自定义 WAV / 可选外部音频）。</summary>
    public static bool Play(string? timbreId, string? dataRoot = null, bool synchronous = false, string? envOverride = null)
    {
        var result = PlayDetailed(timbreId, dataRoot, synchronous, envOverride);
        return result.Played;
    }

    public static SoundPlayResult PlayDetailed(string? timbreId, string? dataRoot = null, bool synchronous = false,
        string? envOverride = null)
    {
        if (!TryResolveTimbre(timbreId, out var resolved, dataRoot, allowOff: true, envOverride: envOverride))
            return new(false, "not_found", timbreId, null, $"未知音色：{timbreId}");
        if (resolved.Id == OffId)
            return new(false, "muted", OffId, OffTimbre.Label, "所选音色为静音");

        if (!resolved.Playable)
            return new(false, "unavailable", resolved.Id, resolved.Label,
                resolved.UnavailableReason ?? "当前环境不支持播放此音色格式");

        TestPlaybackObserver?.Invoke(resolved.Id, synchronous);
        if (SuppressPlaybackForTests)
            return new(true, "played", resolved.Id, resolved.Label, "测试模式下已拦截实际音频输出");

        if (resolved.Source == SoundPresetSource.CustomExternal)
        {
            var okExt = !string.IsNullOrWhiteSpace(resolved.SourcePath) &&
                PlayExternalAudioFile(resolved.SourcePath, synchronous);
            return okExt
                ? new(true, "played", resolved.Id, resolved.Label)
                : new(false, "unavailable", resolved.Id, resolved.Label,
                    resolved.UnavailableReason ?? "本机音频播放器执行失败");
        }

        if (resolved.Source == SoundPresetSource.CustomWav)
        {
            if (string.IsNullOrWhiteSpace(resolved.SourcePath) || !File.Exists(resolved.SourcePath))
                return new(false, "not_found", resolved.Id, resolved.Label, "自定义 WAV 文件已不存在");
            var okWav = PlayCustomWavFile(resolved.SourcePath, synchronous);
            return okWav
                ? new(true, "played", resolved.Id, resolved.Label)
                : new(false, "unavailable", resolved.Id, resolved.Label, "WAV 文件读取或播放失败");
        }

        if (resolved.Source == SoundPresetSource.CustomRecipe)
        {
            if (!TryFindCustomEntry(resolved.Id, dataRoot, envOverride, out var recipe) ||
                recipe.RecipeNotes is not { Length: > 0 } || recipe.RecipeDurationSeconds is not { } dur)
                return new(false, "not_found", resolved.Id, resolved.Label, "自定义配方已失效");
            var wav = EncodePcm16Wav(RenderNotes(dur, recipe.RecipeNotes));
            var okRecipe = PlayWavBytes(wav, cacheKey: null, stampTicks: 0, synchronous);
            return okRecipe
                ? new(true, "played", resolved.Id, resolved.Label)
                : new(false, "unavailable", resolved.Id, resolved.Label, "当前平台音频输出不可用");
        }

        // Builtin preset
        var okBuiltin = PlayBuiltin(resolved.Id, synchronous);
        return okBuiltin
            ? new(true, "played", resolved.Id, resolved.Label)
            : new(false, "unavailable", resolved.Id, resolved.Label, "当前平台音频输出不可用");
    }

    public static bool TryParseNoteFrequency(string? noteText, out double freqHz)
    {
        freqHz = 0;
        if (string.IsNullOrWhiteSpace(noteText)) return false;
        var m = NoteNameRegex().Match(noteText.Trim());
        if (!m.Success) return false;
        var letter = char.ToUpperInvariant(m.Groups[1].Value[0]);
        var accidental = m.Groups[2].Value;
        if (!int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var octave))
            return false;
        var semitone = letter switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => -1
        };
        if (semitone < 0) return false;
        if (accidental == "#") semitone++;
        else if (accidental is "b" or "B") semitone--;
        var midi = (octave + 1) * 12 + semitone;
        if (midi < 21 || midi > 120) return false;
        freqHz = 440.0 * Math.Pow(2.0, (midi - 69) / 12.0);
        return true;
    }

    private static IReadOnlyList<CustomCatalogEntry> ResolveMergedCatalog(string? dataRoot, string? envOverride)
    {
        var byId = new Dictionary<string, CustomCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(BuiltinSpecs.Length + 8);
        foreach (var spec in BuiltinSpecs)
        {
            byId[spec.Info.Id] = new CustomCatalogEntry(spec.Info, spec.DurationSeconds, spec.Notes);
            order.Add(spec.Info.Id);
        }

        var customCount = 0;
        foreach (var dir in ResolveCustomSoundDirectories(dataRoot, envOverride))
        {
            if (customCount >= MaxCustomTimbres) break;
            var entries = ScanCustomDirectoryCached(dir);
            foreach (var entry in entries)
            {
                if (customCount >= MaxCustomTimbres) break;
                if (!byId.ContainsKey(entry.Info.Id))
                {
                    order.Add(entry.Info.Id);
                    customCount++;
                }
                byId[entry.Info.Id] = entry;
            }
        }

        var result = new List<CustomCatalogEntry>(order.Count);
        foreach (var id in order)
            result.Add(byId[id]);
        return result;
    }

    private static bool TryFindCustomEntry(string? raw, string? dataRoot, string? envOverride, out CustomCatalogEntry entry)
    {
        entry = default!;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        foreach (var candidate in ResolveMergedCatalog(dataRoot, envOverride))
        {
            if (candidate.Info.Source == SoundPresetSource.Builtin) continue;
            if (string.Equals(candidate.Info.Id, trimmed, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.Info.Label, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                entry = candidate;
                return true;
            }
        }
        return false;
    }

    private static IReadOnlyList<CustomCatalogEntry> ScanCustomDirectoryCached(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        try
        {
            var dirAttrs = File.GetAttributes(directory);
            if ((dirAttrs & FileAttributes.ReparsePoint) != 0) return [];
            var files = Directory.GetFiles(directory);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            var sb = new StringBuilder(files.Length * 32);
            foreach (var f in files)
            {
                var info = new FileInfo(f);
                sb.Append(info.Name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
            var fingerprint = sb.ToString();
            if (DirectoryCache.TryGetValue(directory, out var cached) && cached.Fingerprint == fingerprint)
                return cached.Entries;
            var scanned = ScanCustomDirectory(directory, files);
            DirectoryCache[directory] = new DirectorySnapshot(fingerprint, scanned);
            return scanned;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static IReadOnlyList<CustomCatalogEntry> ScanCustomDirectory(string directory, string[] files)
    {
        var entries = new Dictionary<string, CustomCatalogEntry>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var fileMetadataByStem = new Dictionary<string, (string? Label, string? Description, string[] Tags)>(StringComparer.OrdinalIgnoreCase);
        var fileMetadataByFileName = new Dictionary<string, (string? Id, string? Label, string? Description, string[] Tags)>(StringComparer.OrdinalIgnoreCase);

        void Put(CustomCatalogEntry entry)
        {
            if (entry.Info.Id.Equals(OffId, StringComparison.OrdinalIgnoreCase)) return;
            if (!entries.ContainsKey(entry.Info.Id))
            {
                if (entries.Count >= MaxCustomTimbres) return;
                order.Add(entry.Info.Id);
            }
            entries[entry.Info.Id] = entry;
        }

        // Pass 1: optional catalog.json / sounds.json manifest (can declare recipes AND metadata for audio files).
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.Equals("catalog.json", StringComparison.OrdinalIgnoreCase) &&
                !name.Equals("sounds.json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsUnsafeFile(file, MaxAudioFileBytes)) continue;
            ParseCatalogManifest(directory, file, Put, fileMetadataByFileName);
        }

        // Pass 2: collect audio stems so sidecar <stem>.json files are recognized as metadata for <stem>.wav/.mp3.
        var audioFiles = new List<(string Path, string Stem, string Ext)>();
        var audioStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files)
        {
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext == ".wav" || ExternalAudioExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                if (IsUnsafeFile(file, MaxAudioFileBytes)) continue;
                var stem = SanitizeTimbreId(Path.GetFileNameWithoutExtension(file));
                if (stem.Length == 0 || stem.Equals(OffId, StringComparison.OrdinalIgnoreCase)) continue;
                audioFiles.Add((file, stem, ext));
                audioStems.Add(stem);
            }
        }

        // Pass 3: standalone .json recipe files OR audio sidecar metadata files.
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("catalog.json", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("sounds.json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (IsUnsafeFile(file, 512 * 1024)) continue;
            var stem = SanitizeTimbreId(Path.GetFileNameWithoutExtension(file));
            if (stem.Length == 0) continue;
            if (TryParseSingleJsonFile(file, stem, out var recipe, out var sidecar))
            {
                if (recipe is not null) Put(recipe);
                else if (sidecar is { } meta && audioStems.Contains(stem)) fileMetadataByStem[stem] = meta;
            }
        }

        // Pass 4: audio files (.wav first-class + optional external audio formats).
        foreach (var (file, stem, ext) in audioFiles)
        {
            var fileName = Path.GetFileName(file);
            string id = stem;
            string label = Path.GetFileNameWithoutExtension(file);
            string description = ext == ".wav" ? $"用户自定义 WAV 音色（{fileName}）" : $"用户自定义 {ext.TrimStart('.').ToUpperInvariant()} 音色（{fileName}）";
            string[] tags = ["custom"];

            if (fileMetadataByFileName.TryGetValue(fileName, out var catMeta))
            {
                if (!string.IsNullOrWhiteSpace(catMeta.Id)) id = SanitizeTimbreId(catMeta.Id);
                if (!string.IsNullOrWhiteSpace(catMeta.Label)) label = catMeta.Label!;
                if (!string.IsNullOrWhiteSpace(catMeta.Description)) description = catMeta.Description!;
                if (catMeta.Tags.Length > 0) tags = catMeta.Tags;
            }
            if (fileMetadataByStem.TryGetValue(stem, out var sideMeta))
            {
                if (!string.IsNullOrWhiteSpace(sideMeta.Label)) label = sideMeta.Label!;
                if (!string.IsNullOrWhiteSpace(sideMeta.Description)) description = sideMeta.Description!;
                if (sideMeta.Tags.Length > 0) tags = sideMeta.Tags;
            }
            if (id.Length == 0 || id.Equals(OffId, StringComparison.OrdinalIgnoreCase)) continue;

            if (ext == ".wav")
            {
                var validWav = HasValidWaveHeader(file);
                var playable = validWav && IsSupported;
                var reason = !validWav
                    ? "文件不是有效的 RIFF/WAVE PCM 音频"
                    : (!IsSupported ? "当前平台缺少音频播放器" : null);
                Put(new CustomCatalogEntry(new SoundTimbreInfo(
                    id, label, description, tags, SoundPresetSource.CustomWav, playable, file, reason)));
            }
            else
            {
                var player = ResolveExternalAudioPlayer(ext);
                var playable = player is not null;
                var reason = playable ? null : $"当前环境缺少外部解码器，建议转为 .wav 或在 PATH 安装 ffplay";
                Put(new CustomCatalogEntry(new SoundTimbreInfo(
                    id, label, description, tags, SoundPresetSource.CustomExternal, playable, file, reason)));
            }
        }

        var list = new List<CustomCatalogEntry>(order.Count);
        foreach (var id in order)
            list.Add(entries[id]);
        return list;
    }

    private static void ParseCatalogManifest(
        string directory,
        string file,
        Action<CustomCatalogEntry> put,
        Dictionary<string, (string? Id, string? Label, string? Description, string[] Tags)> fileMeta)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in root.EnumerateArray())
                    ParseCatalogItem(directory, file, null, item, put, fileMeta);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("sounds", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in arr.EnumerateArray())
                        ParseCatalogItem(directory, file, null, item, put, fileMeta);
                }
                else
                {
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.Object)
                            ParseCatalogItem(directory, file, prop.Name, prop.Value, put, fileMeta);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
    }

    private static void ParseCatalogItem(
        string directory,
        string sourceFile,
        string? fallbackId,
        JsonElement item,
        Action<CustomCatalogEntry> put,
        Dictionary<string, (string? Id, string? Label, string? Description, string[] Tags)> fileMeta)
    {
        if (item.ValueKind != JsonValueKind.Object) return;
        var rawId = ReadOptionalString(item, "id") ?? fallbackId;
        var label = ReadOptionalString(item, "label");
        var desc = ReadOptionalString(item, "description");
        var tags = ReadTags(item);

        if (ReadOptionalString(item, "file") is { Length: > 0 } relFile)
        {
            var safeName = Path.GetFileName(relFile.Trim());
            if (safeName.Length > 0 && string.Equals(safeName, relFile.Trim(), StringComparison.Ordinal))
            {
                fileMeta[safeName] = (rawId, label, desc, tags);
            }
            return;
        }

        if (TryParseRecipeObject(item, rawId, sourceFile, out var recipe))
            put(recipe);
    }

    private static bool TryParseSingleJsonFile(
        string file,
        string fallbackId,
        out CustomCatalogEntry? recipe,
        out (string? Label, string? Description, string[] Tags)? sidecar)
    {
        recipe = null;
        sidecar = null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (TryParseRecipeObject(root, fallbackId, file, out var parsedRecipe))
            {
                recipe = parsedRecipe;
                return true;
            }
            var label = ReadOptionalString(root, "label");
            var desc = ReadOptionalString(root, "description");
            var tags = ReadTags(root);
            if (label is not null || desc is not null || tags.Length > 0)
            {
                sidecar = (label, desc, tags);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return false;
    }

    private static bool TryParseRecipeObject(JsonElement obj, string? fallbackId, string sourceFile, out CustomCatalogEntry entry)
    {
        entry = default!;
        if (!obj.TryGetProperty("notes", out var notesEl) || notesEl.ValueKind != JsonValueKind.Array)
            return false;

        var id = SanitizeTimbreId(ReadOptionalString(obj, "id") ?? fallbackId ?? "");
        if (id.Length == 0 || id.Equals(OffId, StringComparison.OrdinalIgnoreCase))
            return false;

        var notes = new List<SoundSynthNote>();
        var maxEnd = 0.0;
        foreach (var n in notesEl.EnumerateArray())
        {
            if (notes.Count >= MaxRecipeNotes) break;
            if (n.ValueKind != JsonValueKind.Object) continue;
            double freq = 0;
            if (n.TryGetProperty("freq", out var freqEl) && freqEl.ValueKind == JsonValueKind.Number && freqEl.TryGetDouble(out var f))
                freq = f;
            else if (n.TryGetProperty("freqHz", out var freqHzEl) && freqHzEl.ValueKind == JsonValueKind.Number && freqHzEl.TryGetDouble(out var f2))
                freq = f2;
            else if (ReadOptionalString(n, "note") is { Length: > 0 } noteName && TryParseNoteFrequency(noteName, out var f3))
                freq = f3;

            if (!double.IsFinite(freq) || freq < 60.0 || freq > 8000.0) continue;
            var start = ReadOptionalDouble(n, "start") ?? ReadOptionalDouble(n, "startSec") ?? 0.0;
            var duration = ReadOptionalDouble(n, "duration") ?? ReadOptionalDouble(n, "durationSec") ?? 0.18;
            var gain = ReadOptionalDouble(n, "gain") ?? 0.36;
            if (!double.IsFinite(start) || !double.IsFinite(duration) || !double.IsFinite(gain)) continue;
            start = Math.Clamp(start, 0.0, MaxRecipeDurationSeconds - 0.02);
            duration = Math.Clamp(duration, 0.02, MaxRecipeDurationSeconds - start);
            gain = Math.Clamp(gain, 0.02, 1.0);
            var wave = ParseWaveform(ReadOptionalString(n, "wave"));
            notes.Add(new SoundSynthNote(freq, start, duration, gain, wave));
            maxEnd = Math.Max(maxEnd, start + duration);
        }
        if (notes.Count == 0) return false;

        var totalDuration = ReadOptionalDouble(obj, "durationSec") ?? ReadOptionalDouble(obj, "duration") ?? (maxEnd + 0.02);
        if (!double.IsFinite(totalDuration)) totalDuration = maxEnd + 0.02;
        totalDuration = Math.Clamp(totalDuration, Math.Min(maxEnd, MaxRecipeDurationSeconds), MaxRecipeDurationSeconds);

        var label = ReadOptionalString(obj, "label") ?? id;
        var description = ReadOptionalString(obj, "description") ?? $"自定义合成音色（{notes.Count} 音，{totalDuration:0.##}s）";
        var tags = ReadTags(obj);
        if (tags.Length == 0) tags = ["custom", "recipe"];

        entry = new CustomCatalogEntry(
            new SoundTimbreInfo(id, label, description, tags, SoundPresetSource.CustomRecipe,
                Playable: IsSupported, SourcePath: sourceFile,
                UnavailableReason: IsSupported ? null : "当前平台缺少音频播放器"),
            totalDuration,
            notes.ToArray());
        return true;
    }

    private static SoundWaveform ParseWaveform(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "triangle" or "tri" => SoundWaveform.Triangle,
        "bell" => SoundWaveform.Bell,
        "marimba" => SoundWaveform.Marimba,
        "warm_alert" or "warmalert" or "alert" => SoundWaveform.WarmAlert,
        _ => SoundWaveform.Sine
    };

    private static bool IsUnsafeFile(string path, long maxBytes)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return true;
            var len = new FileInfo(path).Length;
            return len <= 0 || len > maxBytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool HasValidWaveHeader(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[12];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(header) < 12) return false;
            return header[0] == (byte)'R' && header[1] == (byte)'I' && header[2] == (byte)'F' && header[3] == (byte)'F' &&
                   header[8] == (byte)'W' && header[9] == (byte)'A' && header[10] == (byte)'V' && header[11] == (byte)'E';
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string SanitizeTimbreId(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.')
                sb.Append(ch);
            else if (char.IsWhiteSpace(ch))
                sb.Append('-');
        }
        return sb.ToString().Trim('-', '.', '_');
    }

    private static string? ReadOptionalString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(el.GetString())
            ? el.GetString()!.Trim()
            : null;

    private static double? ReadOptionalDouble(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var v)
            ? v
            : null;

    private static string[] ReadTags(JsonElement obj)
    {
        if (!obj.TryGetProperty("tags", out var el) || el.ValueKind != JsonValueKind.Array) return [];
        var list = new List<string>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
            {
                var tag = item.GetString()!.Trim();
                if (!list.Contains(tag, StringComparer.OrdinalIgnoreCase))
                    list.Add(tag);
            }
        }
        return list.ToArray();
    }

    private static bool PlayBuiltin(string id, bool synchronous)
    {
        if (OperatingSystem.IsLinux())
            return PlayWavBytesLinux(SynthesizeWav(id), synchronous);
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var wave = BuiltinWaveCache.GetOrAdd(id, static key => PinnedWave.Create(SynthesizeWav(key)));
            var flags = SndMemory | SndNoDefault | (synchronous ? SndSync : SndAsync);
            return PlaySoundW(wave.Pointer, nint.Zero, flags);
        }
        catch
        {
            return false;
        }
    }

    private static bool PlayCustomWavFile(string filePath, bool synchronous)
    {
        if (IsUnsafeFile(filePath, MaxAudioFileBytes) || !HasValidWaveHeader(filePath)) return false;
        if (OperatingSystem.IsLinux())
        {
            var player = ResolveLinuxWavPlayer();
            if (player is null) return false;
            return RunPlayerProcess(player.Value.Exe, [.. player.Value.Args, filePath], synchronous);
        }
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var stamp = File.GetLastWriteTimeUtc(filePath).Ticks;
            if (!CustomWaveCache.TryGetValue(filePath, out var wave) || wave.StampTicks != stamp)
            {
                var bytes = File.ReadAllBytes(filePath);
                if (CustomWaveCache.Count >= MaxCachedCustomWaves)
                    CustomWaveCache.Clear();
                wave = PinnedWave.Create(bytes, stamp);
                CustomWaveCache[filePath] = wave;
            }
            var flags = SndMemory | SndNoDefault | (synchronous ? SndSync : SndAsync);
            return PlaySoundW(wave.Pointer, nint.Zero, flags);
        }
        catch
        {
            return false;
        }
    }

    private static bool PlayWavBytes(byte[] wav, string? cacheKey, long stampTicks, bool synchronous)
    {
        if (OperatingSystem.IsLinux())
            return PlayWavBytesLinux(wav, synchronous);
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var wave = cacheKey is not null
                ? CustomWaveCache.AddOrUpdate(cacheKey, _ => PinnedWave.Create(wav, stampTicks), (_, _) => PinnedWave.Create(wav, stampTicks))
                : PinnedWave.Create(wav, stampTicks);
            var flags = SndMemory | SndNoDefault | (synchronous ? SndSync : SndAsync);
            if (!synchronous)
            {
                // Keep ephemeral pinned buffer alive long enough for async winmm playback.
                var keepAlive = wave;
                var ok = PlaySoundW(keepAlive.Pointer, nint.Zero, flags);
                if (ok && cacheKey is null)
                    _ = Task.Delay(6000).ContinueWith(_ => GC.KeepAlive(keepAlive), TaskScheduler.Default);
                return ok;
            }
            return PlaySoundW(wave.Pointer, nint.Zero, flags);
        }
        catch
        {
            return false;
        }
    }

    private static bool PlayWavBytesLinux(byte[] wav, bool synchronous)
    {
        var player = ResolveLinuxWavPlayer();
        if (player is null) return false;
        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"fui-sfx-{Environment.ProcessId}-{Guid.NewGuid():N}.wav");
            PlatformFs.WritePrivateBytesAtomic(tmp, wav);
            var ok = RunPlayerProcess(player.Value.Exe, [.. player.Value.Args, tmp], synchronous, deleteAfter: tmp);
            if (!ok) { try { File.Delete(tmp); } catch { } }
            return ok;
        }
        catch
        {
            return false;
        }
    }

    private static bool PlayExternalAudioFile(string filePath, bool synchronous)
    {
        if (IsUnsafeFile(filePath, MaxAudioFileBytes)) return false;
        var player = ResolveExternalAudioPlayer(Path.GetExtension(filePath));
        if (player is null) return false;
        return RunPlayerProcess(player.Value.Exe, [.. player.Value.Args, filePath], synchronous);
    }

    private static bool RunPlayerProcess(string exe, string[] args, bool synchronous, string? deleteAfter = null)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);
            var proc = Process.Start(psi);
            if (proc is null) return false;
            try { proc.StandardInput.Close(); } catch { }
            if (synchronous)
            {
                try { proc.WaitForExit(6000); }
                finally
                {
                    proc.Dispose();
                    if (deleteAfter is not null) try { File.Delete(deleteAfter); } catch { }
                }
            }
            else
            {
                _ = Task.Run(() =>
                {
                    try { proc.WaitForExit(10000); }
                    finally
                    {
                        proc.Dispose();
                        if (deleteAfter is not null) try { File.Delete(deleteAfter); } catch { }
                    }
                });
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (string Exe, string[] Args)? ResolveLinuxWavPlayer()
    {
        (string Name, string[] Args)[] candidates =
        [
            ("pw-play", []),
            ("paplay", []),
            ("aplay", ["-q"])
        ];
        return ResolveFirstOnPath(candidates);
    }

    private static (string Exe, string[] Args)? ResolveExternalAudioPlayer(string ext)
    {
        if (OperatingSystem.IsLinux())
        {
            (string Name, string[] Args)[] linuxCandidates =
            [
                ("pw-play", []),
                ("ffplay", ["-nodisp", "-autoexit", "-loglevel", "quiet"])
            ];
            return ResolveFirstOnPath(linuxCandidates);
        }
        if (OperatingSystem.IsWindows())
        {
            (string Name, string[] Args)[] winCandidates =
            [
                ("ffplay.exe", ["-nodisp", "-autoexit", "-loglevel", "quiet"]),
                ("ffplay", ["-nodisp", "-autoexit", "-loglevel", "quiet"])
            ];
            return ResolveFirstOnPath(winCandidates);
        }
        return null;
    }

    private static (string Exe, string[] Args)? ResolveFirstOnPath((string Name, string[] Args)[] candidates)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVar)) return null;
        foreach (var (name, args) in candidates)
        {
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var full = Path.Combine(dir.Trim(), name);
                    if (OperatingSystem.IsWindows() ? File.Exists(full) : PlatformFs.IsExecutableFile(full))
                        return (full, args);
                }
                catch (ArgumentException)
                {
                }
            }
        }
        return null;
    }

    private static short[] RenderNotes(double totalSeconds, SoundSynthNote[] notes)
    {
        var count = Math.Max(1, (int)Math.Ceiling(totalSeconds * SampleRate));
        var mix = new double[count];
        foreach (var note in notes)
        {
            var startIdx = Math.Max(0, (int)(note.StartSec * SampleRate));
            var len = Math.Max(1, (int)(note.DurationSec * SampleRate));
            var endIdx = Math.Min(count, startIdx + len);
            var attackSamples = Math.Max(1, (int)(0.006 * SampleRate));
            for (var i = startIdx; i < endIdx; i++)
            {
                var local = i - startIdx;
                var t = local / (double)SampleRate;
                var progress = local / (double)len;
                var attack = local < attackSamples ? local / (double)attackSamples : 1.0;
                var decayRate = note.Wave switch
                {
                    SoundWaveform.Marimba => 7.0,
                    SoundWaveform.Bell => 5.2,
                    SoundWaveform.WarmAlert => 3.5,
                    _ => 4.6
                };
                var envelope = attack * Math.Exp(-decayRate * progress) * (1.0 - Math.Pow(progress, 6));
                var phase = 2.0 * Math.PI * note.FreqHz * t;
                var sample = note.Wave switch
                {
                    SoundWaveform.Triangle => 0.72 * Triangle(phase) + 0.28 * Math.Sin(phase),
                    SoundWaveform.Bell => 0.72 * Math.Sin(phase) + 0.20 * Math.Sin(2.0 * phase) * Math.Exp(-3.0 * progress) +
                                          0.08 * Math.Sin(3.0 * phase) * Math.Exp(-5.5 * progress),
                    SoundWaveform.Marimba => 0.80 * Math.Sin(phase) + 0.20 * Math.Sin(4.0 * phase) * Math.Exp(-10.0 * progress),
                    SoundWaveform.WarmAlert => 0.65 * Math.Sin(phase) + 0.25 * Triangle(phase) + 0.10 * Math.Sin(2.0 * phase),
                    _ => Math.Sin(phase)
                };
                mix[i] += sample * note.Gain * envelope;
            }
        }

        var peak = 0.0;
        for (var i = 0; i < count; i++)
        {
            var abs = Math.Abs(mix[i]);
            if (abs > peak) peak = abs;
        }
        var scale = peak > 0.88 ? 0.88 / peak : 1.0;

        var pcm = new short[count];
        for (var i = 0; i < count; i++)
        {
            var clamped = Math.Clamp(mix[i] * scale, -1.0, 1.0);
            pcm[i] = (short)Math.Round(clamped * short.MaxValue);
        }
        return pcm;
    }

    private static double Triangle(double radians)
    {
        var frac = (radians / (2.0 * Math.PI)) % 1.0;
        if (frac < 0) frac += 1.0;
        return 4.0 * Math.Abs(frac - 0.5) - 1.0;
    }

    private static byte[] EncodePcm16Wav(short[] samples)
    {
        var dataBytes = samples.Length * 2;
        var wav = new byte[44 + dataBytes];
        wav[0] = (byte)'R'; wav[1] = (byte)'I'; wav[2] = (byte)'F'; wav[3] = (byte)'F';
        WriteInt32(wav, 4, 36 + dataBytes);
        wav[8] = (byte)'W'; wav[9] = (byte)'A'; wav[10] = (byte)'V'; wav[11] = (byte)'E';
        wav[12] = (byte)'f'; wav[13] = (byte)'m'; wav[14] = (byte)'t'; wav[15] = (byte)' ';
        WriteInt32(wav, 16, 16);
        WriteInt16(wav, 20, 1);
        WriteInt16(wav, 22, 1);
        WriteInt32(wav, 24, SampleRate);
        WriteInt32(wav, 28, SampleRate * 2);
        WriteInt16(wav, 32, 2);
        WriteInt16(wav, 34, 16);
        wav[36] = (byte)'d'; wav[37] = (byte)'a'; wav[38] = (byte)'t'; wav[39] = (byte)'a';
        WriteInt32(wav, 40, dataBytes);
        Buffer.BlockCopy(samples, 0, wav, 44, dataBytes);
        return wav;
    }

    private static void WriteInt16(byte[] dst, int offset, short value)
    {
        dst[offset] = (byte)(value & 0xFF);
        dst[offset + 1] = (byte)((value >> 8) & 0xFF);
    }

    private static void WriteInt32(byte[] dst, int offset, int value)
    {
        dst[offset] = (byte)(value & 0xFF);
        dst[offset + 1] = (byte)((value >> 8) & 0xFF);
        dst[offset + 2] = (byte)((value >> 16) & 0xFF);
        dst[offset + 3] = (byte)((value >> 24) & 0xFF);
    }

    [GeneratedRegex("^([A-Ga-g])([#bB]?)(-?\\d+)$", RegexOptions.CultureInvariant)]
    private static partial Regex NoteNameRegex();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern bool PlaySoundW(nint pszSound, nint hmod, uint fdwSound);
}

/// <summary>
/// 跨进程（多开 FUI 窗口 + FumoHost 扩展）音频仲裁闸门：
/// 1) 统一服从人类总静音开关（<c>fui/settings.json</c> <c>notificationSound</c> 与 <c>FUI_NOTIFICATIONS</c> 环境变量）；
/// 2) 按事件指纹做跨进程防重，消除多开 FUI 窗口收到同一事件时的叠响；
/// 3) 为模型主动播报提供全局冷却并登记最近播报记录，便于回合结束去重。
/// </summary>
public static class SoundPlaybackGate
{
    private static readonly Lock LocalGate = new();
    private static readonly Dictionary<string, long> LocalStamps = new(StringComparer.OrdinalIgnoreCase);

    private sealed class GateState
    {
        public Dictionary<string, long> ChannelUtcMs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> FingerprintUtcMs { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public long LastModelPlayUtcMs { get; set; }
        public string? LastModelTimbre { get; set; }
    }

    public static bool IsEnvironmentMuted(IReadOnlyDictionary<string, string?>? environment = null)
    {
        string Get(string key) => environment is not null
            ? (environment.TryGetValue(key, out var v) ? v ?? "" : "")
            : (Environment.GetEnvironmentVariable(key) ?? "");

        var setting = Get("FUI_NOTIFICATIONS").Trim().ToLowerInvariant();
        return setting is "off" or "0" or "false" ||
               Get("FUI_NO_NOTIFY") == "1" ||
               Get("FUI_NO_DESKTOP_NOTIFY") == "1";
    }

    public static bool IsMasterSoundMuted(string? dataRoot, IReadOnlyDictionary<string, string?>? environment = null)
    {
        if (IsEnvironmentMuted(environment)) return true;
        if (string.IsNullOrWhiteSpace(dataRoot)) return false;
        try
        {
            var settingsPath = Path.Combine(Path.GetFullPath(dataRoot), "fui", "settings.json");
            if (!File.Exists(settingsPath)) return false;
            using var stream = new FileStream(settingsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("notificationSound", out var prop) &&
                prop.ValueKind == JsonValueKind.False)
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return false;
    }

    public static bool TryAcquireSlot(
        string? dataRoot,
        string channelKey,
        int channelCooldownMs,
        string? fingerprint = null,
        int fingerprintDedupeMs = 1500,
        bool isModelPlay = false,
        string? timbreId = null,
        long? nowUtcMs = null)
    {
        var now = nowUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (string.IsNullOrWhiteSpace(dataRoot))
        {
            return TryAcquireLocalOnly(channelKey, channelCooldownMs, fingerprint, fingerprintDedupeMs, now);
        }

        var statePath = Path.Combine(Path.GetFullPath(dataRoot), "runtime", "sound-gate.json");
        try
        {
            return WithGateLock(statePath, () =>
            {
                var state = ReadState(statePath);
                PruneStale(state, now);

                if (!string.IsNullOrWhiteSpace(fingerprint) && fingerprintDedupeMs > 0 &&
                    state.FingerprintUtcMs.TryGetValue(fingerprint, out var lastFp) &&
                    now - lastFp >= 0 && now - lastFp < fingerprintDedupeMs)
                {
                    return false;
                }

                if (channelCooldownMs > 0 &&
                    state.ChannelUtcMs.TryGetValue(channelKey, out var lastCh) &&
                    now - lastCh >= 0 && now - lastCh < channelCooldownMs)
                {
                    return false;
                }

                state.ChannelUtcMs[channelKey] = now;
                if (!string.IsNullOrWhiteSpace(fingerprint))
                    state.FingerprintUtcMs[fingerprint] = now;
                if (isModelPlay)
                {
                    state.LastModelPlayUtcMs = now;
                    state.LastModelTimbre = timbreId;
                }
                WriteState(statePath, state);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return TryAcquireLocalOnly(channelKey, channelCooldownMs, fingerprint, fingerprintDedupeMs, now);
        }
    }

    public static bool WasModelPlayedRecently(string? dataRoot, int windowMs, long? nowUtcMs = null)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || windowMs <= 0) return false;
        var now = nowUtcMs ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var statePath = Path.Combine(Path.GetFullPath(dataRoot), "runtime", "sound-gate.json");
        try
        {
            var state = ReadState(statePath);
            return state.LastModelPlayUtcMs > 0 && now - state.LastModelPlayUtcMs >= 0 &&
                   now - state.LastModelPlayUtcMs < windowMs;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool TryAcquireLocalOnly(string channelKey, int channelCooldownMs, string? fingerprint,
        int fingerprintDedupeMs, long now)
    {
        lock (LocalGate)
        {
            if (!string.IsNullOrWhiteSpace(fingerprint) && fingerprintDedupeMs > 0)
            {
                var fpKey = "fp:" + fingerprint;
                if (LocalStamps.TryGetValue(fpKey, out var lastFp) && now - lastFp >= 0 && now - lastFp < fingerprintDedupeMs)
                    return false;
            }
            var chKey = "ch:" + channelKey;
            if (channelCooldownMs > 0 && LocalStamps.TryGetValue(chKey, out var lastCh) &&
                now - lastCh >= 0 && now - lastCh < channelCooldownMs)
                return false;
            LocalStamps[chKey] = now;
            if (!string.IsNullOrWhiteSpace(fingerprint))
                LocalStamps["fp:" + fingerprint] = now;
            return true;
        }
    }

    private static T WithGateLock<T>(string statePath, Func<T> action)
    {
        if (OperatingSystem.IsWindows())
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(statePath.ToLowerInvariant())))[..16];
            using var mutex = new Mutex(false, $"Local\\FuFuCode.SoundGate.{hash}");
            var acquired = false;
            try
            {
                try { acquired = mutex.WaitOne(200); }
                catch (AbandonedMutexException) { acquired = true; }
                return action();
            }
            finally
            {
                if (acquired) try { mutex.ReleaseMutex(); } catch { }
            }
        }

        lock (LocalGate)
            return action();
    }

    private static GateState ReadState(string path)
    {
        if (!File.Exists(path)) return new GateState();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonSerializer.Deserialize<GateState>(stream) ?? new GateState();
    }

    private static void WriteState(string path, GateState state)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        PlatformFs.WritePrivateBytesAtomic(path, bytes);
    }

    private static void PruneStale(GateState state, long now)
    {
        const long retentionMs = 60_000;
        foreach (var key in state.ChannelUtcMs.Where(kv => now - kv.Value > retentionMs || kv.Value > now + 5_000).Select(kv => kv.Key).ToArray())
            state.ChannelUtcMs.Remove(key);
        foreach (var key in state.FingerprintUtcMs.Where(kv => now - kv.Value > retentionMs || kv.Value > now + 5_000).Select(kv => kv.Key).ToArray())
            state.FingerprintUtcMs.Remove(key);
    }
}
