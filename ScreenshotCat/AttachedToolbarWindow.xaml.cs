using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using ScreenshotCat.Interop;
using ScreenshotCat.Services;
using WinRT.Interop;

namespace ScreenshotCat;

public sealed partial class AttachedToolbarWindow : Window
{
    private const int ToolbarHeightDip = 40;
    private const int ToolbarWidthDip = 320;

    private readonly nint _targetHwnd;
    private readonly Action<nint> _onAnnotateRequested;
    private readonly DispatcherTimer _followTimer = new();
    private readonly TargetWindowTracker _targetWindowTracker;
    private readonly ToolbarPositioner _positioner;
    private AppWindow? _appWindow;
    private NativeMethods.POINT _dragStartCursor;
    private NativeMethods.RECT _dragStartTargetRect;
    private bool _isDraggingTarget;
    private bool _isShown;

    public event EventHandler? CancelRequested;

    public AttachedToolbarWindow(nint targetHwnd, Action<nint> onAnnotateRequested)
    {
        _targetHwnd = targetHwnd;
        _onAnnotateRequested = onAnnotateRequested;

        InitializeComponent();
        SystemBackdrop = new ScreenshotCat.Services.ToolbarAcrylicBackdrop();
        ConfigureWindow();
        _targetWindowTracker = new TargetWindowTracker(
            targetHwnd,
            DispatcherQueue,
            () => FollowTarget());
        _positioner = new ToolbarPositioner(this, Root, _appWindow!, () => FollowTarget());
        Activated += AttachedToolbarWindow_Activated;
        Closed += AttachedToolbarWindow_Closed;

        // WinEvent drives movement immediately; this low-frequency timer only
        // handles target close/minimize cases that do not emit a location event.
        _followTimer.Interval = TimeSpan.FromMilliseconds(250);
        _followTimer.Tick += (_, _) => FollowTarget();
    }

    public void StartFollowing()
    {
        if (!FollowTarget())
        {
            return;
        }

        _followTimer.Start();
    }

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.IsShownInSwitchers = false;
        _appWindow.Hide();
        _isShown = false;
        NativeMethods.ConfigureBorderlessToolWindow(hwnd);
        NativeMethods.DisableDwmBorder(hwnd);
    }

    private bool FollowTarget()
    {
        if (_targetHwnd == 0 || !NativeMethods.IsWindow(_targetHwnd))
        {
            Close();
            return false;
        }

        if (!NativeMethods.IsWindowVisible(_targetHwnd)
            || NativeMethods.IsIconic(_targetHwnd)
            || !ToolbarPositioner.TryGetTargetBounds(_targetHwnd, out var rect))
        {
            HideToolbar();
            return true;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        if (foreground != _targetHwnd
            && NativeMethods.GetAncestor(foreground, NativeMethods.GaRoot) != _targetHwnd)
        {
            HideToolbar();
            return true;
        }

        if (!_positioner.PlaceBesideTarget(rect, ToolbarWidthDip, ToolbarHeightDip))
        {
            HideToolbar();
            return true;
        }

        if (!_isShown)
        {
            _appWindow?.Show(activateWindow: false);
            _isShown = true;
        }
        return true;
    }

    private void HideToolbar()
    {
        if (!_isShown)
        {
            return;
        }

        _appWindow?.Hide();
        _isShown = false;
    }

    private void AttachedToolbarWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        NativeMethods.DisableDwmBorder(WindowNative.GetWindowHandle(this));
    }

    private void DragRegion_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(DragRegion);
        if (!point.Properties.IsLeftButtonPressed
            || !NativeMethods.GetCursorPos(out _dragStartCursor)
            || !NativeMethods.GetWindowRect(_targetHwnd, out _dragStartTargetRect))
        {
            return;
        }

        _isDraggingTarget = true;
        DragRegion.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void DragRegion_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTarget
            || !e.GetCurrentPoint(DragRegion).Properties.IsLeftButtonPressed
            || !NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        var x = _dragStartTargetRect.Left + cursor.X - _dragStartCursor.X;
        var y = _dragStartTargetRect.Top + cursor.Y - _dragStartCursor.Y;
        NativeMethods.SetWindowPos(
            _targetHwnd,
            0,
            x,
            y,
            0,
            0,
            NativeMethods.SwpNoSize | NativeMethods.SwpNoZOrder | NativeMethods.SwpNoActivate);
        FollowTarget();
        e.Handled = true;
    }

    private void DragRegion_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDraggingTarget)
        {
            return;
        }

        _isDraggingTarget = false;
        DragRegion.ReleasePointerCaptures();
        e.Handled = true;
    }

    private void AnnotateButton_Click(object sender, RoutedEventArgs e) => _onAnnotateRequested(_targetHwnd);

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        CancelRequested?.Invoke(this, EventArgs.Empty);
        Close();
    }

    private void AttachedToolbarWindow_Closed(object sender, WindowEventArgs args)
    {
        _followTimer.Stop();
        _targetWindowTracker.Dispose();
        _positioner.Dispose();
        _isDraggingTarget = false;
    }
}
