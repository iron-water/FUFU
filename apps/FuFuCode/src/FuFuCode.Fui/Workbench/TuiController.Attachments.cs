using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using FuFuCode.Core.Security;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private static string AttachmentDisplayName(FileAttachment file)
    {
        var trimmed = file.Path.TrimEnd('/', '\\');
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrEmpty(name) ? file.Path : name;
    }

    private bool TryAttachChip(FileAttachment rawFile, bool appendTrailingSpace, out string displayName)
    {
        displayName = AttachmentDisplayName(rawFile);
        var existingIdx = _attachments.FindIndex(x =>
            SamePath(x.Path, rawFile.Path) && string.Equals(x.Selector, rawFile.Selector, StringComparison.Ordinal));
        if (existingIdx >= 0 && !string.IsNullOrEmpty(_attachments[existingIdx].AtomToken))
            _composer.RemoveAtomToken(_attachments[existingIdx].AtomToken);
        var kind = Composer.AtomKindFor(rawFile);
        // 芯片视觉文本保持简短的 displayName，但发给模型的 expansion 必须保留完整 rawFile.Path（含外部目录父路径或项目子目录），
        // 避免外部路径（如 C:\Great-notes\Design\Kubai）退化成孤立末段名 "Kubai"。
        var expansion = kind == ComposerAtomKind.Image ? "" : rawFile.Path + (rawFile.Selector ?? "");
        var atom = _composer.InsertAttachmentAtom(kind, displayName, rawFile.Path, expansion,
            detailLabel: rawFile.SummaryBadge, selector: rawFile.Selector, formatBadge: rawFile.FormatLabel,
            contentHash: Convert.ToHexString(rawFile.Digest).ToLowerInvariant(),
            appendTrailingSpace: appendTrailingSpace);
        var stored = rawFile with { AtomToken = atom.Token };
        if (existingIdx >= 0) _attachments[existingIdx] = stored;
        else _attachments.Add(stored);
        return true;
    }

    private void SyncComposerAtomsWithAttachments()
    {
        if (_composer.Atoms.Count == 0 && _detachedAtomFiles.Count == 0 && !_attachments.Any(a => a.AtomToken is not null))
            return;
        for (var i = _attachments.Count - 1; i >= 0; i--)
        {
            var att = _attachments[i];
            if (att.AtomToken is { Length: > 0 } token && !_composer.Atoms.ContainsKey(token))
            {
                _detachedAtomFiles[token] = att;
                _attachments.RemoveAt(i);
            }
        }
        foreach (var atom in _composer.Atoms.Values)
        {
            if (_detachedAtomFiles.Remove(atom.Token, out var restored) &&
                !_attachments.Any(a => SamePath(a.Path, restored.Path)))
            {
                _attachments.Add(restored);
            }
        }
    }

    private void DetachAttachment(FileAttachment file)
    {
        _attachments.Remove(file);
        if (file.AtomToken is { Length: > 0 } token)
        {
            _detachedAtomFiles.Remove(token);
            _composer.RemoveAtomToken(token);
        }
    }

    private void ClearAllAttachments()
    {
        for (var i = _attachments.Count - 1; i >= 0; i--)
            DetachAttachment(_attachments[i]);
        _detachedAtomFiles.Clear();
    }

    private void HandleAttachmentMouseAction(string? action)
    {
        if (action is { Length: > 0 })
        {
            if (action.StartsWith("paste-detach:", StringComparison.Ordinal))
            {
                var token = action["paste-detach:".Length..];
                if (_composer.RemoveAtomToken(token))
                {
                    if (_lastFoldedPasteToken == token) _lastFoldedPasteToken = null;
                    if (_pendingLargePasteToken == token) _pendingLargePasteToken = null;
                    _status = "已移除粘贴片段";
                    Dirty = true;
                }
                return;
            }
            if (action.StartsWith("paste-preview:", StringComparison.Ordinal))
            {
                var token = action["paste-preview:".Length..];
                if (_composer.Atoms.TryGetValue(token, out var pasteAtom) && pasteAtom.Kind == ComposerAtomKind.Paste)
                {
                    _pendingLargePasteToken = token;
                    var fmt = pasteAtom.FormatBadge is { Length: > 0 } b && b != "文本" ? $" · {b}" : "";
                    OpenPicker("large-paste", $"粘贴片段 #{pasteAtom.Id} ({pasteAtom.LineCount} 行{fmt})",
                    [
                        new("expand", "在输入框中原地展开正文", "将折叠卡片还原为完整可编辑多行文本"),
                        new("artifact", "保存为粘贴文件并附加", "保存到会话隔离目录并作为独立上下文文件发送"),
                        new("wrap", "显式包裹 <attachment> 标签", "提交时强制以 <attachment> 块发送"),
                        new("inline", "保持隔离折叠卡片（默认）", "混合/大粘贴提交时自动隔离为 <pasted_content>")
                    ], options: new(PreserveOrder: true, Detail: choice => choice.Detail));
                    Dirty = true;
                }
                return;
            }
            if (action.StartsWith("detach:", StringComparison.Ordinal) &&
                int.TryParse(action.AsSpan(7), out var removeIdx) &&
                removeIdx >= 0 && removeIdx < _attachments.Count)
            {
                var target = _attachments[removeIdx];
                DetachAttachment(target);
                _status = $"已移除 {Path.GetFileName(target.Path)}";
                Dirty = true;
                return;
            }
            if (action.StartsWith("preview:", StringComparison.Ordinal) &&
                int.TryParse(action.AsSpan(8), out var previewIdx) &&
                previewIdx >= 0 && previewIdx < _attachments.Count)
            {
                var file = _attachments[previewIdx];
                if (file.MimeType is not null && file.ImageBytes is not null)
                {
                    var desc = file.ImageWidth > 0 ? $" · {file.ImageWidth}×{file.ImageHeight} · {file.FormatLabel ?? file.MimeType}" : "";
                    Info($"{file.Path}{desc}",
                        [new TuiImage(file.Path, file.MimeType, file.ImageBytes, MaxRows: 14)],
                        DraftImagePreviewSourcePrefix + file.Path);
                }
                else
                {
                    Info($"{file.Path}\n{file.Text}");
                }
                return;
            }
        }
        if (_job is null)
            TriggerUiAction(_attachments.Count > 0 ? "detach" : "attach");
    }

    private void AttachSmartPasteSegments(SmartPasteAnalysis analysis)
    {
        if (_job is { Id: "attach-paste" })
        {
            _pendingPastes.Enqueue(() => AttachSmartPasteSegments(analysis));
            Dirty = true;
            return;
        }
        var files = Files();
        var segments = analysis.Segments;
        var isPureEntities = segments.All(s => s.Kind != PasteSegmentKind.Text || string.IsNullOrWhiteSpace(s.RawText));
        Begin("attach-paste", async ct =>
        {
            var resolved = new List<ResolvedPasteItem>(segments.Count);
            for (var i = 0; i < segments.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var seg = segments[i];
                if (seg.Kind == PasteSegmentKind.Text)
                {
                    if (!isPureEntities)
                        resolved.Add(new(LiteralText: seg.RawText));
                    continue;
                }
                var nextIsWs = i + 1 < segments.Count && segments[i + 1].Kind == PasteSegmentKind.Text &&
                               segments[i + 1].RawText.Length > 0 && char.IsWhiteSpace(segments[i + 1].RawText[0]);
                var appendSpace = isPureEntities || !nextIsWs;
                try
                {
                    FileAttachment att;
                    if (seg.Kind == PasteSegmentKind.DataImage)
                    {
                        att = ProjectFiles.CreateDataUriImageAttachment(seg.DataMimeType!, seg.Base64Data!);
                    }
                    else
                    {
                        var full = seg.ResolvedPath!;
                        if (files.TryGetProjectRelativePath(full, out var relPath))
                            att = await files.ReadAttachmentAsync(relPath, ct, seg.LineSelector, seg.PageSelector);
                        else
                            att = await files.ReadExternalAttachmentAsync(full, ct, seg.LineSelector, seg.PageSelector);
                    }
                    var fallbackLiteral = isPureEntities && segments.Count > 1 && appendSpace && i + 1 < segments.Count
                        ? seg.RawText + " "
                        : seg.RawText;
                    resolved.Add(new(LiteralText: fallbackLiteral, Attachment: att, AppendTrailingSpace: appendSpace));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
                {
                    // Preserve raw text inline when an individual entity is denied or unreadable instead of aborting or losing the pasted text.
                    // For opportunistic mixed-prose path guesses, keep quiet inline text instead of spamming red errors.
                    var fallbackRaw = isPureEntities && segments.Count > 1 && appendSpace && i + 1 < segments.Count
                        ? seg.RawText + " "
                        : seg.RawText;
                    resolved.Add(new(LiteralText: fallbackRaw, Warning: isPureEntities ? ex.Message : null));
                }
            }
            return new Result(
                ResolvedPaste: resolved,
                PasteFallbackText: isPureEntities ? null : analysis.SanitizedText,
                PasteFormatBadge: analysis.FormatBadge,
                StrippedInvisibleCount: analysis.StrippedInvisibleCount);
        }, cancellable: true);
    }

    private void AttachPastedFilePaths(IReadOnlyList<string> paths)
    {
        if (_job is { Id: "attach-paste" })
        {
            _pendingPastes.Enqueue(() => AttachPastedFilePaths(paths));
            Dirty = true;
            return;
        }
        var files = Files();
        Begin("attach-paste", async ct =>
        {
            var loaded = new List<FileAttachment>(paths.Count);
            foreach (var full in paths)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    FileAttachment item = files.TryGetProjectRelativePath(full, out var relPath)
                        ? await files.ReadAttachmentAsync(relPath, ct)
                        : await files.ReadExternalAttachmentAsync(full, ct);
                    loaded.Add(item);
                }
                catch (Exception ex) when (paths.Count == 1 && (ex is FileNotFoundException or IOException or InvalidDataException) &&
                                           _clipboard.HasImage())
                {
                    // If a screenshot/clipboard manager's temp file vanished or failed to decode while
                    // an in-memory clipboard image is present (PixPin / CopyQ), fall back seamlessly to it.
                    loaded.Add(await files.ReadClipboardImageAsync(ct));
                }
            }
            return new Result(Files: loaded);
        }, cancellable: true);
    }

    private static string StripQuotes(string value)
    {
        var s = value.Trim();
        return s.Length >= 2 &&
               ((s[0] == '"' && s[^1] == '"') ||
                (s[0] == '\'' && s[^1] == '\'') ||
                (s[0] == '<' && s[^1] == '>') ||
                (s[0] == '\u201c' && s[^1] == '\u201d') ||
                (s[0] == '\u2018' && s[^1] == '\u2019'))
            ? s[1..^1].Trim()
            : s;
    }

    private void ApplyLargePasteChoice(string mode)
    {
        var pasteToken = _pendingLargePasteToken;
        _pendingLargePasteToken = null;
        if (pasteToken is null || !_composer.Atoms.TryGetValue(pasteToken, out var atom)) return;
        switch (mode)
        {
            case "wrap":
                _composer.SetAtomExpansion(pasteToken,
                    $"<attachment name=\"paste-{atom.Id}.txt\" lines=\"{atom.LineCount}\">\n{atom.Expansion}\n</attachment>");
                _status = $"已将 {pasteToken} 设为 <attachment> 块";
                break;
            case "artifact":
                AttachLargePasteArtifact(atom, pasteToken);
                break;
            case "expand":
                _composer.ExpandAtomInDraft(pasteToken);
                _status = $"已展开 {atom.LineCount} 行内容";
                break;
            default:
                _status = $"已保留行内片段 {pasteToken}";
                break;
        }
        Dirty = true;
    }

    private void AttachLargePasteArtifact(ComposerAtom atom, string pasteToken)
    {
        var utf8 = Encoding.UTF8.GetBytes(atom.Expansion);
        if (utf8.Length > ProjectFiles.MaxTotalWireBytes)
        {
            Error($"粘贴内容超过单条消息传输上限 ({ProjectFiles.MaxTotalWireBytes / 1024 / 1024} MiB)。");
            return;
        }
        var name = $"paste-{atom.Id}.txt";
        var displayPath = name;
        if (!string.IsNullOrWhiteSpace(_dataRoot))
        {
            try
            {
                var folder = Path.Combine(_dataRoot, "fui", "pastes", SanitizePathSegment(_active.Id));
                Directory.CreateDirectory(folder);
                var fullPath = Path.Combine(folder, $"paste-{atom.Id}-{Guid.NewGuid():N}.txt");
                File.WriteAllBytes(fullPath, utf8);
                displayPath = Path.Combine("pastes", $"paste-{atom.Id}.txt");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        _attachments.Add(new(displayPath, atom.Expansion, SHA256.HashData(utf8),
            Source: FileAttachmentSource.External, ByteCount: utf8.Length));
        var idx = _composer.Text.IndexOf(pasteToken, StringComparison.Ordinal);
        if (idx >= 0) _composer.ReplaceRange(idx, idx + pasteToken.Length, "");
        Info($"已将大粘贴保存并附加为 {displayPath}（{atom.LineCount} 行）");
    }

    private static string SanitizePathSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        return chars.Length == 0 ? "session" : new string(chars);
    }
}
