using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using ScreenshotCat.Interop;
using ScreenshotCat.Services;
using WinRT.Interop;

namespace ScreenshotCat;

public sealed partial class AnnotationSessionToolbarWindow : Window
{
    private const int ToolbarHeightDip = 40;
    private const int ToolbarWidthDip = 448;

    private readonly nint _targetHwnd;
    private readonly nint _annotationHwnd;
    private readonly Action _onCancel;
    private readonly Action _onClear;
    private readonly Action _onFinish;
    private readonly Action<bool> _onPausedChanged;
    private readonly DispatcherTimer _followTimer = new();
    private readonly TargetWindowTracker _targetWindowTracker;
    private readonly ToolbarPositioner _positioner;
    private AppWindow? _appWindow;
    private NativeMethods.POINT _dragStartCursor;
    private NativeMethods.RECT _dragStartTargetRect;
    private bool _isDraggingTarget;
    private bool _isShown;
    private bool _isPaused;
    private bool _toolbarHidden;
    private int _commentCount;

    public AnnotationSessionToolbarWindow(
        nint targetHwnd,
        nint annotationHwnd,
        Action onCancel,
        Action onClear,
        Action onFinish,
        Action<bool> onPausedChanged)
    {
        _targetHwnd = targetHwnd;
        _annotationHwnd = annotationHwnd;
        _onCancel = onCancel;
        _onClear = onClear;
        _onFinish = onFinish;
        _onPausedChanged = onPausedChanged;

        InitializeComponent();
        SystemBackdrop = new ScreenshotCat.Services.ToolbarAcrylicBackdrop();
        ConfigureWindow();
        _targetWindowTracker = new TargetWindowTracker(
            targetHwnd,
            DispatcherQueue,
            () => FollowTarget());
        _positioner = new ToolbarPositioner(this, Root, _appWindow!, () => FollowTarget());
        Activated += AnnotationSessionToolbarWindow_Activated;
        Closed += AnnotationSessionToolbarWindow_Closed;
        _followTimer.Interval = TimeSpan.FromMilliseconds(250);
        _followTimer.Tick += (_, _) => FollowTarget();
    }

    public void StartFollowing(bool startHidden = false)
    {
        _toolbarHidden = startHidden;
        if (!FollowTarget())
        {
            return;
        }

        _followTimer.Start();
    }

    public void SetCommentCount(int count)
    {
        _commentCount = Math.Max(0, count);
        FinishText.Text = "保存";
        FinishButton.IsEnabled = _commentCount > 0 && !_isPaused;
        UpdateStatusAndPauseUi();
    }

    public void SetSavingState(bool isSaving, string? message = null)
    {
        Root.IsHitTestVisible = !isSaving;
        if (isSaving)
        {
            StatusText.Text = message ?? "正在保存批注…";
            FinishButton.IsEnabled = false;
            FinishText.Text = "保存中";
            PauseButton.IsEnabled = false;
            return;
        }

        PauseButton.IsEnabled = true;
        FinishText.Text = "保存";
        FinishButton.IsEnabled = _commentCount > 0 && !_isPaused;
        if (!string.IsNullOrWhiteSpace(message))
        {
            StatusText.Text = message;
            return;
        }

        UpdateStatusAndPauseUi();
    }

    private void UpdateStatusAndPauseUi()
    {
        PauseButton.Content = _isPaused ? "继续批注" : "暂停";
        PauseButton.IsEnabled = true;
        if (AnnotationDialogs.Showing || _isPaused)
        {
            StatusText.Text = _commentCount > 0
                ? $"已暂停 · 保留 {_commentCount} 条"
                : "已暂停 · 可操作窗口";
            return;
        }

        StatusText.Text = _commentCount == 0 ? "正在批注" : $"正在批注 · {_commentCount} 条";
    }

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.IsShownInSwitchers = false;
        _appWindow.Hide();
        _isShown = false;
        NativeMethods.ConfigureBorderlessToolWindow(hwnd, _annotationHwnd);
        NativeMethods.DisableDwmBorder(hwnd);
    }

    private bool FollowTarget()
    {
        if (_targetHwnd == 0 || !NativeMethods.IsWindow(_targetHwnd))
        {
            HideToolbarWindow();
            return false;
        }

        // Hidden toolbar stays hidden, no matter how the pause state or the target changes.
        if (_toolbarHidden)
        {
            HideToolbarWindow();
            return true;
        }

        if (!NativeMethods.IsWindowVisible(_targetHwnd)
            || NativeMethods.IsIconic(_targetHwnd)
            || !ToolbarPositioner.TryGetTargetBounds(_targetHwnd, out var rect))
        {
            HideToolbarWindow();
            return true;
        }

        var foreground = NativeMethods.GetForegroundWindow();
        var foregroundRoot = NativeMethods.GetAncestor(foreground, NativeMethods.GaRoot);
        // While paused, keep the toolbar visible even if the user operates the target
        // or briefly focuses a child window, so they can resume annotation.
        if (!_isPaused
            && foreground != _targetHwnd
            && foregroundRoot != _targetHwnd
            && foreground != _annotationHwnd
            && foregroundRoot != _annotationHwnd)
        {
            HideToolbarWindow();
            return true;
        }

        if (!_positioner.PlaceBesideTarget(rect, ToolbarWidthDip, ToolbarHeightDip))
        {
            HideToolbarWindow();
            return true;
        }

        if (!_isShown)
        {
            _appWindow?.Show(activateWindow: false);
            _isShown = true;
        }
        return true;
    }

    /// <summary>Hides the toolbar on user request and keeps it hidden while the session runs.</summary>
    public void HideToolbar()
    {
        _toolbarHidden = true;
        HideToolbarWindow();
    }

    /// <summary>Shows the toolbar again after the user asked to hide it.</summary>
    public void ShowToolbar()
    {
        _toolbarHidden = false;
        FollowTarget();
    }

    private void HideToolbarWindow()
    {
        if (!_isShown)
        {
            return;
        }

        _appWindow?.Hide();
        _isShown = false;
    }

    private void AnnotationSessionToolbarWindow_Activated(object sender, WindowActivatedEventArgs args)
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

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _onCancel();

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (AnnotationDialogs.Showing || _isPaused)
        {
            return;
        }

        _onClear();
    }

    private void FinishButton_Click(object sender, RoutedEventArgs e)
    {
        if (AnnotationDialogs.Showing || _isPaused)
        {
            return;
        }

        _onFinish();
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePaused();
    }

    public void TogglePaused()
    {
        if (AnnotationDialogs.Showing) return;
        _isPaused = !_isPaused;
        UpdateStatusAndPauseUi();
        FinishButton.IsEnabled = _commentCount > 0 && !_isPaused;
        _onPausedChanged(_isPaused);
        if (!_isPaused)
        {
            FollowTarget();
        }
    }

    private void LocateButton_Click(object sender, RoutedEventArgs e)
    {
        NativeMethods.BringWindowToTop(_targetHwnd);
        NativeMethods.SetForegroundWindow(_targetHwnd);
    }

    private void AnnotationSessionToolbarWindow_Closed(object sender, WindowEventArgs args)
    {
        _followTimer.Stop();
        _targetWindowTracker.Dispose();
        _positioner.Dispose();
        _isDraggingTarget = false;
    }
}
