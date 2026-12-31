using FuFuCode.Extensions.Sdk;

namespace FuFuCode.Fui;

internal sealed record FuiSoundPreset(
    string Id,
    string Label,
    string Description,
    bool IsCustom = false,
    bool Playable = true,
    string? SourcePath = null);

internal enum FuiNotificationEventKind
{
    Complete,
    Attention,
    Error,
    Background
}

/// <summary>
/// FUI 音频适配层：薄包装 <see cref="SoundLibrary"/>（统一内置音色 + <c>&lt;dataRoot&gt;/sounds/</c> 自定义音色目录），
/// 保持 FUI 设置、试听、快捷键与桌面端/扩展使用完全同一份音色真相源。
/// </summary>
internal static class FuiAudioPlayer
{
    internal const string OffId = SoundLibrary.OffId;
    internal const string DefaultCompleteId = SoundLibrary.DefaultCompleteId;
    internal const string DefaultAttentionId = SoundLibrary.DefaultAttentionId;
    internal const string DefaultErrorId = SoundLibrary.DefaultErrorId;
    internal const string DefaultBackgroundId = SoundLibrary.DefaultBackgroundId;

    private static volatile string? _defaultDataRoot;

    internal static readonly FuiSoundPreset[] Presets =
        SoundLibrary.BuiltinPresetsWithOff.Select(ToPreset).ToArray();

    internal static readonly string[] PresetIds =
        Presets.Select(p => p.Id).ToArray();

    internal static void ConfigureDataRoot(string? dataRoot)
    {
        if (!string.IsNullOrWhiteSpace(dataRoot))
            _defaultDataRoot = Path.GetFullPath(dataRoot);
    }

    internal static string? ConfiguredDataRoot => _defaultDataRoot;

    internal static FuiSoundPreset[] AllPresets(string? dataRoot = null) =>
        SoundLibrary.ListTimbres(dataRoot ?? _defaultDataRoot, includeOff: true)
            .Select(ToPreset)
            .ToArray();

    internal static string[] AllPresetIds(string? dataRoot = null) =>
        AllPresets(dataRoot).Select(p => p.Id).ToArray();

    /// <summary>Global test hook: suppresses actual OS speaker output during automated tests.</summary>
    internal static bool SuppressPlaybackForTests
    {
        get => SoundLibrary.SuppressPlaybackForTests;
        set => SoundLibrary.SuppressPlaybackForTests = value;
    }

    internal static bool IsSupported => SoundLibrary.IsSupported;

    internal static string NormalizeId(string? raw, string fallback, string? dataRoot = null) =>
        SoundLibrary.NormalizeId(raw, fallback, dataRoot ?? _defaultDataRoot);

    internal static bool TryNormalizeId(string? raw, out string normalized, string? dataRoot = null) =>
        SoundLibrary.TryNormalizeId(raw, out normalized, dataRoot ?? _defaultDataRoot);

    internal static string LabelFor(string? id, string? dataRoot = null) =>
        SoundLibrary.LabelFor(id, dataRoot ?? _defaultDataRoot);

    internal static string SoundIdFor(FuiSettings settings, FuiNotificationEventKind kind, string? dataRoot = null)
    {
        if (!settings.NotificationSound) return OffId;
        var root = dataRoot ?? _defaultDataRoot;
        return kind switch
        {
            FuiNotificationEventKind.Complete => NormalizeId(settings.SoundOnComplete, DefaultCompleteId, root),
            FuiNotificationEventKind.Attention => NormalizeId(settings.SoundOnAttention, DefaultAttentionId, root),
            FuiNotificationEventKind.Error => NormalizeId(settings.SoundOnError, DefaultErrorId, root),
            FuiNotificationEventKind.Background => NormalizeId(settings.SoundOnBackground, DefaultBackgroundId, root),
            _ => OffId
        };
    }

    internal static bool Play(string? timbreId, bool synchronous = false, string? dataRoot = null) =>
        SoundLibrary.Play(timbreId, dataRoot ?? _defaultDataRoot, synchronous);

    /// <summary>Builds a valid 16-bit mono 44.1 kHz RIFF/WAVE buffer for the given preset or custom recipe.</summary>
    internal static byte[] SynthesizeWav(string timbreId, string? dataRoot = null) =>
        SoundLibrary.SynthesizeWav(timbreId, dataRoot ?? _defaultDataRoot);

    private static FuiSoundPreset ToPreset(SoundTimbreInfo info) =>
        new(info.Id, info.Label, info.Description,
            IsCustom: info.Source != SoundPresetSource.Builtin,
            Playable: info.Playable,
            SourcePath: info.SourcePath);
}
