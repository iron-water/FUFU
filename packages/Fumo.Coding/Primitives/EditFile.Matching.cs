using Fumo.Kernel;
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace Fumo.Coding;

public abstract partial class CodingToolSet
{
    internal readonly record struct LineSpan(int ContentStart, int ContentEnd, int EndWithEol, string Eol);

    internal readonly record struct EditLineScope(int? StartLine, int? EndLine)
    {
        public bool HasBounds => StartLine.HasValue || EndLine.HasValue;

        public string FormatRange() => (StartLine, EndLine) switch
        {
            ({ } s, { } e) => $"第 {s}-{e} 行",
            ({ } s, null) => $"第 {s} 行起",
            (null, { } e) => $"第 1-{e} 行",
            _ => "全文件",
        };
    }

    private readonly record struct ResolvedEditMatch(int Start, int Length, string Replacement, int LineNumber);

    private readonly record struct IndentShift(
        string AddedPrefix,
        string RemovedPrefix,
        bool UseColumnShift,
        int TabWidth,
        int ColumnDelta,
        bool TargetUsesTabs)
    {
        public static readonly IndentShift None = new(string.Empty, string.Empty, false, 0, 0, false);

        public bool IsIdentity =>
            !UseColumnShift && string.IsNullOrEmpty(AddedPrefix) && string.IsNullOrEmpty(RemovedPrefix);
    }

    private static bool TryParseLineScope(JsonElement obj, EditLineScope fallback, string prefix,
        out EditLineScope scope, out string? error)
    {
        scope = fallback;
        error = null;
        var hasOwnStart = false;
        var hasOwnEnd = false;
        int? start = null;
        int? end = null;

        if (TryFindFirstNonNullProperty(obj, ["start_line", "startLine"], out var startElem))
        {
            if (startElem.ValueKind != JsonValueKind.Number || !startElem.TryGetInt32(out var s) || s < 0)
            {
                error = $"{prefix}start_line 必须是 >= 1 的整数。";
                return false;
            }
            if (s > 0)
            {
                start = s;
                hasOwnStart = true;
            }
        }
        if (TryFindFirstNonNullProperty(obj, ["end_line", "endLine"], out var endElem))
        {
            if (endElem.ValueKind != JsonValueKind.Number || !endElem.TryGetInt32(out var e) || e < 0)
            {
                error = $"{prefix}end_line 必须是 >= 1 的整数。";
                return false;
            }
            if (e > 0)
            {
                end = e;
                hasOwnEnd = true;
            }
        }

        if (!hasOwnStart && !hasOwnEnd)
        {
            scope = fallback;
            return true;
        }

        start ??= fallback.StartLine;
        end ??= fallback.EndLine;
        if (start is { } sv && end is { } ev && ev < sv)
        {
            error = $"{prefix}end_line（{ev}）不能小于 start_line（{sv}）：end_line 是绝对行号而非行数（若想从第 {sv} 行起覆盖 {ev} 行，请传 end_line: {sv + ev - 1}）。";
            return false;
        }

        scope = new EditLineScope(start, end);
        return true;
    }

    private static LineSpan[] BuildLineIndex(string text)
    {
        if (text.Length == 0) return [];
        var lines = new List<LineSpan>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '\n') continue;
            var isCrlf = i > start && text[i - 1] == '\r';
            var contentEnd = isCrlf ? i - 1 : i;
            var eol = isCrlf ? "\r\n" : "\n";
            lines.Add(new LineSpan(start, contentEnd, i + 1, eol));
            start = i + 1;
        }
        if (start < text.Length)
            lines.Add(new LineSpan(start, text.Length, text.Length, string.Empty));
        return lines.ToArray();
    }

    private static (int FirstLine, int LastLine, int CharStart, int CharEnd, bool EmptyScope) ResolveScopeBounds(
        string rawContent, LineSpan[] lines, EditLineScope scope)
    {
        if (lines.Length == 0)
            return (0, -1, 0, 0, true);

        var first = Math.Max(0, (scope.StartLine ?? 1) - 1);
        var last = Math.Min(lines.Length - 1, (scope.EndLine ?? lines.Length) - 1);
        if (first >= lines.Length || last < first)
            return (first, last, rawContent.Length, rawContent.Length, true);

        return (first, last, lines[first].ContentStart, lines[last].EndWithEol, false);
    }

    private static (ResolvedEditMatch? Match, string? Error) ResolveLineRangeMatch(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string newStr, EditLineScope scope, string prefix, string relPath)
    {
        if (lines.Length == 0)
            return (null, $"{prefix}文件 '{relPath}' 为空，无法按 {scope.FormatRange()} 替换；写入新内容请改用 write_file。");

        var startLine = scope.StartLine ?? 1;
        var endLine = scope.EndLine ?? startLine;
        if (startLine > lines.Length)
            return (null, $"{prefix}指定的 {scope.FormatRange()} 超出 '{relPath}' 总行数（共 {lines.Length} 行）；若要在文件末尾追加内容，请改用 write_file(path=\"{relPath}\", append=true, content=...)，或先用 read_file 核对末尾行号。");

        var firstIdx = startLine - 1;
        var lastIdx = Math.Min(lines.Length - 1, endLine - 1);
        if (lastIdx < firstIdx)
            return (null, $"{prefix}无效行范围：{scope.FormatRange()}。");

        var localEol = uniformEol ?? DetectLocalLineEndingRange(lines, firstIdx, lastIdx);
        var normalizedNew = AdaptNewLineEndings(newStr, localEol);

        int spanStart;
        int spanEnd;
        string replacement;
        if (newStr.Length == 0)
        {
            if (lines[lastIdx].Eol.Length > 0)
            {
                spanStart = lines[firstIdx].ContentStart;
                spanEnd = lines[lastIdx].EndWithEol;
            }
            else if (firstIdx > 0)
            {
                spanStart = lines[firstIdx - 1].ContentEnd;
                spanEnd = lines[lastIdx].ContentEnd;
            }
            else
            {
                spanStart = 0;
                spanEnd = rawContent.Length;
            }
            replacement = string.Empty;
        }
        else if (newStr.Replace("\r\n", "\n").EndsWith('\n'))
        {
            spanStart = lines[firstIdx].ContentStart;
            spanEnd = lines[lastIdx].Eol.Length > 0 ? lines[lastIdx].EndWithEol : lines[lastIdx].ContentEnd;
            replacement = normalizedNew;
        }
        else
        {
            spanStart = lines[firstIdx].ContentStart;
            spanEnd = lines[lastIdx].ContentEnd;
            replacement = normalizedNew;
        }

        return (new ResolvedEditMatch(spanStart, spanEnd - spanStart, replacement, startLine), null);
    }

    private static (List<ResolvedEditMatch> Matches, string? Error) ResolveRegexMatches(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string pattern, string newStr, EditLineScope scope, string prefix)
    {
        Regex compiled;
        try
        {
            compiled = new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException ex)
        {
            return ([], $"{prefix}正则表达式无效：{ex.Message}");
        }

        var (_, _, charStart, charEnd, emptyScope) = ResolveScopeBounds(rawContent, lines, scope);
        if (emptyScope) return ([], null);

        // 将作用域文本规范为 LF 并记录每个 LF 位置在原文的起始下标；
        // 对 \r\n 折叠出的 \n，映射其起始位置到 \r 处，确保未吞并 \n 的 `$` 匹配不会截断 \r。
        var lfBuilder = new StringBuilder(charEnd - charStart);
        var lfToRaw = new List<int>(charEnd - charStart + 1);
        for (var i = charStart; i < charEnd; i++)
        {
            if (rawContent[i] == '\r' && i + 1 < charEnd && rawContent[i + 1] == '\n')
            {
                lfToRaw.Add(i);
                lfBuilder.Append('\n');
                i++;
                continue;
            }
            lfToRaw.Add(i);
            lfBuilder.Append(rawContent[i]);
        }
        lfToRaw.Add(charEnd);
        var lfSlice = lfBuilder.ToString();

        MatchCollection matches;
        try
        {
            matches = compiled.Matches(lfSlice);
        }
        catch (RegexMatchTimeoutException)
        {
            return ([], $"{prefix}正则表达式匹配超时（超过 5 秒），请简化表达式或缩小 start_line/end_line 范围。");
        }

        var resolved = new List<ResolvedEditMatch>(matches.Count);
        var lfTemplate = newStr.Replace("\r\n", "\n");
        foreach (Match match in matches)
        {
            if (!match.Success) continue;
            var rawStart = lfToRaw[match.Index];
            var rawEnd = lfToRaw[match.Index + match.Length];
            var lineNo = FindLineNumberAtOffset(lines, rawStart);
            var localEol = uniformEol ?? DetectLocalLineEndingAtLine(lines, lineNo - 1, null);
            var evaluated = match.Result(lfTemplate);
            var adapted = AdaptNewLineEndings(evaluated, localEol);
            resolved.Add(new ResolvedEditMatch(rawStart, rawEnd - rawStart, adapted, lineNo));
        }
        return (resolved, null);
    }

    private static List<ResolvedEditMatch> ResolveMatches(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string oldStr, string newStr, EditLineScope scope, ref string? normalizedRawCache)
    {
        var (firstLine, lastLine, charStart, charEnd, emptyScope) = ResolveScopeBounds(rawContent, lines, scope);
        if (emptyScope || oldStr.Length == 0) return [];

        // 第 1 阶：精确子串匹配（原文 -> LF -> CRLF，混排换行文件补走混合 EOL 精确匹配）。
        var exact = TryMatchExactSubstring(rawContent, rawContent, lines, uniformEol,
            oldStr, newStr, charStart, charEnd);
        if (exact.Count > 0) return exact;
        if (uniformEol is null && oldStr.Contains('\n'))
        {
            var mixedExact = TryMatchMixedEolSubstring(rawContent, rawContent, lines,
                oldStr, newStr, charStart, charEnd);
            if (mixedExact.Count > 0) return mixedExact;
        }

        // 仅空白字符构成的锚点只走精确匹配，防止误把空行当作模糊锚点。
        if (string.IsNullOrWhiteSpace(oldStr)) return [];

        // 第 2 阶：Unicode 似形符（智能引号、破折号、特殊空格）1:1 映射精确子串匹配。
        normalizedRawCache ??= NormalizeUnicodeLookalikes(rawContent);
        var normOld = NormalizeUnicodeLookalikes(oldStr);
        if (!string.Equals(normOld, oldStr, StringComparison.Ordinal) ||
            !ReferenceEquals(normalizedRawCache, rawContent))
        {
            var unicodeMatches = TryMatchExactSubstring(rawContent, normalizedRawCache, lines, uniformEol,
                normOld, newStr, charStart, charEnd);
            if (unicodeMatches.Count > 0) return unicodeMatches;
            if (uniformEol is null && normOld.Contains('\n'))
            {
                var mixedUnicode = TryMatchMixedEolSubstring(rawContent, normalizedRawCache, lines,
                    normOld, newStr, charStart, charEnd);
                if (mixedUnicode.Count > 0) return mixedUnicode;
            }
        }

        // 第 3 阶：按行忽略行尾空白 + Unicode 似形符 + EOF 尾换行容错匹配。
        var lineMatches = TryMatchFuzzyLines(rawContent, lines, uniformEol,
            oldStr, newStr, firstLine, lastLine, allowIndentShift: false);
        if (lineMatches.Count > 0) return lineMatches;

        // 第 4 阶：全非空行统一缩进平移（含 Tab↔空格列宽等比平移），并同步调整 new_string 缩进。
        var indentMatches = TryMatchFuzzyLines(rawContent, lines, uniformEol,
            oldStr, newStr, firstLine, lastLine, allowIndentShift: true);
        if (indentMatches.Count > 0) return indentMatches;

        // 第 5 阶：多行跨行局部起止（行中起或行中止）+ 续行统一缩进容错匹配。
        return TryMatchPartialMultiline(rawContent, lines, uniformEol, oldStr, newStr, firstLine, lastLine);
    }

    private static List<ResolvedEditMatch> TryMatchMixedEolSubstring(
        string rawContent, string searchSource, LineSpan[] lines,
        string oldCandidateBase, string newStr, int charStart, int charEnd)
    {
        var lfOld = oldCandidateBase.Replace("\r\n", "\n");
        if (lfOld.Length == 0 || !lfOld.Contains('\n')) return [];

        var lfBuilder = new StringBuilder(charEnd - charStart);
        var lfToRaw = new List<int>(charEnd - charStart + 1);
        for (var i = charStart; i < charEnd; i++)
        {
            if (searchSource[i] == '\r' && i + 1 < charEnd && searchSource[i + 1] == '\n')
            {
                lfToRaw.Add(i);
                lfBuilder.Append('\n');
                i++;
                continue;
            }
            lfToRaw.Add(i);
            lfBuilder.Append(searchSource[i]);
        }
        lfToRaw.Add(charEnd);
        var lfSlice = lfBuilder.ToString();
        if (lfSlice.Length < lfOld.Length) return [];

        var results = new List<ResolvedEditMatch>();
        var cursor = 0;
        while (lfSlice.Length - cursor >= lfOld.Length)
        {
            var pos = lfSlice.IndexOf(lfOld, cursor, StringComparison.Ordinal);
            if (pos < 0) break;
            var rawStart = lfToRaw[pos];
            var rawEnd = lfToRaw[pos + lfOld.Length];
            var startLineNo = FindLineNumberAtOffset(lines, rawStart);
            var endLineNo = FindLineNumberAtOffset(lines, rawEnd > rawStart ? rawEnd - 1 : rawStart);
            var localEol = DetectLocalLineEndingRange(lines, startLineNo - 1, endLineNo - 1);
            var adaptedNew = AdaptNewLineEndings(newStr, localEol);
            results.Add(new ResolvedEditMatch(rawStart, rawEnd - rawStart, adaptedNew, startLineNo));
            cursor = pos + lfOld.Length;
        }
        return results;
    }

    private static List<ResolvedEditMatch> TryMatchExactSubstring(
        string rawContent, string searchSource, LineSpan[] lines, string? uniformEol,
        string oldCandidateBase, string newStr, int charStart, int charEnd)
    {
        var lfOld = oldCandidateBase.Replace("\r\n", "\n");
        var lfNew = newStr.Replace("\r\n", "\n");
        var crlfOld = lfOld.Replace("\n", "\r\n");
        var crlfNew = lfNew.Replace("\n", "\r\n");

        var candidates = new List<(string Old, string New)>(3) { (oldCandidateBase, newStr) };
        if (!string.Equals(lfOld, oldCandidateBase, StringComparison.Ordinal))
            candidates.Add((lfOld, lfNew));
        if (!string.Equals(crlfOld, oldCandidateBase, StringComparison.Ordinal) &&
            !string.Equals(crlfOld, lfOld, StringComparison.Ordinal))
            candidates.Add((crlfOld, crlfNew));

        foreach (var (candidateOld, candidateNew) in candidates)
        {
            if (candidateOld.Length == 0 || charEnd - charStart < candidateOld.Length) continue;

            var hits = new List<int>();
            var cursor = charStart;
            while (charEnd - cursor >= candidateOld.Length)
            {
                var pos = searchSource.IndexOf(candidateOld, cursor, charEnd - cursor, StringComparison.Ordinal);
                if (pos < 0) break;
                hits.Add(pos);
                cursor = pos + candidateOld.Length;
            }
            if (hits.Count == 0) continue;

            var singleLineOld = !candidateOld.Contains('\n') && !candidateOld.Contains('\r');
            var hasMultiLineNew = candidateNew.Contains('\n');
            var results = new List<ResolvedEditMatch>(hits.Count);
            foreach (var pos in hits)
            {
                var lineNo = FindLineNumberAtOffset(lines, pos);
                var adaptedNew = singleLineOld && hasMultiLineNew
                    ? AdaptNewLineEndings(candidateNew, DetectLocalLineEndingAtLine(lines, lineNo - 1, uniformEol))
                    : candidateNew;
                results.Add(new ResolvedEditMatch(pos, candidateOld.Length, adaptedNew, lineNo));
            }
            return results;
        }
        return [];
    }

    private static List<ResolvedEditMatch> TryMatchFuzzyLines(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string oldStr, string newStr, int firstLine, int lastLine, bool allowIndentShift)
    {
        var lfOld = oldStr.Replace("\r\n", "\n");
        var consumeTrailingEol = lfOld.EndsWith('\n');
        var bodyOld = consumeTrailingEol ? lfOld[..^1] : lfOld;
        var needleLines = bodyOld.Split('\n');
        if (needleLines.Length == 0 || lastLine - firstLine + 1 < needleLines.Length) return [];

        var needleNorm = new string[needleLines.Length];
        var needleWs = new string[needleLines.Length];
        var hasContent = false;
        for (var i = 0; i < needleLines.Length; i++)
        {
            // 先做 Unicode 似形符归一再裁行尾空白，确保行尾的不换行空格 (\u00A0 等) 也能被视为行尾空白一起抹平。
            var normalizedEnd = NormalizeUnicodeLookalikes(needleLines[i]).TrimEnd(' ', '\t');
            var wsLen = CountLeadingWhitespace(normalizedEnd);
            needleWs[i] = normalizedEnd[..wsLen];
            needleNorm[i] = allowIndentShift ? normalizedEnd[wsLen..] : normalizedEnd;
            if (needleNorm[i].Length > 0) hasContent = true;
        }
        if (!hasContent) return [];

        var matches = new List<ResolvedEditMatch>();
        var limit = lastLine - needleLines.Length + 1;
        for (var i = firstLine; i <= limit; i++)
        {
            var endIdx = i + needleLines.Length - 1;
            var eofMissingTrailingEol = consumeTrailingEol && lines[endIdx].Eol.Length == 0;
            if (eofMissingTrailingEol && endIdx != lines.Length - 1)
                continue;

            if (!TryMatchBlockAtLine(rawContent, lines, i, needleNorm, needleWs, allowIndentShift, out var shift))
                continue;

            var startLine = lines[i];
            var endLine = lines[endIdx];
            var matchStart = startLine.ContentStart;
            var matchEnd = consumeTrailingEol && !eofMissingTrailingEol ? endLine.EndWithEol : endLine.ContentEnd;
            var localEol = uniformEol ?? DetectLocalLineEndingRange(lines, i, endIdx);
            var adaptedNew = BuildLineReplacement(newStr, localEol, shift);
            if (eofMissingTrailingEol && adaptedNew.EndsWith(localEol, StringComparison.Ordinal))
                adaptedNew = adaptedNew[..^localEol.Length];
            matches.Add(new ResolvedEditMatch(matchStart, matchEnd - matchStart, adaptedNew, i + 1));
            i += needleLines.Length - 1;
        }
        return matches;
    }

    private static bool TryMatchBlockAtLine(
        string rawContent, LineSpan[] lines, int startLineIndex,
        string[] needleNorm, string[] needleWs, bool allowIndentShift,
        out IndentShift shift)
    {
        shift = IndentShift.None;
        var addedPrefix = string.Empty;
        var removedPrefix = string.Empty;
        var shiftEstablished = false;
        var prefixFailed = false;
        var anyTabMixed = false;

        for (var j = 0; j < needleNorm.Length; j++)
        {
            var lineSpan = lines[startLineIndex + j];
            var rawLineSlice = rawContent.Substring(lineSpan.ContentStart, lineSpan.ContentEnd - lineSpan.ContentStart);
            var hayNormLine = NormalizeUnicodeLookalikes(rawLineSlice).TrimEnd(' ', '\t');

            if (!allowIndentShift)
            {
                if (hayNormLine.Length == 0 && needleNorm[j].Length == 0) continue;
                if (!string.Equals(hayNormLine, needleNorm[j], StringComparison.Ordinal))
                    return false;
                continue;
            }

            var hayWsLen = CountLeadingWhitespace(hayNormLine);
            var hayContent = hayNormLine[hayWsLen..];
            if (needleNorm[j].Length == 0)
            {
                if (hayContent.Length != 0) return false;
                continue;
            }

            if (!string.Equals(hayContent, needleNorm[j], StringComparison.Ordinal))
                return false;

            var hayWs = hayNormLine[..hayWsLen];
            var oldWs = needleWs[j];
            if (!anyTabMixed && (hayWs.Contains('\t') || oldWs.Contains('\t')))
                anyTabMixed = true;

            if (prefixFailed) continue;

            if (!shiftEstablished)
            {
                shiftEstablished = true;
                if (hayWs.StartsWith(oldWs, StringComparison.Ordinal))
                    addedPrefix = hayWs[oldWs.Length..];
                else if (oldWs.StartsWith(hayWs, StringComparison.Ordinal))
                    removedPrefix = oldWs[hayWs.Length..];
                else
                    prefixFailed = true;
            }
            else if (addedPrefix.Length > 0)
            {
                if (!hayWs.StartsWith(addedPrefix, StringComparison.Ordinal) ||
                    !hayWs[addedPrefix.Length..].Equals(oldWs, StringComparison.Ordinal))
                    prefixFailed = true;
            }
            else if (removedPrefix.Length > 0)
            {
                if (!oldWs.StartsWith(removedPrefix, StringComparison.Ordinal) ||
                    !oldWs[removedPrefix.Length..].Equals(hayWs, StringComparison.Ordinal))
                    prefixFailed = true;
            }
            else if (!string.Equals(hayWs, oldWs, StringComparison.Ordinal))
            {
                prefixFailed = true;
            }
        }

        if (!allowIndentShift)
            return true;
        if (!prefixFailed && shiftEstablished)
        {
            shift = new IndentShift(addedPrefix, removedPrefix, false, 0, 0, false);
            return true;
        }
        if (anyTabMixed)
            return TryMatchBlockByVisualColumns(rawContent, lines, startLineIndex, needleNorm, needleWs, out shift);
        return false;
    }

    private static bool TryMatchBlockByVisualColumns(
        string rawContent, LineSpan[] lines, int startLineIndex,
        string[] needleNorm, string[] needleWs, out IndentShift shift)
    {
        shift = default;
        ReadOnlySpan<int> candidateWidths = [4, 2];
        foreach (var tabWidth in candidateWidths)
        {
            int? delta = null;
            var tabLines = 0;
            var spaceOnlyLines = 0;
            var ok = true;
            for (var j = 0; j < needleNorm.Length; j++)
            {
                if (needleNorm[j].Length == 0) continue;
                var lineSpan = lines[startLineIndex + j];
                var hayRaw = rawContent.AsSpan(lineSpan.ContentStart, lineSpan.ContentEnd - lineSpan.ContentStart);
                var hayWsLen = CountLeadingWhitespace(hayRaw);
                var hayWs = hayRaw[..hayWsLen];
                var hayCol = VisualIndentColumns(hayWs, tabWidth);
                var oldCol = VisualIndentColumns(needleWs[j].AsSpan(), tabWidth);
                var lineDelta = hayCol - oldCol;
                if (delta is null) delta = lineDelta;
                else if (delta.Value != lineDelta) { ok = false; break; }

                if (hayWs.Contains('\t')) tabLines++;
                else if (hayWs.Length > 0) spaceOnlyLines++;
            }
            if (ok && delta.HasValue)
            {
                shift = new IndentShift(string.Empty, string.Empty, true, tabWidth, delta.Value,
                    TargetUsesTabs: tabLines > 0 && tabLines >= spaceOnlyLines);
                return true;
            }
        }
        return false;
    }

    private static List<ResolvedEditMatch> TryMatchPartialMultiline(
        string rawContent, LineSpan[] lines, string? uniformEol,
        string oldStr, string newStr, int firstLine, int lastLine)
    {
        var lfOld = oldStr.Replace("\r\n", "\n");
        var consumeTrailingEol = lfOld.EndsWith('\n');
        var bodyOld = consumeTrailingEol ? lfOld[..^1] : lfOld;
        var needleLines = bodyOld.Split('\n');
        if (needleLines.Length < 2 || lastLine - firstLine + 1 < needleLines.Length) return [];

        var need0 = NormalizeUnicodeLookalikes(needleLines[0]).TrimEnd(' ', '\t');
        if (need0.Length == 0) return [];
        var need0WsLen = CountLeadingWhitespace(need0);
        var need0Ws = need0[..need0WsLen];
        var need0Content = need0[need0WsLen..];

        var m = needleLines.Length;
        var tailNorm = new string[m - 1];
        var tailWs = new string[m - 1];
        for (var j = 1; j < m; j++)
        {
            var normalized = NormalizeUnicodeLookalikes(needleLines[j]).TrimEnd(' ', '\t');
            var wsLen = CountLeadingWhitespace(normalized);
            tailWs[j - 1] = normalized[..wsLen];
            tailNorm[j - 1] = normalized[wsLen..];
        }

        var matches = new List<ResolvedEditMatch>();
        var limit = lastLine - m + 1;
        for (var i = firstLine; i <= limit; i++)
        {
            var endIdx = i + m - 1;
            var eofMissingTrailingEol = consumeTrailingEol && lines[endIdx].Eol.Length == 0;
            if (eofMissingTrailingEol && endIdx != lines.Length - 1)
                continue;

            var line0Span = lines[i];
            var hay0Raw = rawContent.Substring(line0Span.ContentStart, line0Span.ContentEnd - line0Span.ContentStart);
            var hay0Norm = NormalizeUnicodeLookalikes(hay0Raw).TrimEnd(' ', '\t');
            var hay0WsLen = CountLeadingWhitespace(hay0Norm);
            var hay0Content = hay0Norm[hay0WsLen..];

            int matchStart;
            bool line0MidContent;
            if (hay0Norm.EndsWith(need0, StringComparison.Ordinal))
            {
                var startOffset = hay0Norm.Length - need0.Length;
                line0MidContent = startOffset > hay0WsLen;
                if (line0MidContent && startOffset > 0 && IsIdentChar(hay0Norm[startOffset - 1]) && IsIdentChar(need0[0]))
                    continue;
                matchStart = line0MidContent ? line0Span.ContentStart + startOffset : line0Span.ContentStart;
            }
            else if (need0Content.Length > 0 && string.Equals(hay0Content, need0Content, StringComparison.Ordinal))
            {
                line0MidContent = false;
                matchStart = line0Span.ContentStart;
            }
            else
            {
                continue;
            }

            // 验证中间行与末行，同时要求真正存在“行中起”或“行中止”，避免放行整行不均匀缩进。
            var lastSpan = lines[endIdx];
            var hayLastRaw = rawContent.Substring(lastSpan.ContentStart, lastSpan.ContentEnd - lastSpan.ContentStart);
            var hayLastNorm = NormalizeUnicodeLookalikes(hayLastRaw).TrimEnd(' ', '\t');
            var hayLastWsLen = CountLeadingWhitespace(hayLastNorm);
            var hayLastContent = hayLastNorm[hayLastWsLen..];
            var needLastContent = tailNorm[^1];

            int matchEnd;
            bool lastLineMidContent;
            if (consumeTrailingEol)
            {
                if (!string.Equals(hayLastContent, needLastContent, StringComparison.Ordinal))
                    continue;
                lastLineMidContent = false;
                matchEnd = eofMissingTrailingEol ? lastSpan.ContentEnd : lastSpan.EndWithEol;
            }
            else if (needLastContent.Length == 0)
            {
                if (hayLastContent.Length != 0) continue;
                lastLineMidContent = false;
                matchEnd = lastSpan.ContentStart + hayLastWsLen;
            }
            else if (hayLastContent.StartsWith(needLastContent, StringComparison.Ordinal))
            {
                lastLineMidContent = hayLastContent.Length > needLastContent.Length;
                if (lastLineMidContent &&
                    IsIdentChar(needLastContent[^1]) &&
                    IsIdentChar(hayLastContent[needLastContent.Length]))
                    continue;
                matchEnd = lastSpan.ContentStart + hayLastWsLen + needLastContent.Length;
            }
            else
            {
                continue;
            }

            if (!line0MidContent && !lastLineMidContent)
                continue;

            // 检查续行（及全行起时的第 0 行）的内容与统一缩进平移。
            var shiftLinesHayWs = new List<string>(m);
            var shiftLinesOldWs = new List<string>(m);
            if (!line0MidContent && need0Content.Length > 0)
            {
                shiftLinesHayWs.Add(hay0Norm[..hay0WsLen]);
                shiftLinesOldWs.Add(need0Ws);
            }

            var middleOk = true;
            for (var j = 1; j < m - 1; j++)
            {
                var midSpan = lines[i + j];
                var midRaw = rawContent.Substring(midSpan.ContentStart, midSpan.ContentEnd - midSpan.ContentStart);
                var midNorm = NormalizeUnicodeLookalikes(midRaw).TrimEnd(' ', '\t');
                var midWsLen = CountLeadingWhitespace(midNorm);
                var midContent = midNorm[midWsLen..];
                if (tailNorm[j - 1].Length == 0)
                {
                    if (midContent.Length != 0) { middleOk = false; break; }
                    continue;
                }
                if (!string.Equals(midContent, tailNorm[j - 1], StringComparison.Ordinal))
                {
                    middleOk = false;
                    break;
                }
                shiftLinesHayWs.Add(midNorm[..midWsLen]);
                shiftLinesOldWs.Add(tailWs[j - 1]);
            }
            if (!middleOk) continue;

            if (needLastContent.Length > 0)
            {
                shiftLinesHayWs.Add(hayLastNorm[..hayLastWsLen]);
                shiftLinesOldWs.Add(tailWs[^1]);
            }

            if (!TryComputeUniformShift(shiftLinesHayWs, shiftLinesOldWs, out var shift))
                continue;

            var localEol = uniformEol ?? DetectLocalLineEndingRange(lines, i, endIdx);
            var adaptedNew = BuildLineReplacement(newStr, localEol, shift, skipFirstLineIndent: line0MidContent);
            if (eofMissingTrailingEol && adaptedNew.EndsWith(localEol, StringComparison.Ordinal))
                adaptedNew = adaptedNew[..^localEol.Length];
            matches.Add(new ResolvedEditMatch(matchStart, matchEnd - matchStart, adaptedNew, i + 1));
            i += m - 1;
        }
        return matches;
    }

    private static bool TryComputeUniformShift(List<string> hayWsList, List<string> oldWsList, out IndentShift shift)
    {
        shift = IndentShift.None;
        if (hayWsList.Count == 0) return true;

        var addedPrefix = string.Empty;
        var removedPrefix = string.Empty;
        var prefixOk = true;
        var anyTabMixed = false;
        for (var k = 0; k < hayWsList.Count; k++)
        {
            var hayWs = hayWsList[k];
            var oldWs = oldWsList[k];
            if (hayWs.Contains('\t') || oldWs.Contains('\t')) anyTabMixed = true;
            if (!prefixOk) continue;
            if (k == 0)
            {
                if (hayWs.StartsWith(oldWs, StringComparison.Ordinal))
                    addedPrefix = hayWs[oldWs.Length..];
                else if (oldWs.StartsWith(hayWs, StringComparison.Ordinal))
                    removedPrefix = oldWs[hayWs.Length..];
                else
                    prefixOk = false;
            }
            else if (addedPrefix.Length > 0)
            {
                if (!hayWs.StartsWith(addedPrefix, StringComparison.Ordinal) ||
                    !hayWs[addedPrefix.Length..].Equals(oldWs, StringComparison.Ordinal))
                    prefixOk = false;
            }
            else if (removedPrefix.Length > 0)
            {
                if (!oldWs.StartsWith(removedPrefix, StringComparison.Ordinal) ||
                    !oldWs[removedPrefix.Length..].Equals(hayWs, StringComparison.Ordinal))
                    prefixOk = false;
            }
            else if (!string.Equals(hayWs, oldWs, StringComparison.Ordinal))
            {
                prefixOk = false;
            }
        }

        if (prefixOk)
        {
            shift = new IndentShift(addedPrefix, removedPrefix, false, 0, 0, false);
            return true;
        }
        if (!anyTabMixed) return false;

        ReadOnlySpan<int> candidateWidths = [4, 2];
        foreach (var tabWidth in candidateWidths)
        {
            int? delta = null;
            var tabLines = 0;
            var spaceOnlyLines = 0;
            var ok = true;
            for (var k = 0; k < hayWsList.Count; k++)
            {
                var d = VisualIndentColumns(hayWsList[k].AsSpan(), tabWidth) -
                        VisualIndentColumns(oldWsList[k].AsSpan(), tabWidth);
                if (delta is null) delta = d;
                else if (delta.Value != d) { ok = false; break; }
                if (hayWsList[k].Contains('\t')) tabLines++;
                else if (hayWsList[k].Length > 0) spaceOnlyLines++;
            }
            if (ok && delta.HasValue)
            {
                shift = new IndentShift(string.Empty, string.Empty, true, tabWidth, delta.Value,
                    TargetUsesTabs: tabLines > 0 && tabLines >= spaceOnlyLines);
                return true;
            }
        }
        return false;
    }

    private static string BuildLineReplacement(string newStr, string localEol, IndentShift shift, bool skipFirstLineIndent = false)
    {
        if (newStr.Length == 0) return string.Empty;
        var lfNew = newStr.Replace("\r\n", "\n");
        if (shift.IsIdentity)
            return localEol == "\n" ? lfNew : lfNew.Replace("\n", localEol);

        var trailingEol = lfNew.EndsWith('\n');
        var body = trailingEol ? lfNew[..^1] : lfNew;
        var lines = body.Split('\n');
        var startIdx = skipFirstLineIndent ? 1 : 0;
        var hasAdded = !string.IsNullOrEmpty(shift.AddedPrefix);
        var hasRemoved = !string.IsNullOrEmpty(shift.RemovedPrefix);
        var canStripAll = !shift.UseColumnShift && hasRemoved && AllNonBlankStartWith(lines, shift.RemovedPrefix, startIdx);

        for (var i = startIdx; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                lines[i] = string.Empty;
                continue;
            }
            if (!shift.UseColumnShift)
            {
                if (hasAdded)
                    lines[i] = shift.AddedPrefix + lines[i];
                else if (canStripAll)
                    lines[i] = lines[i][shift.RemovedPrefix.Length..];
            }
            else
            {
                var wsLen = CountLeadingWhitespace(lines[i]);
                var oldCol = VisualIndentColumns(lines[i].AsSpan(0, wsLen), shift.TabWidth);
                var targetCol = Math.Max(0, oldCol + shift.ColumnDelta);
                lines[i] = BuildIndentString(targetCol, shift.TabWidth, shift.TargetUsesTabs) + lines[i][wsLen..];
            }
        }

        var joined = string.Join(localEol, lines);
        return trailingEol ? joined + localEol : joined;
    }

    private static bool AllNonBlankStartWith(string[] lines, string prefix, int startIdx = 0)
    {
        for (var i = startIdx; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i])) continue;
            if (!lines[i].StartsWith(prefix, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    private static int VisualIndentColumns(ReadOnlySpan<char> ws, int tabWidth)
    {
        var col = 0;
        for (var i = 0; i < ws.Length; i++)
            col = ws[i] == '\t' ? col + (tabWidth - (col % tabWidth)) : col + 1;
        return col;
    }

    private static string BuildIndentString(int col, int tabWidth, bool useTabs)
    {
        if (col <= 0) return string.Empty;
        if (!useTabs) return new string(' ', col);
        var tabs = col / tabWidth;
        var spaces = col % tabWidth;
        if (spaces == 0) return new string('\t', tabs);
        if (tabs == 0) return new string(' ', spaces);
        return new string('\t', tabs) + new string(' ', spaces);
    }

    private static bool IsIdentChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_';

    private static int CountLeadingWhitespace(ReadOnlySpan<char> span)
    {
        var i = 0;
        while (i < span.Length && span[i] is ' ' or '\t') i++;
        return i;
    }

    private static string NormalizeUnicodeLookalikes(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!NeedsUnicodeNormalization(text[i])) continue;
            var chars = text.ToCharArray();
            for (var j = i; j < chars.Length; j++)
            {
                chars[j] = chars[j] switch
                {
                    '\u2018' or '\u2019' or '\u201A' or '\u201B' => '\'',
                    '\u201C' or '\u201D' or '\u201E' or '\u201F' => '"',
                    '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => '-',
                    '\u00A0' or (>= '\u2002' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000' => ' ',
                    _ => chars[j],
                };
            }
            return new string(chars);
        }
        return text;
    }

    private static bool NeedsUnicodeNormalization(char c) => c switch
    {
        '\u2018' or '\u2019' or '\u201A' or '\u201B' => true,
        '\u201C' or '\u201D' or '\u201E' or '\u201F' => true,
        '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => true,
        '\u00A0' or (>= '\u2002' and <= '\u200A') or '\u202F' or '\u205F' or '\u3000' => true,
        _ => false,
    };

    private static string AdaptNewLineEndings(string text, string localEol) =>
        localEol == "\n" ? text.Replace("\r\n", "\n") : text.Replace("\r\n", "\n").Replace("\n", localEol);

    private static string DetectLocalLineEndingRange(LineSpan[] lines, int firstIdx, int lastIdx)
    {
        var crlf = 0;
        var lf = 0;
        for (var i = Math.Max(0, firstIdx); i <= Math.Min(lines.Length - 1, lastIdx); i++)
        {
            if (lines[i].Eol == "\r\n") crlf++;
            else if (lines[i].Eol == "\n") lf++;
        }
        if (crlf > 0 || lf > 0) return crlf >= lf ? "\r\n" : "\n";
        return DetectLocalLineEndingAtLine(lines, firstIdx, null);
    }

    private static string DetectLocalLineEndingAtLine(LineSpan[] lines, int lineIndex, string? uniformEol)
    {
        if (uniformEol is not null) return uniformEol;
        if (lines.Length == 0) return "\n";
        var idx = Math.Clamp(lineIndex, 0, lines.Length - 1);
        if (lines[idx].Eol.Length > 0) return lines[idx].Eol;
        for (var d = 1; d < lines.Length; d++)
        {
            if (idx - d >= 0 && lines[idx - d].Eol.Length > 0) return lines[idx - d].Eol;
            if (idx + d < lines.Length && lines[idx + d].Eol.Length > 0) return lines[idx + d].Eol;
        }
        return "\n";
    }

    private static int FindLineNumberAtOffset(LineSpan[] lines, int offset)
    {
        if (lines.Length == 0) return 1;
        var lo = 0;
        var hi = lines.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (offset < lines[mid].ContentStart)
                hi = mid - 1;
            else if (offset >= lines[mid].EndWithEol && mid < lines.Length - 1)
                lo = mid + 1;
            else
                return mid + 1;
        }
        return lines.Length;
    }

    /// <summary>
    /// 供 write_file 覆盖时生成简洁的逐行 diff；超过安全复杂度上限或超时时跳过预览（不影响已写盘内容）。
    /// </summary>
    internal static string BuildTextDiffPreview(string oldText, string newText, int maxChars, CancellationToken ct)
    {
        if (string.Equals(oldText, newText, StringComparison.Ordinal))
            return string.Empty;
        if (oldText.Length > 1024 * 1024 || newText.Length > 1024 * 1024)
            return "（文本超过 1 MiB，已跳过覆盖 diff 预览）";

        var oldLines = oldText.Replace("\r\n", "\n").Split('\n');
        var newLines = newText.Replace("\r\n", "\n").Split('\n');

        var prefix = 0;
        var minLen = Math.Min(oldLines.Length, newLines.Length);
        while (prefix < minLen && string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
            prefix++;

        var suffix = 0;
        while (suffix < minLen - prefix &&
               string.Equals(oldLines[oldLines.Length - 1 - suffix], newLines[newLines.Length - 1 - suffix], StringComparison.Ordinal))
            suffix++;

        var oldMidLen = oldLines.Length - prefix - suffix;
        var newMidLen = newLines.Length - prefix - suffix;
        if ((long)oldMidLen * newMidLen > 2_000_000)
        {
            var contextStart = Math.Max(0, prefix - PreviewContextLines);
            var sbLarge = new StringBuilder();
            sbLarge.AppendLine($"@@ 第 {prefix + 1} 行起大幅改写（原变化 {oldMidLen} 行 → 新 {newMidLen} 行） @@");
            for (var i = contextStart; i < prefix; i++)
                sbLarge.AppendLine($"  {ClipPreviewLine(oldLines[i])}");
            for (var i = 0; i < Math.Min(oldMidLen, MaxPreviewChangedLines); i++)
                sbLarge.AppendLine($"- {ClipPreviewLine(oldLines[prefix + i])}");
            if (oldMidLen > MaxPreviewChangedLines)
                sbLarge.AppendLine($"- ... (其余 {oldMidLen - MaxPreviewChangedLines} 行)");
            for (var i = 0; i < Math.Min(newMidLen, MaxPreviewChangedLines); i++)
                sbLarge.AppendLine($"+ {ClipPreviewLine(newLines[prefix + i])}");
            if (newMidLen > MaxPreviewChangedLines)
                sbLarge.AppendLine($"+ ... (其余 {newMidLen - MaxPreviewChangedLines} 行)");
            return TruncateDiffPreview(sbLarge.ToString().TrimEnd(), maxChars);
        }

        // 标准 LCS 回溯生成局部 hunks（带时间与取消保护）。
        var dp = new int[(oldMidLen + 1) * (newMidLen + 1)];
        var width = newMidLen + 1;
        for (var i = oldMidLen - 1; i >= 0; i--)
        {
            if ((i & 63) == 0 && ct.IsCancellationRequested)
                return string.Empty;
            var oi = oldLines[prefix + i];
            var row = i * width;
            var nextRow = (i + 1) * width;
            for (var j = newMidLen - 1; j >= 0; j--)
            {
                dp[row + j] = string.Equals(oi, newLines[prefix + j], StringComparison.Ordinal)
                    ? dp[nextRow + j + 1] + 1
                    : Math.Max(dp[nextRow + j], dp[row + j + 1]);
            }
        }

        var ops = new List<(char Kind, int OldIdx, int NewIdx)>();
        var a = 0;
        var b = 0;
        while (a < oldMidLen && b < newMidLen)
        {
            if (string.Equals(oldLines[prefix + a], newLines[prefix + b], StringComparison.Ordinal))
            {
                ops.Add((' ', prefix + a, prefix + b));
                a++;
                b++;
            }
            else if (dp[(a + 1) * width + b] >= dp[a * width + b + 1])
            {
                ops.Add(('-', prefix + a, -1));
                a++;
            }
            else
            {
                ops.Add(('+', -1, prefix + b));
                b++;
            }
        }
        while (a < oldMidLen) { ops.Add(('-', prefix + a, -1)); a++; }
        while (b < newMidLen) { ops.Add(('+', -1, prefix + b)); b++; }

        var sb = new StringBuilder();
        var hunkCount = 0;
        var pos = 0;
        while (pos < ops.Count)
        {
            while (pos < ops.Count && ops[pos].Kind == ' ') pos++;
            if (pos >= ops.Count) break;

            var leadStart = Math.Max(0, pos - PreviewContextLines);
            var end = pos;
            var trailingEqual = 0;
            while (end < ops.Count)
            {
                if (ops[end].Kind == ' ')
                {
                    trailingEqual++;
                    if (trailingEqual > PreviewContextLines * 2) break;
                }
                else
                {
                    trailingEqual = 0;
                }
                end++;
            }
            var hunkEnd = Math.Min(ops.Count, trailingEqual > PreviewContextLines * 2 ? end - trailingEqual + PreviewContextLines : end);

            var headerLine = ops[pos].Kind == '+' ? ops[pos].NewIdx + 1 : ops[pos].OldIdx + 1;
            if (hunkCount++ > 0) sb.AppendLine();
            sb.AppendLine($"@@ 第 {headerLine} 行附近变更 @@");
            if (leadStart == 0 && prefix > 0 && pos < PreviewContextLines)
            {
                var preStart = Math.Max(0, prefix - (PreviewContextLines - pos));
                for (var c = preStart; c < prefix; c++)
                    sb.AppendLine($"  {ClipPreviewLine(oldLines[c])}");
            }
            for (var k = leadStart; k < hunkEnd; k++)
            {
                var lineText = ops[k].Kind == '+' ? newLines[ops[k].NewIdx] : oldLines[ops[k].OldIdx];
                sb.AppendLine($"{ops[k].Kind} {ClipPreviewLine(lineText)}");
            }
            if (hunkEnd == ops.Count && suffix > 0)
            {
                var shownTrail = Math.Min(PreviewContextLines, suffix);
                for (var c = 0; c < shownTrail; c++)
                    sb.AppendLine($"  {ClipPreviewLine(oldLines[oldLines.Length - suffix + c])}");
            }

            pos = hunkEnd;
            if (sb.Length >= maxChars) break;
        }

        return TruncateDiffPreview(sb.ToString().TrimEnd(), maxChars);
    }

    private static string TruncateDiffPreview(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        var cut = SafeSliceLength(text, Math.Max(64, maxChars - 40));
        return text[..cut].TrimEnd() + "\n... (覆盖 diff 预览已达展示上限，全文已完整落盘)";
    }

    private const int MaxFuzzyLocatorChars = 1024 * 1024;
    private const int MaxFuzzyLocatorLines = 30_000;
    private const int MaxDiagnosticSnippetLines = 12;
    private const int MaxDiagnosticSnippetChars = 1000;
    private const int MaxDiagnosticLineChars = 240;

    private static readonly HashSet<string> CommonCodeStopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "return", "const", "var", "let", "int", "string", "bool", "void", "public", "private", "internal",
        "protected", "static", "readonly", "sealed", "override", "virtual", "async", "await", "class",
        "struct", "record", "enum", "using", "namespace", "if", "else", "for", "foreach", "while", "switch",
        "case", "break", "continue", "new", "true", "false", "null", "this", "base", "def", "self", "none",
        "from", "import", "pass", "try", "catch", "finally", "throw", "with", "function", "export", "default",
        "the", "and", "not", "out", "ref",
    };

    private static string FormatRawSnippet(
        string rawContent, LineSpan[] lines, int startLine1Based, int endLine1Based,
        int maxLines = MaxDiagnosticSnippetLines, int maxChars = MaxDiagnosticSnippetChars)
    {
        if (lines.Length == 0) return string.Empty;
        var s = Math.Clamp(startLine1Based, 1, lines.Length);
        var e = Math.Clamp(endLine1Based, s, lines.Length);
        var truncatedByLines = false;
        if (e - s + 1 > maxLines)
        {
            e = s + maxLines - 1;
            truncatedByLines = true;
        }

        var sb = new StringBuilder();
        var bodyLines = new List<string>(e - s + 1);
        var usedChars = 0;
        var actualEnd = s - 1;
        for (var lineNo = s; lineNo <= e; lineNo++)
        {
            var span = lines[lineNo - 1];
            var lineText = rawContent.Substring(span.ContentStart, span.ContentEnd - span.ContentStart);
            if (lineText.Length > MaxDiagnosticLineChars)
                lineText = lineText[..SafeSliceLength(lineText, MaxDiagnosticLineChars)] + " …";
            if (bodyLines.Count > 0 && usedChars + lineText.Length + 1 > maxChars)
            {
                truncatedByLines = true;
                break;
            }
            bodyLines.Add(lineText);
            usedChars += lineText.Length + 1;
            actualEnd = lineNo;
        }
        if (bodyLines.Count == 0) return string.Empty;

        var rangeLabel = actualEnd == s ? $"第 {s} 行" : $"第 {s}-{actualEnd} 行";
        sb.AppendLine($"--- {rangeLabel}原文（不含行号前缀）---");
        foreach (var l in bodyLines) sb.AppendLine(l);
        if (truncatedByLines) sb.AppendLine("... (已按诊断上限截断)");
        sb.Append("---");
        return sb.ToString();
    }

    private static string FormatMatchLinePreviews(string rawContent, LineSpan[] lines, IReadOnlyList<ResolvedEditMatch> matches, int maxItems = 5)
    {
        if (lines.Length == 0 || matches.Count == 0) return string.Empty;
        var sb = new StringBuilder();
        var seen = new HashSet<int>();
        var count = 0;
        foreach (var m in matches)
        {
            if (m.LineNumber < 1 || m.LineNumber > lines.Length || !seen.Add(m.LineNumber))
                continue;
            var span = lines[m.LineNumber - 1];
            var text = rawContent.Substring(span.ContentStart, span.ContentEnd - span.ContentStart).Trim();
            if (text.Length > 160)
                text = text[..SafeSliceLength(text, 160)] + " …";
            sb.AppendLine($"- 第 {m.LineNumber} 行: {text}");
            if (++count >= maxItems) break;
        }
        return sb.ToString().TrimEnd();
    }

    private static (int StartLine, int EndLine, double Score)? FindBestCandidateWindow(
        string rawContent, LineSpan[] lines, string oldStr, EditLineScope scope)
    {
        if (rawContent.Length == 0 || rawContent.Length > MaxFuzzyLocatorChars ||
            lines.Length == 0 || lines.Length > MaxFuzzyLocatorLines ||
            string.IsNullOrWhiteSpace(oldStr))
            return null;

        var rawNeedleLines = oldStr.Replace("\r\n", "\n").Split('\n');
        var firstNonBlank = 0;
        while (firstNonBlank < rawNeedleLines.Length && string.IsNullOrWhiteSpace(rawNeedleLines[firstNonBlank]))
            firstNonBlank++;
        var lastNonBlank = rawNeedleLines.Length - 1;
        while (lastNonBlank >= firstNonBlank && string.IsNullOrWhiteSpace(rawNeedleLines[lastNonBlank]))
            lastNonBlank--;
        if (firstNonBlank > lastNonBlank) return null;

        var needleSliceLen = Math.Min(lastNonBlank - firstNonBlank + 1, 20);
        var needleTrimmed = new string[needleSliceLen];
        var nonBlankIndices = new List<int>(needleSliceLen);
        var longestIdx = 0;
        for (var i = 0; i < needleSliceLen; i++)
        {
            needleTrimmed[i] = NormalizeUnicodeLookalikes(rawNeedleLines[firstNonBlank + i]).Trim();
            if (needleTrimmed[i].Length > 0)
            {
                nonBlankIndices.Add(i);
                if (needleTrimmed[i].Length > needleTrimmed[longestIdx].Length)
                    longestIdx = i;
            }
        }
        if (nonBlankIndices.Count == 0) return null;

        // 提取最具区分度的锚点 token（标识符与中文词组）及其所在行偏移。
        var anchors = ExtractAnchorTokens(needleTrimmed);
        var scanFirst = scope.HasBounds ? Math.Max(0, (scope.StartLine ?? 1) - 1) : 0;
        var scanLast = scope.HasBounds ? Math.Min(lines.Length - 1, (scope.EndLine ?? lines.Length) - 1) : lines.Length - 1;
        if (scanFirst > scanLast) return null;

        var topSeeds = new List<(int LineIdx, int Offset, int Weight)>(28);
        if (anchors.Count > 0)
        {
            for (var i = scanFirst; i <= scanLast; i++)
            {
                var span = lines[i];
                if (span.ContentEnd - span.ContentStart == 0) continue;
                var lineSpan = rawContent.AsSpan(span.ContentStart, span.ContentEnd - span.ContentStart);
                var weight = 0;
                var bestOffset = 0;
                var bestTokLen = 0;
                for (var a = 0; a < anchors.Count; a++)
                {
                    var tok = anchors[a];
                    if (lineSpan.IndexOf(tok.Token.AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        weight += tok.Token.Length;
                        if (tok.Token.Length > bestTokLen)
                        {
                            bestTokLen = tok.Token.Length;
                            bestOffset = tok.NeedleOffset;
                        }
                    }
                }
                if (weight > 0)
                    InsertTopSeed(topSeeds, i, bestOffset, weight, 24);
            }
        }

        if (topSeeds.Count == 0 && scanLast - scanFirst + 1 <= 4000)
        {
            var longestNorm = needleTrimmed[longestIdx];
            for (var i = scanFirst; i <= scanLast; i++)
            {
                var span = lines[i];
                if (span.ContentEnd - span.ContentStart == 0) continue;
                var hayTrim = NormalizeUnicodeLookalikes(rawContent.Substring(span.ContentStart, span.ContentEnd - span.ContentStart)).Trim();
                if (hayTrim.Length == 0) continue;
                var sim = ComputeBigramDice(longestNorm, hayTrim);
                if (sim >= 0.30)
                    InsertTopSeed(topSeeds, i, longestIdx, (int)(sim * 1000), 16);
            }
        }
        if (topSeeds.Count == 0) return null;

        var candidateStarts = new HashSet<int>();
        foreach (var seed in topSeeds)
        {
            var aligned = Math.Clamp(seed.LineIdx - seed.Offset, scanFirst, Math.Max(scanFirst, scanLast - needleSliceLen + 1));
            candidateStarts.Add(aligned);
            if (seed.LineIdx != aligned)
                candidateStarts.Add(Math.Clamp(seed.LineIdx, scanFirst, Math.Max(scanFirst, scanLast - needleSliceLen + 1)));
        }

        var longAnchorTokens = new List<string>();
        foreach (var a in anchors)
            if (a.Token.Length >= 8) longAnchorTokens.Add(a.Token);
        double bestScore = 0;
        var bestStart = -1;
        var bestEnd = -1;
        var bestHasLongToken = false;

        foreach (var start in candidateStarts)
        {
            var end = Math.Min(scanLast, start + needleSliceLen - 1);
            var sumSim = 0.0;
            var hasLongHit = false;
            foreach (var nIdx in nonBlankIndices)
            {
                var nLine = needleTrimmed[nIdx];
                var bestLineSim = 0.0;
                var targetIdx = start + nIdx;
                var lo = Math.Max(scanFirst, targetIdx - 1);
                var hi = Math.Min(scanLast, targetIdx + 1);
                for (var h = lo; h <= hi; h++)
                {
                    var sp = lines[h];
                    if (sp.ContentEnd <= sp.ContentStart) continue;
                    var hayTrim = NormalizeUnicodeLookalikes(rawContent.Substring(sp.ContentStart, sp.ContentEnd - sp.ContentStart)).Trim();
                    if (hayTrim.Length == 0) continue;
                    var s = string.Equals(nLine, hayTrim, StringComparison.Ordinal)
                        ? 1.0
                        : string.Equals(nLine, hayTrim, StringComparison.OrdinalIgnoreCase)
                            ? 0.95
                            : ComputeBigramDice(nLine, hayTrim);
                    if (s > bestLineSim) bestLineSim = s;
                    if (!hasLongHit && longAnchorTokens.Count > 0)
                    {
                        foreach (var lt in longAnchorTokens)
                        {
                            if (hayTrim.Contains(lt, StringComparison.OrdinalIgnoreCase))
                            {
                                hasLongHit = true;
                                break;
                            }
                        }
                    }
                }
                sumSim += bestLineSim;
            }

            var avgScore = sumSim / nonBlankIndices.Count;
            if (hasLongHit) avgScore = Math.Min(1.0, avgScore + 0.06);
            if (avgScore > bestScore)
            {
                bestScore = avgScore;
                bestStart = start;
                bestEnd = end;
                bestHasLongToken = hasLongHit;
            }
        }

        if (bestStart < 0) return null;
        if (bestScore >= 0.45 || (bestHasLongToken && bestScore >= 0.35))
            return (bestStart + 1, bestEnd + 1, bestScore);
        return null;
    }

    private static List<(string Token, int NeedleOffset)> ExtractAnchorTokens(string[] needleTrimmed)
    {
        var map = new Dictionary<string, (string Token, int Offset)>(StringComparer.OrdinalIgnoreCase);
        var fallback = new Dictionary<string, (string Token, int Offset)>(StringComparer.OrdinalIgnoreCase);

        for (var idx = 0; idx < needleTrimmed.Length; idx++)
        {
            var line = needleTrimmed[idx];
            var i = 0;
            while (i < line.Length)
            {
                if (IsIdentChar(line[i]))
                {
                    var start = i;
                    while (i < line.Length && IsIdentChar(line[i])) i++;
                    if (i - start >= 3)
                    {
                        var tok = line[start..i];
                        fallback.TryAdd(tok, (tok, idx));
                        if (!CommonCodeStopwords.Contains(tok))
                            map.TryAdd(tok, (tok, idx));
                    }
                    continue;
                }
                if (line[i] >= '\u4E00' && line[i] <= '\u9FFF')
                {
                    var start = i;
                    while (i < line.Length && line[i] >= '\u4E00' && line[i] <= '\u9FFF') i++;
                    if (i - start >= 2)
                    {
                        var tok = line[start..i];
                        fallback.TryAdd(tok, (tok, idx));
                        map.TryAdd(tok, (tok, idx));
                    }
                    continue;
                }
                i++;
            }
        }

        var source = map.Count > 0 ? map.Values : fallback.Values;
        var list = new List<(string Token, int NeedleOffset)>(source);
        list.Sort(static (a, b) => b.Token.Length.CompareTo(a.Token.Length));
        if (list.Count > 12) list.RemoveRange(12, list.Count - 12);
        return list;
    }

    private static void InsertTopSeed(List<(int LineIdx, int Offset, int Weight)> seeds, int lineIdx, int offset, int weight, int capacity)
    {
        if (seeds.Count < capacity)
        {
            seeds.Add((lineIdx, offset, weight));
            return;
        }
        var minIdx = 0;
        var minWeight = seeds[0].Weight;
        for (var i = 1; i < seeds.Count; i++)
        {
            if (seeds[i].Weight < minWeight)
            {
                minWeight = seeds[i].Weight;
                minIdx = i;
            }
        }
        if (weight > minWeight)
            seeds[minIdx] = (lineIdx, offset, weight);
    }

    private static double ComputeBigramDice(string a, string b)
    {
        if (a.Length == 0 || b.Length == 0) return 0;
        if (a.Length == 1 || b.Length == 1)
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0;

        var nA = Math.Min(a.Length - 1, 256);
        var nB = Math.Min(b.Length - 1, 256);
        Span<int> bigA = stackalloc int[nA];
        Span<int> bigB = stackalloc int[nB];
        for (var i = 0; i < nA; i++)
            bigA[i] = (char.ToLowerInvariant(a[i]) << 16) | char.ToLowerInvariant(a[i + 1]);
        for (var i = 0; i < nB; i++)
            bigB[i] = (char.ToLowerInvariant(b[i]) << 16) | char.ToLowerInvariant(b[i + 1]);
        bigA.Sort();
        bigB.Sort();

        var ia = 0;
        var ib = 0;
        var common = 0;
        while (ia < nA && ib < nB)
        {
            if (bigA[ia] == bigB[ib])
            {
                common++;
                ia++;
                ib++;
            }
            else if (bigA[ia] < bigB[ib]) ia++;
            else ib++;
        }
        return (2.0 * common) / (nA + nB);
    }
}
