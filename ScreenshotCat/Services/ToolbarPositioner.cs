using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using ScreenshotCat.Interop;
using Windows.Graphics;
using WinRT.Interop;

namespace ScreenshotCat.Services;

internal sealed class ToolbarPositioner : IDisposable
{
    private const int DwmwaExtendedFrameBounds = 9;

    private readonly Window _window;
    private readonly FrameworkElement _root;
    private readonly AppWindow _appWindow;
    private readonly nint _hwnd;
    private readonly Action _onScaleChanged;
    private XamlRoot? _xamlRoot;
    private double _rasterizationScale;
    private bool _disposed;

    public ToolbarPositioner(Window window, FrameworkElement root, AppWindow appWindow, Action onScaleChanged)
    {
        _window = window;
        _root = root;
        _appWindow = appWindow;
        _hwnd = WindowNative.GetWindowHandle(window);
        _onScaleChanged = onScaleChanged;
        _root.Loaded += Root_Loaded;
    }

    public static bool TryGetTargetBounds(nint hwnd, out NativeMethods.RECT bounds)
    {
        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out bounds, Marshal.SizeOf<NativeMethods.RECT>()) == 0
            && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
        {
            return true;
        }

        return NativeMethods.GetWindowRect(hwnd, out bounds)
            && bounds.Right > bounds.Left && bounds.Bottom > bounds.Top;
    }

    public bool PlaceBesideTarget(NativeMethods.RECT target, int widthDip, int heightDip)
    {
        return MoveForCurrentDpi(widthDip, heightDip, (width, height) => FindBesideTarget(target, width, height));
    }

    public bool PlaceAtTop(NativeMethods.RECT target, int widthDip, int heightDip)
    {
        return MoveForCurrentDpi(widthDip, heightDip, (width, height) =>
        {
            width = Math.Min(width, target.Right - target.Left);
            height = Math.Min(height, target.Bottom - target.Top);
            return new RectInt32(target.Left + (target.Right - target.Left - width) / 2, target.Top, width, height);
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _root.Loaded -= Root_Loaded;
        if (_xamlRoot is not null)
        {
            _xamlRoot.Changed -= XamlRoot_Changed;
            _xamlRoot = null;
        }
    }

    private bool MoveForCurrentDpi(int widthDip, int heightDip, Func<int, int, RectInt32?> findBounds)
    {
        // A move can change the window's DPI. Recalculate after the move and
        // again when XAML reports a new rasterization scale.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var dpi = NativeMethods.GetDpiForWindow(_hwnd);
            var width = NativeMethods.DipToPhysicalPixels(_hwnd, widthDip);
            var height = NativeMethods.DipToPhysicalPixels(_hwnd, heightDip);
            var placement = findBounds(width, height);
            if (placement is not { } bounds || bounds.Width < 1 || bounds.Height < 1)
            {
                return false;
            }

            if (!NativeMethods.GetWindowRect(_hwnd, out var current)
                || current.Left != bounds.X || current.Top != bounds.Y
                || current.Right - current.Left != bounds.Width || current.Bottom - current.Top != bounds.Height)
            {
                _appWindow.MoveAndResize(bounds);
            }

            if (NativeMethods.GetDpiForWindow(_hwnd) == dpi)
            {
                break;
            }
        }

        return true;
    }

    private static RectInt32? FindBesideTarget(NativeMethods.RECT target, int width, int height)
    {
        RectInt32? best = null;
        long bestOverlap = long.MaxValue;
        long bestDistance = long.MaxValue;
        var centerX = target.Left + (target.Right - target.Left) / 2;

        // Top wins ties, then bottom and the two sides. When no edge fits,
        // choose the visible placement that covers the least target area.
        for (var edge = 0; edge < 4; edge++)
        {
            var candidateX = edge switch
            {
                2 => target.Left - width,
                3 => target.Right,
                _ => centerX - width / 2
            };
            var candidateY = edge switch
            {
                0 => target.Top - height,
                1 => target.Bottom,
                _ => target.Top
            };
            var point = new NativeMethods.POINT { X = candidateX + width / 2, Y = candidateY + height / 2 };
            var monitor = NativeMethods.MonitorFromPoint(point, NativeMethods.MonitorDefaultToNearest);
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                continue;
            }

            var screen = info.rcWork;
            var actualWidth = Math.Min(width, screen.Right - screen.Left);
            var actualHeight = Math.Min(height, screen.Bottom - screen.Top);
            if (actualWidth < 1 || actualHeight < 1)
            {
                continue;
            }

            candidateX = edge switch
            {
                2 => target.Left - actualWidth,
                3 => target.Right,
                _ => centerX - actualWidth / 2
            };
            candidateY = edge == 0 ? target.Top - actualHeight : candidateY;
            var x = Math.Clamp(candidateX, screen.Left, screen.Right - actualWidth);
            var y = Math.Clamp(candidateY, screen.Top, screen.Bottom - actualHeight);
            var overlapWidth = Math.Max(0, Math.Min(x + actualWidth, target.Right) - Math.Max(x, target.Left));
            var overlapHeight = Math.Max(0, Math.Min(y + actualHeight, target.Bottom) - Math.Max(y, target.Top));
            var overlap = (long)overlapWidth * overlapHeight;
            var distance = edge switch
            {
                0 => Math.Abs((long)target.Top - (y + actualHeight)),
                1 => Math.Abs((long)y - target.Bottom),
                2 => Math.Abs((long)target.Left - (x + actualWidth)),
                _ => Math.Abs((long)x - target.Right)
            };
            if (overlap < bestOverlap || (overlap == bestOverlap && distance < bestDistance))
            {
                best = new RectInt32(x, y, actualWidth, actualHeight);
                bestOverlap = overlap;
                bestDistance = distance;
            }
        }

        return best;
    }

    private void Root_Loaded(object sender, RoutedEventArgs args)
    {
        if (_xamlRoot == _root.XamlRoot)
        {
            return;
        }

        if (_xamlRoot is not null)
        {
            _xamlRoot.Changed -= XamlRoot_Changed;
        }

        _xamlRoot = _root.XamlRoot;
        if (_xamlRoot is not null)
        {
            _rasterizationScale = _xamlRoot.RasterizationScale;
            _xamlRoot.Changed += XamlRoot_Changed;
        }
    }

    private void XamlRoot_Changed(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (_rasterizationScale == sender.RasterizationScale)
        {
            return;
        }

        _rasterizationScale = sender.RasterizationScale;
        _window.DispatcherQueue.TryEnqueue(() =>
        {
            if (!_disposed)
            {
                _onScaleChanged();
            }
        });
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out NativeMethods.RECT value, int valueSize);
}
