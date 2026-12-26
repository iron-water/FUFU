using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using FuFuCode.App.Abstractions;
using FuFuCode.App.Integration;
using FuFuCode.App.ViewModels;
using FuFuCode.App.Views;
using SkiaSharp;

namespace FuFuCode.App.Tests;

internal static class ChatAttachmentsSelfTest
{
    private sealed class CapturingSteer : IPromptSteering
    {
        public bool CanSteer => true;
        public bool ThrowOnSteer { get; set; }
        public List<(string Text, IReadOnlyList<ChatImage>? Images)> Calls { get; } = [];

        public Task SteerAsync(string text, CancellationToken cancellationToken = default) =>
            SteerAsync(text, null, cancellationToken);

        public Task SteerAsync(string text, IReadOnlyList<ChatImage>? images, CancellationToken cancellationToken = default)
        {
            if (ThrowOnSteer) throw new InvalidOperationException("steer rejected");
            Calls.Add((text, images));
            return Task.CompletedTask;
        }
    }

    internal static void Run(Action<string> pass, Action<string> fail)
    {
        void Check(bool ok, string message) { if (ok) pass("Chat attachments: " + message); else fail("Chat attachments: " + message); }
        var session = new ScriptedChatSession();
        var input = new InputViewModel(session) { DraftText = "先看[▧ 附件 01]再比较" };
        const string context = "图片：C:\\images\\a&b.png\n正文含 </attachment> 和 </attached_files>，之后仍有内容";
        input.AddAttachment(new AttachedFile("C:\\images\\a&b.png", context), insertReference: false);
        var text = input.ComposePrompt();
        Check(AttachmentPresentation.Parse(text).Files.Single().Context == context,
            "ComposePrompt roundtrip preserves embedded closing tags and all file prose");
        var entry = new UserMessageViewModel { Text = text };
        Check(entry.Text == text && entry.DisplayText == "先看[▧ 附件 01]再比较" && entry.DisplayAttachments.Single().Path == "C:\\images\\a&b.png",
            "display strips the attachment envelope while preserving the complete submission and inline position");
        input.RemoveAttachmentCommand.Execute(input.Attachments.Single());
        Check(input.DraftText == "先看[▧ 附件 01]再比较", "removing a file never rewrites user-authored prose");
        input.AddAttachment(new AttachedFile("C:\\images\\next.pdf", "next"), insertReference: false);
        Check(input.Attachments.Single().ReferenceNumber == 2, "removed attachment numbers are not reused for another file");
        Check(AttachmentPresentation.Parse("解释 <attached_files> 的用法").Body == "解释 <attached_files> 的用法",
            "ordinary prose containing the tag is preserved");
        var files = Enumerable.Range(1, 5).Select(number => new AttachedFile($"C:\\missing\\{number}.pdf", "fixture")).ToArray();
        var wallet = new AttachmentWallet { Files = files };
        wallet.Measure(new Size(360, 600)); wallet.Arrange(new Rect(0, 0, 360, wallet.DesiredSize.Height));
        var row = wallet.Children.OfType<Grid>().Single();
        Check(row.Children.Count == 3 && row.Children.All(card => Math.Abs(card.Bounds.Width - row.Children[0].Bounds.Width) < 0.1),
            "collapsed wallet shows three equal cards");
        wallet.Children.OfType<Button>().Single().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Check(wallet.Children.OfType<Grid>().Sum(grid => grid.Children.Count) == 5,
            "wallet edge expands every attachment into rows below");

        // Busy-turn queueing & steering with image/file attachments must NOT be blocked by artificial UI restrictions!
        var steer = new CapturingSteer();
        var busySession = new ScriptedChatSession { Activity = SessionActivity.Running };
        var busyInput = new InputViewModel(busySession) { Steering = steer, DraftText = "看这张图" };
        var imgAtt = new AttachedFile("C:\\images\\shot.png", "图片：C:\\images\\shot.png", new ChatImage("iVBORw0KGgo=", "image/png"));
        busyInput.AddAttachment(imgAtt, insertReference: false);
        Check(busyInput.CanSend, "InputViewModel.CanSend allows queueing with image attachments while turn is active");
        Check(busyInput.CanSteer, "InputViewModel.CanSteer allows steering with file/image attachments");
        TestUiHost.PumpTask(busyInput.SteerCommand.ExecuteAsync(null));
        Check(steer.Calls.Count == 1 && steer.Calls[0].Images is { Count: 1 } &&
              steer.Calls[0].Images![0].Data == "iVBORw0KGgo=" && busyInput.Attachments.Count == 0,
            "SteerCommand delivers attached image + text via IPromptSteering and clears attachments");

        // Failed steer restores draft + attachments faithfully.
        steer.ThrowOnSteer = true;
        busyInput.DraftText = "失败回填";
        busyInput.AddAttachment(imgAtt, insertReference: false);
        TestUiHost.PumpTask(busyInput.SteerCommand.ExecuteAsync(null));
        Check(busyInput.DraftText == "失败回填" && busyInput.Attachments.Count == 1,
            "failed steer restores both draft text and attachments");

        // MessageReferenceExtractor no longer drops >12 links or >24 files.
        var manyLinks = string.Join('\n', Enumerable.Range(1, 18).Select(i => $"[doc-{i}](https://example.com/p/{i})"));
        var manyFiles = string.Join('\n', Enumerable.Range(1, 32).Select(i => $"src/mod{i}/file{i}.cs"));
        var extractedLinks = new List<MessageLinkViewModel>();
        var extractedFiles = new List<MessageFileViewModel>();
        MessageReferenceExtractor.Extract(manyLinks + "\n" + manyFiles, extractedLinks, extractedFiles);
        Check(extractedLinks.Count == 18 && extractedFiles.Count == 32,
            $"MessageReferenceExtractor preserves all 18 links and 32 files without 12/24 truncation (got {extractedLinks.Count}/{extractedFiles.Count})");

        var dirTemp = System.IO.Directory.CreateTempSubdirectory("app-dir-attach");
        try
        {
            System.IO.File.WriteAllText(System.IO.Path.Combine(dirTemp.FullName, "hello.txt"), "hi");
            var loadedDir = AttachedFile.LoadAsync(dirTemp.FullName + System.IO.Path.DirectorySeparatorChar).GetAwaiter().GetResult();
            Check(loadedDir.IsDirectory && loadedDir.Path == dirTemp.FullName &&
                  loadedDir.Name == dirTemp.Name &&
                  loadedDir.Context.Contains("hello.txt", StringComparison.Ordinal),
                "AttachedFile.LoadAsync handles directories cleanly without FileNotFoundException");

            // AttachedFile.LoadAsync uses shared ModelImage pipeline (scales large PNG cleanly).
            var bigPngPath = System.IO.Path.Combine(dirTemp.FullName, "large.png");
            using (var bmp = new SKBitmap(new SKImageInfo(3000, 3000, SKColorType.Bgra8888, SKAlphaType.Premul)))
            {
                bmp.Erase(new SKColor(40, 80, 120, 255));
                using var skImg = SKImage.FromBitmap(bmp);
                using var encoded = skImg.Encode(SKEncodedImageFormat.Png, 100);
                System.IO.File.WriteAllBytes(bigPngPath, encoded.ToArray());
            }
            var loadedBigImg = TestUiHost.PumpTask(AttachedFile.LoadAsync(bigPngPath));
            Check(loadedBigImg.Image is not null && loadedBigImg.ByteCount is > 0 and <= 4 * 1024 * 1024,
                "AttachedFile.LoadAsync normalizes oversized image through ModelImage pipeline");

            Check(FuFuCode.Core.AppDataLayout.IsUnderDirectory(
                    System.IO.Path.Combine(System.IO.Path.GetPathRoot(dirTemp.FullName)!, "probe.txt"),
                    System.IO.Path.GetPathRoot(dirTemp.FullName)!),
                "AppDataLayout.IsUnderDirectory handles drive roots without double separators");
        }
        finally
        {
            dirTemp.Delete(true);
        }
    }
}
