namespace FuFuCode.Fui;

internal sealed partial class TuiController
{
    private FuiRichViewport? _richViewport;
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

    internal void OpenRichViewport(FuiRichBlock block)
    {
        ArgumentNullException.ThrowIfNull(block);
        _transcriptSelection = null;
        _selectingTranscript = false;
        ClosePicker();
        CloseCompletion();
        _inlineEdit = null;
        _richViewport = new FuiRichViewport(block, preferImage: block.SupportsImageMode && block.IsCurrentlyImage);
        Dirty = true;
    }

    internal void CloseRichViewport()
    {
        if (_richViewport is null) return;
        _richViewport = null;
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

    private void CopyRichBlockSource(FuiRichBlock block)
    {
        var payload = !string.IsNullOrEmpty(block.Source) ? block.Source : block.LocalFilePath;
        if (string.IsNullOrEmpty(payload)) return;
        var res = _clipboard.CopyText(payload);
        _osc52Copy?.Invoke(payload);
        var kindLabel = !string.IsNullOrEmpty(block.Source) ? $"{block.Title} 源码（{payload.Length} 字符）" : $"{block.Title} 路径";
        var msg = res.Success || _osc52Copy is not null
            ? $"已复制 {kindLabel}"
            : $"复制失败：{res.Error ?? "未知原因"}";
        _status = msg;
        if (_richViewport is not null) _richViewport.StatusMessage = msg;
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
        switch (action)
        {
            case "rv:close": CloseRichViewport(); break;
            case "rv:zoom-in": rv.ZoomBy(25); break;
            case "rv:zoom-out": rv.ZoomBy(-25); break;
            case "rv:fit": rv.ResetFit(); break;
            case "rv:mode": rv.CycleMode(); break;
            case "rv:copy": CopyRichBlockSource(rv.Block); break;
        }
        Dirty = true;
    }

    private void RichViewportKey(ConsoleKeyInfo key)
    {
        if (_richViewport is not { } rv) return;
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
                rv.PanBy(0, -12);
                break;
            case ConsoleKey.PageDown:
                rv.PanBy(0, 12);
                break;
            case ConsoleKey.Home:
                rv.ResetPan();
                break;
            case ConsoleKey.M:
                rv.CycleMode();
                break;
            case ConsoleKey.C:
                CopyRichBlockSource(rv.Block);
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
                if (key.KeyChar is '+' or '=')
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
            if (hit.Kind == MouseHitKind.RichViewportAction && !string.IsNullOrEmpty(hit.Action))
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
