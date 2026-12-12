using System.Drawing;
using ScreenshotCat.Interop;
using ScreenshotCat.Models;

namespace ScreenshotCat.Services;

public sealed class SelectionDetectionService
{
    public sealed record DetectedWindow(nint Hwnd, Rectangle Bounds);

    public Rectangle? DetectWindowOrControl(Point screenPoint, Rectangle monitorBounds)
    {
        return DetectControlOrWindow(screenPoint, monitorBounds);
    }

    public Rectangle? DetectWindowAtPoint(Point screenPoint, Rectangle monitorBounds, int? excludedProcessId = null)
    {
        var point = new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y };
        var hwnd = NativeMethods.WindowFromPoint(point);
        return TryDetectWindow(hwnd, monitorBounds, excludedProcessId);
    }

    public Rectangle? DetectTopLevelWindowAtPoint(Point screenPoint, Rectangle monitorBounds, int? excludedProcessId = null)
    {
        return DetectTopLevelWindowHandleAtPoint(screenPoint, monitorBounds, excludedProcessId)?.Bounds;
    }

    public DetectedWindow? DetectTopLevelWindowHandleAtPoint(Point screenPoint, Rectangle monitorBounds, int? excludedProcessId = null)
    {
        DetectedWindow? result = null;
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
            if (ProcessIdentityService.IsCurrentApplicationProcess(processId)
                || (excludedProcessId.HasValue && processId == excludedProcessId.Value))
            {
                return true;
            }

            if (!NativeMethods.GetWindowRect(hwnd, out var rect))
            {
                return true;
            }

            var candidate = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
            if (!candidate.Contains(screenPoint))
            {
                return true;
            }

            var clamped = Rectangle.Intersect(candidate, monitorBounds);
            if (!IsUseful(candidate, monitorBounds) || !clamped.Contains(screenPoint))
            {
                return true;
            }

            result = new DetectedWindow(hwnd, clamped);
            return false;
        }, 0);

        return result;
    }

    /// <summary>
    /// O(1) lookup for the interactive highlight path. The capture overlay is
    /// click-through while picking, so WindowFromPoint already reports the real
    /// window under the cursor without enumerating every top-level window.
    /// </summary>
    public DetectedWindow? DetectTopLevelWindowHandleAtPointFast(
        Point screenPoint,
        Rectangle monitorBounds,
        int? excludedProcessId = null)
    {
        var point = new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y };
        var hwnd = NativeMethods.WindowFromPoint(point);
        if (hwnd == 0)
        {
            return null;
        }

        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot);
        if (root == 0)
        {
            root = hwnd;
        }

        if (!NativeMethods.IsWindowVisible(root))
        {
            return null;
        }

        NativeMethods.GetWindowThreadProcessId(root, out var processId);
        if (ProcessIdentityService.IsCurrentApplicationProcess(processId)
            || (excludedProcessId.HasValue && processId == excludedProcessId.Value))
        {
            return null;
        }

        if (!NativeMethods.GetWindowRect(root, out var rect))
        {
            return null;
        }

        var candidate = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        if (!candidate.Contains(screenPoint))
        {
            return null;
        }

        var clamped = Rectangle.Intersect(candidate, monitorBounds);
        if (!IsUseful(candidate, monitorBounds) || !clamped.Contains(screenPoint))
        {
            return null;
        }

        return new DetectedWindow(root, clamped);
    }

    public Rectangle? GetTopLevelWindowBounds(nint hwnd, Rectangle monitorBounds, int? excludedProcessId = null)
    {
        return TryDetectWindow(hwnd, monitorBounds, excludedProcessId);
    }

    public Rectangle? DetectForegroundWindow(Rectangle monitorBounds, int? excludedProcessId = null)
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        return TryDetectWindow(hwnd, monitorBounds, excludedProcessId);
    }

    public Rectangle? DetectControlOrWindow(Point screenPoint, Rectangle monitorBounds)
    {
        var control = TryDetectControl(screenPoint, monitorBounds);
        if (control.HasValue)
        {
            return control;
        }

        return TryDetectWindow(screenPoint, monitorBounds);
    }

    public Rectangle? DetectGraphicCard(CaptureResult capture, Point screenPoint) =>
        RustCore.DetectCard(capture, screenPoint);

    private static Rectangle? TryDetectControl(Point screenPoint, Rectangle monitorBounds)
    {
        var point = new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y };
        var hwnd = NativeMethods.WindowFromPoint(point);
        if (hwnd == 0)
        {
            return null;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
        if (ProcessIdentityService.IsCurrentApplicationProcess(processId))
        {
            return null;
        }

        // Prefer the deepest visible child under the cursor for control-sized selection.
        var leaf = hwnd;
        for (var depth = 0; depth < 8; depth++)
        {
            if (!NativeMethods.ScreenToClient(leaf, ref point))
            {
                break;
            }

            var child = NativeMethods.RealChildWindowFromPoint(leaf, point);
            if (child == 0 || child == leaf)
            {
                break;
            }

            leaf = child;
            point = new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y };
        }

        if (!NativeMethods.GetWindowRect(leaf, out var rect))
        {
            return null;
        }

        var candidate = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return IsUseful(candidate, monitorBounds) ? Rectangle.Intersect(candidate, monitorBounds) : null;
    }

    private static Rectangle? TryDetectWindow(Point screenPoint, Rectangle monitorBounds)
    {
        var point = new NativeMethods.POINT { X = screenPoint.X, Y = screenPoint.Y };
        var hwnd = NativeMethods.WindowFromPoint(point);
        return TryDetectWindow(hwnd, monitorBounds, excludedProcessId: null);
    }

    private static Rectangle? TryDetectWindow(nint hwnd, Rectangle monitorBounds, int? excludedProcessId)
    {
        if (hwnd == 0)
        {
            return null;
        }

        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot);
        if (root == 0)
        {
            return null;
        }

        NativeMethods.GetWindowThreadProcessId(root, out var processId);
        if (ProcessIdentityService.IsCurrentApplicationProcess(processId)
            || (excludedProcessId.HasValue && processId == excludedProcessId.Value))
        {
            return null;
        }

        if (!NativeMethods.GetWindowRect(root, out var rect))
        {
            return null;
        }

        var candidate = Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom);
        return IsUseful(candidate, monitorBounds) ? Rectangle.Intersect(candidate, monitorBounds) : null;
    }

    private static bool IsUseful(Rectangle rect, Rectangle monitorBounds)
    {
        var clamped = Rectangle.Intersect(rect, monitorBounds);
        return clamped.Width >= 24
            && clamped.Height >= 24
            && rect.Width <= monitorBounds.Width * 1.25
            && rect.Height <= monitorBounds.Height * 1.25;
    }

}
