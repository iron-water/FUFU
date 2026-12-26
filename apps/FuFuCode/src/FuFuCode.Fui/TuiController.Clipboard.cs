using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using FuFuCode.App.Abstractions;
using FuFuCode.Core.Hosting;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private void CopyComposerSelection()
    {
        var selected = _composer.SelectedText;
        var result = _clipboard.CopyText(selected);
        if (result.Success) _status = $"已复制 {selected.EnumerateRunes().Count()} 字符";
        else Error("复制选区失败：" + (result.Error ?? "未知原因"));
        Dirty = true;
    }

    private void CutComposerSelection()
    {
        var selected = _composer.SelectedText;
        var copied = _clipboard.CopyText(selected);
        if (!copied.Success)
        {
            Error("剪切选区失败：" + (copied.Error ?? "未知原因"));
            return;
        }
        PrepareComposerMutation();
        _composer.CutSelection();
        SyncComposerAtomsWithAttachments();
        CloseCompletion();
        _status = $"已剪切 {selected.EnumerateRunes().Count()} 字符";
        Dirty = true;
    }

    private bool PasteClipboardText()
    {
        if (!_clipboard.TryReadText(out var text, out _)) return false;
        return PasteText(text);
    }

    internal bool HandleEmptyBracketedPaste()
    {
        if (_approvals.Count != 0 || _keyCaptureAction is not null || _picker is not null ||
            _dialog is not null || _providerSetup is not null || _inlineEdit is not null)
            return false;
        if (_clipboard.ReadDropEntries(1) is { Length: > 0 } || _clipboard.HasImage())
        {
            HandleSmartClipboardPaste();
            return true;
        }
        return false;
    }

    private void HandleSmartClipboardPaste()
    {
        // Priority 1: Explorer/Finder CF_HDROP entries (supports BOTH files and folders, unlimited count!).
        if (_job is null && _providerSetup is null && _inlineEdit is null && _dialog is null &&
            _clipboard.ReadDropEntries() is { Length: > 0 } dropEntries)
        {
            AttachPastedFilePaths(dropEntries);
            return;
        }

        // Priority 2: Rich HTML clipboard (CF_HTML) with inline data:image/* or semantic tables/headings/lists/links.
        // Plain IDE syntax-highlighted code snippets have ShouldPreferOverPlainText == false so CF_UNICODETEXT wins.
        if (_dialog is null && _providerSetup is null && _inlineEdit is null &&
            _clipboard.TryReadHtml(out var clipHtml))
        {
            var converted = SmartPasteRouter.ConvertHtmlClipboard(clipHtml);
            if (converted.ShouldPreferOverPlainText && PasteText(converted.Markdown))
            {
                if (converted.InlineImageCount > 0)
                    _status = $"已从富文本剪贴板转换 Markdown（含 {converted.InlineImageCount} 张内嵌图片）";
                return;
            }
        }

        var hasText = _clipboard.TryReadText(out var clipText, out _);

        // Priority 3: Native clipboard bitmap (PNG / DIBV5 / DIB) when there is no text or only a trivial
        // image URL/filename companion (so copying an image from a browser/chat app isn't shadowed by text).
        if (_dialog is null && _providerSetup is null && _inlineEdit is null &&
            _clipboard.HasImage() && (!hasText || SmartPasteRouter.IsTrivialImageTextCompanion(clipText)))
        {
            PasteClipboardImage(insertChip: true);
            return;
        }

        // Priority 4: Plain text routed through SmartPasteRouter (in-place path/dir/slice/data-URI extraction).
        if (hasText && PasteText(clipText)) return;

        // Fallback: check clipboard image directly (covers ClipboardImage.OverrideForTests in unit tests).
        PasteClipboardImage(insertChip: true);
    }

    internal bool PasteText(string rawText)
    {
        var clean = TerminalText.Clean(rawText, 0, out _, expandTabs: false);
        if (clean.Length == 0) return false;
        if (_approvals.Count != 0 || _keyCaptureAction is not null) return false;
        if (_dialog is { } activeDialog)
        {
            var sanitizedDialog = SmartPasteRouter.StripInvisibleSpoofing(clean, out _);
            var pasted = activeDialog.PasteText(sanitizedDialog);
            if (pasted) Dirty = true;
            return pasted;
        }
        if (_picker is { } picker)
        {
            var sanitizedPicker = SmartPasteRouter.StripInvisibleSpoofing(clean, out _);
            foreach (var ch in sanitizedPicker) picker.Edit(new(ch, (ConsoleKey)0, false, false, false), 5);
            Dirty = true;
            return true;
        }

        var analysis = SmartPasteRouter.AnalyzePaste(clean, _active.Project);
        if ((_job is null || _job.Id == "attach-paste") && _providerSetup is null && _inlineEdit is null && analysis.HasEntities)
        {
            _lastFoldedPasteToken = null;
            AttachSmartPasteSegments(analysis);
            return true;
        }

        var sanitized = analysis.SanitizedText;
        if (sanitized.Length == 0) return false;

        // Repeat-paste toggle (Claude Code pattern): pasting the exact same folded block again
        // expands the chip in place for direct editing instead of duplicating or popping up a modal.
        if (_lastFoldedPasteToken is { Length: > 0 } lastToken &&
            _composer.Atoms.TryGetValue(lastToken, out var prevAtom) &&
            prevAtom.Kind == ComposerAtomKind.Paste &&
            string.Equals(prevAtom.Expansion, sanitized, StringComparison.Ordinal))
        {
            PrepareComposerMutation();
            _composer.ExpandAtomInDraft(lastToken);
            _lastFoldedPasteToken = null;
            _pendingLargePasteToken = null;
            SyncComposerAtomsWithAttachments();
            CloseCompletion();
            _status = $"已展开粘贴 ({prevAtom.LineCount} 行) · Ctrl+Z 可重新折叠";
            Dirty = true;
            return true;
        }

        PrepareComposerMutation();
        _composer.InsertPastedText(sanitized, out var foldedAtom, _pasteCache, analysis.FormatBadge);
        SyncComposerAtomsWithAttachments();
        CloseCompletion();
        var stripNotice = analysis.StrippedInvisibleCount > 0 ? $" · 已清洗 {analysis.StrippedInvisibleCount} 个隐形字符" : "";
        if (foldedAtom is not null)
        {
            _lastFoldedPasteToken = foldedAtom.Token;
            _pendingLargePasteToken = foldedAtom.Token;
            var fmt = foldedAtom.FormatBadge is { Length: > 0 } b && b != "文本" ? $" · {b}" : "";
            _status = $"已折叠粘贴 ({foldedAtom.LineCount} 行{fmt}) · 再次 Ctrl+V 展开{stripNotice}";
        }
        else
        {
            _lastFoldedPasteToken = null;
            if (analysis.StrippedInvisibleCount > 0)
                _status = $"已清洗 {analysis.StrippedInvisibleCount} 个隐形字符";
            RefreshCompletionAfterEdit();
        }
        Dirty = true;
        return true;
    }

    private void CopyTranscriptSelection(FuiTranscriptSelection selection)
    {
        var text = TranscriptSelectionHelper.ExtractText(_lastFrame, selection);
        if (string.IsNullOrEmpty(text)) return;
        var result = _clipboard.CopyText(text);
        _osc52Copy?.Invoke(text);
        if (result.Success)
            _status = $"已复制 {text.EnumerateRunes().Count()} 字符";
        else if (_osc52Copy is not null)
            _status = $"已通过终端复制 {text.EnumerateRunes().Count()} 字符";
        else
            Error("复制失败：" + (result.Error ?? "未知原因"));
        Dirty = true;
    }

    private void PasteClipboardImage(bool insertChip = false)
    {
        Begin("paste-image", async ct =>
        {
            var clip = await Files().ReadClipboardImageAsync(ct);
            return insertChip ? new Result(Files: [clip]) : new Result(File: clip);
        }, cancellable: true);
    }
}
