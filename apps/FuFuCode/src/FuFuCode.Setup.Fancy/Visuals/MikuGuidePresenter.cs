using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using FuFuCode.Setup.Hosting;
using FuFuVrm;
using FuFuVrm.Avalonia;
using FuFuVrm.Stage;

namespace FuFuCode.Setup.Fancy.Visuals;

/// <summary>
/// Unified dual-mode Miku guide presenter:
/// - Default (GitHub-safe): crisp embedded hi-bit pixel-art sprites (PixelMikuGuideControl).
/// - Local drop-in VRM 3D slot: automatically loads a local VRM/GLB/manifest from
///   --avatar, FUFUCODE_SETUP_AVATAR, or setup/fancy/avatar/ and renders via FuFuVrm's
///   VrmCharacterView with faithful balanced MToon lighting, open expressive eyes, and live
///   switching between 3D VRM and Hi-Bit Pixel Miku in the same window!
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
    private readonly Border _pixelDock;
    private readonly TextBlock _pixelStateLabel;
    private readonly Button _bpmBtn;
    private readonly Button _stanceBtn;
    private VrmCharacterView? _vrmView;
    private int _shaderPresetIndex;
    private bool _reducedMotion;
    private bool _preferVrmModel = true;

    public MikuGuidePresenter(string? explicitAvatarPath = null)
    {
        ClipToBounds = false;
        Background = Brushes.Transparent;

        _pixelGuide = new PixelMikuGuideControl();
        Children.Add(_pixelGuide);

        _pixelStateLabel = new TextBlock
        {
            Text = _pixelGuide.ActiveStateBadge,
            FontSize = 10,
            FontWeight = FontWeight.Bold,
            Foreground = new SolidColorBrush(Color.Parse("#78FFF5")),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 4, 0)
        };
        _bpmBtn = MakePixelMiniBtn("♫ 128", () => _pixelGuide.TriggerQuickAction(PixelQuickAction.CycleBeat));
        _stanceBtn = MakePixelMiniBtn("✦ 随幕", () => _pixelGuide.TriggerQuickAction(PixelQuickAction.CycleStance));

        var dockRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                _pixelStateLabel,
                MakePixelMiniBtn("🖐 击掌", () => _pixelGuide.TriggerQuickAction(PixelQuickAction.HighFive)),
                MakePixelMiniBtn("♥ 摸头", () => _pixelGuide.TriggerQuickAction(PixelQuickAction.HeadPat)),
                _bpmBtn,
                _stanceBtn
            }
        };
        _pixelDock = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#CC091426")),
            BorderBrush = new SolidColorBrush(Color.Parse("#8839C5BB")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(7, 4),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12),
            Child = dockRow
        };
        Children.Add(_pixelDock);

        _pixelGuide.StateBadgeChanged += badge =>
        {
            _pixelStateLabel.Text = badge;
            _bpmBtn.Content = $"♫ {_pixelGuide.ActiveBpm}";
            _stanceBtn.Content = $"✦ {_pixelGuide.ActiveStanceLabel}";
        };
        _pixelGuide.CharacterInteracted += ev =>
        {
            _pixelStateLabel.Text = ev.StateBadgeText;
            _bpmBtn.Content = $"♫ {_pixelGuide.ActiveBpm}";
            _stanceBtn.Content = $"✦ {_pixelGuide.ActiveStanceLabel}";
            CharacterInteracted?.Invoke(ev);
        };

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

    private static Button MakePixelMiniBtn(string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            FontSize = 10,
            Padding = new Thickness(6, 2),
            CornerRadius = new CornerRadius(3),
            Background = new SolidColorBrush(Color.Parse("#9910203A")),
            BorderBrush = new SolidColorBrush(Color.Parse("#6639C5BB")),
            BorderThickness = new Thickness(1),
            Foreground = Brushes.White,
            Cursor = new Cursor(StandardCursorType.Hand)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static ToonShaderStyle CreateBalancedMToon()
    {
        var style = ToonShaderStyle.CreateMToon();
        // Keep ambient + direct sum <= 0.94 so pale anime skin, blush, and white blouses retain soft cel shading without clipping white.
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
                TargetFps = _reducedMotion ? 24 : 60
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

            // Keep base mood Neutral so VRM 0.x models (e.g. HatsuneMikuNT) keep wide open sparkling eyes!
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

    /// <summary>Live toggle between local 3D VRM model and embedded Hi-Bit Pixel Miku.</summary>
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
            _vrmView.IsVisible = showVrm;
        _pixelGuide.IsVisible = !showVrm;
        _pixelDock.IsVisible = !showVrm;
    }

    private static void ApplyStageFraming(VrmCharacterView view)
    {
        view.AutoFrame(AvatarFramingMode.UpperBody, horizontalOffset: -0.02f);
        view.ZoomCamera(0.83f);
        view.Camera.Pan(0f, -0.015f);
        view.RequestRedraw();
    }

    /// <summary>
    /// Many VRM 0.x / MMD models bind eye-squishing morphs (e.g. はぅ / 笑い) inside the "happy" and "relaxed"
    /// presets, which causes procedural Wave/Cheer actions to squeeze the guide's eyes into thick dark bars.
    /// Filtering out eye-closing bindings from happy/relaxed keeps wide sparkling eyes while preserving the smile
    /// and leaving natural periodic blink untouched.
    /// </summary>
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

                    // Gently soften mouth-wide smile on "happy" so Wave/Cheer stay bright & expressive.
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
        var mesh = doc.Meshes[meshIndex];
        foreach (var prim in mesh.Primitives)
        {
            if ((uint)targetIndex < (uint)prim.MorphTargets.Count)
                return prim.MorphTargets[targetIndex].Name ?? string.Empty;
        }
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
            _vrmView.TargetFps = reduced ? 24 : 60;
        }
    }

    public void SetAct(GuideActPose pose, StageMood mood, string? speechLine = null)
    {
        _pixelGuide.Mood = mood;
        _pixelGuide.Pose = pose;
        if (!string.IsNullOrWhiteSpace(speechLine))
            _pixelGuide.TriggerSpeech(Math.Clamp(speechLine.Length * 0.055f, 0.7f, 2.4f));

        if (_vrmView is null) return;

        // Keep Neutral base mood on install acts so VRM 0.x `joy` never squishes eyes shut permanently.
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
        if (_vrmView is null) return;

        _vrmView.Controller.ApplyPhysicsImpulse(new Vector3(0f, positive ? 1.1f : -0.5f, 0.35f));
        if (positive)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Nod, fadeSeconds: 0.18f);
    }

    public void SpeakCue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _pixelGuide.TriggerSpeech(Math.Clamp(text.Length * 0.055f, 0.7f, 2.2f));
    }

    public void SetDisclaimerAccepted(bool accepted)
    {
        _pixelGuide.SetSubState(accepted ? PixelSubState.DisclaimerAccepted : PixelSubState.Default);
        if (accepted && _vrmView is not null)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Nod, fadeSeconds: 0.2f);
    }

    public void SetAuditState(bool scanning, bool hasAlert)
    {
        var state = scanning
            ? PixelSubState.AuditScanning
            : hasAlert ? PixelSubState.AuditAlert : PixelSubState.AuditPassed;
        _pixelGuide.SetSubState(state);
        if (_vrmView is not null && !scanning)
        {
            _vrmView.Controller.Actions.TryPlay(
                hasAlert ? CharacterAction.ShakeHead : CharacterAction.Nod,
                fadeSeconds: 0.22f);
        }
    }

    public void SetConfigTab(int tabIndex)
    {
        _pixelGuide.SetConfigTab(tabIndex);
        if (_vrmView is not null)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.Present, fadeSeconds: 0.22f);
    }

    public void SetInstallProgress(double fraction, bool moduleCompleted)
    {
        _pixelGuide.SetInstallProgress(fraction, moduleCompleted);
    }

    public void SetKeepFancyChoice(bool keepFancy)
    {
        _pixelGuide.SetSubState(keepFancy ? PixelSubState.KeepFancyLoved : PixelSubState.AutoCleanupSalute);
    }

    public void SetUninstallDangerWarning(bool active)
    {
        _pixelGuide.SetSubState(active ? PixelSubState.UninstallDangerWarn : PixelSubState.Default);
        if (_vrmView is not null && active)
            _vrmView.Controller.Actions.TryPlay(CharacterAction.ShakeHead, fadeSeconds: 0.22f);
    }

    public void PointAtControl(Control? target)
    {
        if (target is null)
        {
            ClearPoint();
            return;
        }

        if (IsUsingVrmModel && _vrmView is not null)
        {
            _vrmView.ReachControl(ArmSide.Right, target, weight: 0.85f, planeZOffset: 0.28f);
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
        if (IsUsingVrmModel)
            _vrmView?.Controller.LookAtNormalized(nx, ny);
    }

    public void ClearGaze()
    {
        _pixelGuide.ClearGaze();
        _vrmView?.Controller.ClearLookAt();
    }
}
