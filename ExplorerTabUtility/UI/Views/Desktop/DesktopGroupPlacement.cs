using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal static class DesktopGroupPlacement
{
    public const int HeaderHeight = 40;
    public const int MinimumWidth = 200;
    public const int MinimumHeight = 120;
    private const int SnapDistance = 16;

    public static int Scale(int value, int fromDpi, int toDpi) =>
        (int)Math.Round(value * ((double)toDpi / Math.Max(1, fromDpi)));

    public static DesktopMonitor ChooseMonitor(IReadOnlyList<DesktopMonitor> monitors,
        DesktopBounds bounds, string deviceId)
    {
        var matching = monitors.FirstOrDefault(monitor => monitor.DeviceId == deviceId);
        if (matching != null)
            return matching;

        // A window can begin just outside the work area after the taskbar changes edges.
        return monitors.Where(monitor => Intersects(monitor.WorkArea!, bounds))
            .OrderByDescending(monitor => IntersectionArea(monitor.WorkArea!, bounds))
            .FirstOrDefault() ?? monitors[0];
    }

    public static DesktopMonitor MonitorAt(IReadOnlyList<DesktopMonitor> monitors, Point point,
        DesktopBounds fallback) => monitors.FirstOrDefault(monitor =>
            Intersects(monitor.WorkArea!, new DesktopBounds(point.X, point.Y, 1, 1)))
            ?? ChooseMonitor(monitors, fallback, string.Empty);

    public static DesktopBounds Restore(DesktopGroupModel group, DesktopMonitor monitor)
    {
        var bounds = group.Bounds;
        var area = monitor.WorkArea!;
        var dpi = group.Monitor.Dpi;
        var previousArea = group.Monitor.WorkArea;
        var sameMonitor = monitor.DeviceId == group.Monitor.DeviceId;
        var x = bounds.X;
        var y = bounds.Y;
        if (sameMonitor && previousArea != null)
        {
            x = area.X + Scale(x - previousArea.X, dpi, monitor.Dpi);
            y = area.Y + Scale(y - previousArea.Y, dpi, monitor.Dpi);
        }
        else if (!Intersects(bounds, area))
        {
            x = area.X + SnapDistance;
            y = area.Y + SnapDistance;
        }

        var width = Scale(bounds.Width, dpi, monitor.Dpi);
        var height = Scale(group.ExpandedHeight > 0 ? group.ExpandedHeight : bounds.Height, dpi, monitor.Dpi);
        return Fit(new DesktopBounds(x, y, width, height), monitor);
    }

    internal static DesktopBounds PlaceNew(DesktopBounds size, DesktopMonitor monitor, Point anchor,
        IEnumerable<DesktopBounds> existing)
    {
        var step = Math.Max(1, Scale(24, 96, monitor.Dpi));
        var width = Scale(size.Width, 96, monitor.Dpi);
        var height = Scale(size.Height, 96, monitor.Dpi);
        var origin = Fit(new DesktopBounds(anchor.X + step, anchor.Y + step, width, height), monitor);
        var occupied = new HashSet<Point>(existing.Select(bounds => new Point(bounds.X, bounds.Y)));
        if (!occupied.Contains(new Point(origin.X, origin.Y)))
            return origin;

        // 以可见的间距错开左上角，靠边时也沿工作区内侧搜索。
        var directions = new[] { new Point(1, 0), new Point(0, 1), new Point(-1, 0), new Point(0, -1),
            new Point(1, 1), new Point(-1, 1), new Point(1, -1), new Point(-1, -1) };
        for (var ring = 1; ring <= occupied.Count; ring++)
        {
            foreach (var direction in directions)
            {
                var candidate = Fit(new DesktopBounds(origin.X + direction.X * step * ring,
                    origin.Y + direction.Y * step * ring, width, height), monitor);
                if (!occupied.Contains(new Point(candidate.X, candidate.Y)))
                    return candidate;
            }
        }

        return origin;
    }

    internal static void ResetToPrimary(IEnumerable<DesktopGroupModel> groups, DesktopMonitor primary)
    {
        var work = primary.WorkArea!;
        var index = 0;
        foreach (var group in groups.OrderBy(group => group.SortOrder))
        {
            var offset = Scale(24 * (1 + index++ % 8), 96, primary.Dpi);
            var dpi = group.Monitor.Dpi;
            var height = group.ExpandedHeight > 0 ? group.ExpandedHeight : group.Bounds.Height;
            group.Bounds = Fit(new DesktopBounds(work.X + offset, work.Y + offset,
                Scale(group.Bounds.Width, dpi, primary.Dpi), Scale(height, dpi, primary.Dpi)), primary);
            group.ExpandedHeight = group.Bounds.Height;
            group.Monitor = primary;
        }
    }

    public static DesktopBounds Fit(DesktopBounds bounds, DesktopMonitor monitor)
    {
        var work = monitor.WorkArea!;
        var width = Clamp(bounds.Width, Math.Min(Scale(MinimumWidth, 96, monitor.Dpi), work.Width), work.Width);
        var height = Clamp(bounds.Height, Math.Min(Scale(MinimumHeight, 96, monitor.Dpi), work.Height), work.Height);
        return new DesktopBounds(Clamp(bounds.X, work.X, work.X + work.Width - width),
            Clamp(bounds.Y, work.Y, work.Y + work.Height - height), width, height);
    }

    public static DesktopBounds Resize(DesktopBounds bounds, DesktopMonitor monitor)
    {
        var work = monitor.WorkArea!;
        var maxWidth = work.X + work.Width - bounds.X;
        var maxHeight = work.Y + work.Height - bounds.Y;
        var minWidth = Math.Min(Scale(MinimumWidth, 96, monitor.Dpi), maxWidth);
        var minHeight = Math.Min(Scale(MinimumHeight, 96, monitor.Dpi), maxHeight);
        return new DesktopBounds(bounds.X, bounds.Y, Clamp(bounds.Width, minWidth, maxWidth),
            Clamp(bounds.Height, minHeight, maxHeight));
    }

    public static DesktopBounds Snap(DesktopBounds bounds, DesktopMonitor monitor,
        IEnumerable<DesktopBounds> others)
    {
        var x = 0;
        var y = 0;
        var bestX = SnapDistance + 1;
        var bestY = SnapDistance + 1;

        void ConsiderX(int delta) => Consider(delta, ref x, ref bestX);
        void ConsiderY(int delta) => Consider(delta, ref y, ref bestY);

        var work = monitor.WorkArea!;
        ConsiderX(work.X - bounds.X);
        ConsiderX(work.X + work.Width - bounds.X - bounds.Width);
        ConsiderY(work.Y - bounds.Y);
        ConsiderY(work.Y + work.Height - bounds.Y - bounds.Height);

        foreach (var other in others)
        {
            if (!Intersects(other, work))
                continue;

            if (bounds.Y <= other.Y + other.Height + SnapDistance
                && other.Y <= bounds.Y + bounds.Height + SnapDistance)
            {
                ConsiderX(other.X - bounds.X);
                ConsiderX(other.X - bounds.X - bounds.Width);
                ConsiderX(other.X + other.Width - bounds.X);
                ConsiderX(other.X + other.Width - bounds.X - bounds.Width);
            }

            if (bounds.X <= other.X + other.Width + SnapDistance
                && other.X <= bounds.X + bounds.Width + SnapDistance)
            {
                ConsiderY(other.Y - bounds.Y);
                ConsiderY(other.Y - bounds.Y - bounds.Height);
                ConsiderY(other.Y + other.Height - bounds.Y);
                ConsiderY(other.Y + other.Height - bounds.Y - bounds.Height);
            }
        }

        return Fit(new DesktopBounds(bounds.X + x, bounds.Y + y, bounds.Width, bounds.Height), monitor);
    }

    private static void Consider(int delta, ref int result, ref int best)
    {
        var distance = Math.Abs(delta);
        if (distance >= best)
            return;

        result = delta;
        best = distance;
    }

    private static bool Intersects(DesktopBounds a, DesktopBounds b) => IntersectionArea(a, b) > 0;

    private static long IntersectionArea(DesktopBounds a, DesktopBounds b)
    {
        var width = Math.Min((long)a.X + a.Width, (long)b.X + b.Width) - Math.Max(a.X, b.X);
        var height = Math.Min((long)a.Y + a.Height, (long)b.Y + b.Height) - Math.Max(a.Y, b.Y);
        return width > 0 && height > 0 ? width * height : 0;
    }

    private static int Clamp(int value, int min, int max) => Math.Max(min, Math.Min(value, max));
}
