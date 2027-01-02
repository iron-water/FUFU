using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;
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

public enum PixelQuickAction
{
    HighFive = 0,
    HeadPat = 1,
    CycleBeat = 2,
    CycleStance = 3
}

public sealed record PixelInteractionEvent(
    PixelHitZone Zone,
    string StateBadgeText,
    string SpeechLine,
    SynthCue Cue,
    float StagePulse,
    int ComboCount = 0);

/// <summary>
/// Interactive hi-bit pixel-art cyber-idol presenter embedded directly in FuFuCode.Setup.Fancy.
/// Combines pre-baked pixel-grid-accurate facial expressions (blink, lip-sync, wink, happy blush,
/// starry eyes, flustered sweatdrop), 2nd-order spring squash-and-stretch physics, 5 direct alpha-tested
/// interactive zones (head-pat/rub, high-five hand, headset BPM toggle, twintail jelly boing, body poke
/// & multi-poke flustered), per-act holographic pixel props, pixel RPG emote bubbles, neon pixel silhouette
/// outlines, glitch slice transitions, and autonomous idle life.
/// </summary>
public sealed class PixelMikuGuideControl : Control
{
    private enum EmoteKind { None, Note, DoubleNote, Heart, Star, Alert, Question, Check, Radar, Spark }

    private enum ParticleKind { Heart, Note, Star, Spark, Confetti, Petal, Ring, EnergyBolt }

    private struct PixelParticle
    {
        public ParticleKind Kind;
        public float X, Y, Vx, Vy;
        public float Age, MaxAge;
        public float Size;
        public SKColor Color;
    }

    private static readonly int[] BpmTiers = [96, 128, 156];
    private static readonly string[] PatLines =
    [
        "诶嘿嘿…头发要被揉乱啦，不过挺舒服的~",
        "摸头能量 +10%，安装加速 Buff 已生效！",
        "再这么摸下去，我可就要赖在你电脑里不走咯♪",
        "呼呼～ 像素形态也是能感受到掌心温度的哦！"
    ];
    private static readonly string[] HighFiveLines =
    [
        "击掌！同步率 100%，今天的代码一定一次过！",
        "Nice High-Five！所有 Bug 退散光波发射！",
        "啪！收到你的能量了，马上全速推进！"
    ];
    private static readonly string[] TwintailLines =
    [
        "喂喂，双马尾可是我的天线，拉太猛会信号紊乱的！",
        "双马尾像素物理引擎在线，弹性满分！"
    ];
    private static readonly string[] PokeLines =
    [
        "戳我干嘛呀，重点都在右边卡片里哦~",
        "嘿！我是领航员不是戳戳乐啦♪"
    ];

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<PixelParticle> _particles = new(64);
    private readonly Random _rng = new(3939);

    private DispatcherTimer? _timer;
    private double _lastTime;
    private float _elapsed;

    // Sprite & pixel-wipe transition state.
    private PixelSpriteKind _prevSprite = PixelSpriteKind.Welcome;
    private PixelSpriteKind _currSprite = PixelSpriteKind.Welcome;
    private PixelSpriteKind? _manualStanceOverride;
    private float _transitionProgress = 1f;
    private float _glitchTimer;

    // Act, sub-state & live UI sync.
    private GuideActPose _pose = GuideActPose.WelcomeWave;
    private PixelSubState _subState = PixelSubState.Default;
    private StageMood _mood = StageMood.DeepSpace;
    private int _configTabIndex;
    private float _installProgress;
    private int _bpmIndex = 1; // default 128 BPM
    private bool _reducedMotion;

    // Expression & autonomous life state.
    private PixelExpression? _reactionExpression;
    private float _reactionTimer;
    private EmoteKind _emoteKind = EmoteKind.Note;
    private float _emoteTimer = 2.6f;
    private float _emotePop = 1f;
    private float _blinkCooldown = 2.8f;
    private float _blinkTimer;
    private bool _pendingDoubleBlink;
    private float _speechDecaySeconds;
    private float _idleSeconds;
    private float _ambientParticleTimer;

    // 2nd-order spring physics (squash/stretch, jump, tilt, twintail shear, shake).
    private float _springScaleY = 1f, _velScaleY;
    private float _springOffsetY, _velOffsetY;
    private float _springSkewX, _velSkewX;
    private float _springShakeX, _velShakeX;
    private float _pulseEnergy;

    // Pointer gaze, hover zone, rub-to-pat, and combo counters.
    private float _gazeX, _gazeY, _targetGazeX, _targetGazeY;
    private float _reachWeight;
    private Point? _reachTargetLocal;
    private PixelHitZone _hoverZone = PixelHitZone.None;
    private Point? _lastHeadMovePos;
    private float _headRubAccum;
    private float _headRubCooldown;
    private int _patCombo;
    private float _patComboDecay;
    private int _pokeCombo;
    private float _pokeComboDecay;
    private int _lineCursor;
    private float _celebrateGlowsticksTimer;
    private float _scanPhase;
    private string _stateBadge = "♪ 迎宾挥手";

    public PixelMikuGuideControl()
    {
        ClipToBounds = false;
        IsHitTestVisible = true;
    }

    public event Action<PixelInteractionEvent>? CharacterInteracted;
    public event Action<string>? StateBadgeChanged;

    public int ActiveBpm => BpmTiers[_bpmIndex];
    public string ActiveStateBadge => _stateBadge;
    public string ActiveStanceLabel => _manualStanceOverride switch
    {
        PixelSpriteKind.Welcome => "迎宾",
        PixelSpriteKind.Encore => "安可",
        PixelSpriteKind.Farewell => "暮光",
        _ => "随幕"
    };

    public GuideActPose Pose
    {
        get => _pose;
        set
        {
            var changed = _pose != value;
            _pose = value;
            _subState = value == GuideActPose.AuditScan ? PixelSubState.AuditScanning : PixelSubState.Default;
            _manualStanceOverride = null;
            SyncSpriteToCurrentPose(triggerTransition: changed);
            ApplyActDefaultEmote(value);
            if (changed)
            {
                InjectImpulse(0.9f);
                KickSpring(scaleY: -0.10f, offsetY: -14f);
            }
            UpdateStateBadge();
            InvalidateVisual();
        }
    }

    public StageMood Mood
    {
        get => _mood;
        set
        {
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
            SyncTimer();
            InvalidateVisual();
        }
    }

    public void SetSubState(PixelSubState subState)
    {
        _subState = subState;
        _idleSeconds = 0f;
        switch (subState)
        {
            case PixelSubState.DisclaimerAccepted:
                SetReaction(PixelExpression.HappyBlush, 2.6f, EmoteKind.Check);
                KickSpring(scaleY: -0.12f, offsetY: -20f);
                SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Star, 10, new SKColor(0x78, 0xFF, 0xF5));
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 4, new SKColor(0xFF, 0x5C, 0xA8));
                break;

            case PixelSubState.AuditScanning:
                _reactionExpression = null;
                _reactionTimer = 0f;
                ShowEmote(EmoteKind.Radar, 6.0f);
                break;

            case PixelSubState.AuditPassed:
                SetReaction(PixelExpression.Wink, 2.4f, EmoteKind.Check);
                KickSpring(scaleY: -0.09f, offsetY: -15f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Star, 8, new SKColor(0x78, 0xFF, 0xF5));
                break;

            case PixelSubState.AuditAlert:
                SetReaction(PixelExpression.Flustered, 8.0f, EmoteKind.Alert);
                _glitchTimer = 0.45f;
                _velShakeX += 260f;
                KickSpring(scaleY: -0.08f, offsetY: -8f);
                break;

            case PixelSubState.KeepFancyLoved:
                SetReaction(PixelExpression.HappyBlush, 3.2f, EmoteKind.Heart);
                KickSpring(scaleY: -0.12f, offsetY: -18f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 9, new SKColor(0xFF, 0x4E, 0x9B));
                break;

            case PixelSubState.AutoCleanupSalute:
                SetReaction(PixelExpression.Wink, 2.2f, EmoteKind.Check);
                KickSpring(scaleY: -0.06f, offsetY: -10f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Spark, 6, new SKColor(0x78, 0xFF, 0xF5));
                break;

            case PixelSubState.UninstallDangerWarn:
                SetReaction(PixelExpression.Flustered, 4.5f, EmoteKind.Alert);
                _glitchTimer = 0.25f;
                _velShakeX += 180f;
                break;
        }
        UpdateStateBadge();
        InvalidateVisual();
    }

    public void SetConfigTab(int tabIndex)
    {
        _configTabIndex = Math.Clamp(tabIndex, 0, 3);
        _idleSeconds = 0f;
        SetReaction(PixelExpression.Wink, 1.35f, EmoteKind.Spark);
        KickSpring(scaleY: -0.07f, offsetY: -10f);
        SpawnBurstAtAnchor(AnchorKind.Prop, ParticleKind.Spark, 6, new SKColor(0x78, 0xFF, 0xF5));
        UpdateStateBadge();
        InvalidateVisual();
    }

    public void SetInstallProgress(double fraction, bool moduleCompleted)
    {
        _installProgress = Math.Clamp((float)fraction, 0f, 1f);
        _idleSeconds = 0f;
        if (moduleCompleted)
        {
            InjectImpulse(1.1f);
            KickSpring(scaleY: -0.13f, offsetY: -22f);
            SetReaction(PixelExpression.Starry, 1.6f, EmoteKind.Star);
            SpawnEnergyStreamToRight();
        }
        InvalidateVisual();
    }

    public void SetGazeNormalized(float nx, float ny)
    {
        _targetGazeX = Math.Clamp(nx, -1f, 1f);
        _targetGazeY = Math.Clamp(ny, -1f, 1f);
    }

    public void ClearGaze()
    {
        _targetGazeX = 0f;
        _targetGazeY = 0f;
        _hoverZone = PixelHitZone.None;
        Cursor = Cursor.Default;
    }

    public void InjectImpulse(float strength = 1.0f)
    {
        var s = Math.Clamp(strength, 0.1f, 2.0f);
        _pulseEnergy = MathF.Min(1.6f, _pulseEnergy + s * 0.78f);
        KickSpring(scaleY: -0.06f * s, offsetY: -9f * s);
    }

    public void TriggerSpeech(float durationSeconds = 1.4f)
    {
        _speechDecaySeconds = MathF.Max(_speechDecaySeconds, Math.Clamp(durationSeconds, 0.35f, 3.6f));
    }

    public void SetReachTarget(Point? localPoint)
    {
        _reachTargetLocal = localPoint;
        if (localPoint is not null)
        {
            InjectImpulse(0.45f);
            ShowEmote(EmoteKind.Spark, 1.8f);
        }
    }

    public void TriggerQuickAction(PixelQuickAction action)
    {
        _idleSeconds = 0f;
        switch (action)
        {
            case PixelQuickAction.HighFive:
                HandleHighFive();
                break;
            case PixelQuickAction.HeadPat:
                HandleHeadPat();
                break;
            case PixelQuickAction.CycleBeat:
                HandleHeadsetTap();
                break;
            case PixelQuickAction.CycleStance:
                CycleManualStance();
                break;
        }
    }

    public void CycleManualStance()
    {
        _manualStanceOverride = _manualStanceOverride switch
        {
            null => PixelSpriteKind.Encore,
            PixelSpriteKind.Encore => PixelSpriteKind.Farewell,
            PixelSpriteKind.Farewell => PixelSpriteKind.Welcome,
            _ => null
        };
        SyncSpriteToCurrentPose(triggerTransition: true);
        _glitchTimer = 0.24f;
        KickSpring(scaleY: -0.11f, offsetY: -16f);
        SetReaction(PixelExpression.Starry, 1.5f, EmoteKind.Spark);
        SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Star, 8, new SKColor(0x78, 0xFF, 0xF5));
        var label = ActiveStanceLabel;
        var speech = _manualStanceOverride is null
            ? "已恢复自动跟随当前步骤切换姿态！"
            : $"切换像素立绘预览：{label}姿态！点击我的头、手、耳机或双马尾试试看♪";
        TriggerSpeech(2.0f);
        UpdateStateBadge();
        CharacterInteracted?.Invoke(new PixelInteractionEvent(
            PixelHitZone.Body, _stateBadge, speech, SynthCue.TabSwitch, 0.7f));
        InvalidateVisual();
    }

    // ==================== Direct Pointer Hit-Testing & Interactions ====================

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var pos = e.GetPosition(this);
        var zone = HitTestLocalPoint(pos);
        if (zone != _hoverZone)
        {
            _hoverZone = zone;
            Cursor = zone == PixelHitZone.None ? Cursor.Default : new Cursor(StandardCursorType.Hand);
        }

        // Gentle rub over the head triggers head-pat automatically!
        if (zone == PixelHitZone.Head && _headRubCooldown <= 0f)
        {
            if (_lastHeadMovePos is { } prev)
            {
                var dx = MathF.Abs((float)(pos.X - prev.X));
                var dy = MathF.Abs((float)(pos.Y - prev.Y));
                if (dx + dy < 45f)
                {
                    _headRubAccum += dx + dy * 0.5f;
                    if (_headRubAccum >= 68f)
                    {
                        _headRubAccum = 0f;
                        _headRubCooldown = 1.15f;
                        HandleHeadPat();
                    }
                }
            }
            _lastHeadMovePos = pos;
        }
        else if (zone != PixelHitZone.Head)
        {
            _lastHeadMovePos = null;
            _headRubAccum = MathF.Max(0f, _headRubAccum - 12f);
        }

        // Spawn tiny stardust sparkles occasionally while hovering over Miku.
        if (zone != PixelHitZone.None && !_reducedMotion && _rng.NextDouble() < 0.14)
        {
            SpawnParticle(ParticleKind.Spark, (float)pos.X, (float)pos.Y,
                (float)(_rng.NextDouble() * 24 - 12), -22f - (float)_rng.NextDouble() * 18f,
                0.55f, 3f, zone == PixelHitZone.Head ? new SKColor(0xFF, 0x7A, 0xBC) : new SKColor(0x78, 0xFF, 0xF5));
        }
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverZone = PixelHitZone.None;
        _lastHeadMovePos = null;
        Cursor = Cursor.Default;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var pos = e.GetPosition(this);
        var zone = HitTestLocalPoint(pos);
        if (zone == PixelHitZone.None) return;

        e.Handled = true;
        _idleSeconds = 0f;
        switch (zone)
        {
            case PixelHitZone.Head:
                HandleHeadPat();
                break;
            case PixelHitZone.HighFiveHand:
                HandleHighFive();
                break;
            case PixelHitZone.Headset:
                HandleHeadsetTap();
                break;
            case PixelHitZone.TwintailLeft:
                HandleTwintailBoing(direction: -1f);
                break;
            case PixelHitZone.TwintailRight:
                HandleTwintailBoing(direction: 1f);
                break;
            default:
                HandleBodyPoke();
                break;
        }
    }

    private void HandleHeadPat()
    {
        _patCombo = _patComboDecay > 0f ? _patCombo + 1 : 1;
        _patComboDecay = 3.5f;
        _pokeCombo = 0;

        KickSpring(scaleY: -0.14f, offsetY: 5f); // cute downward squish on head pat!
        _pulseEnergy = MathF.Min(1.5f, _pulseEnergy + 0.65f);

        if (_patCombo >= 3)
        {
            _patCombo = 0;
            _celebrateGlowsticksTimer = 3.4f;
            SetReaction(PixelExpression.Starry, 3.2f, EmoteKind.Heart);
            KickSpring(scaleY: -0.16f, offsetY: -24f);
            SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 10, new SKColor(0xFF, 0x4E, 0x9B));
            SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Star, 8, new SKColor(0x78, 0xFF, 0xF5));
            const string line = "好感度满格暴击！！应援棒全开，今天的演出为你加倍闪耀★";
            TriggerSpeech(2.4f);
            UpdateStateBadge("♥ 摸头连击 MAX");
            CharacterInteracted?.Invoke(new PixelInteractionEvent(
                PixelHitZone.Head, _stateBadge, line, SynthCue.EncoreChord, 1.15f, ComboCount: 3));
        }
        else
        {
            SetReaction(PixelExpression.HappyBlush, 2.5f, EmoteKind.Heart);
            SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Heart, 5, new SKColor(0xFF, 0x62, 0xAA));
            var line = PatLines[_lineCursor++ % PatLines.Length];
            TriggerSpeech(1.9f);
            UpdateStateBadge("♥ 摸头开心");
            CharacterInteracted?.Invoke(new PixelInteractionEvent(
                PixelHitZone.Head, _stateBadge, line, SynthCue.ModulePulse, 0.72f, ComboCount: _patCombo));
        }
        InvalidateVisual();
    }

    private void HandleHighFive()
    {
        _pokeCombo = 0;
        SetReaction(PixelExpression.Starry, 2.4f, EmoteKind.Star);
        KickSpring(scaleY: -0.15f, offsetY: -24f);
        _pulseEnergy = MathF.Min(1.6f, _pulseEnergy + 1.0f);

        var handPt = GetAnchorScreenPoint(AnchorKind.Hand);
        SpawnParticle(ParticleKind.Ring, handPt.X, handPt.Y, 0, 0, 0.45f, 12f, new SKColor(0x78, 0xFF, 0xF5));
        SpawnParticle(ParticleKind.Ring, handPt.X, handPt.Y, 0, 0, 0.58f, 8f, new SKColor(0xFF, 0x3D, 0x9A));
        SpawnBurst(handPt.X, handPt.Y, ParticleKind.Star, 10, new SKColor(0x78, 0xFF, 0xF5));

        var line = HighFiveLines[_lineCursor++ % HighFiveLines.Length];
        TriggerSpeech(2.0f);
        UpdateStateBadge("★ 击掌共鸣");
        CharacterInteracted?.Invoke(new PixelInteractionEvent(
            PixelHitZone.HighFiveHand, _stateBadge, line, SynthCue.EncoreChord, 1.0f));
        InvalidateVisual();
    }

    private void HandleHeadsetTap()
    {
        _bpmIndex = (_bpmIndex + 1) % BpmTiers.Length;
        var bpm = ActiveBpm;
        var tierName = bpm switch { 96 => "Chill 轻律动", 128 => "Live 标准演出", _ => "Hyper 超燃安可" };
        SetReaction(PixelExpression.Wink, 2.0f, EmoteKind.DoubleNote);
        KickSpring(scaleY: -0.09f, offsetY: -12f);
        _pulseEnergy = MathF.Min(1.5f, _pulseEnergy + 0.8f);

        var hsPt = GetAnchorScreenPoint(AnchorKind.Headset);
        SpawnParticle(ParticleKind.Ring, hsPt.X, hsPt.Y, 0, 0, 0.45f, 10f, new SKColor(0xFF, 0x2A, 0x85));
        SpawnParticle(ParticleKind.Ring, hsPt.X, hsPt.Y, 0, 0, 0.65f, 14f, new SKColor(0x39, 0xC5, 0xBB));
        SpawnBurst(hsPt.X, hsPt.Y, ParticleKind.Note, 5, new SKColor(0x78, 0xFF, 0xF5));

        var line = $"耳机监听同步！舞台节拍切换为 {bpm} BPM（{tierName}）♫";
        TriggerSpeech(2.1f);
        UpdateStateBadge($"♫ {bpm} BPM");
        CharacterInteracted?.Invoke(new PixelInteractionEvent(
            PixelHitZone.Headset, _stateBadge, line, SynthCue.TabSwitch, 0.8f));
        InvalidateVisual();
    }

    private void HandleTwintailBoing(float direction)
    {
        _velSkewX += direction * 1.65f;
        KickSpring(scaleY: -0.06f, offsetY: -8f);
        SetReaction(PixelExpression.Wink, 1.7f, EmoteKind.Note);
        var center = GetAnchorScreenPoint(AnchorKind.Head);
        SpawnBurst(center.X + direction * 76f, center.Y + 88f, ParticleKind.Spark, 8, new SKColor(0x52, 0xF2, 0xE8));

        var line = TwintailLines[_lineCursor++ % TwintailLines.Length];
        TriggerSpeech(1.8f);
        UpdateStateBadge("♪ 双马尾弹弹");
        CharacterInteracted?.Invoke(new PixelInteractionEvent(
            direction < 0 ? PixelHitZone.TwintailLeft : PixelHitZone.TwintailRight,
            _stateBadge, line, SynthCue.Click, 0.55f));
        InvalidateVisual();
    }

    private void HandleBodyPoke()
    {
        _pokeCombo = _pokeComboDecay > 0f ? _pokeCombo + 1 : 1;
        _pokeComboDecay = 2.8f;

        if (_pokeCombo >= 3)
        {
            _pokeCombo = 0;
            SetReaction(PixelExpression.Flustered, 2.8f, EmoteKind.Alert);
            _glitchTimer = 0.32f;
            _velShakeX += 290f;
            KickSpring(scaleY: -0.11f, offsetY: -10f);
            SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Spark, 7, new SKColor(0xFF, 0x4F, 0x6D));
            const string line = "喂喂！别一直戳啦，再戳我就要开启防骚扰护盾咯！(> <)";
            TriggerSpeech(2.4f);
            UpdateStateBadge("! 炸毛抗议");
            CharacterInteracted?.Invoke(new PixelInteractionEvent(
                PixelHitZone.Body, _stateBadge, line, SynthCue.Warning, 0.85f, ComboCount: 3));
        }
        else
        {
            SetReaction(PixelExpression.Wink, 1.6f, EmoteKind.Note);
            KickSpring(scaleY: -0.08f, offsetY: -12f);
            SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Note, 3, new SKColor(0x78, 0xFF, 0xF5));
            var line = PokeLines[_lineCursor++ % PokeLines.Length];
            TriggerSpeech(1.7f);
            UpdateStateBadge("♪ 俏皮眨眼");
            CharacterInteracted?.Invoke(new PixelInteractionEvent(
                PixelHitZone.Body, _stateBadge, line, SynthCue.Click, 0.5f, ComboCount: _pokeCombo));
        }
        InvalidateVisual();
    }

    // ==================== Simulation Loop ====================

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _lastTime = _clock.Elapsed.TotalSeconds;
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += OnTick;
        }
        SyncTimer();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _timer?.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    private void SyncTimer()
    {
        if (_timer is null) return;
        if (!_reducedMotion && VisualRoot is not null) _timer.Start();
        else _timer.Stop();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp((float)(now - _lastTime), 0.001f, 0.05f);
        _lastTime = now;
        if (_reducedMotion || !IsEffectivelyVisible) return;

        StepSimulation(dt);
        InvalidateVisual();
    }

    internal void StepSimulation(float dt)
    {
        _elapsed += dt;
        _scanPhase = (_scanPhase + dt * 0.62f) % 1f;
        _pulseEnergy = MathF.Max(0f, _pulseEnergy - dt * 1.75f);
        _glitchTimer = MathF.Max(0f, _glitchTimer - dt);
        _headRubCooldown = MathF.Max(0f, _headRubCooldown - dt);
        _patComboDecay = MathF.Max(0f, _patComboDecay - dt);
        _pokeComboDecay = MathF.Max(0f, _pokeComboDecay - dt);
        _celebrateGlowsticksTimer = MathF.Max(0f, _celebrateGlowsticksTimer - dt);

        if (_speechDecaySeconds > 0f)
            _speechDecaySeconds = MathF.Max(0f, _speechDecaySeconds - dt);

        if (_transitionProgress < 1f)
            _transitionProgress = MathF.Min(1f, _transitionProgress + dt * 4.8f);

        if (_reactionTimer > 0f)
        {
            _reactionTimer -= dt;
            if (_reactionTimer <= 0f)
            {
                _reactionExpression = null;
                UpdateStateBadge();
            }
        }

        if (_emoteTimer > 0f)
        {
            _emoteTimer = MathF.Max(0f, _emoteTimer - dt);
            _emotePop = MathF.Min(1f, _emotePop + dt * 8.5f);
        }

        // Autonomous natural eye-blink (with occasional cute double blink).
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
                    _blinkCooldown = 2.6f + (float)_rng.NextDouble() * 2.5f;
                }
            }
        }

        // Autonomous idle curiosity so Miku never feels static.
        _idleSeconds += dt;
        if (_idleSeconds >= 7.5f && _reactionTimer <= 0f && _subState != PixelSubState.AuditAlert)
        {
            _idleSeconds = 0f;
            if (_pose is GuideActPose.InstallEncore or GuideActPose.CompleteCheer)
            {
                KickSpring(scaleY: -0.07f, offsetY: -10f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Note, 3, new SKColor(0x78, 0xFF, 0xF5));
            }
            else if (_pose == GuideActPose.TwilightFarewell)
            {
                ShowEmote(EmoteKind.Note, 2.2f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Petal, 4, new SKColor(0xC9, 0x94, 0xFF));
            }
            else
            {
                SetReaction(PixelExpression.Wink, 1.3f, EmoteKind.Note);
                KickSpring(scaleY: -0.05f, offsetY: -7f);
                SpawnBurstAtAnchor(AnchorKind.Head, ParticleKind.Note, 2, new SKColor(0x78, 0xFF, 0xF5));
            }
        }

        // Ambient per-act particles (confetti on CompleteCheer, twilight petals on Farewell, notes on Encore).
        _ambientParticleTimer += dt;
        if (_ambientParticleTimer >= 0.24f)
        {
            _ambientParticleTimer = 0f;
            var w = (float)Math.Max(Bounds.Width, 320);
            var h = (float)Math.Max(Bounds.Height, 440);
            if (_pose == GuideActPose.CompleteCheer || _subState == PixelSubState.KeepFancyLoved)
            {
                SKColor[] confettiCols =
                [
                    new(0x39, 0xC5, 0xBB), new(0xFF, 0x2A, 0x85),
                    new(0xFF, 0xD9, 0x5A), new(0x78, 0xFF, 0xF5), new(0xC6, 0x7A, 0xFF)
                ];
                SpawnParticle(ParticleKind.Confetti,
                    20f + (float)_rng.NextDouble() * (w - 40f), 16f,
                    (float)(_rng.NextDouble() * 30 - 15), 44f + (float)_rng.NextDouble() * 36f,
                    3.2f, 5f, confettiCols[_rng.Next(confettiCols.Length)]);
            }
            else if (_pose == GuideActPose.TwilightFarewell)
            {
                SpawnParticle(ParticleKind.Petal,
                    20f + (float)_rng.NextDouble() * (w - 40f), 14f,
                    -16f - (float)_rng.NextDouble() * 14f, 24f + (float)_rng.NextDouble() * 18f,
                    4.2f, 5f, _rng.Next(2) == 0 ? new SKColor(0xB8, 0x84, 0xFF) : new SKColor(0x88, 0xC8, 0xFF));
            }
            else if (_pose == GuideActPose.InstallEncore && _rng.NextDouble() < 0.7)
            {
                SpawnParticle(ParticleKind.Note,
                    w * 0.22f + (float)_rng.NextDouble() * w * 0.56f, h * 0.62f,
                    (float)(_rng.NextDouble() * 28 - 14), -48f - (float)_rng.NextDouble() * 24f,
                    1.6f, 6f, _rng.Next(2) == 0 ? new SKColor(0x78, 0xFF, 0xF5) : new SKColor(0xFF, 0x4E, 0x9B));
            }
        }

        // Update 2nd-order damped springs.
        StepSpring(ref _springScaleY, ref _velScaleY, target: 1f, stiffness: 210f, damping: 14f, dt);
        StepSpring(ref _springOffsetY, ref _velOffsetY, target: 0f, stiffness: 185f, damping: 13f, dt);
        StepSpring(ref _springSkewX, ref _velSkewX, target: 0f, stiffness: 150f, damping: 9.5f, dt);
        StepSpring(ref _springShakeX, ref _velShakeX, target: 0f, stiffness: 460f, damping: 16f, dt);

        var smooth = Math.Clamp(dt * 7.5f, 0f, 1f);
        _gazeX += (_targetGazeX - _gazeX) * smooth;
        _gazeY += (_targetGazeY - _gazeY) * smooth;

        var targetReach = _reachTargetLocal is not null ? 1f : 0f;
        _reachWeight += (targetReach - _reachWeight) * Math.Clamp(dt * 7.5f, 0f, 1f);

        // Update particles.
        for (var i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Age += dt;
            if (p.Age >= p.MaxAge)
            {
                _particles.RemoveAt(i);
                continue;
            }
            p.X += p.Vx * dt;
            p.Y += p.Vy * dt;
            if (p.Kind == ParticleKind.Star || p.Kind == ParticleKind.Spark)
                p.Vy += 65f * dt;
            else if (p.Kind == ParticleKind.Confetti)
                p.Vx += MathF.Sin(_elapsed * 5f + i) * 18f * dt;
            else if (p.Kind == ParticleKind.Petal)
                p.Vx += MathF.Sin(_elapsed * 2.4f + i) * 10f * dt;
            _particles[i] = p;
        }
    }

    private static void StepSpring(ref float value, ref float velocity, float target, float stiffness, float damping, float dt)
    {
        var force = (target - value) * stiffness - velocity * damping;
        velocity += force * dt;
        value += velocity * dt;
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
        ShowEmote(emote, MathF.Min(duration, 2.4f));
    }

    private void ShowEmote(EmoteKind kind, float duration)
    {
        _emoteKind = kind;
        _emoteTimer = duration;
        _emotePop = 0.15f;
    }

    private void SyncSpriteToCurrentPose(bool triggerTransition)
    {
        var next = _manualStanceOverride ?? MapPoseToSprite(_pose);
        if (next != _currSprite)
        {
            _prevSprite = _currSprite;
            _currSprite = next;
            _transitionProgress = _reducedMotion || !triggerTransition ? 1f : 0f;
            if (triggerTransition && !_reducedMotion)
                _glitchTimer = 0.22f;
        }
    }

    private void ApplyActDefaultEmote(GuideActPose pose)
    {
        _reactionExpression = null;
        _reactionTimer = 0f;
        switch (pose)
        {
            case GuideActPose.WelcomeWave: ShowEmote(EmoteKind.Note, 2.8f); break;
            case GuideActPose.DisclaimerAttention: ShowEmote(EmoteKind.Question, 3.2f); break;
            case GuideActPose.AuditScan: ShowEmote(EmoteKind.Radar, 5.0f); break;
            case GuideActPose.ConfigPoint: ShowEmote(EmoteKind.Spark, 2.6f); break;
            case GuideActPose.InstallEncore: ShowEmote(EmoteKind.Star, 4.0f); break;
            case GuideActPose.CompleteCheer: ShowEmote(EmoteKind.Heart, 4.5f); break;
            case GuideActPose.TwilightFarewell: ShowEmote(EmoteKind.Note, 3.5f); break;
        }
    }

    private void UpdateStateBadge(string? transientOverride = null)
    {
        var next = transientOverride ?? (_subState switch
        {
            PixelSubState.DisclaimerAccepted => "✓ 条款已确认",
            PixelSubState.AuditScanning => "◎ 体检扫描中",
            PixelSubState.AuditPassed => "✓ 体检通过",
            PixelSubState.AuditAlert => "⚠ 兼容警报",
            PixelSubState.KeepFancyLoved => "♥ 留下陪伴",
            PixelSubState.AutoCleanupSalute => "✓ 轻量启航",
            PixelSubState.UninstallDangerWarn => "⚠ 数据提醒",
            _ => _pose switch
            {
                GuideActPose.WelcomeWave => "♪ 迎宾挥手",
                GuideActPose.DisclaimerAttention => "? 认真听讲",
                GuideActPose.AuditScan => "◎ 环境诊断",
                GuideActPose.ConfigPoint => _configTabIndex switch
                {
                    0 => "✦ 路径配置",
                    1 => "✦ 模型网络",
                    2 => "✦ 性能调优",
                    _ => "✦ 内核策略"
                },
                GuideActPose.InstallEncore => "★ 安可演出",
                GuideActPose.CompleteCheer => "★ 启航庆功",
                GuideActPose.TwilightFarewell => "♪ 暮光告别",
                _ => "♪ 像素初音"
            }
        });
        if (!string.Equals(_stateBadge, next, StringComparison.Ordinal))
        {
            _stateBadge = next;
            StateBadgeChanged?.Invoke(_stateBadge);
        }
    }

    private PixelExpression ResolveActiveExpression()
    {
        if (_reactionExpression is { } forced)
            return forced;

        if (_subState == PixelSubState.AuditAlert || _subState == PixelSubState.UninstallDangerWarn)
            return PixelExpression.Flustered;

        var speaking = _speechDecaySeconds > 0f && !_reducedMotion;
        if (_blinkTimer > 0f)
            return speaking ? PixelExpression.BlinkOpen : PixelExpression.Blink;

        if (speaking)
        {
            // 3-frame pixel lip-sync cadence (closed -> mid-o -> full open)
            var phase = (int)(_elapsed * 11f) % 4;
            return phase switch
            {
                0 => PixelExpression.Normal,
                1 => PixelExpression.TalkMid,
                2 => PixelExpression.Normal,
                _ => PixelExpression.Calm
            };
        }

        return _pose switch
        {
            GuideActPose.DisclaimerAttention or GuideActPose.AuditScan => PixelExpression.Calm,
            GuideActPose.InstallEncore => PixelExpression.Starry,
            GuideActPose.CompleteCheer => PixelExpression.HappyBlush,
            GuideActPose.TwilightFarewell => PixelExpression.Normal,
            _ => PixelExpression.Normal
        };
    }

    // ==================== Coordinate Mapping & Particle Spawners ====================

    private enum AnchorKind { Head, Hand, Headset, Emote, Prop }

    private bool TryComputeSpriteRect(PixelMikuSpriteBank.SpritePack pack, out SKRect dst, out float scale)
    {
        var w = (float)Bounds.Width;
        var h = (float)Bounds.Height;
        if (w < 80 || h < 120)
        {
            dst = default;
            scale = 1f;
            return false;
        }
        return TryComputeSpriteRect(pack.Width, pack.Height, w, h, _pulseEnergy, _gazeX, _gazeY, 0f, _reducedMotion, out dst, out scale);
    }

    private static bool TryComputeSpriteRect(
        int bmpW, int bmpH, float w, float h, float pulse, float gazeX, float gazeY, float bobY, bool reducedMotion,
        out SKRect dst, out float scale)
    {
        var maxW = w * 0.96f;
        var maxH = h * 0.88f;
        scale = MathF.Min(maxW / bmpW, maxH / bmpH) * (1f + pulse * 0.015f);
        var drawW = bmpW * scale;
        var drawH = bmpH * scale;
        var paraX = reducedMotion ? 0f : gazeX * 6.0f;
        var paraY = reducedMotion ? 0f : -gazeY * 3.0f;
        var cx = w * 0.49f + paraX;
        var bottomY = h * 0.93f + bobY + paraY;
        dst = new SKRect(cx - drawW * 0.5f, bottomY - drawH, cx + drawW * 0.5f, bottomY);
        return true;
    }

    private PixelHitZone HitTestLocalPoint(Point p)
    {
        var pack = PixelMikuSpriteBank.Get(_currSprite);
        if (pack is null || !TryComputeSpriteRect(pack, out var dst, out var scale))
            return PixelHitZone.None;
        var sx = (int)((p.X - dst.Left) / scale);
        var sy = (int)((p.Y - dst.Top) / scale);
        return pack.HitTestZone(sx, sy);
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
            AnchorKind.Headset => pack.HeadsetCenter,
            AnchorKind.Emote => pack.EmoteAnchor,
            _ => pack.PropAnchor
        };
        return new SKPoint(dst.Left + pt.X * scale, dst.Top + pt.Y * scale);
    }

    private void SpawnParticle(ParticleKind kind, float x, float y, float vx, float vy, float maxAge, float size, SKColor color)
    {
        if (_particles.Count >= 72) _particles.RemoveAt(0);
        _particles.Add(new PixelParticle
        {
            Kind = kind,
            X = x,
            Y = y,
            Vx = vx,
            Vy = vy,
            Age = 0f,
            MaxAge = maxAge,
            Size = size,
            Color = color
        });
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
            var angle = (MathF.PI * 2f * i / count) + (float)(_rng.NextDouble() * 0.4 - 0.2);
            var speed = kind == ParticleKind.Heart ? (28f + (float)_rng.NextDouble() * 34f) : (52f + (float)_rng.NextDouble() * 68f);
            var vx = MathF.Cos(angle) * speed;
            var vy = kind == ParticleKind.Heart ? (-38f - (float)_rng.NextDouble() * 36f) : (MathF.Sin(angle) * speed - 22f);
            SpawnParticle(kind, cx + (float)(_rng.NextDouble() * 14 - 7), cy + (float)(_rng.NextDouble() * 10 - 5),
                vx, vy, 0.75f + (float)_rng.NextDouble() * 0.55f, 6f, color);
        }
    }

    private void SpawnEnergyStreamToRight()
    {
        var origin = GetAnchorScreenPoint(AnchorKind.Prop);
        for (var i = 0; i < 8; i++)
        {
            SpawnParticle(ParticleKind.EnergyBolt,
                origin.X - 18f, origin.Y + (float)(_rng.NextDouble() * 44 - 22),
                210f + (float)_rng.NextDouble() * 120f, (float)(_rng.NextDouble() * 50 - 25),
                0.75f, 6f, i % 2 == 0 ? new SKColor(0x78, 0xFF, 0xF5) : new SKColor(0xFF, 0x3A, 0x92));
        }
    }

    // ==================== Rendering ====================

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var snapshot = new RenderSnapshot(
            Bounds: new Rect(Bounds.Size),
            Pose: _pose,
            SubState: _subState,
            ConfigTabIndex: _configTabIndex,
            InstallProgress: _installProgress,
            PrevSprite: _prevSprite,
            CurrSprite: _currSprite,
            Expression: ResolveActiveExpression(),
            TransitionProgress: _transitionProgress,
            GlitchActive: _glitchTimer > 0f || (_subState == PixelSubState.AuditAlert && MathF.Sin(_elapsed * 9f) > 0.72f),
            Palette: StageThemePalette.ForMood(_mood),
            Time: _elapsed,
            Bpm: ActiveBpm,
            ScanPhase: _scanPhase,
            GazeX: _gazeX,
            GazeY: _gazeY,
            Pulse: _pulseEnergy,
            SpringScaleY: _springScaleY,
            SpringOffsetY: _springOffsetY,
            SpringSkewX: _springSkewX,
            SpringShakeX: _springShakeX,
            HoverZone: _hoverZone,
            EmoteKind: _emoteTimer > 0f ? _emoteKind : EmoteKind.None,
            EmotePop: _emotePop,
            ShowGlowsticks: _pose == GuideActPose.InstallEncore || _celebrateGlowsticksTimer > 0f,
            ReachWeight: _reachWeight,
            ReachTarget: _reachTargetLocal,
            ReducedMotion: _reducedMotion,
            Particles: _particles.ToArray());

        context.Custom(new SpriteDrawOp(snapshot));
    }

    /// <summary>Headless rasterization helper verifying all embedded hi-bit sprites & expressions render cleanly.</summary>
    public static SKBitmap RenderPoseToBitmap(
        GuideActPose pose,
        StageMood mood,
        int width = 420,
        int height = 560,
        float time = 1.25f,
        PixelExpression? expressionOverride = null,
        PixelSubState subState = PixelSubState.Default)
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
            ConfigTabIndex: 1,
            InstallProgress: 0.72f,
            PrevSprite: kind,
            CurrSprite: kind,
            Expression: expr,
            TransitionProgress: 1f,
            GlitchActive: subState == PixelSubState.AuditAlert,
            Palette: StageThemePalette.ForMood(mood),
            Time: time,
            Bpm: 128,
            ScanPhase: 0.45f,
            GazeX: 0.15f,
            GazeY: -0.05f,
            Pulse: 0.55f,
            SpringScaleY: 1f,
            SpringOffsetY: 0f,
            SpringSkewX: 0f,
            SpringShakeX: 0f,
            HoverZone: PixelHitZone.None,
            EmoteKind: subState == PixelSubState.AuditAlert ? EmoteKind.Alert : EmoteKind.Star,
            EmotePop: 1f,
            ShowGlowsticks: pose == GuideActPose.InstallEncore,
            ReachWeight: 0f,
            ReachTarget: null,
            ReducedMotion: false,
            Particles: []);
        DrawSpriteStage(canvas, snap);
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
        int ConfigTabIndex,
        float InstallProgress,
        PixelSpriteKind PrevSprite,
        PixelSpriteKind CurrSprite,
        PixelExpression Expression,
        float TransitionProgress,
        bool GlitchActive,
        StageThemePalette Palette,
        float Time,
        int Bpm,
        float ScanPhase,
        float GazeX,
        float GazeY,
        float Pulse,
        float SpringScaleY,
        float SpringOffsetY,
        float SpringSkewX,
        float SpringShakeX,
        PixelHitZone HoverZone,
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
            var sx = (int)((p.X - dst.Left) / scale);
            var sy = (int)((p.Y - dst.Top) / scale);
            return pack.IsOpaqueAt(sx, sy);
        }
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature is null) return;
            using var lease = leaseFeature.Lease();
            DrawSpriteStage(lease.SkCanvas, snap);
        }
    }

    private static void DrawSpriteStage(SKCanvas canvas, RenderSnapshot s)
    {
        var w = (float)s.Bounds.Width;
        var h = (float)s.Bounds.Height;
        if (w < 80 || h < 120) return;

        var currPack = PixelMikuSpriteBank.Get(s.CurrSprite);
        if (currPack is null) return;

        var beatHz = s.Bpm / 60f;
        var beatPhase = s.Time * beatHz * MathF.PI;
        var isAlert = s.SubState is PixelSubState.AuditAlert or PixelSubState.UninstallDangerWarn;
        var outlineColor = ResolveOutlineColor(s);

        // Per-act distinct posture & rhythm choreography.
        var breathY = s.ReducedMotion ? 0f : MathF.Sin(s.Time * 2.4f) * 3.5f;
        var rhythmBounce = s.ReducedMotion ? 0f : s.Pose switch
        {
            GuideActPose.InstallEncore => -MathF.Abs(MathF.Sin(beatPhase)) * (7.5f + s.InstallProgress * 5.5f),
            GuideActPose.CompleteCheer => -MathF.Abs(MathF.Sin(beatPhase * 0.85f)) * 7.0f,
            GuideActPose.WelcomeWave => -MathF.Abs(MathF.Sin(beatPhase * 0.5f)) * 3.0f,
            _ => 0f
        };
        var tiltDeg = s.ReducedMotion ? 0f : s.Pose switch
        {
            GuideActPose.DisclaimerAttention => 1.2f,
            GuideActPose.AuditScan => isAlert ? MathF.Sin(s.Time * 26f) * 1.4f : -1.2f,
            GuideActPose.ConfigPoint => 2.5f + s.GazeX * 1.2f,
            GuideActPose.InstallEncore => MathF.Sin(beatPhase) * 2.6f,
            GuideActPose.CompleteCheer => MathF.Sin(beatPhase * 0.75f) * 2.0f,
            GuideActPose.TwilightFarewell => -1.5f + MathF.Sin(s.Time * 1.4f) * 0.8f,
            _ => s.GazeX * 1.6f
        };

        var totalBobY = breathY + rhythmBounce + s.SpringOffsetY;

        // 1. Luminous stage aura behind pixel Miku.
        var haloCenter = new SKPoint(w * 0.49f + (s.ReducedMotion ? 0f : s.GazeX * 3f), h * 0.52f + breathY * 0.5f);
        using (var haloPaint = new SKPaint
        {
            IsAntialias = true,
            Color = outlineColor.WithAlpha((byte)Math.Clamp(44 + s.Pulse * 65 + (s.HoverZone != PixelHitZone.None ? 24 : 0), 28, 165)),
            MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 28f)
        })
        {
            canvas.DrawOval(haloCenter.X, haloCenter.Y, w * 0.34f, h * 0.36f, haloPaint);
        }

        // 2. Compute fitted rect & spring transform.
        if (!TryComputeSpriteRect(currPack.Width, currPack.Height, w, h, s.Pulse, s.GazeX, s.GazeY, totalBobY, s.ReducedMotion, out var dst, out var scale))
            return;

        // Volume-preserving squash & stretch + twintail shear + alert shake.
        var sy = Math.Clamp(s.SpringScaleY, 0.82f, 1.18f);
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

        // 3. Draw 1px crisp pixel-stepped neon silhouette glow around Miku!
        var outlineAlpha = (byte)(s.HoverZone != PixelHitZone.None ? 220 : isAlert ? 230 : 125 + (int)(MathF.Sin(s.Time * 3.5f) * 35));
        using (var maskPaint = new SKPaint
        {
            ColorFilter = SKColorFilter.CreateBlendMode(outlineColor.WithAlpha(outlineAlpha), SKBlendMode.SrcIn)
        })
        {
            canvas.DrawImage(currPack.SilhouetteMask, dst, new SKSamplingOptions(SKFilterMode.Nearest), maskPaint);
        }

        // 4. Draw pixel sprite (with pixel-slice glitch transition when switching stances or on E6 alert!).
        var currImg = currPack.GetExpression(s.Expression);
        if (s.TransitionProgress < 0.99f && s.PrevSprite != s.CurrSprite && PixelMikuSpriteBank.Get(s.PrevSprite) is { } prevPack)
        {
            DrawPixelWipeTransition(canvas, prevPack.GetExpression(PixelExpression.Normal), currImg, dst, s.TransitionProgress, s.Time);
        }
        else if (s.GlitchActive && !s.ReducedMotion)
        {
            DrawGlitchSlicedSprite(canvas, currImg, dst, s.Time, isAlert ? 7f : 4f);
        }
        else
        {
            canvas.DrawImage(currImg, dst, new SKSamplingOptions(SKFilterMode.Nearest));
        }

        // 5. Audit scanning holographic pixel laser sweeping across Miku!
        if (s.Pose == GuideActPose.AuditScan && s.SubState == PixelSubState.AuditScanning && !s.ReducedMotion)
        {
            var scanY = dst.Top + dst.Height * s.ScanPhase;
            using var scanGlow = new SKPaint { IsAntialias = false, Color = new SKColor(0x39, 0xC5, 0xBB, 85) };
            canvas.DrawRect(dst.Left - 8, scanY - 6, dst.Width + 16, 12, scanGlow);
            using var scanCore = new SKPaint { IsAntialias = false, Color = new SKColor(0x9A, 0xFF, 0xF8, 235) };
            canvas.DrawRect(dst.Left - 12, scanY - 1, dst.Width + 24, 3, scanCore);
        }

        // 6. Subtle interactive high-five beacon on waving hand (invites user to click hand!).
        if ((s.Pose == GuideActPose.WelcomeWave || s.HoverZone == PixelHitZone.HighFiveHand) && !s.ReducedMotion)
        {
            var hx = dst.Left + currPack.HandCenter.X * scale;
            var hy = dst.Top + currPack.HandCenter.Y * scale;
            var pulseAlpha = (byte)(s.HoverZone == PixelHitZone.HighFiveHand ? 235 : 90 + (int)(MathF.Sin(s.Time * 4.5f) * 65));
            DrawPixelCrossStar(canvas, hx, hy, s.HoverZone == PixelHitZone.HighFiveHand ? 11f : 7f,
                new SKColor(0x78, 0xFF, 0xF5, pulseAlpha));
        }

        canvas.Restore();

        // 7. Per-act floating holographic pixel props (outside face, beside shoulder/hand!).
        var propPt = new SKPoint(dst.Left + currPack.PropAnchor.X * scale, dst.Top + currPack.PropAnchor.Y * scale + MathF.Sin(s.Time * 3.1f) * 4f);
        DrawPerActHoloProp(canvas, s, propPt);

        // 8. Pixel RPG Emote Bubble above head/right temple!
        if (s.EmoteKind != EmoteKind.None)
        {
            var emotePt = new SKPoint(dst.Left + currPack.EmoteAnchor.X * scale, dst.Top + currPack.EmoteAnchor.Y * scale);
            DrawPixelEmoteBubble(canvas, emotePt, s.EmoteKind, s.EmotePop, s.Palette, s.Time, isAlert);
        }

        // 9. Concert Pixel Glowsticks cheering along bottom during InstallEncore / 3-pat combo!
        if (s.ShowGlowsticks && !s.ReducedMotion)
            DrawPixelGlowsticks(canvas, w, h, s.Time, beatHz, s.Palette);

        // 10. Pixel Particles (hearts, notes, stars, shockwave rings, confetti, petals, energy bolts).
        DrawParticles(canvas, s.Particles);

        // 11. Luminous pixel guide beam when actively guiding toward an Act-1 card.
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

            using var ring = new SKPaint
            {
                IsAntialias = false,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 3f,
                Color = s.Palette.SecondaryNeon.WithAlpha((byte)(220 * s.ReachWeight))
            };
            var r = 10f + MathF.Sin(s.Time * 8f) * 3f;
            canvas.DrawRect(target.X - r, target.Y - r, r * 2f, r * 2f, ring);
        }
    }

    private static SKColor ResolveOutlineColor(RenderSnapshot s)
    {
        if (s.SubState is PixelSubState.AuditAlert or PixelSubState.UninstallDangerWarn)
            return new SKColor(0xFF, 0x4F, 0x6D);
        if (s.Expression == PixelExpression.HappyBlush || s.SubState == PixelSubState.KeepFancyLoved)
            return new SKColor(0xFF, 0x5C, 0xAA);
        if (s.Expression == PixelExpression.Starry || s.Pose == GuideActPose.InstallEncore)
            return new SKColor(0x78, 0xFF, 0xF5);
        if (s.Pose == GuideActPose.TwilightFarewell)
            return new SKColor(0xA8, 0x7A, 0xFF);
        return s.Palette.PrimaryNeon;
    }

    private static void DrawPixelWipeTransition(SKCanvas canvas, SKImage prevImg, SKImage currImg, SKRect dst, float progress, float time)
    {
        const int bands = 14;
        var bandH = dst.Height / bands;
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
        for (var i = 0; i < bands; i++)
        {
            var bandThresh = (i + 0.5f) / bands;
            var useNew = progress >= bandThresh * 0.85f;
            var jitter = MathF.Abs(progress - bandThresh) < 0.16f ? MathF.Sin(time * 55f + i * 2.1f) * 9f : 0f;
            var clip = new SKRect(dst.Left - 14, dst.Top + i * bandH, dst.Right + 14, dst.Top + (i + 1) * bandH + 1f);
            canvas.Save();
            canvas.ClipRect(clip);
            var shifted = new SKRect(dst.Left + jitter, dst.Top, dst.Right + jitter, dst.Bottom);
            canvas.DrawImage(useNew ? currImg : prevImg, shifted, sampling);
            canvas.Restore();
        }
    }

    private static void DrawGlitchSlicedSprite(SKCanvas canvas, SKImage img, SKRect dst, float time, float amp)
    {
        const int slices = 10;
        var sliceH = dst.Height / slices;
        var sampling = new SKSamplingOptions(SKFilterMode.Nearest);
        for (var i = 0; i < slices; i++)
        {
            var wave = MathF.Sin(time * 48f + i * 1.9f);
            var dx = wave > 0.65f ? amp : wave < -0.65f ? -amp : 0f;
            var clip = new SKRect(dst.Left - 12, dst.Top + i * sliceH, dst.Right + 12, dst.Top + (i + 1) * sliceH + 1f);
            canvas.Save();
            canvas.ClipRect(clip);
            canvas.DrawImage(img, new SKRect(dst.Left + dx, dst.Top, dst.Right + dx, dst.Bottom), sampling);
            canvas.Restore();
        }
    }

    private static void DrawPerActHoloProp(SKCanvas canvas, RenderSnapshot s, SKPoint pt)
    {
        if (s.Pose is GuideActPose.WelcomeWave or GuideActPose.InstallEncore or GuideActPose.CompleteCheer or GuideActPose.TwilightFarewell)
            return;

        // Crisp 36x32 pixel-art holographic card floating beside Miku's right side.
        var px = MathF.Round(pt.X - 18f);
        var py = MathF.Round(pt.Y - 16f);
        var isAlert = s.SubState == PixelSubState.AuditAlert;
        var borderCol = isAlert ? new SKColor(0xFF, 0x4F, 0x6D) : new SKColor(0x39, 0xC5, 0xBB);
        var fillCol = isAlert ? new SKColor(0x38, 0x0C, 0x1A, 215) : new SKColor(0x0B, 0x1F, 0x36, 215);

        using var fill = new SKPaint { IsAntialias = false, Color = fillCol };
        using var stroke = new SKPaint { IsAntialias = false, Color = borderCol };
        canvas.DrawRect(px + 2, py, 32, 30, fill);
        canvas.DrawRect(px, py + 2, 36, 26, fill);
        // Pixel border edges
        canvas.DrawRect(px + 2, py, 32, 2, stroke);
        canvas.DrawRect(px + 2, py + 28, 32, 2, stroke);
        canvas.DrawRect(px, py + 2, 2, 26, stroke);
        canvas.DrawRect(px + 34, py + 2, 2, 26, stroke);

        // Draw crisp 7x7 pixel glyph inside holo card matching the act & tab!
        string[] glyph = s.Pose switch
        {
            GuideActPose.DisclaimerAttention => s.SubState == PixelSubState.DisclaimerAccepted
                ? [".......", ".....##", "....##.", "##.##..", ".###...", "..#....", "......."]
                : [".#####.", "#.....#", "#.###.#", "#.##..#", "#.###.#", "#.....#", ".#####."],
            GuideActPose.AuditScan => s.SubState switch
            {
                PixelSubState.AuditAlert => ["...#...", "..###..", "..###..", "..###..", "...#...", ".......", "...#..."],
                PixelSubState.AuditPassed => [".......", ".....##", "....##.", "##.##..", ".###...", "..#....", "......."],
                _ => ["..###..", ".#...#.", "#..#..#", "#.###.#", "#..#..#", ".#...#.", "..###.."]
            },
            GuideActPose.ConfigPoint => s.ConfigTabIndex switch
            {
                0 => ["###....", "#######", "#.....#", "#.....#", "#.....#", "#######", "......."], // Folder
                1 => ["..###..", ".#.#.#.", "#######", ".#.#.#.", "..###..", "...#...", ".#####."], // Network/AI
                2 => [".......", ".....##", "...#.##", ".#.#.##", ".#.#.##", "#######", "......."], // Perf bars
                _ => [".#####.", "#..#..#", "#.###.#", "#..#..#", ".#...#.", "..###..", "...#..."]  // Shield/Kernel
            },
            _ => []
        };

        var glyphCol = isAlert ? new SKColor(0xFF, 0x7A, 0x8F)
            : s.SubState is PixelSubState.DisclaimerAccepted or PixelSubState.AuditPassed
                ? new SKColor(0x78, 0xFF, 0xD4)
                : new SKColor(0x78, 0xFF, 0xF5);
        DrawPixelGlyph(canvas, glyph, px + 7, py + 4, cell: 3, glyphCol);
    }

    private static void DrawPixelEmoteBubble(SKCanvas canvas, SKPoint pt, EmoteKind kind, float pop, StageThemePalette p, float time, bool isAlert)
    {
        var scale = Math.Clamp(pop, 0.2f, 1.0f);
        var bob = MathF.Sin(time * 5.2f) * 3f;
        var bw = 34f;
        var bh = 28f;
        var bx = MathF.Round(pt.X - bw * 0.5f);
        var by = MathF.Round(pt.Y - bh * 0.5f + bob);

        canvas.Save();
        canvas.Translate(pt.X, pt.Y + bob);
        canvas.Scale(scale, scale);
        canvas.Translate(-pt.X, -(pt.Y + bob));

        var border = isAlert || kind == EmoteKind.Alert ? new SKColor(0xFF, 0x4F, 0x6D)
            : kind == EmoteKind.Heart ? new SKColor(0xFF, 0x5C, 0xAA)
            : p.PrimaryNeon;
        var bg = new SKColor(0x0A, 0x15, 0x29, 232);

        using var bgPaint = new SKPaint { IsAntialias = false, Color = bg };
        using var edgePaint = new SKPaint { IsAntialias = false, Color = border };

        // Crisp notched RPG pixel speech bubble + tail pointer toward Miku
        canvas.DrawRect(bx + 2, by, bw - 4, bh, bgPaint);
        canvas.DrawRect(bx, by + 2, bw, bh - 4, bgPaint);
        canvas.DrawRect(bx + 2, by, bw - 4, 2, edgePaint);
        canvas.DrawRect(bx + 2, by + bh - 2, bw - 4, 2, edgePaint);
        canvas.DrawRect(bx, by + 2, 2, bh - 4, edgePaint);
        canvas.DrawRect(bx + bw - 2, by + 2, 2, bh - 4, edgePaint);
        // Little bottom-left pixel tail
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
            EmoteKind.DoubleNote => ["..#####", "..#...#", "..#...#", "##..##.", "##..##.", ".......", "......."],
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

    private static void DrawPixelGlowsticks(SKCanvas canvas, float w, float h, float time, float beatHz, StageThemePalette p)
    {
        const int count = 8;
        using var paint = new SKPaint { IsAntialias = false };
        for (var i = 0; i < count; i++)
        {
            var bx = 34f + i * ((w - 68f) / (count - 1));
            var by = h - 38f;
            var angle = MathF.Sin(time * beatHz * MathF.PI + i * 0.55f) * 26f;
            var col = (i % 3) switch
            {
                0 => p.PrimaryNeon,
                1 => p.SecondaryNeon,
                _ => new SKColor(0x78, 0xFF, 0xF5)
            };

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
                    DrawPixelGlyph(canvas,
                        [".#.#.", "#####", "#####", ".###.", "..#.."],
                        MathF.Round(p.X - 5), MathF.Round(p.Y - 5), cell: 2, col);
                    break;

                case ParticleKind.Note:
                    DrawPixelGlyph(canvas,
                        ["..###", "..#..", "..#..", "###..", "###.."],
                        MathF.Round(p.X - 5), MathF.Round(p.Y - 5), cell: 2, col);
                    break;

                case ParticleKind.Star:
                    DrawPixelCrossStar(canvas, p.X, p.Y, 5f + life * 3f, col);
                    break;

                case ParticleKind.Ring:
                    var r = p.Size + (1f - life) * 42f;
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
                    var cw = p.Kind == ParticleKind.Petal ? 6f : 5f;
                    var ch = p.Kind == ParticleKind.Petal ? 4f : 5f;
                    canvas.DrawRect(MathF.Round(p.X), MathF.Round(p.Y), cw, ch, paint);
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
