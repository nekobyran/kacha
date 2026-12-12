using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using ScreenshotCat.Interop;
using ScreenshotCat.Services;
using WinRT.Interop;
using DRectangle = System.Drawing.Rectangle;

namespace ScreenshotCat;

public sealed partial class FullscreenAnnotationToolbarWindow : Window
{
    private const int ToolbarHeightDip = 40;
    private const int ToolbarWidthDip = 344;

    private readonly nint _ownerHwnd;
    private readonly DRectangle _monitorBounds;
    private readonly Action _onClose;
    private readonly Action _onAnnotate;
    private readonly Action _onExitAnnotation;
    private readonly Func<Task> _onSaveAsync;
    private readonly ToolbarPositioner _positioner;
    private AppWindow? _appWindow;
    private AppWindow? _ownerAppWindow;
    private bool _annotationMode;
    private bool _isSaving;
    private bool _isShown;

    public FullscreenAnnotationToolbarWindow(
        nint ownerHwnd,
        DRectangle monitorBounds,
        Action onClose,
        Action onAnnotate,
        Action onExitAnnotation,
        Func<Task> onSaveAsync)
    {
        _ownerHwnd = ownerHwnd;
        _monitorBounds = monitorBounds;
        _onClose = onClose;
        _onAnnotate = onAnnotate;
        _onExitAnnotation = onExitAnnotation;
        _onSaveAsync = onSaveAsync;

        InitializeComponent();
        SystemBackdrop = new ScreenshotCat.Services.ToolbarAcrylicBackdrop();
        ConfigureWindow();
        _positioner = new ToolbarPositioner(this, Root, _appWindow!, PositionAtMonitorTop);
        if (_ownerHwnd != 0)
        {
            _ownerAppWindow = AppWindow.GetFromWindowId(Win32Interop.GetWindowIdFromWindow(_ownerHwnd));
            if (_ownerAppWindow is not null)
            {
                _ownerAppWindow.Changed += OwnerAppWindow_Changed;
            }
        }
        Activated += ToolbarWindow_Activated;
        Closed += ToolbarWindow_Closed;
    }

    public void ShowAtMonitorTop()
    {
        _isShown = true;
        PositionAtMonitorTop();
        var hwnd = WindowNative.GetWindowHandle(this);
        _appWindow?.Show(activateWindow: false);
        NativeMethods.BringWindowToTop(hwnd);
    }

    private void PositionAtMonitorTop()
    {
        if (!_isShown)
        {
            return;
        }

        if (!ToolbarPositioner.TryGetTargetBounds(_ownerHwnd, out var bounds))
        {
            bounds = new NativeMethods.RECT
            {
                Left = _monitorBounds.Left,
                Top = _monitorBounds.Top,
                Right = _monitorBounds.Right,
                Bottom = _monitorBounds.Bottom
            };
        }

        _positioner.PlaceAtTop(bounds, ToolbarWidthDip, ToolbarHeightDip);
    }

    private void OwnerAppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
    {
        PositionAtMonitorTop();
    }

    public void SetAnnotationMode(bool annotationMode)
    {
        _annotationMode = annotationMode;
        ModeText.Text = annotationMode ? "全屏批注" : "全屏常驻批注";
        ActionText.Text = annotationMode ? "结束批注" : "批注";
        SaveButton.Visibility = annotationMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ConfigureWindow()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.IsShownInSwitchers = false;
        _appWindow.Hide();
        NativeMethods.ConfigureBorderlessToolWindow(hwnd, _ownerHwnd);
        NativeMethods.DisableDwmBorder(hwnd);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _onClose();

    private void ActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_annotationMode)
        {
            _onExitAnnotation();
            return;
        }

        _onAnnotate();
    }

    private async void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isSaving)
        {
            return;
        }

        _isSaving = true;
        SaveButton.IsEnabled = false;
        try
        {
            await _onSaveAsync();
        }
        finally
        {
            _isSaving = false;
            SaveButton.IsEnabled = true;
        }
    }

    private void ToolbarWindow_Activated(object sender, WindowActivatedEventArgs args)
    {
        NativeMethods.DisableDwmBorder(WindowNative.GetWindowHandle(this));
    }

    private void ToolbarWindow_Closed(object sender, WindowEventArgs args)
    {
        _isShown = false;
        if (_ownerAppWindow is not null)
        {
            _ownerAppWindow.Changed -= OwnerAppWindow_Changed;
            _ownerAppWindow = null;
        }
        _positioner.Dispose();
    }
}
