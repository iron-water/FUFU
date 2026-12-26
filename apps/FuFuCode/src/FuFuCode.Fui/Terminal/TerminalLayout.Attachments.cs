using System.Diagnostics;
using System.Globalization;
using System.Text;
using FuFuCode.App.Abstractions;
using FuFuCode.Core;
using SkiaSharp;
using Fumo.Coding.Reading;

namespace FuFuCode.Fui;

internal sealed partial class TerminalLayout
{
    private (string Row0, string Row1) GetOrAddCardThumb(string key, Func<(string Row0, string Row1)> factory)
    {
        if (_cardThumbCache.TryGetValue(key, out var hit))
        {
            _cardThumbLru.Remove(hit);
            _cardThumbLru.AddFirst(hit);
            return (hit.Value.Row0, hit.Value.Row1);
        }
        var created = factory();
        var bytes = Math.Max(64L, ((long)created.Row0.Length + created.Row1.Length) * sizeof(char));
        if (bytes <= MaxCardThumbCacheBytes)
        {
            var node = new LinkedListNode<CardThumbCacheEntry>(new CardThumbCacheEntry(key, created.Row0, created.Row1, bytes));
            _cardThumbLru.AddFirst(node);
            _cardThumbCache[key] = node;
            _cardThumbCacheBytes += bytes;
            while (_cardThumbCacheBytes > MaxCardThumbCacheBytes && _cardThumbLru.Last is { } oldest && !ReferenceEquals(oldest, node))
            {
                _cardThumbLru.RemoveLast();
                _cardThumbCache.Remove(oldest.Value.Key);
                _cardThumbCacheBytes -= oldest.Value.EstimatedBytes;
            }
        }
        return created;
    }
    private sealed record AttachmentTrayPlan(
        bool UseCardGrid,
        int RowCount,
        int CardsPerRow,
        int CardWidth,
        int VisibleCount,
        int CardHeight = 5);

    private readonly record struct TrayCardEntry(FileAttachment? File, int AttachmentIndex, ComposerAtom? PasteAtom);

    private static List<TrayCardEntry> CollectTrayEntries(IReadOnlyList<FileAttachment> attachments,
        IReadOnlyDictionary<string, ComposerAtom>? atoms, string draft)
    {
        var list = new List<TrayCardEntry>(attachments.Count + (atoms?.Count ?? 0));
        for (var i = 0; i < attachments.Count; i++)
            list.Add(new(attachments[i], i, null));
        if (atoms is { Count: > 0 } && !string.IsNullOrEmpty(draft))
        {
            var pastes = new List<ComposerAtom>();
            foreach (var atom in atoms.Values)
            {
                if (atom.Kind == ComposerAtomKind.Paste && draft.Contains(atom.Token, StringComparison.Ordinal))
                    pastes.Add(atom);
            }
            pastes.Sort((a, b) => a.Id.CompareTo(b.Id));
            foreach (var paste in pastes)
                list.Add(new(null, -1, paste));
        }
        return list;
    }

    private static AttachmentTrayPlan PlanAttachmentTray(IReadOnlyList<TrayCardEntry> entries, int columns,
        int maxTrayRoom, bool boxedComposer)
    {
        if (entries.Count == 0 || columns < 8 || maxTrayRoom <= 0)
            return new(false, 0, 0, 0, 0, 0);

        // Visually square attachment tile: terminal cells are ~2:1 tall-to-wide, so 14 cols × 5 rows
        // (falling back to 14 cols × 4 rows when vertical room is tight) yields a compact ~1.25:1 square card.
        const int squareCardWidth = 14;
        var innerColumns = boxedComposer ? Math.Max(0, columns - 2) : columns;
        if (innerColumns >= squareCardWidth + 2 && maxTrayRoom >= 4)
        {
            var maxCardsPerRow = Math.Max(1, (innerColumns - 1) / (squareCardWidth + 1));
            var cardsPerRow = Math.Min(entries.Count, maxCardsPerRow);
            var neededGroups = (entries.Count + cardsPerRow - 1) / cardsPerRow;
            var cardH = neededGroups * 5 <= maxTrayRoom ? 5 : 4;
            if (neededGroups * cardH <= maxTrayRoom)
                return new(true, neededGroups * cardH, cardsPerRow, squareCardWidth, entries.Count, cardH);
        }
        return new(false, 1, 0, 0, entries.Count, 1);
    }

    private static (string Icon, Ink AccentInk) CardStyleFor(FileAttachment file) => file.EffectiveKind switch
    {
        FileAttachmentKind.Image => ("📷", Ink.ToolWarn),
        FileAttachmentKind.Document => ("📑", Ink.ToolTitle),
        FileAttachmentKind.Directory => ("📁", Ink.ToolTitle),
        FileAttachmentKind.Archive => ("📦", Ink.ToolTitle),
        FileAttachmentKind.Binary => ("⚙", Ink.ToolPath),
        _ => ("📄", Ink.ToolTitle)
    };

    private static bool DraftAlreadyShowsIcon(string draft, string? atomToken, string icon) =>
        !string.IsNullOrEmpty(draft) &&
        !string.IsNullOrEmpty(atomToken) &&
        !string.IsNullOrEmpty(icon) &&
        atomToken.Contains(icon, StringComparison.Ordinal) &&
        draft.Contains(atomToken, StringComparison.Ordinal);

    private ScreenRow[] BuildAttachmentTray(IReadOnlyList<TrayCardEntry> entries, AttachmentTrayPlan plan,
        int columns, ImageCells? cell, int startRow, IReadOnlyDictionary<string, ComposerAtom>? atoms,
        string draft, bool boxedComposer, out AttachmentCardHit[] hits)
    {
        if (!plan.UseCardGrid)
            return BuildCompactAttachmentStrip(entries, columns, startRow, atoms, boxedComposer, out hits);

        var hitList = new List<AttachmentCardHit>(entries.Count);
        var rows = new ScreenRow[plan.RowCount];
        var cardW = plan.CardWidth;
        var cardH = Math.Clamp(plan.CardHeight, 4, 5);
        var innerW = Math.Max(4, cardW - 2);
        var textW = Math.Max(4, cardW - 4);
        var rowGroups = (entries.Count + plan.CardsPerRow - 1) / plan.CardsPerRow;

        for (var g = 0; g < rowGroups; g++)
        {
            var rowBase = g * cardH;
            var groupFirstIdx = g * plan.CardsPerRow;
            var groupCount = Math.Min(plan.CardsPerRow, entries.Count - groupFirstIdx);
            var cardStarts = new int[groupCount];
            var curCol = boxedComposer ? 2 : 1; // Reserve col 0 for outer "│" when composer is boxed.
            for (var c = 0; c < groupCount; c++)
            {
                cardStarts[c] = curCol;
                curCol += cardW + 1;
            }

            var lineSpans = new List<StyledSpan>[cardH];
            for (var r = 0; r < cardH; r++)
            {
                lineSpans[r] = new List<StyledSpan>(groupCount * 6 + 4);
                if (boxedComposer) lineSpans[r].Add(new("│", Ink.CodeFence));
            }
            var strips1 = cell is not null ? new List<ImageStrip>(groupCount) : null;
            var strips2 = cell is not null ? new List<ImageStrip>(groupCount) : null;

            for (var c = 0; c < groupCount; c++)
            {
                for (var r = 0; r < cardH; r++)
                    lineSpans[r].Add(new(" ", Ink.Plain));

                var entry = entries[groupFirstIdx + c];
                var cardX = cardStarts[c];

                string icon;
                Ink accentInk;
                int badgeNo;
                string name;
                string formatLabel;
                string sizeLabel;
                string bottomMeta;
                Ink bottomInk;
                string? atomToken;
                var isImage = false;
                FileAttachment? file = entry.File;

                if (entry.PasteAtom is { } paste)
                {
                    icon = "📋";
                    accentInk = Ink.ToolTitle;
                    badgeNo = paste.Id;
                    atomToken = paste.Token;
                    formatLabel = paste.FormatBadge is { Length: > 0 } b ? b : "文本";
                    name = $"粘贴 #{paste.Id}";
                    var byteLen = Encoding.UTF8.GetByteCount(paste.Expansion);
                    sizeLabel = FormatByteSize(byteLen);
                    bottomMeta = $"+{paste.LineCount} 行";
                    bottomInk = Ink.ToolTitle;
                }
                else
                {
                    var f = file!;
                    isImage = f.MimeType is not null;
                    (icon, accentInk) = CardStyleFor(f);
                    badgeNo = ResolveBadgeNumber(f, entry.AttachmentIndex, atoms);
                    atomToken = f.AtomToken;
                    var trimmedPath = f.Path.TrimEnd('/', '\\');
                    name = TerminalText.SingleLine(Path.GetFileName(trimmedPath));
                    if (name.Length == 0) name = TerminalText.SingleLine(f.Path);
                    if (f.EffectiveKind == FileAttachmentKind.Directory) name += "/";
                    else if (!string.IsNullOrEmpty(f.Selector)) name += f.Selector;

                    formatLabel = isImage
                        ? (f.FormatLabel ?? ShortMimeLabel(f.MimeType!))
                        : (f.FormatLabel ?? DetectFileTypeLabel(f.Path, f));
                    var byteCount = f.ByteCount ?? (isImage ? (long)(f.EncodedBytes?.Length ?? 0) : Encoding.UTF8.GetByteCount(f.Text));
                    sizeLabel = byteCount > 0 ? FormatByteSize(byteCount) : "";
                    bottomMeta = isImage
                        ? (f.ImageWidth > 0 && f.ImageHeight > 0 ? $"{f.ImageWidth}×{f.ImageHeight}" : "图片")
                        : (f.SummaryBadge is { Length: > 0 } sb ? sb : FormatLineBadge(f));
                    bottomInk = isImage || f.IsTruncated ? Ink.ToolWarn : accentInk;
                }

                // Avoid duplicating the same emoji when the inline chip right below already displays it.
                var showHeaderIcon = !DraftAlreadyShowsIcon(draft, atomToken, icon);

                // Row 0: ╭─ #2 ─────×─╮  (or ╭─ 📷 #1 ──×─╮ when standalone without inline chip)
                var badgeTag = $"#{badgeNo}";
                var headSpans = new List<StyledSpan>(5) { new("╭─ ", Ink.ToolBorder) };
                var headW = 3;
                if (showHeaderIcon)
                {
                    var iconPart = icon + " ";
                    var iconPartW = TerminalText.Width(iconPart);
                    if (headW + iconPartW + TerminalText.Width(badgeTag) + 3 <= cardW)
                    {
                        headSpans.Add(new(iconPart, accentInk));
                        headW += iconPartW;
                    }
                }
                var tagBudget = Math.Max(1, cardW - headW - 3);
                var shownTag = TerminalText.Clip(badgeTag, tagBudget);
                headSpans.Add(new(shownTag, Ink.ToolWarn));
                headW += TerminalText.Width(shownTag);

                var remBeforeClose = cardW - headW - 3; // reserves "×─╮" (3 cols)
                if (remBeforeClose >= 1)
                {
                    headSpans.Add(new(" " + new string('─', remBeforeClose - 1), Ink.ToolBorder));
                    headW += remBeforeClose;
                }
                var closeColStart = cardX + headW;
                var closeColEnd = closeColStart + 1;
                headSpans.Add(new("×", Ink.ToolPath));
                headSpans.Add(new("─╮", Ink.ToolBorder));
                lineSpans[0].AddRange(headSpans);

                // Body rows (no repeated icon inside the card body):
                // - Sixel-capable image card: full-width miniature thumbnail on rows 1..2 (+ filename on row 3 when cardH == 5).
                // - Text/non-Sixel card: filename, format, and size cleanly stacked inside the square frame.
                var nameShown = Pad(ClipMiddle(name, textW), textW);
                var hasSixelThumb = isImage && file is not null && cell is not null &&
                    file.Preview is { Width: > 0, Height: > 0 } && textW >= 6;
                if (hasSixelThumb)
                {
                    var preview = file!.Preview!;
                    var cInfoVal = cell!.Value;
                    var thumbCols = textW;
                    var thumbKey = $"{Convert.ToHexString(file.Digest)}:{thumbCols}:{cInfoVal.Width}x{cInfoVal.Height}:{cInfoVal.Background:x6}";
                    var cachedThumb = GetOrAddCardThumb(thumbKey,
                        () => EncodeCardThumbnail(preview, thumbCols * cInfoVal.Width, 2 * cInfoVal.Height, cInfoVal));
                    strips1!.Add(new(cardX + 2, cachedThumb.Row0));
                    strips2!.Add(new(cardX + 2, cachedThumb.Row1));

                    var blankInner = new string(' ', innerW);
                    lineSpans[1].Add(new("│", Ink.ToolBorder));
                    lineSpans[1].Add(new(blankInner, Ink.Plain));
                    lineSpans[1].Add(new("│", Ink.ToolBorder));

                    lineSpans[2].Add(new("│", Ink.ToolBorder));
                    lineSpans[2].Add(new(blankInner, Ink.Plain));
                    lineSpans[2].Add(new("│", Ink.ToolBorder));

                    if (cardH >= 5)
                    {
                        lineSpans[3].Add(new("│ ", Ink.ToolBorder));
                        lineSpans[3].Add(new(nameShown, Ink.ToolTarget));
                        lineSpans[3].Add(new(" │", Ink.ToolBorder));
                    }
                }
                else if (cardH >= 5)
                {
                    var fmtShown = Pad(TerminalText.Clip(formatLabel, textW), textW);
                    var sizeShown = Pad(TerminalText.Clip(sizeLabel, textW), textW);

                    lineSpans[1].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[1].Add(new(nameShown, Ink.ToolTarget));
                    lineSpans[1].Add(new(" │", Ink.ToolBorder));

                    lineSpans[2].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[2].Add(new(fmtShown, Ink.ToolPath));
                    lineSpans[2].Add(new(" │", Ink.ToolBorder));

                    lineSpans[3].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[3].Add(new(sizeShown, Ink.ToolPath));
                    lineSpans[3].Add(new(" │", Ink.ToolBorder));
                }
                else
                {
                    var compactInfo = sizeLabel.Length > 0 ? $"{formatLabel} · {sizeLabel}" : formatLabel;
                    var infoShown = Pad(TerminalText.Clip(compactInfo, textW), textW);

                    lineSpans[1].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[1].Add(new(nameShown, Ink.ToolTarget));
                    lineSpans[1].Add(new(" │", Ink.ToolBorder));

                    lineSpans[2].Add(new("│ ", Ink.ToolBorder));
                    lineSpans[2].Add(new(infoShown, Ink.ToolPath));
                    lineSpans[2].Add(new(" │", Ink.ToolBorder));
                }

                // Bottom row: ╰─ 934×371 ──╯ (total display width == cardW)
                var maxMetaW = Math.Max(2, cardW - 5);
                bottomMeta = TerminalText.Clip(bottomMeta, maxMetaW);
                var metaW = TerminalText.Width(bottomMeta);
                var dashCount = Math.Max(0, cardW - 5 - metaW);
                var bottomRowIdx = cardH - 1;
                lineSpans[bottomRowIdx].Add(new("╰─ ", Ink.ToolBorder));
                lineSpans[bottomRowIdx].Add(new(bottomMeta, bottomInk));
                lineSpans[bottomRowIdx].Add(new(" " + new string('─', dashCount) + "╯", Ink.ToolBorder));

                var absRowStart = startRow + rowBase;
                hitList.Add(new(absRowStart, absRowStart + cardH - 1, cardX, cardX + cardW,
                    closeColStart, closeColEnd, absRowStart, entry.AttachmentIndex,
                    entry.PasteAtom?.Token));
            }

            for (var r = 0; r < cardH; r++)
            {
                var rowStrips = r == 1 ? strips1 : r == 2 ? strips2 : null;
                rows[rowBase + r] = MakeCardLine(lineSpans[r], columns, boxedComposer, rowStrips);
            }
        }

        hits = hitList.ToArray();
        return rows;

        static ScreenRow MakeCardLine(List<StyledSpan> spans, int cols, bool boxed, List<ImageStrip>? strips = null)
        {
            if (boxed && cols >= 2)
            {
                var used = 0;
                foreach (var sp in spans) used += TerminalText.Width(sp.Text);
                var pad = cols - 1 - used;
                if (pad > 0) spans.Add(new(new string(' ', pad), Ink.Plain));
                var fittedInner = FitSpans(spans, cols - 1);
                var finalSpans = new List<StyledSpan>((fittedInner?.Count ?? 0) + 1);
                if (fittedInner is not null)
                {
                    for (var i = 0; i < fittedInner.Count; i++) finalSpans.Add(fittedInner[i]);
                }
                var innerW = fittedInner is not null ? TerminalText.Width(fittedInner.Text) : 0;
                if (innerW < cols - 1)
                    finalSpans.Add(new(new string(' ', cols - 1 - innerW), Ink.Plain));
                finalSpans.Add(new("│", Ink.CodeFence));
                var closed = StyledSpanList.From(finalSpans);
                return new(closed.Text, Ink.ToolBorder, strips is { Count: > 0 } ? strips : null, 0, closed);
            }
            var fitted = FitSpans(spans, cols);
            var text = fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), cols);
            return new(text, Ink.ToolBorder, strips is { Count: > 0 } ? strips : null, 0, fitted);
        }
    }

    private static ScreenRow[] BuildCompactAttachmentStrip(IReadOnlyList<TrayCardEntry> entries,
        int columns, int startRow, IReadOnlyDictionary<string, ComposerAtom>? atoms, bool boxedComposer,
        out AttachmentCardHit[] hits)
    {
        var spans = new List<StyledSpan>(entries.Count * 6 + 4);
        var hitList = new List<AttachmentCardHit>(entries.Count);
        var rightLimit = boxedComposer && columns >= 2 ? columns - 1 : columns;
        var col = 0;
        if (boxedComposer && columns >= 2)
        {
            spans.Add(new("│ ", Ink.CodeFence));
            col = 2;
        }
        else
        {
            spans.Add(new(" ", Ink.Plain));
            col = 1;
        }
        for (var i = 0; i < entries.Count; i++)
        {
            if (col >= rightLimit - 4) break;
            if (i > 0)
            {
                spans.Add(new(" ", Ink.Plain));
                col++;
            }
            var entry = entries[i];
            string icon;
            Ink accentInk;
            int badge;
            string name;
            string meta;
            if (entry.PasteAtom is { } paste)
            {
                icon = "📋";
                accentInk = Ink.ToolTitle;
                badge = paste.Id;
                name = paste.FormatBadge is { Length: > 0 } b && b != "文本" ? b : "粘贴";
                meta = $" +{paste.LineCount}行";
            }
            else
            {
                var file = entry.File!;
                var isImage = file.MimeType is not null;
                (icon, accentInk) = CardStyleFor(file);
                badge = ResolveBadgeNumber(file, entry.AttachmentIndex, atoms);
                var trimmed = file.Path.TrimEnd('/', '\\');
                name = TerminalText.SingleLine(Path.GetFileName(trimmed));
                if (name.Length == 0) name = TerminalText.SingleLine(file.Path);
                if (file.EffectiveKind == FileAttachmentKind.Directory) name += "/";
                meta = isImage && file.ImageWidth > 0 && file.ImageHeight > 0
                    ? $" {file.ImageWidth}×{file.ImageHeight}"
                    : !isImage ? $" {(file.SummaryBadge is { Length: > 0 } sb ? sb : FormatLineBadge(file))}" : "";
            }
            var maxChipName = Math.Max(4, (rightLimit - col - 12) / Math.Max(1, entries.Count - i));
            var shortName = ClipMiddle(name, Math.Min(16, maxChipName));

            var startCol = col;
            void AddPart(string t, Ink ink)
            {
                var clipped = TerminalText.Clip(t, Math.Max(0, rightLimit - col));
                if (clipped.Length == 0) return;
                spans.Add(new(clipped, ink));
                col += TerminalText.Width(clipped);
            }
            AddPart("[", Ink.ToolBorder);
            AddPart($"{icon} #{badge}", accentInk);
            AddPart(" " + shortName + meta, Ink.ToolTarget);
            var closeStart = col + 1;
            AddPart(" ×", Ink.ToolPath);
            var closeEnd = Math.Max(closeStart + 1, col);
            AddPart("]", Ink.ToolBorder);

            hitList.Add(new(startRow, startRow, startCol, col, closeStart, closeEnd, startRow,
                entry.AttachmentIndex, entry.PasteAtom?.Token));
        }

        if (boxedComposer && columns >= 2)
        {
            if (col < rightLimit)
                spans.Add(new(new string(' ', rightLimit - col), Ink.Plain));
            spans.Add(new("│", Ink.CodeFence));
        }

        hits = hitList.ToArray();
        var fitted = FitSpans(spans, columns);
        return [new(fitted?.Text ?? TerminalText.Clip(string.Concat(spans.Select(s => s.Text)), columns), Ink.Composer, Spans: fitted)];
    }

    private static int ResolveBadgeNumber(FileAttachment file, int index, IReadOnlyDictionary<string, ComposerAtom>? atoms)
    {
        if (file.AtomToken is { Length: > 0 } token)
        {
            if (atoms is not null && atoms.TryGetValue(token, out var atom)) return atom.Id;
            var hash = token.IndexOf('#');
            if (hash >= 0)
            {
                var end = hash + 1;
                while (end < token.Length && char.IsDigit(token[end])) end++;
                if (end > hash + 1 && int.TryParse(token.AsSpan(hash + 1, end - hash - 1), out var parsed))
                    return parsed;
            }
        }
        return index + 1;
    }

    private static string ClipMiddle(string text, int maxWidth)
    {
        if (maxWidth <= 0 || text.Length == 0) return "";
        if (TerminalText.Width(text) <= maxWidth) return text;
        if (maxWidth <= 4) return TerminalText.Clip(text, maxWidth);
        var ext = Path.GetExtension(text);
        var extW = TerminalText.Width(ext);
        if (extW > 0 && extW + 3 < maxWidth)
        {
            var headBudget = maxWidth - extW - 1;
            return TerminalText.Clip(text, headBudget + 1) + ext;
        }
        return TerminalText.Clip(text, maxWidth, tail: true);
    }

    private static string FormatByteSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB"
    };

    private static string ShortMimeLabel(string mime) => mime switch
    {
        "image/png" => "PNG",
        "image/jpeg" => "JPEG",
        "image/webp" => "WebP",
        "image/gif" => "GIF",
        "image/bmp" => "BMP",
        "image/svg+xml" => "SVG",
        _ => "IMG"
    };

    internal static string FormatUserTranscriptText(string text) => MessageBlock.FormatUserTranscriptText(text);

    private static string DetectFileTypeLabel(string path, FileAttachment file) =>
        file.IsClipboardAttachment ? "剪贴板" : DetectExtensionLabel(path);

    internal static string DetectExtensionLabel(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".cs" or ".csx" => "C#",
            ".ts" or ".tsx" => "TS",
            ".js" or ".jsx" => "JS",
            ".py" => "Python",
            ".json" or ".jsonc" => "JSON",
            ".md" or ".markdown" => "Markdown",
            ".ps1" => "PowerShell",
            ".sh" => "Shell",
            ".rs" => "Rust",
            ".go" => "Go",
            ".xml" or ".axaml" or ".csproj" => "XML",
            ".yaml" or ".yml" => "YAML",
            ".txt" => "文本",
            _ => ext.Length > 1 ? ext[1..].ToUpperInvariant() : "文本"
        };
    }

    private static string FormatLineBadge(FileAttachment file)
    {
        if (file.Text.Length == 0) return "空文件";
        var lines = 1;
        foreach (var ch in file.Text) if (ch == '\n') lines++;
        return $"{lines} 行";
    }

    private static (string Row0, string Row1) EncodeCardThumbnail(ProjectImagePreview preview,
        int targetW, int targetH, ImageCells cell)
    {
        using var src = new SKBitmap(new SKImageInfo(preview.Width, preview.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        src.Pixels = preview.Pixels;
        using var dst = new SKBitmap(new SKImageInfo(targetW, targetH, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(dst))
        {
            canvas.Clear(SKColors.Transparent);
            var fit = MathF.Min(targetW / (float)preview.Width, targetH / (float)preview.Height);
            var w = Math.Max(1, (int)MathF.Round(preview.Width * fit));
            var h = Math.Max(1, (int)MathF.Round(preview.Height * fit));
            var rect = new SKRect((targetW - w) / 2f, (targetH - h) / 2f, (targetW + w) / 2f, (targetH + h) / 2f);
            using var paint = new SKPaint { IsAntialias = true };
            using var srcImg = SKImage.FromBitmap(src);
            canvas.DrawImage(srcImg, rect, new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
            canvas.Flush();
        }
        var pixels = dst.Pixels;
        var row0 = EncodePreview(pixels, targetW, 0, Math.Min(cell.Height, targetH), cell);
        var row1H = Math.Max(0, targetH - cell.Height);
        var row1 = row1H > 0 ? EncodePreview(pixels, targetW, cell.Height, row1H, cell) : "";
        return (row0, row1);
    }

    // Real-color previews use a compact 6x6x6 palette. Transparent pixels stay unset so the
    // terminal background remains visible; partially transparent pixels blend into that background.
    private static string EncodePreview(SKColor[] pixels, int width, int top, int height, ImageCells cell)
    {
        var palette = new bool[216];
        var indexes = new byte[width * height];
        indexes.AsSpan().Fill(255);
        var start = top * width;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var pixel = pixels[start + y * width + x];
                if (pixel.Alpha == 0) continue;
                var red = Blend(pixel.Red, cell.Background >> 16 & 255, pixel.Alpha);
                var green = Blend(pixel.Green, cell.Background >> 8 & 255, pixel.Alpha);
                var blue = Blend(pixel.Blue, cell.Background & 255, pixel.Alpha);
                var r = (red * 5 + 127) / 255;
                var g = (green * 5 + 127) / 255;
                var b = (blue * 5 + 127) / 255;
                var index = (byte)(r * 36 + g * 6 + b);
                indexes[y * width + x] = index;
                palette[index] = true;
            }

        var bytes = new StringBuilder();
        bytes.Append("\x1bP0;1;0q\"1;1;").Append(width).Append(';').Append(height);
        for (var i = 0; i < palette.Length; i++)
        {
            if (!palette[i]) continue;
            var r = i / 36;
            var g = i / 6 % 6;
            var b = i % 6;
            bytes.Append('#').Append(i).Append(";2;").Append((r * 100 + 2) / 5).Append(';')
                .Append((g * 100 + 2) / 5).Append(';').Append((b * 100 + 2) / 5);
        }

        for (var y = 0; y < height; y += 6)
        {
            if (y != 0) bytes.Append('-');
            var band = Math.Min(6, height - y);
            var used = new bool[216];
            for (var dy = 0; dy < band; dy++)
                for (var x = 0; x < width; x++)
                {
                    var index = indexes[(y + dy) * width + x];
                    if (index != 255) used[index] = true;
                }
            for (var index = 0; index < used.Length; index++)
            {
                if (!used[index]) continue;
                var last = -1;
                for (var x = 0; x < width; x++)
                {
                    var bits = 0;
                    for (var dy = 0; dy < band; dy++)
                        if (indexes[(y + dy) * width + x] == index) bits |= 1 << dy;
                    if (bits != 0) last = x;
                }
                if (last < 0) continue;
                bytes.Append('$').Append('#').Append(index);
                for (var x = 0; x <= last;)
                {
                    var bits = 0;
                    for (var dy = 0; dy < band; dy++)
                        if (indexes[(y + dy) * width + x] == index) bits |= 1 << dy;
                    var count = 1;
                    while (x + count <= last)
                    {
                        var nextBits = 0;
                        for (var dy = 0; dy < band; dy++)
                            if (indexes[(y + dy) * width + x + count] == index) nextBits |= 1 << dy;
                        if (nextBits != bits) break;
                        count++;
                    }
                    var ch = (char)(63 + bits);
                    if (count > 3) bytes.Append('!').Append(count).Append(ch);
                    else bytes.Append(ch, count);
                    x += count;
                }
            }
        }
        return bytes.Append("\x1b\\").ToString();
    }

    private static int Blend(int foreground, int background, int alpha) =>
        (foreground * alpha + background * (255 - alpha) + 127) / 255;
}
