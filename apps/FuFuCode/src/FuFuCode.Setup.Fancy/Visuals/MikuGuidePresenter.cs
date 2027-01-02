using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FuFuCode.Setup.Hosting;
using FuFuVrm;
using FuFuVrm.Avalonia;
using FuFuVrm.Stage;

namespace FuFuCode.Setup.Fancy.Visuals;

/// <summary>
/// Unified dual-mode Miku guide presenter:
/// - GitHub default: zero-lag hi-bit pixel Miku with live 7-direction mouse eye tracking and rich
///   option-hover / option-selection reactivity across all acts.
/// - Local drop-in 3D VRM slot: auto-loads local VRM with balanced MToon lighting & wide open eyes.
/// - Strictly pauses whichever renderer is hidden (0% background 3D CPU/GPU when in Pixel Mode!).
/// </summary>
public sealed class MikuGuidePresenter : Panel
{
    private static readonly (string Name, Func<ToonShaderStyle> Factory)[] ShaderPresets =
    [
        ("MToon", CreateBalancedMToon),
        ("PopArt", ToonShaderStyle.CreatePopArtAnime),
        ("Cel", ToonShaderStyle.CreateClassicCel),
        ("Cyber", ToonShaderStyle.CreateHologramCyber)
    ];

    private readonly PixelMikuGuideControl _pixelGuide;
    private VrmCharacterView? _vrmView;
    private int _shaderPresetIndex;
    private bool _reducedMotion;
    private bool _preferVrmModel = true;

    public MikuGuidePresenter(string? explicitAvatarPath = null)
    {
        ClipToBounds = false;
        Background = Brushes.Transparent;

        _pixelGuide = new PixelMikuGuideControl();
        _pixelGuide.CharacterInteracted += ev => CharacterInteracted?.Invoke(ev);
        Children.Add(_pixelGuide);

        var discovered = ResolveDropInAvatarPath(explicitAvatarPath);
        if (!string.IsNullOrWhiteSpace(discovered))
            TryAttachVrmAvatar(discovered);
    }

    public bool HasVrmLoaded => _vrmView is not null;
    public bool IsUsingVrmModel => _vrmView is not null && _preferVrmModel;
    public string LoadedAvatarLabel { get; private set; } = "高精像素初音";
    public string ActiveShaderName => ShaderPresets[_shaderPresetIndex].Name;

    public event Action? PresentationModeChanged;
    public event Action<PixelInteractionEvent>? CharacterInteracted;

    private static ToonShaderStyle CreateBalancedMToon()
    {
        var style = ToonShaderStyle.CreateMToon();
        style.LightColor = new Vector3(0.76f, 0.77f, 0.80f);
        style.AmbientColor = new Vector3(0.14f, 0.15f, 0.18f);
        style.LightDirection = Vector3.Normalize(new Vector3(0.32f, 0.48f, 0.82f));
        return style;
    }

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
                ShaderStyle = CreateBalancedMToon(),
                TrackPointerWithLookAt = true,
                CameraInteractionEnabled = false,
                Force2DFallback = _reducedMotion,
                // Drive 3D stepping externally from the window's unified 30fps timer instead of unconstrained 144/240Hz vsync spin!
                AutoSimulationStepping = false,
                TargetFps = _reducedMotion ? 18 : 30
            };

            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                view.LoadFromManifest(path);
            }
            else
            {
                var doc = KeepGuideEyesOpen(VrmLoader.LoadFromFile(path));
                view.LoadAvatar(doc);
            }

            ApplyStageFraming(view);
            var framedAfterLayout = false;
            view.PropertyChanged += (_, ev) =>
            {
                if (!framedAfterLayout && ev.Property == BoundsProperty &&
                    view.Bounds.Width > 20 && view.Bounds.Height > 20)
                {
                    framedAfterLayout = true;
                    ApplyStageFraming(view);
                }
            };

            view.Controller.SetBaseMood(CharacterMood.Neutral);
            view.Controller.Actions.TryPlay(CharacterAction.Wave, fadeSeconds: 0.25f);

            if (_vrmView is not null)
                Children.Remove(_vrmView);

            _vrmView = view;
            Children.Add(view);
            _preferVrmModel = true;
            SyncActivePresenterVisibility();
            var title = view.Runtime.Document.Metadata.Title;
            LoadedAvatarLabel = !string.IsNullOrWhiteSpace(title) ? title : Path.GetFileNameWithoutExtension(path);
            PresentationModeChanged?.Invoke();
            return true;
        }
        catch
        {
            _preferVrmModel = false;
            SyncActivePresenterVisibility();
            return false;
        }
    }

    public bool ToggleVrmVsPixelMode()
    {
        if (_vrmView is null) return false;
        _preferVrmModel = !_preferVrmModel;
        SyncActivePresenterVisibility();
        PresentationModeChanged?.Invoke();
        return _preferVrmModel;
    }

    private void SyncActivePresenterVisibility()
    {
        var showVrm = _vrmView is not null && _preferVrmModel;
        if (_vrmView is not null)
        {
            _vrmView.IsVisible = showVrm;
            // CRITICAL for zero stutter: completely pause 3D VRM physics & GL loop when Pixel Mode is active!
            _vrmView.IsPaused = !showVrm;
        }
        _pixelGuide.IsVisible = !showVrm;
    }

    public bool HasActivePixelMotion => !IsUsingVrmModel && _pixelGuide.HasActiveMotion;

    public void AdvanceFrame(float dt)
    {
        if (IsUsingVrmModel)
        {
            if (_vrmView is not null && !_vrmView.IsPaused)
                _vrmView.AdvanceSimulation(dt);
        }
        else
        {
            _pixelGuide.AdvanceFrame(dt);
        }
    }

    private static void ApplyStageFraming(VrmCharacterView view)
    {
        view.AutoFrame(AvatarFramingMode.UpperBody, horizontalOffset: -0.02f);
        view.ZoomCamera(0.83f);
        view.Camera.Pan(0f, -0.015f);
        view.RequestRedraw();
    }

    private static VrmDocument KeepGuideEyesOpen(VrmDocument doc)
    {
        if (doc.Expressions.Count == 0) return doc;

        var changed = false;
        var updated = new Dictionary<string, VrmExpression>(doc.Expressions.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var (key, expr) in doc.Expressions)
        {
            if ((key.Equals("happy", StringComparison.OrdinalIgnoreCase) ||
                 key.Equals("relaxed", StringComparison.OrdinalIgnoreCase)) &&
                expr.MorphBindings.Count > 0)
            {
                var kept = new List<VrmMorphBinding>(expr.MorphBindings.Count);
                foreach (var bind in expr.MorphBindings)
                {
                    var targetName = ResolveMorphTargetName(doc, bind.MeshIndex, bind.MorphTargetIndex);
                    if (IsEyeClosingMorphName(targetName))
                    {
                        changed = true;
                        continue;
                    }
                    var w = key.Equals("happy", StringComparison.OrdinalIgnoreCase)
                        ? MathF.Min(bind.Weight, 0.65f)
                        : bind.Weight;
                    if (MathF.Abs(w - bind.Weight) > 1e-4f) changed = true;
                    kept.Add(bind with { Weight = w });
                }

                updated[key] = new VrmExpression
                {
                    Name = expr.Name,
                    IsBinary = expr.IsBinary,
                    OverrideBlink = expr.OverrideBlink,
                    OverrideLookAt = expr.OverrideLookAt,
                    OverrideMouth = expr.OverrideMouth,
                    MorphBindings = kept,
                    MaterialBindings = expr.MaterialBindings
                };
            }
            else
            {
                updated[key] = expr;
            }
        }

        if (!changed) return doc;

        return new VrmDocument
        {
            Metadata = doc.Metadata,
            Nodes = doc.Nodes,
            RootNodeIndices = doc.RootNodeIndices,
            Meshes = doc.Meshes,
            Skins = doc.Skins,
            Materials = doc.Materials,
            Textures = doc.Textures,
            HumanoidBones = doc.HumanoidBones,
            Expressions = updated,
            Colliders = doc.Colliders,
            SpringBoneChains = doc.SpringBoneChains,
            LookAt = doc.LookAt,
            Animations = doc.Animations,
            NodeConstraints = doc.NodeConstraints,
            FirstPersonMeshAnnotations = doc.FirstPersonMeshAnnotations,
            FirstPersonBoneIndex = doc.FirstPersonBoneIndex,
            FirstPersonBoneOffset = doc.FirstPersonBoneOffset,
            Diagnostics = doc.Diagnostics,
            VrmaLookAtNodeIndex = doc.VrmaLookAtNodeIndex,
            VrmaLookAtOffsetFromHeadBone = doc.VrmaLookAtOffsetFromHeadBone
        };
    }

    private static string ResolveMorphTargetName(VrmDocument doc, int meshIndex, int targetIndex)
    {
        if ((uint)meshIndex >= (uint)doc.Meshes.Count) return string.Empty;
        foreach (var prim in doc.Meshes[meshIndex].Primitives)
            if ((uint)targetIndex < (uint)prim.MorphTargets.Count)
                return prim.MorphTargets[targetIndex].Name ?? string.Empty;
        return string.Empty;
    }

    private static bool IsEyeClosingMorphName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        return name.Contains("はぅ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("笑い", StringComparison.OrdinalIgnoreCase)
            || name.Contains("まばたき", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ウィンク", StringComparison.OrdinalIgnoreCase)
            || name.Contains("ｳｨﾝｸ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("wink", StringComparison.OrdinalIgnoreCase)
            || name.Contains("blink", StringComparison.OrdinalIgnoreCase)
            || name.Contains("eye_close", StringComparison.OrdinalIgnoreCase)
            || name.Contains("eyeclose", StringComparison.OrdinalIgnoreCase)
            || name.Contains("eye_joy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("fcl_eye_joy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("fcl_eye_close", StringComparison.OrdinalIgnoreCase);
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
            _vrmView.TargetFps = reduced ? 20 : 30;
        }
    }

    public void SetAct(GuideActPose pose, StageMood mood, string? speechLine = null)
    {
        _pixelGuide.Mood = mood;
        _pixelGuide.Pose = pose;
        if (!string.IsNullOrWhiteSpace(speechLine))
            _pixelGuide.TriggerSpeech(Math.Clamp(speechLine.Length * 0.055f, 0.7f, 2.4f));

        if (_vrmView is null) return;

        var (action, baseMood, yaw) = pose switch
        {
            GuideActPose.WelcomeWave => (CharacterAction.Wave, CharacterMood.Neutral, 10f),
            GuideActPose.DisclaimerAttention => (CharacterAction.Listen, CharacterMood.Neutral, 12f),
            GuideActPose.AuditScan => (CharacterAction.Think, CharacterMood.Neutral, 10f),
            GuideActPose.ConfigPoint => (CharacterAction.Present, CharacterMood.Neutral, 14f),
            GuideActPose.InstallEncore => (CharacterAction.Cheer, CharacterMood.Neutral, 5f),
            GuideActPose.CompleteCheer => (CharacterAction.Cheer, CharacterMood.Neutral, 0f),
            GuideActPose.TwilightFarewell => (CharacterAction.Bow, CharacterMood.Neutral, 0f),
            _ => (CharacterAction.Idle, CharacterMood.Neutral, 0f)
        };

        _vrmView.Controller.SetFacingYawDegrees(yaw);
        _vrmView.Controller.SetBaseMood(baseMood);
        _vrmView.Controller.Actions.TryPlay(action, fadeSeconds: 0.25f, repeat: pose == GuideActPose.InstallEncore);
    }

    public void PulseReaction(bool positive = true)
    {
        _pixelGuide.InjectImpulse(positive ? 1.0f : 0.7f);
        if (_vrmView is null || !IsUsingVrmModel) return;

        _vrmView.Controller.ApplyPhysicsImpulse(new Vector3(0f, positive ? 1.1f : -0.5f, 0.35f));
        if (positive)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Nod, fadeSeconds: 0.18f);
    }

    public void SpeakCue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _pixelGuide.TriggerSpeech(Math.Clamp(text.Length * 0.055f, 0.7f, 2.2f));
    }

    public void OnOptionHovered(Control? target, PixelOptionIcon icon, OptionReactionTone tone, bool isPrimaryCta = false)
    {
        var mapped = MapControlCenter(target);
        _pixelGuide.SetOptionHover(mapped, icon, tone, isPrimaryCta);
        if (IsUsingVrmModel && _vrmView is not null && target is not null &&
            _vrmView.TryProjectControlToWorld(target, out var worldPt, 0.5f))
        {
            _vrmView.Controller.LookAtWorld(worldPt);
        }
    }

    public void ClearOptionHover() => _pixelGuide.ClearOptionHover();

    public void OnOptionSelected(Control? target, PixelOptionIcon icon, OptionReactionTone tone)
    {
        var mapped = MapControlCenter(target);
        _pixelGuide.ReactToOptionSelection(mapped, icon, tone);
        if (IsUsingVrmModel && _vrmView is not null)
        {
            if (target is not null && _vrmView.TryProjectControlToWorld(target, out var worldPt, 0.5f))
                _vrmView.Controller.LookAtWorld(worldPt);
            _vrmView.Controller.Actions.TryPlay(
                tone == OptionReactionTone.Caution ? CharacterAction.ShakeHead : CharacterAction.Nod,
                fadeSeconds: 0.2f);
        }
    }

    public void SetDisclaimerAccepted(bool accepted)
    {
        _pixelGuide.SetSubState(accepted ? PixelSubState.DisclaimerAccepted : PixelSubState.Default);
        if (accepted && IsUsingVrmModel && _vrmView is not null)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Nod, fadeSeconds: 0.2f);
    }

    public void SetAuditState(bool scanning, bool hasAlert)
    {
        var state = scanning
            ? PixelSubState.AuditScanning
            : hasAlert ? PixelSubState.AuditAlert : PixelSubState.AuditPassed;
        _pixelGuide.SetSubState(state);
        if (IsUsingVrmModel && _vrmView is not null && !scanning)
            _vrmView.Controller.Actions.TryPlay(hasAlert ? CharacterAction.ShakeHead : CharacterAction.Nod, fadeSeconds: 0.22f);
    }

    public void SetConfigTab(int tabIndex)
    {
        _pixelGuide.SetConfigTab(tabIndex);
        if (IsUsingVrmModel && _vrmView is not null)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Present, fadeSeconds: 0.22f);
    }

    public void SetInstallProgress(double fraction, bool moduleCompleted) =>
        _pixelGuide.SetInstallProgress(fraction, moduleCompleted);

    public void SetKeepFancyChoice(bool keepFancy) =>
        _pixelGuide.SetSubState(keepFancy ? PixelSubState.KeepFancyLoved : PixelSubState.AutoCleanupSalute);

    public void SetUninstallDangerWarning(bool active)
    {
        _pixelGuide.SetSubState(active ? PixelSubState.UninstallDangerWarn : PixelSubState.Default);
        if (IsUsingVrmModel && _vrmView is not null && active)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.ShakeHead, fadeSeconds: 0.22f);
    }

    public void PointAtControl(Control? target)
    {
        if (target is null) { ClearPoint(); return; }
        if (IsUsingVrmModel && _vrmView is not null)
        {
            _vrmView.ReachControl(ArmSide.Right, target, weight: 0.85f, planeZOffset: 0.28f);
            if (_vrmView.TryProjectControlToWorld(target, out var worldPt, 0.5f))
                _vrmView.Controller.LookAtWorld(worldPt);
            return;
        }
        _pixelGuide.SetReachTarget(MapControlCenter(target));
    }

    public void ClearPoint()
    {
        _pixelGuide.SetReachTarget(null);
        _vrmView?.ReleaseArm(ArmSide.Right);
    }

    public void UpdatePointerInWindow(Visual windowVisual, Point windowPoint, Size windowSize)
    {
        if (windowSize.Width <= 1 || windowSize.Height <= 1) return;
        var nx = (float)((windowPoint.X / windowSize.Width) * 2.0 - 1.0);
        var ny = (float)(1.0 - (windowPoint.Y / windowSize.Height) * 2.0);
        _pixelGuide.SetGazeNormalized(nx, ny);
        if (windowVisual.TranslatePoint(windowPoint, _pixelGuide) is { } localPt)
            _pixelGuide.UpdatePointerLocal(localPt);

        if (IsUsingVrmModel)
            _vrmView?.Controller.LookAtNormalized(nx, ny);
    }

    public void ClearGaze()
    {
        _pixelGuide.ClearGaze();
        _vrmView?.Controller.ClearLookAt();
    }

    private Point? MapControlCenter(Control? target)
    {
        if (target is null || target.Bounds.Width <= 0 || target.Bounds.Height <= 0) return null;
        return target.TranslatePoint(new Point(target.Bounds.Width * 0.5, target.Bounds.Height * 0.5), _pixelGuide);
    }
}
