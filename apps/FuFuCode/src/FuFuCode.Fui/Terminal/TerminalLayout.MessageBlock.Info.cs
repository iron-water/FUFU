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
    private sealed partial class MessageBlock
    {
        private bool TryBuildStructuredInfoRows(string text, int safeCols, string? projectRoot)
        {
            if (safeCols < 12 || !text.Contains('\n')) return false;
            var rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
            if (rawLines.Length < 2) return false;
            var first = TerminalText.Clean(rawLines[0]).Trim();
            if (first.Length == 0) return false;

            if (first.StartsWith("FUI doctor", StringComparison.Ordinal))
            {
                BuildDoctorRows(rawLines, safeCols);
                return true;
            }

            if (LooksLikeDiffBlock(first, rawLines))
            {
                BuildDiffInfoRows(first, rawLines, safeCols, projectRoot);
                return true;
            }

            if (LooksLikeFilePreview(first, rawLines, out var filePath))
            {
                BuildFilePreviewRows(first, filePath, rawLines, safeCols, projectRoot);
                return true;
            }

            if (LooksLikeKeyValueDashboard(first, rawLines))
            {
                BuildDashboardInfoRows(first, rawLines, safeCols);
                return true;
            }

            return false;
        }

        private void BuildDoctorRows(string[] rawLines, int columns)
        {
            const string rail = "│  ";
            var inner = Math.Max(1, columns - 3);
            _rows.Add(new(TerminalText.Clip("╭── ⓘ FUI doctor", columns), Ink.ToolTitle,
                Spans: StyledSpanList.From([new("╭── ", Ink.ToolBorder), new("ⓘ ", Ink.Tool), new("FUI doctor", Ink.ToolTitle)])));

            for (var i = 1; i < rawLines.Length; i++)
            {
                var line = TerminalText.Clean(rawLines[i]).TrimEnd();
                if (line.Length == 0) continue;
                var trimmedStart = line.TrimStart();
                if (line.StartsWith("  ", StringComparison.Ordinal))
                {
                    AddWrappedRailText(trimmedStart, DoctorValueInk(trimmedStart), columns, inner);
                    continue;
                }
                var split = IndexOfDoubleSpace(line);
                if (split > 0)
                {
                    var gap = split;
                    while (gap < line.Length && line[gap] == ' ') gap++;
                    var labelCol = line[..gap];
                    var value = line[gap..];
                    var valInk = DoctorValueInk(value);
                    var labelW = TerminalText.Width(labelCol);
                    if (labelW < inner - 4)
                    {
                        var valBudget = inner - labelW;
                        var wrapped = new List<TerminalText.Slice>();
                        TerminalText.Wrap(value, valBudget, 0, wrapped);
                        var padLabel = new string(' ', labelW);
                        for (var k = 0; k < wrapped.Count; k++)
                        {
                            var prefixLabel = k == 0 ? labelCol : padLabel;
                            var rowText = TerminalText.Clip(rail + prefixLabel + wrapped[k].Text, columns);
                            _rows.Add(new(rowText, valInk, Spans: StyledSpanList.From([
                                new(rail, Ink.ToolBorder),
                                new(prefixLabel, Ink.ToolPath),
                                new(wrapped[k].Text, valInk)
                            ])));
                        }
                        continue;
                    }
                }
                AddWrappedRailText(line, DoctorValueInk(line), columns, inner);
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void BuildDiffInfoRows(string first, string[] rawLines, int columns, string? projectRoot)
        {
            var inner = Math.Max(1, columns - 3);
            var shortFirst = TerminalLayout.ShortenPathsInText(first, projectRoot);
            var spans = new List<StyledSpan>
            {
                new("╭── ", Ink.ToolBorder),
                new("≡ 差异  ", Ink.ToolTitle),
                new(TerminalText.Clip(shortFirst, Math.Max(1, columns - 10)), Ink.ToolTarget)
            };
            var head = StyledSpanList.From(spans);
            _rows.Add(new(TerminalText.Clip(head.Text, columns), Ink.ToolTitle, Spans: head));

            const int maxRows = 240;
            for (var i = 1; i < rawLines.Length; i++)
            {
                if (_rows.Count >= maxRows)
                {
                    AddWrappedRailText("… [差异显示已截断]", Ink.ToolWarn, columns, inner);
                    break;
                }
                var clean = TerminalText.Clean(rawLines[i]).TrimEnd();
                var ink = clean.StartsWith("@@ ", StringComparison.Ordinal) ? Ink.Tool
                    : clean.StartsWith("diff --git ", StringComparison.Ordinal) ||
                      clean.StartsWith("index ", StringComparison.Ordinal) ||
                      clean.StartsWith("--- ", StringComparison.Ordinal) ||
                      clean.StartsWith("+++ ", StringComparison.Ordinal) ? Ink.DiffMeta
                    : clean.StartsWith('+') ? Ink.DiffAdded
                    : clean.StartsWith('-') ? Ink.DiffRemoved
                    : clean.StartsWith("… ", StringComparison.Ordinal) ? Ink.ToolWarn
                    : Ink.ToolTarget;
                AddWrappedRailText(clean, ink, columns, inner);
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void BuildFilePreviewRows(string first, string filePath, string[] rawLines, int columns, string? projectRoot)
        {
            const string rail = "│  ";
            var inner = Math.Max(1, columns - 3);
            var shortHead = TerminalLayout.ShortenPathsInText(first, projectRoot);
            var headSpans = new List<StyledSpan>
            {
                new("╭── ", Ink.ToolBorder),
                new("≡ 预览  ", Ink.ToolTitle),
                new(TerminalText.Clip(shortHead, Math.Max(1, columns - 10)), Ink.ToolTarget)
            };
            var head = StyledSpanList.From(headSpans);
            _rows.Add(new(TerminalText.Clip(head.Text, columns), Ink.ToolTitle, Spans: head));

            var lang = DetectSyntaxLanguage(filePath);
            const int maxRows = 240;
            for (var i = 1; i < rawLines.Length; i++)
            {
                if (_rows.Count >= maxRows)
                {
                    AddWrappedRailText("… [预览显示已截断]", Ink.ToolWarn, columns, inner);
                    break;
                }
                var clean = TerminalText.Clean(rawLines[i]);
                if (lang is not null)
                {
                    var hi = SyntaxHighlighter.Highlight(clean, lang);
                    foreach (var wrapped in StyledText.Wrap(hi, inner))
                    {
                        if (_rows.Count >= maxRows) break;
                        _rows.Add(ToolIndented(new ScreenRow(wrapped.Text, Ink.Code, Spans: wrapped.Spans), rail, Ink.ToolBorder));
                    }
                }
                else
                {
                    AddWrappedRailText(clean, Ink.ToolTarget, columns, inner);
                }
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void BuildDashboardInfoRows(string first, string[] rawLines, int columns)
        {
            const string rail = "│  ";
            var inner = Math.Max(1, columns - 3);
            var hasStandaloneTitle = IndexOfDoubleSpace(first) < 0 && !first.Contains('：') && !first.StartsWith("会话", StringComparison.Ordinal);
            var title = hasStandaloneTitle ? first : "会话与状态";
            _rows.Add(new(TerminalText.Clip("╭── ⓘ " + title, columns), Ink.ToolTitle,
                Spans: StyledSpanList.From([new("╭── ", Ink.ToolBorder), new("ⓘ ", Ink.Tool), new(TerminalText.Clip(title, Math.Max(1, columns - 6)), Ink.ToolTitle)])));

            var start = hasStandaloneTitle ? 1 : 0;
            for (var i = start; i < rawLines.Length; i++)
            {
                var clean = TerminalText.Clean(rawLines[i]).TrimEnd();
                if (clean.Length == 0) continue;
                var sep = IndexOfDoubleSpace(clean);
                if (sep > 0)
                {
                    var gap = sep;
                    while (gap < clean.Length && clean[gap] == ' ') gap++;
                    var key = clean[..gap];
                    var val = clean[gap..];
                    var labelW = TerminalText.Width(key);
                    if (labelW < inner - 4)
                    {
                        var valBudget = inner - labelW;
                        var wrapped = new List<TerminalText.Slice>();
                        TerminalText.Wrap(val, valBudget, 0, wrapped);
                        var padKey = new string(' ', labelW);
                        var valInk = DoctorValueInk(val);
                        for (var k = 0; k < wrapped.Count; k++)
                        {
                            var prefixKey = k == 0 ? key : padKey;
                            _rows.Add(new(TerminalText.Clip(rail + prefixKey + wrapped[k].Text, columns), valInk,
                                Spans: StyledSpanList.From([new(rail, Ink.ToolBorder), new(prefixKey, Ink.ToolPath), new(wrapped[k].Text, valInk)])));
                        }
                        continue;
                    }
                }
                AddWrappedRailText(clean, DoctorValueInk(clean), columns, inner);
            }
            if (columns >= 4)
                _rows.Add(new("╰──", Ink.ToolBorder, Spans: StyledSpanList.From([new("╰──", Ink.ToolBorder)])));
        }

        private void AddWrappedRailText(string text, Ink ink, int columns, int inner)
        {
            const string rail = "│  ";
            if (text.Length == 0)
            {
                _rows.Add(new(rail, ink, Spans: StyledSpanList.From([new(rail, Ink.ToolBorder)])));
                return;
            }
            var pieces = new List<TerminalText.Slice>();
            TerminalText.Wrap(text, inner, 0, pieces);
            foreach (var p in pieces)
            {
                _rows.Add(new(TerminalText.Clip(rail + p.Text, columns), ink,
                    Spans: StyledSpanList.From([new(rail, Ink.ToolBorder), new(p.Text, ink)])));
            }
        }

        private static int IndexOfDoubleSpace(string line) => line.IndexOf("  ", StringComparison.Ordinal);

        private static Ink DoctorValueInk(string text)
        {
            if (text.Contains('✗') || text.Contains("失败") || text.Contains("错误") || text.Contains("不可用"))
                return Ink.ToolError;
            if (text.Contains('⚠') || text.Contains("未安装") || text.Contains("降级") || text.Contains("缺失") ||
                text.Contains("未配置") || text.Contains("过旧"))
                return Ink.ToolWarn;
            if (text.Contains('✓') || text.Contains("可用") || text.Contains("正常") || text.Contains("已连接"))
                return Ink.ToolSuccess;
            return Ink.ToolTarget;
        }

        private static bool LooksLikeDiffBlock(string first, string[] rawLines)
        {
            if (first.StartsWith("diff --git ", StringComparison.Ordinal) ||
                first.StartsWith("差异", StringComparison.Ordinal) ||
                (first.Contains(" · +", StringComparison.Ordinal) && first.Contains(" -", StringComparison.Ordinal)))
                return true;
            for (var i = 1; i < Math.Min(rawLines.Length, 16); i++)
            {
                var t = rawLines[i];
                if (t.StartsWith("@@ ", StringComparison.Ordinal) || t.StartsWith("diff --git ", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static bool LooksLikeFilePreview(string first, string[] rawLines, out string path)
        {
            path = "";
            if (rawLines.Length < 2) return false;
            if (first.StartsWith('-') || first.StartsWith('*') || first.StartsWith('#') || first.StartsWith('['))
                return false;
            var metaSep = first.IndexOf(" · ", StringComparison.Ordinal);
            var candidate = (metaSep > 0 ? first[..metaSep] : first).Trim();
            if (candidate.Length == 0 || candidate.Contains(' ')) return false;
            if (!(candidate.Contains('/') || candidate.Contains('\\') || Path.GetExtension(candidate).Length is >= 2 and <= 8))
                return false;
            path = candidate;
            return true;
        }

        private static bool LooksLikeKeyValueDashboard(string first, string[] rawLines)
        {
            if (first.StartsWith("会话  ", StringComparison.Ordinal) ||
                first.StartsWith("运行中 · ", StringComparison.Ordinal))
                return true;
            var kvCount = 0;
            for (var i = 0; i < Math.Min(rawLines.Length, 8); i++)
            {
                var line = rawLines[i].TrimEnd();
                if (IndexOfDoubleSpace(line) > 0 && !line.StartsWith("  ", StringComparison.Ordinal))
                    kvCount++;
            }
            return kvCount >= 3;
        }

        private static string? DetectSyntaxLanguage(string path)
        {
            var ext = Path.GetExtension(path).ToLowerInvariant();
            return ext switch
            {
                ".cs" or ".csx" => "csharp",
                ".ts" or ".tsx" => "typescript",
                ".js" or ".jsx" or ".mjs" or ".cjs" => "javascript",
                ".json" or ".jsonc" => "json",
                ".py" or ".pyi" => "python",
                ".sh" or ".bash" or ".zsh" => "bash",
                ".ps1" or ".psm1" => "powershell",
                ".rs" => "rust",
                ".go" => "go",
                ".sql" => "sql",
                ".diff" or ".patch" => "diff",
                _ => null
            };
        }

        private IReadOnlyList<ScreenRow> ToolBodyRows(ToolCardSection section, int width,
            ImageCells? cell, Func<string, ResolvedImage?>? resolveImage,
            MarkdownRenderOptions? markdownOptions = null, FormulaRenderOptions? mathOptions = null, string? projectRoot = null)
        {
            var imageSyntax = section.Lines.Any(line => line.Language is null &&
                (MarkdownImages.MayContainImage(line.Text) || MarkdownImages.MayContainDataUri(line.Text) || RichRows.MayContainDiagramFile(line.Text)));
            if (section.Markdown || imageSyntax)
            {
                _rich ??= new();
                _rich.Project(string.Join('\n', section.Lines.Select(line => line.Text)), width, cell,
                    allowMarkdown: section.Markdown, allowMath: section.Markdown, resolveImage,
                    attached: null, Ink.Tool, markdownOptions, mathOptions, projectRoot);
                var rows = new List<ScreenRow>(_rich.Rows.Count);
                foreach (var item in _rich.Rows)
                    rows.Add(item with { Ink = item.Ink == Ink.Plain ? Ink.Tool : item.Ink });
                return rows;
            }

            var output = new List<ScreenRow>();
            foreach (var line in section.Lines)
            {
                var clean = TerminalText.Clean(line.Text);
                if (line.Language is { Length: > 0 } language)
                {
                    var spans = SyntaxHighlighter.Highlight(clean, language);
                    foreach (var wrapped in StyledText.Wrap(spans, width))
                        output.Add(new(wrapped.Text, line.Ink == Ink.Tool ? Ink.Code : line.Ink,
                            Spans: wrapped.Spans));
                    continue;
                }

                var pieces = new List<TerminalText.Slice>();
                TerminalText.Wrap(clean, width, 0, pieces);
                for (var k = 0; k < pieces.Count; k++)
                    output.Add(new ScreenRow(pieces[k].Text, line.Ink));
            }
            return output;
        }

        private static ScreenRow ToolIndented(ScreenRow row, string prefix, Ink prefixInk) =>
            row with
            {
                Text = prefix + row.Text,
                ImageIndent = row.ImageIndent + TerminalText.Width(prefix),
                Spans = row.Spans is not null
                    ? FrameSpans(row, prefix, "", -1, prefixInk)
                    : StyledSpanList.From([new(prefix, prefixInk), new(row.Text, row.Ink)])
            };

        private static string ToolTitle(ToolCardView tool, bool collapsed, bool detailed, int columns)
        {
            var available = Math.Max(1, columns - 4);
            var title = $"工具 {(collapsed ? "▸" : detailed ? "≡" : "▾")} {tool.Verb}";

            void Add(string value, bool clip = false)
            {
                if (string.IsNullOrWhiteSpace(value)) return;
                var separator = " · ";
                var remaining = available - TerminalText.Width(title) - TerminalText.Width(separator);
                if (remaining <= 0) return;
                var shown = clip ? TerminalText.Clip(value, remaining) : value;
                if (TerminalText.Width(shown) > remaining) return;
                title += separator + shown;
            }

            Add(tool.StatusLabel);
            if (!string.Equals(tool.ToolName, tool.Verb, StringComparison.Ordinal))
                Add(TerminalText.Clip(tool.ToolName, 24));
            if (tool.Target is { } target) Add(target, clip: true);
            foreach (var stat in tool.Stats) Add(stat);
            return TerminalText.Clip(title, available);
        }

        private static Ink RoleInk(string kind) => kind switch
        {
            "user" => Ink.User,
            "assistant" => Ink.Assistant,
            "thinking" => Ink.Thinking,
            "tool" => Ink.Tool,
            "approval" => Ink.Approval,
            "error" => Ink.Error,
            _ => Ink.Info
        };

        private static string RoleTitle(string kind) => kind switch
        {
            "user" => "",
            "assistant" => "FUMO",
            "approval" => "许可",
            "error" => "错误",
            _ => "信息"
        };

        private static string CompactLabel(string kind) => kind switch
        {
            "user" => "› ",
            "assistant" => "FUMO › ",
            "thinking" => "思考 › ",
            "approval" => "许可 › ",
            "error" => "错误 › ",
            _ => "· "
        };
    }
}
