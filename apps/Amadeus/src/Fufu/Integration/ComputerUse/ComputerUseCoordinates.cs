namespace FuFuCode.Fufu.Integration.ComputerUse;

public readonly record struct ScreenPoint(int X, int Y);
public readonly record struct ScreenArea(int X, int Y, int Width, int Height)
{
    public long Right => (long)X + Width;
    public long Bottom => (long)Y + Height;
    public bool Contains(ScreenPoint p) => Width > 0 && Height > 0 && p.X >= X && p.X < Right && p.Y >= Y && p.Y < Bottom;
}

/// <summary>All inputs/outputs are physical virtual-desktop pixels, never window-relative coordinates.</summary>
public static class ComputerUseCoordinates
{
    public static ScreenPoint NormalizeAbsolute(ScreenPoint point, ScreenArea desktop)
    {
        if (desktop.Width < 2 || desktop.Height < 2 || !desktop.Contains(point))
            throw new ArgumentOutOfRangeException(nameof(point));
        return new((int)Math.Round(((long)point.X - desktop.X) * 65535d / (desktop.Width - 1)),
            (int)Math.Round(((long)point.Y - desktop.Y) * 65535d / (desktop.Height - 1)));
    }

    public static int DipToPixels(double dip, double scaling)
    {
        if (!double.IsFinite(dip) || dip <= 0 || !double.IsFinite(scaling) || scaling <= 0)
            throw new ArgumentOutOfRangeException(nameof(scaling));
        return checked((int)Math.Ceiling(dip * scaling));
    }

    public static ScreenPoint? PlaceBeside(ScreenPoint target, ScreenArea workArea, int width, int height, int gap = 16)
    {
        if (!workArea.Contains(target) || width <= 0 || height <= 0 || gap < 1 ||
            width > workArea.Width || height > workArea.Height) return null;
        var candidates = new (long X, long Y)[]
        {
            ((long)target.X + gap, (long)target.Y - height / 2),
            ((long)target.X - gap - width, (long)target.Y - height / 2),
            ((long)target.X - width / 2, (long)target.Y + gap),
            ((long)target.X - width / 2, (long)target.Y - gap - height)
        };
        foreach (var candidate in candidates)
        {
            var x = Math.Clamp(candidate.X, workArea.X, workArea.Right - width);
            var y = Math.Clamp(candidate.Y, workArea.Y, workArea.Bottom - height);
            if (target.X > x - gap && target.X < x + width + gap &&
                target.Y > y - gap && target.Y < y + height + gap) continue;
            return new(checked((int)x), checked((int)y));
        }
        return null; // Never cover the target just to make the animation succeed.
    }
}
