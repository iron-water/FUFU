using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private FuiRichViewport? _richViewport;
    private bool _richViewportFocused;
    private double _richViewportRatio = 0.44;
    private bool _draggingRichViewport;
    private int _richDragLastCol;
    private int _richDragLastRow;
    private readonly Dictionary<string, int> _richPanX = new(StringComparer.Ordinal);
    private readonly HashSet<string> _richTextModeKeys = new(StringComparer.Ordinal);
    private long _richModeVersion;

    private FuiRichViewport? VisibleRichViewport =>
        _approvals.Count == 0 && _dialog is null && _picker is null && _inlineEdit is null
            ? _richViewport
            : null;

    private FuiRichViewport? FullscreenRichViewport =>
        VisibleRichViewport is { Docked: false } rv ? rv : null;

    private FuiRichViewport? DockedRichViewport =>
        VisibleRichViewport is { Docked: true } rv ? rv : null;

    internal void OpenRichViewport(FuiRichBlock block, bool? dockedOverride = null)
    {
        ArgumentNullException.ThrowIfNull(block);
        _transcriptSelection = null;
        _selectingTranscript = false;
        ClosePicker();
        CloseCompletion();
        _inlineEdit = null;
        var keepDocked = dockedOverride ?? (_richViewport?.Docked == true);
        _richViewport = new FuiRichViewport(block, preferImage: block.SupportsImageMode && block.IsCurrentlyImage, docked: keepDocked);
        _richViewportFocused = true;
        Dirty = true;
    }

    internal void OpenToolInspector(int blockIndex)
    {
        if (blockIndex < 0 || blockIndex >= _lines.Count || _lines[blockIndex].Kind != "tool")
            return;
        var block = FuiInspectorDocumentBuilder.BuildForTool(_lines[blockIndex], blockIndex, _active.Project);
        OpenRichViewport(block);
        _status = $"审阅工具：{block.Title}";
    }

    internal void OpenFileInspector(string fileUriOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileUriOrPath)) return;
        var extraRoots = CurrentAdditionalDirectories is { Count: > 0 } dirs
            ? dirs.Select(d => d.Path).ToArray()
            : null;
        var block = FuiInspectorDocumentBuilder.BuildForFile(fileUriOrPath, _active.Project, extraRoots);
        OpenRichViewport(block);
        _status = $"审阅文件：{block.Title}";
    }

    internal void CloseRichViewport()
    {
        if (_richViewport is null) return;
        _richViewport = null;
        _richViewportFocused = false;
        _draggingRichViewport = false;
        _status = "已返回对话";
        Dirty = true;
    }

    private void HandleRichBlockAction(string action, FuiRichBlock block)
    {
        if (action.StartsWith("rich:expand:", StringComparison.Ordinal))
        {
            OpenRichViewport(block);
            return;
        }
        if (action.StartsWith("rich:mode:", StringComparison.Ordinal))
        {
            if (!_richTextModeKeys.Remove(block.Key))
                _richTextModeKeys.Add(block.Key);
            _richPanX.Remove(block.Key);
            _richModeVersion++;
            _status = block.IsCurrentlyImage ? "已切换为字符排版" : "已切换为图形渲染";
            Dirty = true;
            return;
        }
        if (action.StartsWith("rich:copy:", StringComparison.Ordinal))
        {
            CopyRichBlockSource(block);
        }
    }

    private void CopyRichBlockSource(FuiRichBlock block, string? explicitContent = null)
    {
        var payload = !string.IsNullOrEmpty(explicitContent)
            ? explicitContent
            : !string.IsNullOrEmpty(block.Source)
                ? block.Source
                : block.LocalFilePath;
        if (string.IsNullOrEmpty(payload)) return;
        var res = _clipboard.CopyText(payload);
        _osc52Copy?.Invoke(payload);
        var kindLabel = !string.IsNullOrEmpty(explicitContent) || !string.IsNullOrEmpty(block.Source)
            ? $"{block.Title} 全文（{payload.Length} 字符）"
            : $"{block.Title} 路径";
        var msg = res.Success || _osc52Copy is not null
            ? $"已复制 {kindLabel}"
            : $"复制失败：{res.Error ?? "未知原因"}";
        _status = msg;
        if (_richViewport is not null) _richViewport.StatusMessage = msg;
        Dirty = true;
    }

    private void OpenRichViewportExternal(FuiRichViewport rv)
    {
        if (rv.ActiveExternalTarget is { Length: > 0 } target)
        {
            var opened = _openLink(target);
            _status = opened.Message;
            rv.StatusMessage = opened.Message;
            Dirty = true;
            return;
        }

        var content = rv.ActiveCopyContent;
        if (string.IsNullOrEmpty(content))
        {
            rv.StatusMessage = "当前视图无可外部打开的目标";
            Dirty = true;
            return;
        }

        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "fui-inspect");
            Directory.CreateDirectory(dir);
            Span<byte> hash = stackalloc byte[32];
            SHA256.HashData(Encoding.UTF8.GetBytes(rv.Block.Key + "|" + (rv.ActiveTab?.Id ?? "raw") + "|" + content.Length), hash);
            var ext = rv.ActiveTempExtension;
            if (!ext.StartsWith('.')) ext = "." + ext;
            var filePath = Path.Combine(dir, "fui-" + Convert.ToHexString(hash[..6]).ToLowerInvariant() + ext);
            File.WriteAllText(filePath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            var uri = FuiFileLinks.BuildFileUri(filePath);
            var opened = _openLink(uri);
            _status = opened.Message;
            rv.StatusMessage = opened.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var err = "写入临时审阅文件失败：" + ex.Message;
            _status = err;
            rv.StatusMessage = err;
        }
        Dirty = true;
    }

    private bool TryPanInlineRichBlock(MouseEvent mouse, int horizDir)
    {
        if (_lastFrame?.Mouse?.RichBlockHits is not { Length: > 0 } hits) return false;
        var chatOffsetX = _lastFrame.Mouse.ChatOffsetX;
        var chatWidth = _lastFrame.Mouse.ChatWidth > 0 ? _lastFrame.Mouse.ChatWidth : Math.Max(1, _lastFrame.Width - chatOffsetX);
        var chatCol = mouse.Column - chatOffsetX;
        if (chatCol < 0 || chatCol >= chatWidth) return false;
        foreach (var hit in hits)
        {
            if (mouse.Row < hit.RowStart || mouse.Row > hit.RowEnd) continue;
            var block = hit.Block;
            if (!block.AllowInlinePan || block.NaturalTextWidth <= chatWidth) return false;
            var cur = _richPanX.TryGetValue(block.Key, out var existing) ? existing : 0;
            var maxPan = Math.Max(0, block.NaturalTextWidth - Math.Max(1, chatWidth - (chatWidth >= 24 ? 3 : 0)));
            var step = mouse.Alt ? 16 : 6;
            var next = Math.Clamp(cur + horizDir * step, 0, maxPan);
            if (next == cur) return true;
            _richPanX[block.Key] = next;
            _status = $"{block.Title} 横向滑动：{next + 1}/{maxPan + 1}";
            Dirty = true;
            return true;
        }
        return false;
    }

    private void HandleRichViewportAction(string action)
    {
        if (_richViewport is not { } rv) return;
        rv.StatusMessage = null;
        if (action.StartsWith("rv:tab:", StringComparison.Ordinal) &&
            int.TryParse(action.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var tabIdx))
        {
            rv.SelectTab(tabIdx);
            Dirty = true;
            return;
        }
        switch (action)
        {
            case "rv:close": CloseRichViewport(); break;
            case "rv:zoom-in": rv.ZoomBy(25); break;
            case "rv:zoom-out": rv.ZoomBy(-25); break;
            case "rv:fit": rv.ResetFit(); break;
            case "rv:mode": rv.CycleMode(); break;
            case "rv:wrap": rv.ToggleWrap(); break;
            case "rv:search": rv.BeginSearch(); break;
            case "rv:open": OpenRichViewportExternal(rv); break;
            case "rv:dock":
                rv.ToggleDocked();
                _richViewportFocused = true;
                _status = rv.Docked ? "已停靠至右侧分屏（按 D 恢复全屏）" : "已切换为全屏审阅";
                break;
            case "rv:copy": CopyRichBlockSource(rv.Block, rv.ActiveCopyContent); break;
        }
        Dirty = true;
    }

    private void RichViewportKey(ConsoleKeyInfo key)
    {
        if (_richViewport is not { } rv) return;
        if (rv.HandlePromptKey(key))
        {
            Dirty = true;
            return;
        }
        rv.StatusMessage = null;
        var shift = key.Modifiers.HasFlag(ConsoleModifiers.Shift);
        var stepX = shift ? 16 : 6;
        var stepY = shift ? 8 : 2;
        switch (key.Key)
        {
            case ConsoleKey.Escape:
            case ConsoleKey.Q:
                CloseRichViewport();
                return;
            case ConsoleKey.LeftArrow:
            case ConsoleKey.H:
                rv.PanBy(-stepX, 0);
                break;
            case ConsoleKey.RightArrow:
            case ConsoleKey.L:
                rv.PanBy(stepX, 0);
                break;
            case ConsoleKey.UpArrow:
            case ConsoleKey.K:
                rv.PanBy(0, -stepY);
                break;
            case ConsoleKey.DownArrow:
            case ConsoleKey.J:
                rv.PanBy(0, stepY);
                break;
            case ConsoleKey.PageUp:
                rv.PanBy(0, -16);
                break;
            case ConsoleKey.PageDown:
                rv.PanBy(0, 16);
                break;
            case ConsoleKey.Home:
                rv.ResetPan();
                break;
            case ConsoleKey.End:
                rv.PanBy(0, 100000);
                break;
            case ConsoleKey.Tab:
                if (rv.Tabs.Count > 1) rv.CycleTab(shift ? -1 : 1);
                break;
            case ConsoleKey.W:
                rv.ToggleWrap();
                break;
            case ConsoleKey.D:
                rv.ToggleDocked();
                _richViewportFocused = true;
                _status = rv.Docked ? "已停靠至右侧分屏（按 D 恢复全屏）" : "已切换为全屏审阅";
                break;
            case ConsoleKey.O:
                OpenRichViewportExternal(rv);
                return;
            case ConsoleKey.G:
                if (rv.Mode != FuiRichViewportMode.Image) rv.BeginGotoLine();
                break;
            case ConsoleKey.N:
                if (rv.Mode != FuiRichViewportMode.Image) rv.NextMatch(shift ? -1 : 1);
                break;
            case ConsoleKey.M:
                rv.CycleMode();
                break;
            case ConsoleKey.C:
                CopyRichBlockSource(rv.Block, rv.ActiveCopyContent);
                break;
            case ConsoleKey.D0:
            case ConsoleKey.NumPad0:
                rv.ResetFit();
                break;
            case ConsoleKey.Add:
            case ConsoleKey.OemPlus:
                if (rv.Mode == FuiRichViewportMode.Image) rv.ZoomBy(25);
                break;
            case ConsoleKey.Subtract:
            case ConsoleKey.OemMinus:
                if (rv.Mode == FuiRichViewportMode.Image) rv.ZoomBy(-25);
                break;
            default:
                if (key.KeyChar == '/')
                {
                    if (rv.Mode != FuiRichViewportMode.Image) rv.BeginSearch();
                }
                else if (key.KeyChar == ':')
                {
                    if (rv.Mode != FuiRichViewportMode.Image) rv.BeginGotoLine();
                }
                else if (key.KeyChar == '[')
                {
                    if (rv.Tabs.Count > 1) rv.CycleTab(-1);
                }
                else if (key.KeyChar == ']')
                {
                    if (rv.Tabs.Count > 1) rv.CycleTab(1);
                }
                else if (key.KeyChar is '+' or '=')
                {
                    if (rv.Mode == FuiRichViewportMode.Image) rv.ZoomBy(25);
                }
                else if (key.KeyChar is '-' or '_')
                {
                    if (rv.Mode == FuiRichViewportMode.Image) rv.ZoomBy(-25);
                }
                break;
        }
        Dirty = true;
    }

    private void RichViewportMouse(MouseEvent mouse, MouseHit hit)
    {
        if (_richViewport is not { } rv) return;
        rv.StatusMessage = null;
        if (mouse.Wheel != MouseWheel.None || mouse.HorizontalWheel != 0)
        {
            if (mouse.Ctrl && mouse.Wheel != MouseWheel.None && rv.Mode == FuiRichViewportMode.Image)
            {
                rv.ZoomBy(mouse.Wheel == MouseWheel.Up ? 25 : -25);
                return;
            }
            var horiz = mouse.HorizontalWheel != 0
                ? mouse.HorizontalWheel
                : (mouse.Wheel != MouseWheel.None && (mouse.Shift || mouse.Alt)
                    ? (mouse.Wheel == MouseWheel.Up ? -1 : 1)
                    : 0);
            if (horiz != 0)
            {
                rv.PanBy(horiz * 6, 0);
                return;
            }
            if (mouse.Wheel != MouseWheel.None)
            {
                rv.PanBy(0, mouse.Wheel == MouseWheel.Up ? -3 : 3);
                return;
            }
        }
        if (mouse.LeftClick && !mouse.Release && !mouse.Motion)
        {
            if (hit.Kind == MouseHitKind.RichViewportAction && !string.IsNullOrEmpty(hit.Action) &&
                hit.Action != "rv:body")
            {
                HandleRichViewportAction(hit.Action);
                return;
            }
            _draggingRichViewport = true;
            _richDragLastCol = mouse.Column;
            _richDragLastRow = mouse.Row;
            return;
        }
        if (mouse.IsLeftDrag && _draggingRichViewport)
        {
            var dx = _richDragLastCol - mouse.Column;
            var dy = _richDragLastRow - mouse.Row;
            _richDragLastCol = mouse.Column;
            _richDragLastRow = mouse.Row;
            if (dx != 0 || dy != 0)
                rv.PanBy(dx, dy);
            return;
        }
        if (mouse.IsLeftRelease)
            _draggingRichViewport = false;
    }
}
