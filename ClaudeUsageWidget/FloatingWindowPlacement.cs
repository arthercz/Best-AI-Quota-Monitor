using System.Windows;

namespace ClaudeUsageWidgetProvider;

internal static class FloatingWindowPlacement
{
    internal static Point AvoidStartButton(Point requested, Size windowSize, Rect taskbar, Rect startButton)
    {
        const double gap = 8;
        if (startButton.IsEmpty || startButton.Width <= 0 || startButton.Height <= 0)
            return requested;

        var protectedArea = startButton;
        protectedArea.Inflate(gap, 0);
        if (!new Rect(requested, windowSize).IntersectsWith(protectedArea))
            return requested;

        var left = startButton.Left - gap - windowSize.Width;
        if (left >= taskbar.Left)
            return new Point(left, requested.Y);

        // A left-aligned Start button may leave no room beside it. Keep the
        // widget readable above the taskbar instead of covering other buttons.
        var top = taskbar.Top >= windowSize.Height + gap
            ? taskbar.Top - gap - windowSize.Height
            : taskbar.Bottom + gap;
        return new Point(requested.X, top);
    }

    internal static Rect PlaceOnTaskbar(
        Rect taskbar,
        Rect tray,
        Size logicalSize,
        int scalePercent)
    {
        if (taskbar.IsEmpty || logicalSize.Width <= 0 || logicalSize.Height <= 0)
            return Rect.Empty;

        _ = scalePercent;
        var scale = taskbar.Height / logicalSize.Height;
        var width = logicalSize.Width * scale;
        var height = logicalSize.Height * scale;
        var trayLeft = tray.IsEmpty ? taskbar.Right : tray.Left;
        var left = Math.Max(taskbar.Left, trayLeft - width);
        var top = taskbar.Top + Math.Max(0, (taskbar.Height - height) / 2d);
        return new Rect(left, top, width, height);
    }

    internal static Point DefaultPosition(Rect workArea, Size windowSize, double margin)
        => new(
            Math.Max(workArea.Left, workArea.Right - windowSize.Width - margin),
            Math.Max(workArea.Top, workArea.Bottom - windowSize.Height - margin));

    internal static Point ClampToWorkAreas(
        Point requested, Size windowSize, IReadOnlyList<Rect> workAreas)
    {
        if (workAreas.Count == 0)
            return requested;

        var requestedRect = new Rect(requested, windowSize);
        var target = workAreas
            .OrderByDescending(area => IntersectionArea(area, requestedRect))
            .ThenBy(area => DistanceSquared(requested, area))
            .First();

        var maxLeft = Math.Max(target.Left, target.Right - windowSize.Width);
        var maxTop = Math.Max(target.Top, target.Bottom - windowSize.Height);
        return new Point(
            Math.Clamp(requested.X, target.Left, maxLeft),
            Math.Clamp(requested.Y, target.Top, maxTop));
    }

    internal static Point PlaceAdjacent(
        Rect anchor, Size popupSize, Rect workArea, double gap = 4)
    {
        var top = anchor.Top - popupSize.Height - gap;
        if (top < workArea.Top)
            top = anchor.Bottom + gap;

        var maxLeft = Math.Max(workArea.Left, workArea.Right - popupSize.Width);
        var maxTop = Math.Max(workArea.Top, workArea.Bottom - popupSize.Height);
        return new Point(
            Math.Clamp(anchor.Left, workArea.Left, maxLeft),
            Math.Clamp(top, workArea.Top, maxTop));
    }

    internal static Rect NearestWorkArea(Point anchor, IReadOnlyList<Rect> workAreas)
    {
        if (workAreas.Count == 0)
            return Rect.Empty;

        return workAreas
            .OrderBy(area => DistanceSquared(anchor, area))
            .First();
    }

    private static double DistanceSquared(Point point, Rect area)
    {
        var x = Math.Clamp(point.X, area.Left, area.Right);
        var y = Math.Clamp(point.Y, area.Top, area.Bottom);
        return Math.Pow(point.X - x, 2) + Math.Pow(point.Y - y, 2);
    }

    private static double IntersectionArea(Rect first, Rect second)
    {
        var intersection = Rect.Intersect(first, second);
        return intersection.IsEmpty ? 0 : intersection.Width * intersection.Height;
    }
}
