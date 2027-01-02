using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Hosting;
using FuFuVrm;
using FuFuVrm.Avalonia;
using FuFuVrm.Stage;

namespace FuFuCode.Setup.Fancy.Visuals;

/// <summary>
/// Unified dual-mode Miku guide presenter:
/// - Drop-in VRM 3D slot: automatically loads a user-provided VRM/GLB/manifest from
///   --avatar, FUFUCODE_SETUP_AVATAR, or setup/fancy/avatar/ and renders it via FuFuVrm's
///   VrmCharacterView (defaulting to faithful MToon shading + shader preset switcher +
///   CharacterActionPlayer + 2-Bone IK ReachControl + LookAt + SpringBone).
/// - Clean default: when no external VRM file is bundled (respecting non-redistributable
///   third-party model licenses), renders the pure-code animated PixelMikuGuideControl.
/// </summary>
public sealed class MikuGuidePresenter : Panel
{
    private static readonly (string Name, Func<ToonShaderStyle> Factory)[] ShaderPresets =
    [
        ("MToon", ToonShaderStyle.CreateMToon),
        ("PopArt", ToonShaderStyle.CreatePopArtAnime),
        ("Cel", ToonShaderStyle.CreateClassicCel),
        ("Cyber", ToonShaderStyle.CreateHologramCyber)
    ];

    private readonly PixelMikuGuideControl _pixelGuide;
    private VrmCharacterView? _vrmView;
    private int _shaderPresetIndex;
    private bool _reducedMotion;

    public MikuGuidePresenter(string? explicitAvatarPath = null)
    {
        ClipToBounds = false;
        Background = Brushes.Transparent;

        _pixelGuide = new PixelMikuGuideControl();
        Children.Add(_pixelGuide);

        var discovered = ResolveDropInAvatarPath(explicitAvatarPath);
        if (!string.IsNullOrWhiteSpace(discovered))
            TryAttachVrmAvatar(discovered);
    }

    public bool IsUsingVrmModel => _vrmView is not null;
    public string LoadedAvatarLabel { get; private set; } = "像素初音（内置默认）";
    public string ActiveShaderName => ShaderPresets[_shaderPresetIndex].Name;

    public static string? ResolveDropInAvatarPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var env = Environment.GetEnvironmentVariable("FUFUCODE_SETUP_AVATAR");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return Path.GetFullPath(env);

        var candidates = new[]
        {
            Path.Combine(FancyModuleLoader.GetFancyDirectory(), "avatar"),
            Path.Combine(AppContext.BaseDirectory, "avatar")
        };

        foreach (var dir in candidates)
        {
            if (!Directory.Exists(dir)) continue;

            var manifest = Path.Combine(dir, "character.json");
            if (File.Exists(manifest)) return manifest;

            var guideVrm = Path.Combine(dir, "guide.vrm");
            if (File.Exists(guideVrm)) return guideVrm;

            var anyVrm = Directory.EnumerateFiles(dir, "*.vrm").FirstOrDefault()
                      ?? Directory.EnumerateFiles(dir, "*.glb").FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(anyVrm)) return anyVrm;
        }

        return null;
    }

    public bool TryAttachVrmAvatar(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return false;

        try
        {
            var view = new VrmCharacterView
            {
                ShaderStyle = ToonShaderStyle.CreateMToon(),
                TrackPointerWithLookAt = true,
                CameraInteractionEnabled = false,
                Force2DFallback = _reducedMotion,
                TargetFps = _reducedMotion ? 24 : 60
            };

            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                view.LoadFromManifest(path);
            else
                view.LoadAvatarFromFile(path);

            view.AutoFrame(AvatarFramingMode.UpperBody, horizontalOffset: -0.02f);
            var framedAfterLayout = false;
            view.PropertyChanged += (_, ev) =>
            {
                if (!framedAfterLayout && ev.Property == BoundsProperty &&
                    view.Bounds.Width > 20 && view.Bounds.Height > 20)
                {
                    framedAfterLayout = true;
                    view.AutoFrame(AvatarFramingMode.UpperBody, horizontalOffset: -0.02f);
                }
            };
            view.Controller.SetBaseMood(CharacterMood.Happy);
            view.Controller.Actions.TryPlay(CharacterAction.Wave, fadeSeconds: 0.25f);

            if (_vrmView is not null)
                Children.Remove(_vrmView);

            _vrmView = view;
            _pixelGuide.IsVisible = false;
            Children.Add(view);
            LoadedAvatarLabel = Path.GetFileNameWithoutExtension(path);
            return true;
        }
        catch
        {
            // Any corrupt/invalid VRM transparently falls back to PixelMikuGuideControl.
            _pixelGuide.IsVisible = true;
            return false;
        }
    }

    public string CycleShaderPreset()
    {
        _shaderPresetIndex = (_shaderPresetIndex + 1) % ShaderPresets.Length;
        if (_vrmView is not null)
        {
            _vrmView.ShaderStyle = ShaderPresets[_shaderPresetIndex].Factory();
            _vrmView.RequestRedraw();
        }
        return ActiveShaderName;
    }

    public void SetReducedMotion(bool reduced)
    {
        _reducedMotion = reduced;
        _pixelGuide.ReducedMotion = reduced;
        if (_vrmView is not null)
        {
            _vrmView.Force2DFallback = reduced;
            _vrmView.TargetFps = reduced ? 24 : 60;
        }
    }

    public void SetAct(GuideActPose pose, StageMood mood, string? speechLine = null)
    {
        _pixelGuide.Mood = mood;
        _pixelGuide.Pose = pose;
        if (!string.IsNullOrWhiteSpace(speechLine))
            _pixelGuide.TriggerSpeech(Math.Clamp(speechLine.Length * 0.065f, 0.8f, 2.8f));

        if (_vrmView is null) return;

        var (action, charMood, yaw) = pose switch
        {
            GuideActPose.WelcomeWave => (CharacterAction.Wave, CharacterMood.Happy, 8f),
            GuideActPose.DisclaimerAttention => (CharacterAction.Listen, CharacterMood.Focused, 12f),
            GuideActPose.AuditScan => (CharacterAction.Think, CharacterMood.Focused, 10f),
            GuideActPose.ConfigPoint => (CharacterAction.Present, CharacterMood.Happy, 14f),
            GuideActPose.InstallEncore => (CharacterAction.Cheer, CharacterMood.Happy, 4f),
            GuideActPose.CompleteCheer => (CharacterAction.Cheer, CharacterMood.Happy, 0f),
            GuideActPose.TwilightFarewell => (CharacterAction.Bow, CharacterMood.Sad, 0f),
            _ => (CharacterAction.Idle, CharacterMood.Neutral, 0f)
        };

        _vrmView.Controller.SetFacingYawDegrees(yaw);
        _vrmView.Controller.SetBaseMood(charMood);
        _vrmView.Controller.Actions.TryPlay(action, fadeSeconds: 0.25f, repeat: pose == GuideActPose.InstallEncore);
        if (!string.IsNullOrWhiteSpace(speechLine))
            _vrmView.Controller.FeedSpeechText(speechLine);
    }

    public void PulseReaction(bool positive = true)
    {
        _pixelGuide.InjectImpulse(positive ? 1.0f : 0.7f);
        if (_vrmView is null) return;

        _vrmView.Controller.ApplyPhysicsImpulse(new Vector3(0f, positive ? 1.2f : -0.6f, 0.4f));
        _vrmView.Controller.TriggerMoodReaction(positive ? CharacterMood.Happy : CharacterMood.Surprised, 1.2f);
        if (positive)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Nod, fadeSeconds: 0.18f);
    }

    public void SpeakCue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _pixelGuide.TriggerSpeech(Math.Clamp(text.Length * 0.06f, 0.7f, 2.4f));
        _vrmView?.Controller.FeedSpeechText(text);
    }

    public void PointAtControl(Control? target)
    {
        if (target is null)
        {
            ClearPoint();
            return;
        }

        if (_vrmView is not null)
        {
            _vrmView.ReachControl(ArmSide.Right, target, weight: 0.88f, planeZOffset: 0.28f);
            if (_vrmView.TryProjectControlToWorld(target, out var worldPt, 0.5f))
                _vrmView.Controller.LookAtWorld(worldPt);
            return;
        }

        var center = new Point(target.Bounds.Width * 0.5, target.Bounds.Height * 0.5);
        var mapped = target.TranslatePoint(center, _pixelGuide);
        _pixelGuide.SetReachTarget(mapped);
    }

    public void ClearPoint()
    {
        _pixelGuide.SetReachTarget(null);
        _vrmView?.ReleaseArm(ArmSide.Right);
    }

    public void UpdatePointerInWindow(Point windowPoint, Size windowSize)
    {
        if (windowSize.Width <= 1 || windowSize.Height <= 1) return;
        var nx = (float)((windowPoint.X / windowSize.Width) * 2.0 - 1.0);
        var ny = (float)(1.0 - (windowPoint.Y / windowSize.Height) * 2.0);
        _pixelGuide.SetGazeNormalized(nx, ny);
        _vrmView?.Controller.LookAtNormalized(nx, ny);
    }

    public void ClearGaze()
    {
        _pixelGuide.ClearGaze();
        _vrmView?.Controller.ClearLookAt();
    }
}
