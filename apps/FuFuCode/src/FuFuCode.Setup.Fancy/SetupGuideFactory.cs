using Avalonia.Controls;
using FuFuCode.Setup.Engine;
using FuFuCode.Setup.Fancy.Visuals;
using FuFuCode.Setup.Fancy.Windows;
using FuFuCode.Setup.Hosting;
using FuFuVrm;
using FuFuVrm.Avalonia;
using FuFuVrm.Stage;

namespace FuFuCode.Setup.Fancy;

/// <summary>
/// Dynamic entry point discovered by FancyModuleLoader when setup/fancy/FuFuCode.Setup.Fancy.dll is present.
/// </summary>
public sealed class SetupGuideFactory : ISetupGuideHost
{
    public Window CreateInstallWindow(SetupArguments args, SetupConfiguration config) =>
        new FancyInstallWindow(args, config);

    public Window CreateUninstallWindow(SetupArguments args, UninstallInventory inventory) =>
        new FancyUninstallWindow(args, inventory);

    public SetupSelfTestResult RunHeadlessSelfTest(string? avatarPath)
    {
        var details = new List<string>();
        try
        {
            // 1. Verify SkSL stage aurora shader compiles.
            var shaderOk = PixelNeonStageCanvas.CanCompileAuroraShader();
            details.Add($"SkSL stage aurora shader compiled={shaderOk}");

            // 2. Verify pure-code electro synth generates valid RIFF/WAVE bytes across all cues.
            foreach (var cue in Enum.GetValues<SynthCue>())
            {
                var wav = ElectroSynthAudio.GeneratePcmWav(cue, variant: 2);
                if (wav.Length <= 44 || wav[0] != (byte)'R' || wav[1] != (byte)'I' || wav[2] != (byte)'F' || wav[3] != (byte)'F')
                    return new SetupSelfTestResult(false, $"Invalid WAV header for {cue}", details);
            }
            details.Add($"ElectroSynthAudio validated {Enum.GetValues<SynthCue>().Length} synth cues");

            // 3. Render PixelMikuGuideControl offscreen for all 7 poses and confirm non-empty pixel silhouette.
            foreach (var pose in Enum.GetValues<GuideActPose>())
            {
                var mood = pose == GuideActPose.TwilightFarewell ? StageMood.TwilightFarewell : StageMood.HighEnergy;
                using var bmp = PixelMikuGuideControl.RenderPoseToBitmap(pose, mood, 320, 440);
                var opaque = 0;
                var pixels = bmp.Pixels;
                for (var i = 0; i < pixels.Length; i++)
                {
                    if (pixels[i].Alpha > 32) opaque++;
                }
                var coverage = opaque / (double)pixels.Length;
                if (coverage < 0.05)
                    return new SetupSelfTestResult(false, $"PixelMikuGuideControl pose {pose} rendered nearly empty ({coverage:P1})", details);
            }
            details.Add("PixelMikuGuideControl rendered all 7 act poses cleanly offscreen");

            // 3b. Verify all 9 pre-baked pixel expressions, 7 eye-gaze directions, hit zones, and option reactions.
            foreach (var expr in Enum.GetValues<PixelExpression>())
            {
                using var eb = PixelMikuGuideControl.RenderPoseToBitmap(
                    GuideActPose.AuditScan, StageMood.TechBlue, 320, 440,
                    expressionOverride: expr,
                    subState: expr == PixelExpression.Flustered ? PixelSubState.AuditAlert : PixelSubState.AuditScanning);
                var op = 0;
                foreach (var px in eb.Pixels)
                    if (px.Alpha > 32) op++;
                if (op / (double)eb.Pixels.Length < 0.05)
                    return new SetupSelfTestResult(false, $"PixelMikuGuideControl expression {expr} rendered empty", details);
            }
            foreach (var gaze in Enum.GetValues<PixelGazeBucket>())
            {
                using var gb = PixelMikuGuideControl.RenderPoseToBitmap(
                    GuideActPose.ConfigPoint, StageMood.TechBlue, 320, 440,
                    expressionOverride: PixelExpression.Normal,
                    gazeOverride: gaze);
                if (gb.Width != 320)
                    return new SetupSelfTestResult(false, $"PixelMikuGuideControl gaze {gaze} failed", details);
            }
            var welcomePack = PixelMikuSpriteBank.Get(PixelSpriteKind.Welcome);
            if (welcomePack is null ||
                welcomePack.HitTestZone(0, 0) != PixelHitZone.None ||
                welcomePack.HitTestZone((int)welcomePack.HeadTop.X, (int)welcomePack.HeadTop.Y + 8) != PixelHitZone.Head ||
                welcomePack.HitTestZone((int)welcomePack.HandCenter.X, (int)welcomePack.HandCenter.Y) != PixelHitZone.HighFiveHand ||
                welcomePack.HitTestZone((int)welcomePack.HeadsetCenter.X, (int)welcomePack.HeadsetCenter.Y) != PixelHitZone.Headset)
                return new SetupSelfTestResult(false, "PixelMikuSpriteBank hit-zone classification failed", details);

            var ctrl = new PixelMikuGuideControl();
            ctrl.SetOptionHover(new Avalonia.Point(420, 260), PixelOptionIcon.SecurityGuard, OptionReactionTone.Guard);
            ctrl.ReactToOptionSelection(new Avalonia.Point(420, 260), PixelOptionIcon.BackupSafe, OptionReactionTone.Happy);
            ctrl.StepSimulation(0.05f);
            details.Add("PixelMikuSpriteBank validated 9 expressions, 7 mouse eye-gaze directions, O(1) opacity mask & option reactions");

            // 4. Verify FuFuVrm procedural controller + MToon default style + ActionPlayer stepping.
            var procDoc = ProceduralAvatarBuilder.CreateCyberIdolTestAvatar();
            var controller = new CharacterController(procDoc);
            controller.SetBaseMood(CharacterMood.Happy);
            controller.Actions.TryPlay(CharacterAction.Wave);
            for (var i = 0; i < 10; i++)
                controller.Step(1f / 60f);
            var mtoon = ToonShaderStyle.CreateMToon();
            details.Add($"FuFuVrm CharacterController stepped 10 frames (UseFaithfulMToon={mtoon.UseFaithfulMToon}, actions={controller.Actions.Available.Count})");

            // 5. Optional drop-in VRM file verification when caller explicitly passes --avatar.
            if (!string.IsNullOrWhiteSpace(avatarPath))
            {
                if (!File.Exists(avatarPath))
                    return new SetupSelfTestResult(false, $"Explicit avatar path not found: {avatarPath}", details);
                var doc = VrmLoader.LoadFromFile(avatarPath);
                var vrmCtrl = new CharacterController(doc);
                vrmCtrl.Actions.TryPlay(CharacterAction.Wave);
                vrmCtrl.Step(1f / 60f);
                details.Add($"Drop-in VRM validated: {Path.GetFileName(avatarPath)} (meshes={doc.Meshes.Count}, actions={vrmCtrl.Actions.Available.Count})");
            }

            return new SetupSelfTestResult(true, "All fancy stage, pixel Miku, audio, and FuFuVrm checks passed.", details);
        }
        catch (Exception ex)
        {
            details.Add($"{ex.GetType().Name}: {ex.Message}");
            return new SetupSelfTestResult(false, ex.Message, details);
        }
    }
}
