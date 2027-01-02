using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using FuFuVrm.Stage;
using SkiaSharp;

namespace FuFuCode.Setup.Fancy.Visuals;

public enum GuideActPose
{
    WelcomeWave = 0,
    DisclaimerAttention = 1,
    AuditScan = 2,
    ConfigPoint = 3,
    InstallEncore = 4,
    CompleteCheer = 5,
    TwilightFarewell = 6
}

public enum PixelSubState
{
    Default = 0,
    DisclaimerAccepted = 1,
    AuditScanning = 2,
    AuditPassed = 3,
    AuditAlert = 4,
    KeepFancyLoved = 5,
    AutoCleanupSalute = 6,
    UninstallDangerWarn = 7
}

public enum PixelOptionIcon
{
    Auto = 0,
    FullStack = 1,
    KernelChip = 2,
    CleanShield = 3,
    ContractLock = 4,
    CheckOk = 5,
    RadarScan = 6,
    AlertWarn = 7,
    FolderPath = 8,
    NetworkAi = 9,
    PerfMeter = 10,
    SecurityGuard = 11,
    BackupSafe = 12,
    DualIsolate = 13,
    ReportDoc = 14,
    HeartLove = 15
}

public enum OptionReactionTone
{
    Friendly = 0,
    Excited = 1,
    Happy = 2,
    Focused = 3,
    Guard = 4,
    Caution = 5
}

public sealed record PixelInteractionEvent(
    PixelHitZone Zone,
    string StateBadgeText,
    string SpeechLine,
    SynthCue Cue,
    float StagePulse);

/// <summary>
/// Zero-lag interactive hi-bit pixel-art cyber-idol presenter driven by:
/// 1. Real-time mouse eye tracking (7 pre-baked pixel pupil gaze directions + subtle body lean).
/// 2. Deep option hover & selection reactivity across all 6 install acts & uninstall (gaze locks onto
///    hovered/selected controls, floating pixel holo icon reflects the exact choice, expression &
///    spring posture react immediately to checkboxes, radios, tabs, and primary CTA buttons).
/// 3. Zero per-frame Gaussian blurs, zero per-frame SKColorFilters, O(1) opacity mask, and no
///    internal DispatcherTimer (ticked in lockstep by the window's single unified frame loop).
/// </summary>
public sealed class PixelMikuGuideControl : Control
{
    private enum EmoteKind { None, Note, Heart, Star, Alert, Question, Check, Radar, Spark }
    private enum ParticleKind { Heart, Note, Star, Spark, Confetti, Petal, Ring, EnergyBolt }

    private struct PixelParticle
    {
        public ParticleKind Kind;
        public float X, Y, Vx, Vy;
        public float Age, MaxAge;
        public float Size;
        public SKColor Color;
    }

    private readonly List<PixelParticle> _particles = new(48);
    private readonly Random _rng = new(3939);
    private float _elapsed;

    // Sprite & pixel-wipe transition state.
    private PixelSpriteKind _prevSprite = PixelSpriteKind.Welcome;
    private PixelSpriteKind _currSprite = PixelSpriteKind.Welcome;
    private float _transitionProgress = 1f;
    private float _glitchTimer;

    // Act, sub-state & live option focus state.
    private GuideActPose _pose = GuideActPose.WelcomeWave;
    private PixelSubState _subState = PixelSubState.Default;
    private StageMood _mood = StageMood.DeepSpace;
    private int _configTabIndex;
    private float _installProgress;
    private bool _reducedMotion;

    private PixelOptionIcon _optionIconOverride = PixelOptionIcon.Auto;
    private OptionReactionTone _hoverTone = OptionReactionTone.Friendly;
    private bool _hoveringPrimaryCta;
    private bool _hoveringCautionOption;
    private Point? _optionTargetLocal;

    // Expression & autonomous blink/lip-sync state.
    private PixelExpression? _reactionExpression;
    private float _reactionTimer;
    private EmoteKind _emoteKind = EmoteKind.Note;
    private float _emoteTimer = 2.6f;
    private float _emotePop = 1f;
    private float _blinkCooldown = 2.8f;
    private float _blinkTimer;
    private bool _pendingDoubleBlink;
    private float _speechDecaySeconds;
    private float _ambientParticleTimer;

    // 2nd-order damped spring physics (volume-preserving squash/stretch, jump, shear, shake).
    private float _springScaleY = 1f, _velScaleY;
    private float _springOffsetY, _velOffsetY;
    private float _springSkewX, _velSkewX;
    private float _springShakeX, _velShakeX;
    private float _pulseEnergy;
    private float _scanPhase;

    // Pointer tracking (coalesced without per-move invalidation!).
    private Point? _pointerLocal;
    private float _mouseAngleRad;
    private bool _hasMouseAngle;
    private float _gazeX, _gazeY, _targetGazeX, _targetGazeY;
    private float _reachWeight;
    private Point? _reachTargetLocal;
    private PixelHitZone _hoverZone = PixelHitZone.None;
    private int _pokeCount;
    private float _pokeDecay;

    public PixelMikuGuideControl()
    {
        ClipToBounds = false;
        IsHitTestVisible = true;
    }

    public event Action<PixelInteractionEvent>? CharacterInteracted;

    public GuideActPose Pose
    {
        get => _pose;
        set
        {
            var changed = _pose != value;
            _pose = value;
            _subState = value == GuideActPose.AuditScan ? PixelSubState.AuditScanning : PixelSubState.Default;
            _optionIconOverride = PixelOptionIcon.Auto;
            _hoveringPrimaryCta = false;
            _hoveringCautionOption = false;
            _optionTargetLocal = null;

            var next = MapPoseToSprite(value);
            if (next != _currSprite)
            {
                _prevSprite = _currSprite;
                _currSprite = next;
                _transitionProgress = _reducedMotion || !changed ? 1f : 0f;
                if (changed && !_reducedMotion) _glitchTimer = 0.20f;
            }
            ApplyActDefaultEmote(value);
            if (changed)
            {
                InjectImpulse(0.85f);
                KickSpring(scaleY: -0.09f, offsetY: -12f);
            }
            InvalidateVisual();
        }
    }

    public StageMood Mood
    {
        get => _mood;
        set
        {
            if (_mood == value) return;
            _mood = value;
            InvalidateVisual();
        }
    }

    public bool ReducedMotion
    {
        get => _reducedMotion;
        set
        {
            _reducedMotion = value;
            if (value) _transitionProgress = 1f;
            InvalidateVisual();
        }
    }

    /// <summary>Updates pointer coordinates in this control's local space for live pixel eye-tracking & radial EQ follow.</summary>
    public void UpdatePointerLocal(Point localPos)
    {
        _pointerLocal = localPos;
        if (Bounds.Width > 20 && Bounds.Height > 20)
        {
            var cx = (float)Bounds.Width * 0.52f;
            var cy = (float)Bounds.Height * 0.52f;
            _mouseAngleRad = MathF.Atan2((float)localPos.Y - cy, (float)localPos.X - cx);
            _hasMouseAngle = true;
        }
    }

    public void SetGazeNormalized(float nx, float ny)
    {
        _targetGazeX = Math.Clamp(nx, -1f, 1f);
        _targetGazeY = Math.Clamp(ny, -1f, 1f);
    }

    public void ClearGaze()
    {
        _pointerLocal = null;
        _hasMouseAngle = false;
        _targetGazeX = 0f;
        _targetGazeY = 0f;
        _hoverZone = PixelHitZone.None;
        _hoveringPrimaryCta = false;
        _hoveringCautionOption = false;
        _optionTargetLocal = null;
        Cursor = Cursor.Default;
    }

    /// <summary>
    /// Called when the user hovers any installer option (card, tab, checkbox, radio, audit row, CTA button).
    /// Immediately snaps Miku's gaze toward the option, updates the floating pixel holo icon, and subtly shifts mood.
    /// </summary>
    public void SetOptionHover(Point? targetLocal, PixelOptionIcon icon, OptionReactionTone tone, bool isPrimaryCta = false)
    {
        _optionTargetLocal = targetLocal;
        _optionIconOverride = icon;
        _hoverTone = tone;
        _hoveringPrimaryCta = isPrimaryCta;
        _hoveringCautionOption = tone == OptionReactionTone.Caution;

        if (isPrimaryCta)
        {
            KickSpring(scaleY: -0.05f, offsetY: -8f);
            _pulseEnergy = MathF.Min(1.4f, _pulseEnergy + 0.35f);
            ShowEmote(EmoteKind.Star, 1.4f);
        }
        else if (tone == OptionReactionTone.Caution)
        {
            ShowEmote(EmoteKind.Alert, 1.4f);
        }
    }

    public void ClearOptionHover()
    {
        _optionTargetLocal = null;
        _hoveringPrimaryCta = false;
        _hoveringCautionOption = false;
        if (_pose is not GuideActPose.ConfigPoint and not GuideActPose.WelcomeWave)
            _optionIconOverride = PixelOptionIcon.Auto;
    }

    /// <summary>
    /// Called when the user actively clicks/toggles an option (checkbox, radio, card, tab, combobox).
    /// Gives tactile spring feedback, tailored expression, holo icon update, and subtle pixel burst.
    /// </summary>
    public void ReactToOptionSelection(Point? targetLocal, PixelOptionIcon icon, OptionReactionTone tone)
    {
        _optionTargetLocal = targetLocal;
        _optionIconOverride = icon;
        _hoverTone = tone;
        _hoveringCautionOption = tone == OptionReactionTone.Caution;

        switch (tone)
        {
            case OptionReactionTone.Excited:
                SetReaction(PixelExpression.Starry, 1.9f, EmoteKind.Star);
                KickSpring(scaleY: -0.10f, offsetY: -15f);
                SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Star, 7, new SKColor(0x78, 0xFF, 0xF5));
                break;

            case OptionReactionTone.Happy:
                SetReaction(PixelExpression.HappyBlush, 2.2f, EmoteKind.Heart);
                KickSpring(scaleY: -0.10f, offsetY: -14f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 6, new SKColor(0xFF, 0x5C, 0xAA));
                break;

            case OptionReactionTone.Guard:
                SetReaction(PixelExpression.Calm, 1.6f, EmoteKind.Check);
                KickSpring(scaleY: -0.06f, offsetY: -8f);
                SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Spark, 6, new SKColor(0x78, 0xFF, 0xF5));
                break;

            case OptionReactionTone.Caution:
                SetReaction(PixelExpression.Flustered, 2.8f, EmoteKind.Alert);
                _glitchTimer = 0.25f;
                _velShakeX += 190f;
                break;

            case OptionReactionTone.Focused:
                SetReaction(PixelExpression.Calm, 1.4f, EmoteKind.Spark);
                KickSpring(scaleY: -0.05f, offsetY: -6f);
                break;

            default:
                SetReaction(PixelExpression.Wink, 1.4f, EmoteKind.Spark);
                KickSpring(scaleY: -0.07f, offsetY: -10f);
                SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Spark, 5, new SKColor(0x78, 0xFF, 0xF5));
                break;
        }
        _pulseEnergy = MathF.Min(1.5f, _pulseEnergy + 0.55f);
    }

    public void SetSubState(PixelSubState subState)
    {
        _subState = subState;
        switch (subState)
        {
            case PixelSubState.DisclaimerAccepted:
                _optionIconOverride = PixelOptionIcon.CheckOk;
                SetReaction(PixelExpression.HappyBlush, 2.4f, EmoteKind.Check);
                KickSpring(scaleY: -0.11f, offsetY: -16f);
                SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Star, 8, new SKColor(0x78, 0xFF, 0xF5));
                break;

            case PixelSubState.AuditScanning:
                _optionIconOverride = PixelOptionIcon.RadarScan;
                _reactionExpression = null;
                _reactionTimer = 0f;
                ShowEmote(EmoteKind.Radar, 5.0f);
                break;

            case PixelSubState.AuditPassed:
                _optionIconOverride = PixelOptionIcon.CheckOk;
                SetReaction(PixelExpression.Wink, 2.0f, EmoteKind.Check);
                KickSpring(scaleY: -0.08f, offsetY: -12f);
                SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Star, 7, new SKColor(0x78, 0xFF, 0xF5));
                break;

            case PixelSubState.AuditAlert:
                _optionIconOverride = PixelOptionIcon.AlertWarn;
                SetReaction(PixelExpression.Flustered, 8.0f, EmoteKind.Alert);
                _glitchTimer = 0.35f;
                _velShakeX += 220f;
                break;

            case PixelSubState.KeepFancyLoved:
                _optionIconOverride = PixelOptionIcon.HeartLove;
                SetReaction(PixelExpression.HappyBlush, 3.0f, EmoteKind.Heart);
                KickSpring(scaleY: -0.11f, offsetY: -16f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 8, new SKColor(0xFF, 0x4E, 0x9B));
                break;

            case PixelSubState.AutoCleanupSalute:
                _optionIconOverride = PixelOptionIcon.CheckOk;
                SetReaction(PixelExpression.Wink, 2.0f, EmoteKind.Check);
                KickSpring(scaleY: -0.06f, offsetY: -8f);
                break;

            case PixelSubState.UninstallDangerWarn:
                _optionIconOverride = PixelOptionIcon.AlertWarn;
                SetReaction(PixelExpression.Flustered, 4.5f, EmoteKind.Alert);
                _glitchTimer = 0.25f;
                _velShakeX += 170f;
                break;

            default:
                _optionIconOverride = PixelOptionIcon.Auto;
                _reactionExpression = null;
                _reactionTimer = 0f;
                break;
        }
    }

    public void SetConfigTab(int tabIndex)
    {
        _configTabIndex = Math.Clamp(tabIndex, 0, 3);
        _optionIconOverride = _configTabIndex switch
        {
            0 => PixelOptionIcon.FolderPath,
            1 => PixelOptionIcon.NetworkAi,
            2 => PixelOptionIcon.PerfMeter,
            _ => PixelOptionIcon.SecurityGuard
        };
        SetReaction(PixelExpression.Wink, 1.25f, EmoteKind.Spark);
        KickSpring(scaleY: -0.06f, offsetY: -9f);
        SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Spark, 5, new SKColor(0x78, 0xFF, 0xF5));
    }

    public void SetInstallProgress(double fraction, bool moduleCompleted)
    {
        _installProgress = Math.Clamp((float)fraction, 0f, 1f);
        if (moduleCompleted)
        {
            InjectImpulse(1.0f);
            KickSpring(scaleY: -0.11f, offsetY: -18f);
            SetReaction(PixelExpression.Starry, 1.5f, EmoteKind.Star);
            SpawnEnergyStreamToRight();
        }
    }

    public void InjectImpulse(float strength = 1.0f)
    {
        var s = Math.Clamp(strength, 0.1f, 2.0f);
        _pulseEnergy = MathF.Min(1.5f, _pulseEnergy + s * 0.72f);
        KickSpring(scaleY: -0.05f * s, offsetY: -8f * s);
    }

    public void TriggerSpeech(float durationSeconds = 1.4f)
    {
        _speechDecaySeconds = MathF.Max(_speechDecaySeconds, Math.Clamp(durationSeconds, 0.35f, 3.4f));
    }

    public void SetReachTarget(Point? localPoint)
    {
        _reachTargetLocal = localPoint;
        if (localPoint is not null)
        {
            _optionTargetLocal = localPoint;
            InjectImpulse(0.45f);
            ShowEmote(EmoteKind.Spark, 1.6f);
        }
    }

    // ==================== Subtle Direct Touch on Sprite ====================

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        _pointerLocal = pos;
        var zone = HitTestLocalPoint(pos);
        if (zone != _hoverZone)
        {
            _hoverZone = zone;
            Cursor = zone == PixelHitZone.None ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverZone = PixelHitZone.None;
        Cursor = Cursor.Default;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var zone = HitTestLocalPoint(e.GetPosition(this));
        if (zone == PixelHitZone.None) return;

        e.Handled = true;
        switch (zone)
        {
            case PixelHitZone.Head:
                SetReaction(PixelExpression.HappyBlush, 2.2f, EmoteKind.Heart);
                KickSpring(scaleY: -0.12f, offsetY: 4f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 5, new SKColor(0xFF, 0x62, 0xAA));
                TriggerSpeech(1.7f);
                CharacterInteracted?.Invoke(new PixelInteractionEvent(
                    zone, "♥ 摸头", "诶嘿嘿～ 快选好右边的选项，我们马上出发！", SynthCue.ModulePulse, 0.65f));
                break;

            case PixelHitZone.HighFiveHand:
                SetReaction(PixelExpression.Starry, 2.0f, EmoteKind.Star);
                KickSpring(scaleY: -0.13f, offsetY: -18f);
                var hp = GetAnchorScreenPoint(AnchorKind.Hand);
                SpawnParticle(ParticleKind.Ring, hp.X, hp.Y, 0, 0, 0.42f, 10f, new SKColor(0x78, 0xFF, 0xF5));
                SpawnBurst(hp.X, hp.Y, ParticleKind.Star, 8, new SKColor(0x78, 0xFF, 0xF5));
                TriggerSpeech(1.8f);
                CharacterInteracted?.Invoke(new PixelInteractionEvent(
                    zone, "★ 击掌", "击掌成功！同步率 100%，继续下一步吧！", SynthCue.EncoreChord, 0.85f));
                break;

            case PixelHitZone.TwintailLeft:
            case PixelHitZone.TwintailRight:
                _velSkewX += (zone == PixelHitZone.TwintailLeft ? -1.4f : 1.4f);
                SetReaction(PixelExpression.Wink, 1.5f, EmoteKind.Note);
                TriggerSpeech(1.5f);
                CharacterInteracted?.Invoke(new PixelInteractionEvent(
                    zone, "♪ 晃动", "双马尾信号天线在线，正在盯紧你的每一项配置！", SynthCue.Click, 0.45f));
                break;

            default:
                _pokeCount = _pokeDecay > 0f ? _pokeCount + 1 : 1;
                _pokeDecay = 2.5f;
                if (_pokeCount >= 3)
                {
                    _pokeCount = 0;
                    SetReaction(PixelExpression.Flustered, 2.4f, EmoteKind.Alert);
                    _velShakeX += 240f;
                    _glitchTimer = 0.28f;
                    TriggerSpeech(1.8f);
                    CharacterInteracted?.Invoke(new PixelInteractionEvent(
                        zone, "! 提示", "别光戳我啦，右边的设置选项正等你拍板呢！", SynthCue.Warning, 0.7f));
                }
                else
                {
                    SetReaction(PixelExpression.Wink, 1.4f, EmoteKind.Note);
                    KickSpring(scaleY: -0.07f, offsetY: -10f);
                    TriggerSpeech(1.5f);
                    CharacterInteracted?.Invoke(new PixelInteractionEvent(
                        zone, "♪ 互动", "鼠标移到右边任意选项上，我会实时跟着提示你哦！", SynthCue.Click, 0.45f));
                }
                break;
        }
    }

    // ==================== Unified External Frame Step (Zero Internal Timer!) ====================

    /// <summary>True when actively bouncing, reacting, speaking, or emitting particles (used for adaptive FPS).</summary>
    public bool HasActiveMotion =>
        _particles.Count > 0 ||
        _pulseEnergy > 0.04f ||
        _glitchTimer > 0f ||
        _transitionProgress < 0.99f ||
        _speechDecaySeconds > 0f ||
        _reactionTimer > 0f ||
        _blinkTimer > 0f ||
        _pose is GuideActPose.InstallEncore or GuideActPose.AuditScan ||
        MathF.Abs(_springScaleY - 1f) > 0.004f ||
        MathF.Abs(_springOffsetY) > 0.3f ||
        MathF.Abs(_springShakeX) > 0.3f;

    public void AdvanceFrame(float dt)
    {
        if (_reducedMotion || !IsEffectivelyVisible) return;
        StepSimulation(Math.Clamp(dt, 0.001f, 0.06f));
        InvalidateVisual();
    }

    internal void StepSimulation(float dt)
    {
        _elapsed += dt;
        _scanPhase = (_scanPhase + dt * 0.65f) % 1f;
        _pulseEnergy = MathF.Max(0f, _pulseEnergy - dt * 1.85f);
        _glitchTimer = MathF.Max(0f, _glitchTimer - dt);
        _pokeDecay = MathF.Max(0f, _pokeDecay - dt);

        if (_speechDecaySeconds > 0f)
            _speechDecaySeconds = MathF.Max(0f, _speechDecaySeconds - dt);

        if (_transitionProgress < 1f)
            _transitionProgress = MathF.Min(1f, _transitionProgress + dt * 5.2f);

        if (_reactionTimer > 0f)
        {
            _reactionTimer -= dt;
            if (_reactionTimer <= 0f) _reactionExpression = null;
        }

        if (_emoteTimer > 0f)
        {
            _emoteTimer = MathF.Max(0f, _emoteTimer - dt);
            _emotePop = MathF.Min(1f, _emotePop + dt * 9f);
        }

        // Natural autonomous blink.
        if (_blinkTimer > 0f)
        {
            _blinkTimer -= dt;
            if (_blinkTimer <= 0f && _pendingDoubleBlink)
            {
                _pendingDoubleBlink = false;
                _blinkCooldown = 0.14f;
            }
        }
        else
        {
            _blinkCooldown -= dt;
            if (_blinkCooldown <= 0f)
            {
                _blinkTimer = 0.135f;
                if (_rng.NextDouble() < 0.22)
                {
                    _pendingDoubleBlink = true;
                    _blinkCooldown = 0.16f;
                }
                else
                {
                    _blinkCooldown = 2.7f + (float)_rng.NextDouble() * 2.4f;
                }
            }
        }

        // Lightweight ambient particles (confetti / petals / encore notes).
        _ambientParticleTimer += dt;
        if (_ambientParticleTimer >= 0.28f)
        {
            _ambientParticleTimer = 0f;
            var w = (float)Math.Max(Bounds.Width, 320);
            var h = (float)Math.Max(Bounds.Height, 440);
            if (_pose == GuideActPose.CompleteCheer || _subState == PixelSubState.KeepFancyLoved)
            {
                SKColor[] cols = [new(0x39, 0xC5, 0xBB), new(0xFF, 0x2A, 0x85), new(0xFF, 0xD9, 0x5A), new(0x78, 0xFF, 0xF5)];
                SpawnParticle(ParticleKind.Confetti,
                    24f + (float)_rng.NextDouble() * (w - 48f), 18f,
                    (float)(_rng.NextDouble() * 26 - 13), 46f + (float)_rng.NextDouble() * 34f,
                    2.8f, 5f, cols[_rng.Next(cols.Length)]);
            }
            else if (_pose == GuideActPose.TwilightFarewell)
            {
                SpawnParticle(ParticleKind.Petal,
                    24f + (float)_rng.NextDouble() * (w - 48f), 16f,
                    -14f - (float)_rng.NextDouble() * 14f, 24f + (float)_rng.NextDouble() * 18f,
                    3.8f, 5f, _rng.Next(2) == 0 ? new SKColor(0xB8, 0x84, 0xFF) : new SKColor(0x88, 0xC8, 0xFF));
            }
            else if (_pose == GuideActPose.InstallEncore)
            {
                SpawnParticle(ParticleKind.Note,
                    w * 0.22f + (float)_rng.NextDouble() * w * 0.54f, h * 0.62f,
                    (float)(_rng.NextDouble() * 24 - 12), -50f - (float)_rng.NextDouble() * 22f,
                    1.5f, 6f, _rng.Next(2) == 0 ? new SKColor(0x78, 0xFF, 0xF5) : new SKColor(0xFF, 0x4E, 0x9B));
            }
        }

        // Damped springs.
        StepSpring(ref _springScaleY, ref _velScaleY, 1f, 220f, 14.5f, dt);
        StepSpring(ref _springOffsetY, ref _velOffsetY, 0f, 195f, 13.5f, dt);
        StepSpring(ref _springSkewX, ref _velSkewX, 0f, 155f, 10f, dt);
        StepSpring(ref _springShakeX, ref _velShakeX, 0f, 460f, 16f, dt);

        var smooth = Math.Clamp(dt * 9.5f, 0f, 1f);
        _gazeX += (_targetGazeX - _gazeX) * smooth;
        _gazeY += (_targetGazeY - _gazeY) * smooth;

        var targetReach = _reachTargetLocal is not null ? 1f : 0f;
        _reachWeight += (targetReach - _reachWeight) * Math.Clamp(dt * 8f, 0f, 1f);

        for (var i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Age += dt;
            if (p.Age >= p.MaxAge) { _particles.RemoveAt(i); continue; }
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            if (p.Kind is ParticleKind.Star or ParticleKind.Spark) p.Vy += 62f * dt;
            _particles[i] = p;
        }
    }

    private static void StepSpring(ref float v, ref float vel, float target, float k, float d, float dt)
    {
        vel += ((target - v) * k - vel * d) * dt;
        v += vel * dt;
    }

    private void KickSpring(float scaleY, float offsetY)
    {
        _velScaleY += scaleY * 14f;
        _velOffsetY += offsetY * 10f;
    }

    private void SetReaction(PixelExpression expr, float duration, EmoteKind emote)
    {
        _reactionExpression = expr;
        _reactionTimer = duration;
        ShowEmote(emote, MathF.Min(duration, 2.2f));
    }

    private void ShowEmote(EmoteKind kind, float duration)
    {
        _emoteKind = kind;
        _emoteTimer = duration;
        _emotePop = 0.2f;
    }

    private void ApplyActDefaultEmote(GuideActPose pose)
    {
        _reactionExpression = null;
        _reactionTimer = 0f;
        switch (pose)
        {
            case GuideActPose.WelcomeWave: ShowEmote(EmoteKind.Note, 2.6f); break;
            case GuideActPose.DisclaimerAttention: ShowEmote(EmoteKind.Question, 3.0f); break;
            case GuideActPose.AuditScan: ShowEmote(EmoteKind.Radar, 4.5f); break;
            case GuideActPose.ConfigPoint: ShowEmote(EmoteKind.Spark, 2.4f); break;
            case GuideActPose.InstallEncore: ShowEmote(EmoteKind.Star, 3.8f); break;
            case GuideActPose.CompleteCheer: ShowEmote(EmoteKind.Heart, 4.0f); break;
            case GuideActPose.TwilightFarewell: ShowEmote(EmoteKind.Note, 3.2f); break;
        }
    }

    private PixelExpression ResolveActiveExpression()
    {
        if (_reactionExpression is { } forced) return forced;
        if (_subState is PixelSubState.AuditAlert or PixelSubState.UninstallDangerWarn || _hoveringCautionOption)
            return PixelExpression.Flustered;
        if (_hoveringPrimaryCta)
            return PixelExpression.Starry;

        var speaking = _speechDecaySeconds > 0f && !_reducedMotion;
        if (_blinkTimer > 0f)
            return speaking ? PixelExpression.BlinkOpen : PixelExpression.Blink;

        if (speaking)
        {
            // Natural anime syllable cadence (~5.5 Hz): wide smile -> half-open smile -> closed smile -> half-open smile.
            var phase = (int)(_elapsed * 5.5f) % 4;
            return phase switch
            {
                0 => PixelExpression.Normal,
                1 => PixelExpression.TalkMid,
                2 => PixelExpression.Calm,
                _ => PixelExpression.TalkMid
            };
        }

        return _pose switch
        {
            GuideActPose.DisclaimerAttention or GuideActPose.AuditScan => PixelExpression.Calm,
            GuideActPose.InstallEncore => PixelExpression.Starry,
            GuideActPose.CompleteCheer => PixelExpression.HappyBlush,
            _ => PixelExpression.Normal
        };
    }

    private PixelGazeBucket ResolvePixelGaze(PixelMikuSpriteBank.SpritePack pack)
    {
        // Priority: hovered option control -> live mouse cursor -> normalized gaze vector.
        var focusPt = _optionTargetLocal ?? _pointerLocal;
        if (focusPt is { } pt && TryComputeSpriteRect(pack, out var dst, out var scale))
        {
            var eyeX = dst.Left + pack.EyesCenter.X * scale;
            var eyeY = dst.Top + pack.EyesCenter.Y * scale;
            var dx = (float)pt.X - eyeX;
            var dy = (float)pt.Y - eyeY;

            if (dx > 55f)
            {
                if (dy < -75f) return PixelGazeBucket.UpRight;
                if (dy > 85f) return PixelGazeBucket.DownRight;
                return PixelGazeBucket.Right;
            }
            if (dx < -55f)
            {
                if (dy < -75f) return PixelGazeBucket.UpLeft;
                if (dy > 85f) return PixelGazeBucket.DownLeft;
                return PixelGazeBucket.Left;
            }
            return PixelGazeBucket.Center;
        }

        if (_gazeX > 0.18f)
        {
            if (_gazeY > 0.30f) return PixelGazeBucket.UpRight;
            if (_gazeY < -0.30f) return PixelGazeBucket.DownRight;
            return PixelGazeBucket.Right;
        }
        if (_gazeX < -0.22f)
        {
            if (_gazeY > 0.30f) return PixelGazeBucket.UpLeft;
            if (_gazeY < -0.30f) return PixelGazeBucket.DownLeft;
            return PixelGazeBucket.Left;
        }
        return PixelGazeBucket.Center;
    }

    private enum AnchorKind { Head, Hand, Prop }

    private bool TryComputeSpriteRect(PixelMikuSpriteBank.SpritePack pack, out SKRect dst, out float scale)
    {
        var w = (float)Bounds.Width;
        var h = (float)Bounds.Height;
        if (w < 80 || h < 120) { dst = default; scale = 1f; return false; }
        return TryComputeSpriteRect(pack.Width, pack.Height, w, h, _pulseEnergy, _gazeX, _gazeY, 0f, _reducedMotion, out dst, out scale);
    }

    private static bool TryComputeSpriteRect(
        int bmpW, int bmpH, float w, float h, float pulse, float gazeX, float gazeY, float bobY, bool reducedMotion,
        out SKRect dst, out float scale)
    {
        var maxW = w * 0.96f;
        var maxH = h * 0.91f;
        scale = MathF.Min(maxW / bmpW, maxH / bmpH) * (1f + pulse * 0.014f);
        var drawW = bmpW * scale;
        var drawH = bmpH * scale;
        var paraX = reducedMotion ? 0f : gazeX * 6.5f;
        var paraY = reducedMotion ? 0f : -gazeY * 3.0f;
        var cx = w * 0.49f + paraX;
        var bottomY = h * 0.97f + bobY + paraY;
        dst = new SKRect(cx - drawW * 0.5f, bottomY - drawH, cx + drawW * 0.5f, bottomY);
        return true;
    }

    private PixelHitZone HitTestLocalPoint(Point p)
    {
        var pack = PixelMikuSpriteBank.Get(_currSprite);
        if (pack is null || !TryComputeSpriteRect(pack, out var dst, out var scale)) return PixelHitZone.None;
        return pack.HitTestZone((int)((p.X - dst.Left) / scale), (int)((p.Y - dst.Top) / scale));
    }

    private SKPoint GetAnchorScreenPoint(AnchorKind kind)
    {
        var pack = PixelMikuSpriteBank.Get(_currSprite);
        if (pack is null || !TryComputeSpriteRect(pack, out var dst, out var scale))
            return new SKPoint((float)Bounds.Width * 0.5f, (float)Bounds.Height * 0.4f);
        var pt = kind switch
        {
            AnchorKind.Head => pack.HeadTop,
            AnchorKind.Hand => pack.HandCenter,
            _ => pack.PropAnchor
        };
        return new SKPoint(dst.Left + pt.X * scale, dst.Top + pt.Y * scale);
    }

    private void SpawnParticle(ParticleKind kind, float x, float y, float vx, float vy, float maxAge, float size, SKColor color)
    {
        if (_particles.Count >= 48) _particles.RemoveAt(0);
        _particles.Add(new PixelParticle { Kind = kind, X = x, Y = y, Vx = vx, Vy = vy, MaxAge = maxAge, Size = size, Color = color });
    }

    private void SpawnBurstAtAnchor(AnchorKind anchor, ParticleKind kind, int count, SKColor color)
    {
        var pt = GetAnchorScreenPoint(anchor);
        SpawnBurst(pt.X, pt.Y, kind, count, color);
    }

    private void SpawnBurst(float cx, float cy, ParticleKind kind, int count, SKColor color)
    {
        for (var i = 0; i < count; i++)
        {
            var angle = (MathF.PI * 2f * i / count) + (float)(_rng.NextDouble() * 0.35 - 0.17);
            var speed = kind == ParticleKind.Heart ? (28f + (float)_rng.NextDouble() * 32f) : (52f + (float)_rng.NextDouble() * 64f);
            SpawnParticle(kind, cx + (float)(_rng.NextDouble() * 12 - 6), cy + (float)(_rng.NextDouble() * 8 - 4),
                MathF.Cos(angle) * speed,
                kind == ParticleKind.Heart ? (-38f - (float)_rng.NextDouble() * 34f) : (MathF.Sin(angle) * speed - 18f),
                0.7f + (float)_rng.NextDouble() * 0.45f, 6f, color);
        }
    }

    private void SpawnEnergyStreamToRight()
    {
        var origin = GetAnchorScreenPoint(AnchorKind.Prop);
        for (var i = 0; i < 7; i++)
        {
            SpawnParticle(ParticleKind.EnergyBolt,
                origin.X - 16f, origin.Y + (float)(_rng.NextDouble() * 42 - 21),
                220f + (float)_rng.NextDouble() * 110f, (float)(_rng.NextDouble() * 44 - 22),
                0.70f, 6f, i % 2 == 0 ? new SKColor(0x78, 0xFF, 0xF5) : new SKColor(0xFF, 0x3A, 0x92));
        }
    }

    // ==================== Rendering (Zero Blur, Zero ColorFilter, <0.4ms/frame) ====================

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var pack = PixelMikuSpriteBank.Get(_currSprite);
        if (pack is null) return;

        var expr = ResolveActiveExpression();
        var gaze = ResolvePixelGaze(pack);

        var snap = new RenderSnapshot(
            Bounds: new Rect(Bounds.Size),
            Pose: _pose,
            SubState: _subState,
            OptionIcon: ResolveActiveOptionIcon(),
            ConfigTabIndex: _configTabIndex,
            InstallProgress: _installProgress,
            PrevSprite: _prevSprite,
            CurrSprite: _currSprite,
            Expression: expr,
            Gaze: gaze,
            TransitionProgress: _transitionProgress,
            GlitchActive: _glitchTimer > 0f || (_subState == PixelSubState.AuditAlert && MathF.Sin(_elapsed * 8f) > 0.78f),
            Palette: StageThemePalette.ForMood(_mood),
            Time: _elapsed,
            ScanPhase: _scanPhase,
            GazeX: _gazeX,
            GazeY: _gazeY,
            HasMouseAngle: _hasMouseAngle,
            MouseAngleRad: _mouseAngleRad,
            Pulse: _pulseEnergy,
            SpringScaleY: _springScaleY,
            SpringOffsetY: _springOffsetY,
            SpringSkewX: _springSkewX,
            SpringShakeX: _springShakeX,
            HoveringCta: _hoveringPrimaryCta,
            EmoteKind: _emoteTimer > 0f ? _emoteKind : EmoteKind.None,
            EmotePop: _emotePop,
            ShowGlowsticks: _pose == GuideActPose.InstallEncore,
            ReachWeight: _reachWeight,
            ReachTarget: _reachTargetLocal,
            ReducedMotion: _reducedMotion,
            Particles: _particles.Count == 0 ? [] : _particles.ToArray());

        context.Custom(new SpriteDrawOp(snap));
    }

    private PixelOptionIcon ResolveActiveOptionIcon()
    {
        if (_optionIconOverride != PixelOptionIcon.Auto) return _optionIconOverride;
        return _pose switch
        {
            GuideActPose.DisclaimerAttention => _subState == PixelSubState.DisclaimerAccepted
                ? PixelOptionIcon.CheckOk : PixelOptionIcon.ContractLock,
            GuideActPose.AuditScan => _subState switch
            {
                PixelSubState.AuditAlert => PixelOptionIcon.AlertWarn,
                PixelSubState.AuditPassed => PixelOptionIcon.CheckOk,
                _ => PixelOptionIcon.RadarScan
            },
            GuideActPose.ConfigPoint => _configTabIndex switch
            {
                0 => PixelOptionIcon.FolderPath,
                1 => PixelOptionIcon.NetworkAi,
                2 => PixelOptionIcon.PerfMeter,
                _ => PixelOptionIcon.SecurityGuard
            },
            _ => PixelOptionIcon.Auto
        };
    }

    /// <summary>Headless rasterization helper verifying all embedded hi-bit sprites, expressions & gaze buckets.</summary>
    public static SKBitmap RenderPoseToBitmap(
        GuideActPose pose,
        StageMood mood,
        int width = 420,
        int height = 560,
        float time = 1.25f,
        PixelExpression? expressionOverride = null,
        PixelSubState subState = PixelSubState.Default,
        PixelGazeBucket gazeOverride = PixelGazeBucket.Center)
    {
        var kind = MapPoseToSprite(pose);
        var expr = expressionOverride ?? (pose switch
        {
            GuideActPose.InstallEncore => PixelExpression.Starry,
            GuideActPose.CompleteCheer => PixelExpression.HappyBlush,
            GuideActPose.DisclaimerAttention => PixelExpression.Calm,
            _ => PixelExpression.Normal
        });
        var bmp = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(SKColors.Transparent);
        var snap = new RenderSnapshot(
            Bounds: new Rect(0, 0, width, height),
            Pose: pose,
            SubState: subState,
            OptionIcon: subState == PixelSubState.AuditAlert ? PixelOptionIcon.AlertWarn : PixelOptionIcon.FolderPath,
            ConfigTabIndex: 1,
            InstallProgress: 0.72f,
            PrevSprite: kind,
            CurrSprite: kind,
            Expression: expr,
            Gaze: gazeOverride,
            TransitionProgress: 1f,
            GlitchActive: subState == PixelSubState.AuditAlert,
            Palette: StageThemePalette.ForMood(mood),
            Time: time,
            ScanPhase: 0.45f,
            GazeX: 0.2f,
            GazeY: -0.05f,
            HasMouseAngle: false,
            MouseAngleRad: 0f,
            Pulse: 0.5f,
            SpringScaleY: 1f,
            SpringOffsetY: 0f,
            SpringSkewX: 0f,
            SpringShakeX: 0f,
            HoveringCta: false,
            EmoteKind: subState == PixelSubState.AuditAlert ? EmoteKind.Alert : EmoteKind.Star,
            EmotePop: 1f,
            ShowGlowsticks: pose == GuideActPose.InstallEncore,
            ReachWeight: 0f,
            ReachTarget: null,
            ReducedMotion: false,
            Particles: []);
        DrawSpriteStage(canvas, snap, grContext: null);
        return bmp;
    }

    private static PixelSpriteKind MapPoseToSprite(GuideActPose pose) => pose switch
    {
        GuideActPose.InstallEncore or GuideActPose.CompleteCheer => PixelSpriteKind.Encore,
        GuideActPose.TwilightFarewell => PixelSpriteKind.Farewell,
        _ => PixelSpriteKind.Welcome
    };

    private sealed record RenderSnapshot(
        Rect Bounds,
        GuideActPose Pose,
        PixelSubState SubState,
        PixelOptionIcon OptionIcon,
        int ConfigTabIndex,
        float InstallProgress,
        PixelSpriteKind PrevSprite,
        PixelSpriteKind CurrSprite,
        PixelExpression Expression,
        PixelGazeBucket Gaze,
        float TransitionProgress,
        bool GlitchActive,
        StageThemePalette Palette,
        float Time,
        float ScanPhase,
        float GazeX,
        float GazeY,
        bool HasMouseAngle,
        float MouseAngleRad,
        float Pulse,
        float SpringScaleY,
        float SpringOffsetY,
        float SpringSkewX,
        float SpringShakeX,
        bool HoveringCta,
        EmoteKind EmoteKind,
        float EmotePop,
        bool ShowGlowsticks,
        float ReachWeight,
        Point? ReachTarget,
        bool ReducedMotion,
        PixelParticle[] Particles);

    private sealed class SpriteDrawOp(RenderSnapshot snap) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = snap.Bounds;
        public bool Equals(ICustomDrawOperation? other) => false;
        public bool HitTest(Point p)
        {
            var pack = PixelMikuSpriteBank.Get(snap.CurrSprite);
            if (pack is null) return false;
            if (!TryComputeSpriteRect(pack.Width, pack.Height, (float)snap.Bounds.Width, (float)snap.Bounds.Height,
                    snap.Pulse, snap.GazeX, snap.GazeY, 0f, snap.ReducedMotion, out var dst, out var scale))
                return false;
            return pack.IsOpaqueAt((int)((p.X - dst.Left) / scale), (int)((p.Y - dst.Top) / scale));
        }
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            DrawSpriteStage(lease.SkCanvas, snap, lease.GrContext);
        }
    }

    private static void DrawSpriteStage(SKCanvas canvas, RenderSnapshot s, GRContext? grContext)
    {
        var w = (float)s.Bounds.Width;
        var h = (float)s.Bounds.Height;
        if (w < 80 || h < 120) return;

        var currPack = PixelMikuSpriteBank.Get(s.CurrSprite);
        if (currPack is null) return;

        var isAlert = s.SubState is PixelSubState.AuditAlert or PixelSubState.UninstallDangerWarn || s.OptionIcon == PixelOptionIcon.AlertWarn;
        var tone = ResolveOutlineTone(s, isAlert);

        // Smooth mouse-responsive posture lean + act rhythm.
        var breathY = s.ReducedMotion ? 0f : MathF.Sin(s.Time * 2.4f) * 3.2f;
        var rhythmBounce = s.ReducedMotion ? 0f : s.Pose switch
        {
            GuideActPose.InstallEncore => -MathF.Abs(MathF.Sin(s.Time * 6.4f)) * (7f + s.InstallProgress * 5f),
            GuideActPose.CompleteCheer => -MathF.Abs(MathF.Sin(s.Time * 4.8f)) * 6f,
            _ => s.HoveringCta ? -MathF.Abs(MathF.Sin(s.Time * 5.2f)) * 4f : 0f
        };
        var tiltDeg = s.ReducedMotion ? 0f : s.Pose switch
        {
            GuideActPose.DisclaimerAttention => 1.0f + s.GazeX * 1.4f,
            GuideActPose.AuditScan => isAlert ? MathF.Sin(s.Time * 24f) * 1.2f : s.GazeX * 1.6f,
            GuideActPose.ConfigPoint => 1.8f + s.GazeX * 1.8f,
            GuideActPose.InstallEncore => MathF.Sin(s.Time * 4.5f) * 2.3f,
            GuideActPose.CompleteCheer => MathF.Sin(s.Time * 3.2f) * 1.8f,
            GuideActPose.TwilightFarewell => -1.2f + s.GazeX * 1.2f,
            _ => s.GazeX * 2.0f
        };

        // 1. Pre-baked GPU-resident radial halo image + mouse-angle reactive circular pixel EQ ring.
        var haloImg = PixelMikuSpriteBank.ResolveForCanvas(PixelMikuSpriteBank.GetHalo(tone), grContext);
        var haloRect = new SKRect(w * 0.08f, h * 0.14f, w * 0.90f, h * 0.92f);
        canvas.DrawImage(haloImg, haloRect, new SKSamplingOptions(SKFilterMode.Linear));

        DrawMouseReactiveSpectrumRing(
            canvas,
            new SKPoint(w * 0.52f, h * 0.52f),
            MathF.Min(w * 0.42f, h * 0.34f),
            s.Palette,
            s.Time,
            s.Palette.SpectrumEnergy + s.Pulse * 0.55f,
            s.HasMouseAngle,
            s.MouseAngleRad);

        // 2. Compute fitted sprite rect + damped spring transform.
        var totalBobY = breathY + rhythmBounce + s.SpringOffsetY;
        if (!TryComputeSpriteRect(currPack.Width, currPack.Height, w, h, s.Pulse, s.GazeX, s.GazeY, totalBobY, s.ReducedMotion, out var dst, out var scale))
            return;

        var sy = Math.Clamp(s.SpringScaleY, 0.84f, 1.16f);
        var sx = 1f / MathF.Sqrt(sy);
        var pivotX = dst.MidX + s.SpringShakeX;
        var pivotY = dst.Bottom;

        canvas.Save();
        canvas.Translate(pivotX, pivotY);
        canvas.RotateDegrees(tiltDeg);
        if (MathF.Abs(s.SpringSkewX) > 0.002f)
            canvas.Skew(Math.Clamp(s.SpringSkewX, -0.14f, 0.14f), 0f);
        canvas.Scale(sx, sy);
        canvas.Translate(-dst.MidX, -dst.Bottom);

        var nearest = new SKSamplingOptions(SKFilterMode.Nearest);

        // 3. Pre-tinted 1px pixel silhouette glow (GPU texture resident, ZERO per-frame upload!).
        canvas.DrawImage(PixelMikuSpriteBank.ResolveForCanvas(currPack.GetOutline(tone), grContext), dst, nearest);

        // 4. Pixel sprite with real 7-direction pupil eye-tracking & optional pixel-slice transition.
        var currImg = PixelMikuSpriteBank.ResolveForCanvas(currPack.GetFrame(s.Expression, s.Gaze), grContext);
        if (s.TransitionProgress < 0.99f && s.PrevSprite != s.CurrSprite && PixelMikuSpriteBank.Get(s.PrevSprite) is { } prevPack)
        {
            var prevImg = PixelMikuSpriteBank.ResolveForCanvas(prevPack.GetFrame(PixelExpression.Normal, PixelGazeBucket.Center), grContext);
            DrawPixelWipeTransition(canvas, prevImg, currImg, dst, s.TransitionProgress, s.Time);
        }
        else if (s.GlitchActive && !s.ReducedMotion)
        {
            DrawGlitchSlicedSprite(canvas, currImg, dst, s.Time, isAlert ? 6f : 3.5f);
        }
        else
        {
            canvas.DrawImage(currImg, dst, nearest);
        }

        // 5. Sweeping pixel scan laser during Act-3 audit scan.
        if (s.Pose == GuideActPose.AuditScan && s.SubState == PixelSubState.AuditScanning && !s.ReducedMotion)
        {
            var scanY = dst.Top + dst.Height * s.ScanPhase;
            using var scanGlow = new SKPaint { IsAntialias = false, Color = new SKColor(0x39, 0xC5, 0xBB, 80) };
            canvas.DrawRect(dst.Left - 8, scanY - 5, dst.Width + 16, 10, scanGlow);
            using var scanCore = new SKPaint { IsAntialias = false, Color = new SKColor(0x9A, 0xFF, 0xF8, 230) };
            canvas.DrawRect(dst.Left - 12, scanY - 1, dst.Width + 24, 3, scanCore);
        }

        canvas.Restore();

        // 6. Floating pixel holo card reflecting hovered/selected option!
        if (s.OptionIcon != PixelOptionIcon.Auto)
        {
            var propPt = new SKPoint(dst.Left + currPack.PropAnchor.X * scale, dst.Top + currPack.PropAnchor.Y * scale + MathF.Sin(s.Time * 3.1f) * 3.5f);
            DrawOptionHoloCard(canvas, s.OptionIcon, propPt, isAlert);
        }

        // 7. Pixel RPG Emote Bubble above right temple.
        if (s.EmoteKind != EmoteKind.None)
        {
            var emotePt = new SKPoint(dst.Left + currPack.EmoteAnchor.X * scale, dst.Top + currPack.EmoteAnchor.Y * scale);
            DrawPixelEmoteBubble(canvas, emotePt, s.EmoteKind, s.EmotePop, s.Palette, s.Time, isAlert);
        }

        // 8. Concert glowsticks during Act-5 Install Encore.
        if (s.ShowGlowsticks && !s.ReducedMotion)
            DrawPixelGlowsticks(canvas, w, h, s.Time, s.Palette);

        // 9. Pixel particles.
        DrawParticles(canvas, s.Particles);

        // 10. Guide beam on Act-1 auto-assist.
        if (s.ReachWeight > 0.1f && s.ReachTarget is { } pt)
        {
            var origin = new SKPoint(w * 0.72f, h * 0.48f + breathY);
            var target = new SKPoint((float)pt.X, (float)pt.Y);
            using var beam = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
                PathEffect = SKPathEffect.CreateDash([8f, 6f], -s.Time * 42f),
                Color = s.Palette.PrimaryNeon.WithAlpha((byte)(215 * s.ReachWeight))
            };
            canvas.DrawLine(origin, target, beam);
        }
    }

    private static void DrawMouseReactiveSpectrumRing(
        SKCanvas canvas,
        SKPoint center,
        float radius,
        StageThemePalette p,
        float time,
        float energy,
        bool hasMouseAngle,
        float mouseAngleRad)
    {
        const int barCount = 30;
        using var ringPaint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.4f,
            Color = p.PrimaryNeon.WithAlpha(62)
        };
        canvas.DrawCircle(center, radius * 0.88f, ringPaint);
        ringPaint.Color = p.SecondaryNeon.WithAlpha(44);
        canvas.DrawCircle(center, radius * 1.12f, ringPaint);

        using var barPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3.2f };
        for (var i = 0; i < barCount; i++)
        {
            var angle = (i / (float)barCount) * MathF.PI * 2f + time * 0.14f;
            var wave = 0.35f + 0.65f * MathF.Abs(MathF.Sin(time * 2.8f + i * 0.52f) * MathF.Cos(time * 1.5f - i * 0.25f));
            var boost = 0f;
            if (hasMouseAngle)
            {
                var diff = MathF.Abs(MathF.Atan2(MathF.Sin(angle - mouseAngleRad), MathF.Cos(angle - mouseAngleRad)));
                if (diff < 0.72f) boost = (1f - diff / 0.72f) * 0.95f;
            }
            var barLen = 7f + 20f * wave * energy + 16f * boost;
            var cos = MathF.Cos(angle);
            var sin = MathF.Sin(angle);
            var r0 = radius * 0.90f;
            var r1 = r0 + barLen;
            var col = i % 3 == 0 ? p.SecondaryNeon : p.PrimaryNeon;
            barPaint.Color = boost > 0.35f
                ? new SKColor(0x98, 0xFF, 0xF8, (byte)Math.Clamp(165 + boost * 85, 120, 250))
                : col.WithAlpha((byte)Math.Clamp(115 + wave * 105, 90, 230));
            canvas.DrawLine(center.X + cos * r0, center.Y + sin * r0, center.X + cos * r1, center.Y + sin * r1, barPaint);
        }
    }

    private static PixelOutlineTone ResolveOutlineTone(RenderSnapshot s, bool isAlert)
    {
        if (isAlert) return PixelOutlineTone.AlertRed;
        if (s.Expression == PixelExpression.HappyBlush || s.SubState == PixelSubState.KeepFancyLoved) return PixelOutlineTone.Pink;
        if (s.Expression == PixelExpression.Starry || s.HoveringCta || s.Pose == GuideActPose.InstallEncore) return PixelOutlineTone.BrightAqua;
        if (s.Pose == GuideActPose.TwilightFarewell) return PixelOutlineTone.TwilightViolet;
        return PixelOutlineTone.Cyan;
    }

    private static void DrawPixelWipeTransition(SKCanvas canvas, SKImage prevImg, SKImage currImg, SKRect dst, float progress, float time)
    {
        const int bands = 12;
        var bandH = dst.Height / bands;
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
        for (var i = 0; i < bands; i++)
        {
            var bandThresh = (i + 0.5f) / bands;
            var useNew = progress >= bandThresh * 0.85f;
            var jitter = MathF.Abs(progress - bandThresh) < 0.15f ? MathF.Sin(time * 52f + i * 2.1f) * 8f : 0f;
            canvas.Save();
            canvas.ClipRect(new SKRect(dst.Left - 12, dst.Top + i * bandH, dst.Right + 12, dst.Top + (i + 1) * bandH + 1f));
            canvas.DrawImage(useNew ? currImg : prevImg, new SKRect(dst.Left + jitter, dst.Top, dst.Right + jitter, dst.Bottom), sampling);
            canvas.Restore();
        }
    }

    private static void DrawGlitchSlicedSprite(SKCanvas canvas, SKImage img, SKRect dst, float time, float amp)
    {
        const int slices = 8;
        var sliceH = dst.Height / slices;
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
        for (var i = 0; i < slices; i++)
        {
            var wave = MathF.Sin(time * 46f + i * 1.9f);
            var dx = wave > 0.65f ? amp : wave < -0.65f ? -amp : 0f;
            canvas.Save();
            canvas.ClipRect(new SKRect(dst.Left - 10, dst.Top + i * sliceH, dst.Right + 10, dst.Top + (i + 1) * sliceH + 1f));
            canvas.DrawImage(img, new SKRect(dst.Left + dx, dst.Top, dst.Right + dx, dst.Bottom), sampling);
            canvas.Restore();
        }
    }

    private static void DrawOptionHoloCard(SKCanvas canvas, PixelOptionIcon icon, SKPoint pt, bool isAlert)
    {
        var px = MathF.Round(pt.X - 18f);
        var py = MathF.Round(pt.Y - 15f);
        var borderCol = isAlert ? new SKColor(0xFF, 0x4F, 0x6D)
            : icon == PixelOptionIcon.HeartLove ? new SKColor(0xFF, 0x5C, 0xAA)
            : new SKColor(0x39, 0xC5, 0xBB);
        var fillCol = isAlert ? new SKColor(0x38, 0x0C, 0x1A, 220) : new SKColor(0x0B, 0x1F, 0x36, 220);

        using var fill = new SKPaint { IsAntialias = false, Color = fillCol };
        using var stroke = new SKPaint { IsAntialias = false, Color = borderCol };
        canvas.DrawRect(px + 2, py, 32, 30, fill);
        canvas.DrawRect(px, py + 2, 36, 26, fill);
        canvas.DrawRect(px + 2, py, 32, 2, stroke);
        canvas.DrawRect(px + 2, py + 28, 32, 2, stroke);
        canvas.DrawRect(px, py + 2, 2, 26, stroke);
        canvas.DrawRect(px + 34, py + 2, 2, 26, stroke);

        string[] glyph = icon switch
        {
            PixelOptionIcon.FullStack => ["#######", "#.....#", "#######", ".......", "###.###", "#.#.#.#", "###.###"],
            PixelOptionIcon.KernelChip => ["..#.#..", ".#####.", "##.#.##", ".#####.", "##.#.##", ".#####.", "..#.#.."],
            PixelOptionIcon.CleanShield or PixelOptionIcon.SecurityGuard => [".#####.", "#..#..#", "#.###.#", "#..#..#", ".#...#.", "..###..", "...#..."],
            PixelOptionIcon.ContractLock => [".#####.", "#.....#", "#.###.#", "#.##..#", "#.###.#", "#.....#", ".#####."],
            PixelOptionIcon.CheckOk or PixelOptionIcon.BackupSafe => [".......", ".....##", "....##.", "##.##..", ".###...", "..#....", "......."],
            PixelOptionIcon.RadarScan => ["..###..", ".#...#.", "#..#..#", "#.###.#", "#..#..#", ".#...#.", "..###.."],
            PixelOptionIcon.AlertWarn => ["...#...", "..###..", "..###..", "..###..", "...#...", ".......", "...#..."],
            PixelOptionIcon.FolderPath => ["###....", "#######", "#.....#", "#.....#", "#.....#", "#######", "......."],
            PixelOptionIcon.NetworkAi => ["..###..", ".#.#.#.", "#######", ".#.#.#.", "..###..", "...#...", ".#####."],
            PixelOptionIcon.PerfMeter => [".......", ".....##", "...#.##", ".#.#.##", ".#.#.##", "#######", "......."],
            PixelOptionIcon.DualIsolate => ["###....", "#.#....", "###.###", "....#.#", "....###", ".......", "......."],
            PixelOptionIcon.ReportDoc => [".#####.", ".#...#.", ".###.#.", ".#...#.", ".###.#.", ".#####.", "......."],
            PixelOptionIcon.HeartLove => [".##.##.", "#######", "#######", ".#####.", "..###..", "...#...", "......."],
            _ => []
        };

        var col = isAlert ? new SKColor(0xFF, 0x7A, 0x8F)
            : icon == PixelOptionIcon.HeartLove ? new SKColor(0xFF, 0x6A, 0xB4)
            : icon is PixelOptionIcon.CheckOk or PixelOptionIcon.BackupSafe ? new SKColor(0x78, 0xFF, 0xD4)
            : new SKColor(0x78, 0xFF, 0xF5);
        DrawPixelGlyph(canvas, glyph, px + 7, py + 4, cell: 3, col);
    }

    private static void DrawPixelEmoteBubble(SKCanvas canvas, SKPoint pt, EmoteKind kind, float pop, StageThemePalette p, float time, bool isAlert)
    {
        var scale = Math.Clamp(pop, 0.2f, 1.0f);
        var bob = MathF.Sin(time * 5.0f) * 2.5f;
        const float bw = 34f, bh = 28f;
        var bx = MathF.Round(pt.X - bw * 0.5f);
        var by = MathF.Round(pt.Y - bh * 0.5f + bob);

        canvas.Save();
        canvas.Translate(pt.X, pt.Y + bob);
        canvas.Scale(scale, scale);
        canvas.Translate(-pt.X, -(pt.Y + bob));

        var border = isAlert || kind == EmoteKind.Alert ? new SKColor(0xFF, 0x4F, 0x6D)
            : kind == EmoteKind.Heart ? new SKColor(0xFF, 0x5C, 0xAA)
            : p.PrimaryNeon;

        using var bgPaint = new SKPaint { IsAntialias = false, Color = new SKColor(0x0A, 0x15, 0x29, 232) };
        using var edgePaint = new SKPaint { IsAntialias = false, Color = border };

        canvas.DrawRect(bx + 2, by, bw - 4, bh, bgPaint);
        canvas.DrawRect(bx, by + 2, bw, bh - 4, bgPaint);
        canvas.DrawRect(bx + 2, by, bw - 4, 2, edgePaint);
        canvas.DrawRect(bx + 2, by + bh - 2, bw - 4, 2, edgePaint);
        canvas.DrawRect(bx, by + 2, 2, bh - 4, edgePaint);
        canvas.DrawRect(bx + bw - 2, by + 2, 2, bh - 4, edgePaint);
        canvas.DrawRect(bx + 6, by + bh, 6, 3, bgPaint);
        canvas.DrawRect(bx + 4, by + bh, 2, 4, edgePaint);
        canvas.DrawRect(bx + 6, by + bh + 3, 4, 2, edgePaint);

        string[] glyph = kind switch
        {
            EmoteKind.Heart => [".##.##.", "#######", "#######", ".#####.", "..###..", "...#...", "......."],
            EmoteKind.Star => ["...#...", "...#...", ".#####.", "..###..", ".##.##.", ".#...#.", "......."],
            EmoteKind.Alert => ["...#...", "..###..", "..###..", "...#...", ".......", "..###..", "...#..."],
            EmoteKind.Question => [".#####.", "##...##", "....##.", "...##..", "...#...", ".......", "...#..."],
            EmoteKind.Check => [".......", ".....##", "....##.", "##.##..", ".###...", "..#....", "......."],
            EmoteKind.Radar => ["..###..", ".#...#.", "#..#..#", "#.###.#", "#..#..#", ".#...#.", "..###.."],
            EmoteKind.Spark => ["...#...", "...#...", "..###..", "#######", "..###..", "...#...", "...#..."],
            _ => ["...###.", "...#...", "...#...", ".###...", "####...", ".##....", "......."]
        };

        var iconCol = kind switch
        {
            EmoteKind.Heart => new SKColor(0xFF, 0x62, 0xAA),
            EmoteKind.Alert => new SKColor(0xFF, 0x5C, 0x77),
            EmoteKind.Star => new SKColor(0xFF, 0xE1, 0x68),
            EmoteKind.Check => new SKColor(0x78, 0xFF, 0xD4),
            _ => new SKColor(0x78, 0xFF, 0xF5)
        };
        DrawPixelGlyph(canvas, glyph, bx + 6, by + 3, cell: 3, iconCol);
        canvas.Restore();
    }

    private static void DrawPixelGlyph(SKCanvas canvas, string[] rows, float x0, float y0, int cell, SKColor color)
    {
        if (rows.Length == 0) return;
        using var paint = new SKPaint { IsAntialias = false, Color = color };
        for (var r = 0; r < rows.Length; r++)
        {
            var row = rows[r];
            for (var c = 0; c < row.Length; c++)
            {
                if (row[c] == '#')
                    canvas.DrawRect(x0 + c * cell, y0 + r * cell, cell, cell, paint);
            }
        }
    }

    private static void DrawPixelGlowsticks(SKCanvas canvas, float w, float h, float time, StageThemePalette p)
    {
        const int count = 8;
        using var paint = new SKPaint { IsAntialias = false };
        for (var i = 0; i < count; i++)
        {
            var bx = 34f + i * ((w - 68f) / (count - 1));
            var by = h - 18f;
            var angle = MathF.Sin(time * 6.5f + i * 0.55f) * 26f;
            var col = (i % 3) switch { 0 => p.PrimaryNeon, 1 => p.SecondaryNeon, _ => new SKColor(0x78, 0xFF, 0xF5) };

            canvas.Save();
            canvas.Translate(bx, by);
            canvas.RotateDegrees(angle);
            paint.Color = col.WithAlpha(85);
            canvas.DrawRect(-5, -34, 10, 26, paint);
            paint.Color = col.WithAlpha(235);
            canvas.DrawRect(-3, -32, 6, 22, paint);
            paint.Color = new SKColor(0x22, 0x2B, 0x3F, 240);
            canvas.DrawRect(-2, -10, 4, 10, paint);
            canvas.Restore();
        }
    }

    private static void DrawParticles(SKCanvas canvas, PixelParticle[] particles)
    {
        if (particles.Length == 0) return;
        using var paint = new SKPaint { IsAntialias = false };
        using var ringPaint = new SKPaint { IsAntialias = false, Style = SKPaintStyle.Stroke, StrokeWidth = 3f };

        foreach (var p in particles)
        {
            var life = 1f - Math.Clamp(p.Age / p.MaxAge, 0f, 1f);
            var alpha = (byte)(life * 245f);
            var col = p.Color.WithAlpha(alpha);
            paint.Color = col;

            switch (p.Kind)
            {
                case ParticleKind.Heart:
                    DrawPixelGlyph(canvas, [".#.#.", "#####", "#####", ".###.", "..#.."],
                        MathF.Round(p.X - 5), MathF.Round(p.Y - 5), cell: 2, col);
                    break;
                case ParticleKind.Note:
                    DrawPixelGlyph(canvas, ["..###", "..#..", "..#..", "###..", "###.."],
                        MathF.Round(p.X - 5), MathF.Round(p.Y - 5), cell: 2, col);
                    break;
                case ParticleKind.Star:
                    DrawPixelCrossStar(canvas, p.X, p.Y, 5f + life * 3f, col);
                    break;
                case ParticleKind.Ring:
                    var r = p.Size + (1f - life) * 38f;
                    ringPaint.Color = col;
                    canvas.DrawRect(MathF.Round(p.X - r), MathF.Round(p.Y - r), MathF.Round(r * 2), MathF.Round(r * 2), ringPaint);
                    break;
                case ParticleKind.EnergyBolt:
                    canvas.DrawRect(MathF.Round(p.X - 8), MathF.Round(p.Y - 2), 16, 4, paint);
                    paint.Color = SKColors.White.WithAlpha(alpha);
                    canvas.DrawRect(MathF.Round(p.X - 2), MathF.Round(p.Y - 1), 6, 2, paint);
                    break;
                case ParticleKind.Confetti:
                case ParticleKind.Petal:
                    canvas.DrawRect(MathF.Round(p.X), MathF.Round(p.Y), p.Kind == ParticleKind.Petal ? 6f : 5f, 4f, paint);
                    break;
                default:
                    canvas.DrawRect(MathF.Round(p.X - 2), MathF.Round(p.Y - 2), 4, 4, paint);
                    break;
            }
        }
    }

    private static void DrawPixelCrossStar(SKCanvas canvas, float cx, float cy, float radius, SKColor color)
    {
        using var paint = new SKPaint { IsAntialias = false, Color = color };
        var r = MathF.Round(radius);
        var x = MathF.Round(cx);
        var y = MathF.Round(cy);
        canvas.DrawRect(x - 1, y - r, 3, r * 2 + 1, paint);
        canvas.DrawRect(x - r, y - 1, r * 2 + 1, 3, paint);
    }
}
