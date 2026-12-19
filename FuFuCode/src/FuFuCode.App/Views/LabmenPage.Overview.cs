using System;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace FuFuCode.App;

internal sealed partial class LabmenView
{
    // 独立绘制缩略图，滚动或缩放时只刷新视口，不重建节点或第二份拓扑。
    private sealed class Overview : Control
    {
        private readonly LabmenView _view;
        private IBrush? ResolveBrush(string key) =>
            this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : null;

        internal Overview(LabmenView view)
        {
            _view = view;
            Width = 152;
            Height = 88;
            Margin = new Thickness(0, 0, 16, 16);
            HorizontalAlignment = HorizontalAlignment.Right;
            VerticalAlignment = VerticalAlignment.Bottom;
            IsVisible = false;
            ZIndex = 8;
            AutomationProperties.SetAutomationId(this, "labmen-overview");
            AutomationProperties.SetName(this, "拓扑概览，点击定位");
            ToolTip.SetTip(this, "点击小地图移动视口；高亮为选中节点，橙色为需关注节点。");
        }

        internal void Update()
        {
            var viewport = _view._viewport.Viewport;
            var scaledW = _view._map.Width * _view._scale;
            var scaledH = _view._map.Height * _view._scale;
            IsVisible = viewport.Width >= 240 && viewport.Height >= 150 && _view._points.Count != 0 &&
                (scaledW > viewport.Width + 1 || scaledH > viewport.Height + 1);
            if (IsVisible) InvalidateVisual();
        }

        private IBrush? ResolveBrush(string key) =>
            this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : null;

        public override void Render(DrawingContext context)
        {
            if (_view._graph is not { } graph || _view._points.Count == 0) return;
            var viewport = _view._viewport;
            var scale = _view._scale;
            double scaledW = _view._map.Width * scale;
            double scaledH = _view._map.Height * scale;
            double width = Math.Max(scaledW, viewport.Viewport.Width);
            double height = Math.Max(scaledH, viewport.Viewport.Height);
            if (width < 1 || height < 1) return;
            double sx = (Width - 12) / width;
            double sy = (Height - 12) / height;
            Point Center(Point point) => new(6 + (point.X + NodeWidth / 2) * scale * sx, 6 + (point.Y + NodeHeight / 2) * scale * sy);

            var bg = ResolveBrush("AppCardBackground");
            var borderBrush = ResolveBrush("CardStrokeColorDefaultBrush");
            var border = borderBrush is not null ? new Pen(borderBrush, 1) : null;
            var accent = ResolveBrush("SystemControlFocusVisualPrimaryBrush");
            var frame = accent is not null ? new Pen(accent, 1.5) : null;
            var nodeBrush = ResolveBrush("AppTextDim");
            var linkBrush = ResolveBrush("AppBorderBrush") ?? nodeBrush;
            var linkPen = linkBrush is not null ? new Pen(linkBrush, 1) : null;

            context.DrawRectangle(bg, border, new Rect(Bounds.Size), 6, 6);
            if (linkPen is not null)
                foreach (var edge in graph.Edges)
                    if (_view._points.TryGetValue(edge.From, out var a) && _view._points.TryGetValue(edge.To, out var b))
                        context.DrawLine(linkPen, Center(a), Center(b));
            foreach (var (id, point) in _view._points)
            {
                var center = Center(point);
                var brush = id == _view._member?.Id ? accent : _view._attention.Contains(id) ? _view.WaitEdgeBrush : nodeBrush;
                context.DrawRectangle(brush, null, new Rect(center.X - 3, center.Y - 2, 6, 4), 1, 1);
            }
            if (frame is not null)
                context.DrawRectangle(null, frame, new Rect(
                    6 + viewport.Offset.X * sx,
                    6 + viewport.Offset.Y * sy,
                    Math.Max(2, viewport.Viewport.Width * sx),
                    Math.Max(2, viewport.Viewport.Height * sy)));
        }

        protected override void OnPointerPressed(PointerPressedEventArgs e)
        {
            base.OnPointerPressed(e);
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            var point = e.GetPosition(this);
            var viewport = _view._viewport;
            viewport.Offset = new(
                ScrollTarget(point.X, Width, _view._map.Width * _view._scale, viewport.Viewport.Width),
                ScrollTarget(point.Y, Height, _view._map.Height * _view._scale, viewport.Viewport.Height));
            e.Handled = true;
        }

        private static double ScrollTarget(double p, double size, double extent, double viewport) =>
            Math.Clamp((p - 6) * extent / (size - 12) - viewport / 2, 0, Math.Max(0, extent - viewport));
    }
}
