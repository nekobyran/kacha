using System.Drawing;
using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using ScreenshotCat.Models;
using ScreenshotCat.Interop;
using ScreenshotCat.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace ScreenshotCat;

public sealed partial class MainWindow : Window
{
    private readonly ScreenCaptureService _captureService = new();
    private readonly ClipboardService _clipboardService = new();
    private readonly SelectionDetectionService _selectionDetectionService = new();
    private readonly StartupService _startupService = new();
    private readonly HotkeySettingsService _hotkeySettingsService = new();
    private readonly PersistentWindowService _persistentWindowService = new();
    private readonly AnnotationUiVisibilityState _annotationUiVisibilityState = new();
    private readonly DispatcherTimer _persistentWindowRestoreTimer = new();
    private HotkeySettings _hotkeySettings = HotkeySettings.Default;
    private readonly TrayService _trayService;
    private readonly ComponentInspector _inspector;
    private HotkeyService? _hotkeyService;
    private CaptureOverlayWindow? _overlayWindow;
    private readonly Dictionary<nint, AttachedToolbarWindow> _attachedToolbarWindows = [];
    private WindowAnnotationOverlayWindow? _annotationOverlayWindow;
    private AnnotationSessionToolbarWindow? _annotationSessionToolbarWindow;
    private nint _activeAnnotationTargetHwnd;
    private Guid _activeAnnotationSessionId;
    private bool _isExiting;
    private bool _confirmingExit;
    private int _capturePending;
    private int _restorePending;
    private readonly HashSet<WindowAnnotationOverlayWindow> _savingAnnotationWindows = [];

    public bool HotkeyRegistered { get; private set; }
    public bool AnnotationEntryRegistered => _hotkeyService?.AnnotationEntryRegistered == true;
    public event EventHandler? HotkeyStatusChanged;
    public HotkeySettings HotkeySettings => _hotkeySettings;
    public bool AutoGraphicRecognition { get; set; }
    public bool StartupRegistered { get; private set; }
    public SaveResult? LastSave { get; private set; }

    public bool LastSaveCopiedToClipboard { get; private set; }

    public event EventHandler<SaveResult>? ScreenshotSaved;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.SetIcon("Assets/AppIcon.ico");
        AppWindow.Resize(new SizeInt32(620, 480));

        RootFrame.Navigate(typeof(MainPage));
        StartupRegistered = _startupService.IsEnabled();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        _trayService = new TrayService(iconPath);
        _trayService.ShowRequested += (_, _) => DispatcherQueue.TryEnqueue(ShowFromBackground);
        _trayService.CaptureRequested += (_, _) => DispatcherQueue.TryEnqueue(StartCapture);
        _trayService.ExitRequested += (_, _) => DispatcherQueue.TryEnqueue(ExitApplication);
        _hotkeySettings = _hotkeySettingsService.Load();
        _inspector = new ComponentInspector(this);
        ToolTipService.SetToolTip(InspectButton, _inspector.Registered
            ? "组件检查  Ctrl + Alt + I" : "组件检查快捷键被占用，可点击打开");
        RegisterHotkey();
        Closed += MainWindow_Closed;
        UpdateTrayToolTip();

        _persistentWindowRestoreTimer.Interval = TimeSpan.FromSeconds(2);
        _persistentWindowRestoreTimer.Tick += (_, _) => RestorePersistentToolbars();
        _persistentWindowRestoreTimer.Start();

        RootFrame.Loaded += (_, _) =>
        {
            if (Environment.GetCommandLineArgs().Contains(StartupService.StartupArgument))
                HideToBackground();
            RestorePersistentToolbars();
        };

    }

    private void InspectButton_Click(object sender, RoutedEventArgs args) => _inspector.Start();

    public void StartCapture()
    {
        if (AnnotationDialogs.Showing || _confirmingExit) return;
        if (_annotationOverlayWindow is not null)
        {
            _annotationOverlayWindow.RequestExitAnnotationMode();
            return;
        }
        if (_overlayWindow is not null)
        {
            _overlayWindow.Activate();
            return;
        }

        if (Interlocked.Exchange(ref _capturePending, 1) != 0)
        {
            return;
        }

        _ = CaptureInBackgroundAsync();
    }

    private async Task CaptureInBackgroundAsync()
    {
        CaptureResult capture;
        Point cursorSystemPoint;
        Rectangle? initialSelection;
        try
        {
            (capture, cursorSystemPoint, initialSelection) = await Task.Run(() =>
            {
                var cursorPoint = _captureService.GetCursorPosition();
                var point = new Point(cursorPoint.X, cursorPoint.Y);
                var result = _captureService.CaptureMonitorAtCursor();
                var selection = _selectionDetectionService.DetectWindowAtPoint(
                        point,
                        result.MonitorBounds,
                        Environment.ProcessId)
                    ?? _selectionDetectionService.DetectForegroundWindow(result.MonitorBounds, Environment.ProcessId);
                return (result, point, selection);
            });
        }
        catch (Exception error)
        {
            Interlocked.Exchange(ref _capturePending, 0);
            ShowFromBackground();
            CaptureError.Message = error.Message;
            CaptureError.IsOpen = true;
            return;
        }

        try
        {
            if (_isExiting)
            {
                capture.Dispose();
                return;
            }

            if (_overlayWindow is not null)
            {
                capture.Dispose();
                _overlayWindow.Activate();
                return;
            }

            var overlay = new CaptureOverlayWindow(
                capture,
                AutoGraphicRecognition,
                OnScreenshotSavedAsync,
                cursorSystemPoint,
                initialSelection,
                hwnd => ShowAttachedToolbar(hwnd));
            overlay.Closed += (_, _) => _overlayWindow = null;
            _overlayWindow = overlay;
            overlay.Activate();
        }
        finally
        {
            Interlocked.Exchange(ref _capturePending, 0);
        }
    }

    public void StartDirectAnnotationForWindow(nint targetHwnd, bool showToolbar = true)
    {
        if (AnnotationDialogs.Showing || _confirmingExit) return;
        if (_annotationOverlayWindow is not null)
        {
            _annotationOverlayWindow.RequestExitAnnotationMode();
            return;
        }
        if (_overlayWindow?.HasChanges == true)
        {
            _overlayWindow.RequestClose();
            return;
        }
        if (targetHwnd == 0 || !NativeMethods.GetWindowRect(targetHwnd, out _))
        {
            return;
        }

        if (showToolbar)
        {
            _annotationUiVisibilityState.ShowToolbar(targetHwnd);
        }
        else
        {
            _annotationUiVisibilityState.HideToolbar(targetHwnd);
        }

        var sessionId = Guid.NewGuid();
        _activeAnnotationTargetHwnd = targetHwnd;
        _activeAnnotationSessionId = sessionId;

        if (_attachedToolbarWindows.Remove(targetHwnd, out var attachedToolbar))
        {
            attachedToolbar.Close();
        }

        _overlayWindow?.Close();
        _annotationOverlayWindow?.Close();
        _annotationSessionToolbarWindow?.Close();

        var annotationWindow = new WindowAnnotationOverlayWindow(targetHwnd);
        var returnToPersistentToolbar = false;
        AnnotationSessionToolbarWindow sessionToolbar = null!;
        sessionToolbar = new AnnotationSessionToolbarWindow(
            targetHwnd,
            WindowNative.GetWindowHandle(annotationWindow),
            () =>
            {
                annotationWindow.RequestExitAnnotationMode(returnToPersistentToolbar: false);
            },
            annotationWindow.ClearAnnotations,
            () =>
            {
                returnToPersistentToolbar = true;
                _ = SaveAnnotationSessionAsync(annotationWindow, sessionToolbar);
            },
            annotationWindow.SetPaused);
        _annotationOverlayWindow = annotationWindow;
        _annotationSessionToolbarWindow = sessionToolbar;
        annotationWindow.SetCompanionToolbarWindow(WindowNative.GetWindowHandle(sessionToolbar));
        annotationWindow.CommentCountChanged += (_, count) => sessionToolbar.SetCommentCount(count);
        annotationWindow.ExitAnnotationModeRequested += (_, _) =>
        {
            returnToPersistentToolbar = annotationWindow.ReturnToPersistentToolbarOnExit;
            _ = ExitAnnotationSessionAsync(annotationWindow, sessionToolbar);
        };
        annotationWindow.Closed += (_, _) =>
        {
            if (ReferenceEquals(_annotationOverlayWindow, annotationWindow))
            {
                _annotationOverlayWindow = null;
            }

            if (ReferenceEquals(_annotationSessionToolbarWindow, sessionToolbar))
            {
                _annotationSessionToolbarWindow = null;
                sessionToolbar.Close();
            }

            var ownsActiveSession = _activeAnnotationSessionId == sessionId;
            if (ownsActiveSession && !returnToPersistentToolbar && !annotationWindow.ReturnToPersistentToolbarOnExit)
                _persistentWindowService.Forget(targetHwnd);
            if (ownsActiveSession)
            {
                _activeAnnotationSessionId = Guid.Empty;
                _activeAnnotationTargetHwnd = 0;
                if (_hotkeyService is not null)
                {
                    _hotkeyService.AnnotationModeActive = false;
                }
            }

            if (ownsActiveSession
                && returnToPersistentToolbar
                && !_annotationUiVisibilityState.IsToolbarHidden(targetHwnd)
                && NativeMethods.IsWindowVisible(targetHwnd))
            {
                DispatcherQueue.TryEnqueue(() => ShowAttachedToolbar(targetHwnd));
            }
        };
        annotationWindow.StartFollowing();
        if (_hotkeyService is not null)
        {
            _hotkeyService.AnnotationModeActive = true;
        }
        sessionToolbar.SetCommentCount(annotationWindow.CommentCount);
        sessionToolbar.StartFollowing(startHidden: !_annotationUiVisibilityState.SessionToolbarVisibleOnStart(targetHwnd));
    }

#if DEBUG
    public void ShowPersistentAnnotationForWindow(nint targetHwnd) => ShowAttachedToolbar(targetHwnd);
#endif

    private async Task SaveAnnotationSessionAsync(
        WindowAnnotationOverlayWindow annotationWindow,
        AnnotationSessionToolbarWindow sessionToolbar)
    {
        if (!_savingAnnotationWindows.Add(annotationWindow))
        {
            return;
        }

        try
        {
            annotationWindow.CommitDraft();
            sessionToolbar.SetSavingState(true);
            annotationWindow.SetSaving(true);
            var result = await annotationWindow.SaveAnnotationsAsync();
            if (result is null)
            {
                sessionToolbar.SetSavingState(false, "请先添加批注");
                return;
            }

            var clipboardFiles = result.ImagePaths
                .Append(result.TextPath)
                .ToArray();
            LastSave = new SaveResult(result.ImagePaths[0], result.SummaryText, result.TextPath);
            LastSaveCopiedToClipboard = await TryCopyFilesAndTextAsync(clipboardFiles, result.SummaryText);
            ScreenshotSaved?.Invoke(this, LastSave);
            annotationWindow.Close();
        }
        catch (Exception error)
        {
            sessionToolbar.SetSavingState(false, "保存失败，请重试");
            await AnnotationDialogs.ShowAsync(annotationWindow.DialogRoot(this), "批注尚未保存",
                error.Message, "知道了", "继续编辑");
        }
        finally
        {
            _savingAnnotationWindows.Remove(annotationWindow);
            annotationWindow.SetSaving(false);
        }
    }

    private async Task ExitAnnotationSessionAsync(
        WindowAnnotationOverlayWindow annotationWindow,
        AnnotationSessionToolbarWindow sessionToolbar)
    {
        if (_confirmingExit || AnnotationDialogs.Showing || _savingAnnotationWindows.Contains(annotationWindow)) return;
        _confirmingExit = true;
        try
        {
            if (annotationWindow.HasDraft || annotationWindow.CommentCount > 0)
            {
                var choice = await AnnotationDialogs.ConfirmExitAsync(annotationWindow.DialogRoot(this));
                if (choice == ContentDialogResult.None)
                {
                    annotationWindow.ResumeEditing();
                    return;
                }
                if (choice == ContentDialogResult.Primary)
                {
                    await SaveAnnotationSessionAsync(annotationWindow, sessionToolbar);
                    return;
                }
            }
            annotationWindow.Close();
        }
        finally { _confirmingExit = false; }
    }

    public async Task<bool> CopyLastAsync()
    {
        if (LastSave is null)
        {
            return false;
        }

        LastSaveCopiedToClipboard = await TryCopyImageAsync(LastSave.ImagePath);
        return LastSaveCopiedToClipboard;
    }

    public void HideToBackground()
    {
        NativeMethods.ShowWindow(WindowNative.GetWindowHandle(this), NativeMethods.SwHide);
    }

    public void ShowFromBackground()
    {
        var hwnd = WindowNative.GetWindowHandle(this);
        NativeMethods.ShowWindow(hwnd, NativeMethods.SwShow);
        NativeMethods.BringWindowToTop(hwnd);
        NativeMethods.SetForegroundWindow(hwnd);
    }

    public async void ExitApplication()
    {
        if (_confirmingExit || _isExiting || AnnotationDialogs.Showing || _savingAnnotationWindows.Count != 0) return;
        if (_annotationOverlayWindow is { } current && _annotationSessionToolbarWindow is { } activeToolbar)
        {
            await ExitAnnotationSessionAsync(current, activeToolbar);
            if (_annotationOverlayWindow is not null) return;
        }
        if (_overlayWindow is { } capture && !await capture.TryCloseAsync()) return;
        _isExiting = true;
        _persistentWindowRestoreTimer.Stop();
        _inspector.Dispose();
        _overlayWindow?.Close();
        _overlayWindow = null;
        foreach (var toolbar in _attachedToolbarWindows.Values.ToArray())
        {
            toolbar.Close();
        }
        _attachedToolbarWindows.Clear();
        _annotationOverlayWindow?.Close();
        _annotationSessionToolbarWindow?.Close();
        _trayService.Dispose();
        Close();
    }

    private void ShowAttachedToolbar(nint targetHwnd, bool remember = true)
    {
        if (targetHwnd == 0 || !NativeMethods.IsWindowVisible(targetHwnd))
        {
            return;
        }

        if (!remember && _annotationUiVisibilityState.IsToolbarHidden(targetHwnd))
        {
            return;
        }

        if (remember)
        {
            _annotationUiVisibilityState.ShowToolbar(targetHwnd);
        }

        if (targetHwnd == _activeAnnotationTargetHwnd)
        {
            return;
        }

        if (_attachedToolbarWindows.TryGetValue(targetHwnd, out var existing))
        {
            return;
        }

        if (remember)
        {
            _persistentWindowService.Remember(targetHwnd);
            NativeMethods.BringWindowToTop(targetHwnd);
            NativeMethods.SetForegroundWindow(targetHwnd);
        }

        var toolbar = new AttachedToolbarWindow(targetHwnd, hwnd => DispatcherQueue.TryEnqueue(() => StartDirectAnnotationForWindow(hwnd)));
        _attachedToolbarWindows[targetHwnd] = toolbar;
        toolbar.CancelRequested += (_, _) => _persistentWindowService.Forget(targetHwnd);
        toolbar.Closed += (_, _) =>
        {
            if (_attachedToolbarWindows.TryGetValue(targetHwnd, out var current)
                && ReferenceEquals(current, toolbar))
            {
                _attachedToolbarWindows.Remove(targetHwnd);
            }
        };
        toolbar.StartFollowing();
    }

    private async void RestorePersistentToolbars()
    {
        if (_isExiting || !_persistentWindowService.HasTargets)
        {
            return;
        }

        if (Interlocked.Exchange(ref _restorePending, 1) != 0)
        {
            return;
        }

        try
        {
            var resolved = await Task.Run(_persistentWindowService.ResolveAvailableWindows);
            if (_isExiting)
            {
                return;
            }

            foreach (var hwnd in resolved)
            {
                if (hwnd == _activeAnnotationTargetHwnd)
                {
                    continue;
                }

                ShowAttachedToolbar(hwnd, remember: false);
            }
        }
        catch
        {
            // The restore timer retries on its next tick.
        }
        finally
        {
            Interlocked.Exchange(ref _restorePending, 0);
        }
    }

    public bool TryUpdateHotkeySettings(HotkeySettings settings, out string error)
    {
        if (!settings.TryValidate(out error))
        {
            return false;
        }

        var previousSettings = _hotkeySettings;
        if (!ApplyHotkeySettings(settings))
        {
            _ = ApplyHotkeySettings(previousSettings);
            error = "新的快捷键无法注册，已恢复之前的设置。";
            return false;
        }

        if (_hotkeySettingsService.TrySave(settings, out error))
        {
            UpdateTrayToolTip();
            return true;
        }

        _ = ApplyHotkeySettings(previousSettings);
        return false;
    }

    private void RegisterHotkey()
    {
        _ = ApplyHotkeySettings(_hotkeySettings);
    }

    private bool ApplyHotkeySettings(HotkeySettings settings)
    {
        _hotkeyService?.Dispose();
        _hotkeySettings = settings;
        var service = new HotkeyService(this, settings);
        _hotkeyService = service;
        service.RegistrationChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(_hotkeyService, service) || _isExiting)
            {
                return;
            }

            HotkeyRegistered = service.IsAvailable;
            UpdateTrayToolTip();
            HotkeyStatusChanged?.Invoke(this, EventArgs.Empty);
        });
        service.CaptureRequested += (_, _) => DispatcherQueue.TryEnqueue(StartCapture);
        service.AnnotationHotkeyRequested += (_, gesture) =>
            DispatcherQueue.TryEnqueue(() => HandleAnnotationHotkey(gesture));
        service.AnnotationModeActive = _annotationOverlayWindow is not null;
        HotkeyRegistered = service.Register();
        return HotkeyRegistered;
    }

    private void HandleAnnotationHotkey(AnnotationHotkeyGestureResult gesture)
    {
        if (AnnotationDialogs.Showing || _confirmingExit) return;
        if (_annotationOverlayWindow is not null && _savingAnnotationWindows.Contains(_annotationOverlayWindow))
        {
            return;
        }

        switch (gesture.Action)
        {
            case AnnotationHotkeyAction.TogglePause:
                _annotationSessionToolbarWindow?.TogglePaused();
                break;
            case AnnotationHotkeyAction.ToggleMode:
                if (_annotationOverlayWindow is not null)
                {
                    _annotationOverlayWindow.RequestExitAnnotationMode();
                    break;
                }

                var toggleTarget = ResolveAnnotationTarget(gesture.TargetHwnd);
                if (toggleTarget != 0)
                {
                    StartDirectAnnotationForWindow(
                        toggleTarget,
                        showToolbar: _annotationUiVisibilityState.SessionToolbarVisibleOnStart(toggleTarget));
                }
                break;
            case AnnotationHotkeyAction.ToggleToolbar:
                ToggleAnnotationToolbar(ResolveAnnotationTarget(gesture.TargetHwnd));
                break;
            case AnnotationHotkeyAction.CancelAnnotation:
                CancelAnnotationSession(ResolveAnnotationTarget(gesture.TargetHwnd));
                break;
            case AnnotationHotkeyAction.ExitAnnotation:
                _annotationOverlayWindow?.RequestExitAnnotationMode();
                break;
        }
    }

    private nint ResolveAnnotationTarget(nint foregroundHwnd)
    {
        if (_activeAnnotationTargetHwnd != 0)
        {
            return _activeAnnotationTargetHwnd;
        }

        if (foregroundHwnd == 0 || !NativeMethods.IsWindowVisible(foregroundHwnd))
        {
            return 0;
        }

        _ = NativeMethods.GetWindowThreadProcessId(foregroundHwnd, out var processId);
        return processId != 0 && !ProcessIdentityService.IsCurrentApplicationProcess(processId)
            ? foregroundHwnd
            : 0;
    }

    private void ToggleAnnotationToolbar(nint targetHwnd)
    {
        if (targetHwnd == 0)
        {
            return;
        }

        if (_annotationUiVisibilityState.IsToolbarHidden(targetHwnd))
        {
            ShowAnnotationToolbarForWindow(targetHwnd);
        }
        else
        {
            HideAnnotationUiForWindow(targetHwnd);
        }
    }

    private void ShowAnnotationToolbarForWindow(nint targetHwnd)
    {
        _annotationUiVisibilityState.ShowToolbar(targetHwnd);
        if (targetHwnd == _activeAnnotationTargetHwnd && _annotationSessionToolbarWindow is not null)
        {
            _annotationSessionToolbarWindow.ShowToolbar();
            return;
        }

        ShowAttachedToolbar(targetHwnd);
    }

    private void CancelAnnotationSession(nint targetHwnd)
    {
        if (targetHwnd == 0 || targetHwnd != _activeAnnotationTargetHwnd)
        {
            return;
        }

        _annotationOverlayWindow?.RequestExitAnnotationMode(returnToPersistentToolbar: false);
    }

    private void HideAnnotationUiForWindow(nint targetHwnd)
    {
        if (targetHwnd == 0)
        {
            return;
        }

        _annotationUiVisibilityState.HideToolbar(targetHwnd);
        _persistentWindowService.Forget(targetHwnd);
        if (_attachedToolbarWindows.Remove(targetHwnd, out var toolbar))
        {
            toolbar.Close();
        }

        if (targetHwnd == _activeAnnotationTargetHwnd)
        {
            // Hiding keeps the running annotation session alive, only the session toolbar goes away.
            _annotationSessionToolbarWindow?.HideToolbar();
        }
    }

    private async Task OnScreenshotSavedAsync(SaveResult result)
    {
        LastSave = result;
        LastSaveCopiedToClipboard = await TryCopyImageAsync(result.ImagePath);
        ScreenshotSaved?.Invoke(this, result);
    }

    private async Task<bool> TryCopyImageAsync(string imagePath)
    {
        try
        {
            await _clipboardService.CopyImageAsync(imagePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<bool> TryCopyFilesAndTextAsync(IReadOnlyList<string> filePaths, string text)
    {
        try
        {
            await _clipboardService.CopyFilesAndTextAsync(filePaths, text);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void MainWindow_Closed(object sender, WindowEventArgs args)
    {
        if (!_isExiting)
        {
            args.Handled = true;
            HideToBackground();
            UpdateTrayToolTip();
            return;
        }

        _hotkeyService?.Dispose();
        _persistentWindowRestoreTimer.Stop();
        _overlayWindow?.Close();
        _overlayWindow = null;
        foreach (var toolbar in _attachedToolbarWindows.Values.ToArray())
        {
            toolbar.Close();
        }
        _attachedToolbarWindows.Clear();
        _annotationOverlayWindow?.Close();
        _annotationSessionToolbarWindow?.Close();
    }

    private void UpdateTrayToolTip()
    {
        var status = HotkeyRegistered ? "截图热键已就绪" : "截图热键不可用";
        var startup = StartupRegistered ? "已设置开机自启" : "开机自启未启用";
        _trayService.SetToolTip($"kacha - {status}，{startup}");
    }
}
