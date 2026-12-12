using ScreenshotCat.Interop;
using ScreenshotCat.Models;
using System.Runtime.InteropServices;
using WinRT.Interop;

namespace ScreenshotCat.Services;

public sealed class HotkeyService : IDisposable
{
    private const int PrimaryCaptureHotkeyId = 2101;
    private const int SecondaryCaptureHotkeyId = 2102;
    private const int AnnotationHotkeyId = 2103;
    private readonly nint _hwnd;
    private readonly HotkeySettings _settings;
    private readonly NativeMethods.SubclassProc _subclassProc;
    private readonly NativeMethods.LowLevelKeyboardProc _keyboardProc;
    private readonly AnnotationHotkeyGesture _annotationGesture = new();
    private readonly object _annotationGestureLock = new();
    private readonly object _hookThreadLock = new();
    private readonly HashSet<uint> _handledKeys = [];
    private nint _keyboardHook;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private volatile bool _hookAvailable;
    private volatile bool _hookStarting;
    private volatile bool _disposed;
    private Timer? _ctrlTabLongPressTimer;
    private Timer? _escapeLongPressTimer;
    private volatile bool _primaryRegistered;
    private volatile bool _secondaryRegistered;
    private volatile bool _annotationRegistered;
    private volatile bool _subclassed;
    private volatile bool _annotationModeActive;

    public event EventHandler? RegistrationChanged;
    public event EventHandler? CaptureRequested;
    public event EventHandler<AnnotationHotkeyGestureResult>? AnnotationHotkeyRequested;

    internal static HotkeyBinding AnnotationEntryBinding => HotkeyBinding.CtrlAltA;
    public bool AnnotationEntryRegistered =>
        IsAnnotationEntryFree
        && ((_subclassed && _annotationRegistered) || _hookStarting || _hookAvailable);
    public bool IsAvailable =>
        _hookStarting
        || _hookAvailable
        || (_subclassed && (_primaryRegistered && _secondaryRegistered));

    public bool AnnotationModeActive
    {
        get => _annotationModeActive;
        set
        {
            if (_annotationModeActive == value)
            {
                return;
            }

            _annotationModeActive = value;
            if (value)
            {
                return;
            }

            lock (_annotationGestureLock)
            {
                StopCtrlTabTimer();
                StopEscapeTimer();
                _annotationGesture.Reset();
            }
        }
    }

    public HotkeyService(Microsoft.UI.Xaml.Window window, HotkeySettings settings)
    {
        _hwnd = WindowNative.GetWindowHandle(window);
        _settings = settings;
        _subclassProc = WndProc;
        _keyboardProc = KeyboardProc;
    }

    public bool Register()
    {
        _subclassed = NativeMethods.SetWindowSubclass(_hwnd, _subclassProc, PrimaryCaptureHotkeyId, 0);
        if (_subclassed)
        {
            _primaryRegistered = NativeMethods.RegisterHotKey(
                _hwnd,
                PrimaryCaptureHotkeyId,
                (uint)_settings.PrimaryCapture.Modifiers | NativeMethods.ModNoRepeat,
                _settings.PrimaryCapture.VirtualKey);
            _secondaryRegistered = NativeMethods.RegisterHotKey(
                _hwnd,
                SecondaryCaptureHotkeyId,
                (uint)_settings.SecondaryCapture.Modifiers | NativeMethods.ModNoRepeat,
                _settings.SecondaryCapture.VirtualKey);
            if (IsAnnotationEntryFree)
            {
                _annotationRegistered = NativeMethods.RegisterHotKey(
                    _hwnd,
                    AnnotationHotkeyId,
                    (uint)AnnotationEntryBinding.Modifiers | NativeMethods.ModNoRepeat,
                    AnnotationEntryBinding.VirtualKey);
            }
        }

        StartHookThread();
        return IsAvailable;
    }

    // The low-level keyboard hook must be installed on a thread that owns a
    // message loop. Keeping it off the UI thread means a stalled UI cannot delay
    // delivery of ordinary keys (for example a browser's own Ctrl+Tab).
    private void StartHookThread()
    {
        if (_hookThread is not null)
        {
            return;
        }

        _hookStarting = true;
        _hookThread = new Thread(KeyboardHookThreadMain)
        {
            IsBackground = true,
            Name = "ScreenshotCat.KeyboardHook"
        };
        _hookThread.SetApartmentState(ApartmentState.STA);
        _hookThread.Start();
    }

    private void KeyboardHookThreadMain()
    {
        // Create the queue before publishing the thread id. Disposal and startup
        // synchronize here so an early close cannot leave a hook behind.
        HookThreadNative.PeekMessage(out _, 0, 0, 0, HookThreadNative.PmNoRemove);
        lock (_hookThreadLock)
        {
            if (_disposed)
            {
                _hookStarting = false;
                return;
            }

            _hookThreadId = HookThreadNative.GetCurrentThreadId();
        }

        var installedHook = NativeMethods.SetWindowsHookEx(NativeMethods.WhKeyboardLl, _keyboardProc, 0, 0);
        lock (_hookThreadLock)
        {
            if (_disposed)
            {
                if (installedHook != 0)
                {
                    NativeMethods.UnhookWindowsHookEx(installedHook);
                }
                _hookStarting = false;
                return;
            }

            _keyboardHook = installedHook;
            _hookAvailable = installedHook != 0;
            _hookStarting = false;
        }

        RegistrationChanged?.Invoke(this, EventArgs.Empty);
        if (!_hookAvailable)
        {
            return;
        }

        while (HookThreadNative.GetMessage(out var message, 0, 0, 0) > 0)
        {
            HookThreadNative.TranslateMessage(ref message);
            HookThreadNative.DispatchMessage(ref message);
        }

        var hook = _keyboardHook;
        _keyboardHook = 0;
        _hookAvailable = false;
        if (hook != 0)
        {
            NativeMethods.UnhookWindowsHookEx(hook);
        }
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam, nuint idSubclass, nuint refData)
    {
        if (msg == NativeMethods.WhHotkey)
        {
            switch ((int)wParam)
            {
                case PrimaryCaptureHotkeyId:
                case SecondaryCaptureHotkeyId:
                    CaptureRequested?.Invoke(this, EventArgs.Empty);
                    return 0;
                case AnnotationHotkeyId:
                    // Direct annotation entry that replaces the old idle Ctrl+Tab.
                    // RegisterHotKey consumes only this exact chord and never
                    // activates or focuses our windows.
                    AnnotationHotkeyRequested?.Invoke(this, new AnnotationHotkeyGestureResult(
                        Handled: true,
                        AnnotationHotkeyAction.ToggleMode,
                        ResolveForegroundRoot()));
                    return 0;
            }
        }

        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private static nint ResolveForegroundRoot()
    {
        var foreground = NativeMethods.GetForegroundWindow();
        return foreground == 0 ? 0 : NativeMethods.GetAncestor(foreground, NativeMethods.GaRoot);
    }

    private bool IsAnnotationEntryFree =>
        _settings.PrimaryCapture != AnnotationEntryBinding
        && _settings.SecondaryCapture != AnnotationEntryBinding;

    private nint KeyboardProc(int nCode, nuint wParam, nint lParam)
    {
        if (!_disposed && nCode >= 0)
        {
            var data = System.Runtime.InteropServices.Marshal.PtrToStructure<NativeMethods.KBDLLHOOKSTRUCT>(lParam);
            var isKeyDown = wParam == NativeMethods.WmKeyDown || wParam == NativeMethods.WmSysKeyDown;
            var isKeyUp = wParam == NativeMethods.WmKeyUp || wParam == NativeMethods.WmSysKeyUp;
            if (isKeyUp && _handledKeys.Remove(data.vkCode)) return 1;
            if (isKeyDown && _handledKeys.Contains(data.vkCode)) return 1;

            // Tab / Ctrl+Tab / Esc belong to an annotation session only. While idle
            // they must reach the focused application so browser tab switching and
            // normal keyboard input keep working.
            if (_annotationModeActive && !AnnotationDialogs.Showing)
            {
                if (data.vkCode == NativeMethods.VkEscape)
                {
                    // Holding Esc cancels the annotation session; the key itself is never swallowed.
                    DispatchAnnotationGesture(HandleEscapeKey(isKeyDown));
                }
                else if (data.vkCode == NativeMethods.VkTab && (isKeyDown || isKeyUp))
                {
                    var result = HandleTabKey(isKeyDown);
                    if (result.Handled)
                    {
                        DispatchAnnotationGesture(result);
                        return 1;
                    }
                }
            }

            if (!isKeyDown)
            {
                return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
            }

            // Only consume a configured chord if RegisterHotKey did not acquire it.
            if ((!_primaryRegistered && MatchesBinding(data.vkCode, _settings.PrimaryCapture))
                || (!_secondaryRegistered && MatchesBinding(data.vkCode, _settings.SecondaryCapture)))
            {
                _handledKeys.Add(data.vkCode);
                CaptureRequested?.Invoke(this, EventArgs.Empty);
                return 1;
            }
            if (IsAnnotationEntryFree && !_annotationRegistered && MatchesBinding(data.vkCode, AnnotationEntryBinding))
            {
                _handledKeys.Add(data.vkCode);
                AnnotationHotkeyRequested?.Invoke(this, new AnnotationHotkeyGestureResult(
                    true, AnnotationHotkeyAction.ToggleMode, ResolveForegroundRoot()));
                return 1;
            }
        }
        return NativeMethods.CallNextHookEx(_keyboardHook, nCode, wParam, lParam);
    }

    private AnnotationHotkeyGestureResult HandleTabKey(bool isKeyDown)
    {
        lock (_annotationGestureLock)
        {
            if (isKeyDown)
            {
                var controlPressed = (NativeMethods.GetAsyncKeyState(NativeMethods.VkControl) & 0x8000) != 0;
                if (!controlPressed)
                {
                    return _annotationGesture.OnPlainTabDown(AnnotationModeActive);
                }

                var foreground = NativeMethods.GetForegroundWindow();
                var target = NativeMethods.GetAncestor(foreground, NativeMethods.GaRoot);
                var result = _annotationGesture.OnCtrlTabDown(target, Environment.TickCount64);
                _ctrlTabLongPressTimer ??= new Timer(
                    _ => HandleCtrlTabLongPress(),
                    null,
                    AnnotationHotkeyGesture.LongPressMilliseconds,
                    Timeout.Infinite);
                return result;
            }

            var ctrlTabResult = _annotationGesture.OnCtrlTabUp(Environment.TickCount64);
            if (ctrlTabResult.Handled)
            {
                StopCtrlTabTimer();
                return ctrlTabResult;
            }

            return _annotationGesture.OnPlainTabUp();
        }
    }

    private AnnotationHotkeyGestureResult HandleEscapeKey(bool isKeyDown)
    {
        lock (_annotationGestureLock)
        {
            if (!isKeyDown)
            {
                StopEscapeTimer();
                return _annotationGesture.OnEscapeUp(Environment.TickCount64);
            }

            var foreground = NativeMethods.GetForegroundWindow();
            var target = NativeMethods.GetAncestor(foreground, NativeMethods.GaRoot);
            var result = _annotationGesture.OnEscapeDown(target, Environment.TickCount64);
            _escapeLongPressTimer ??= new Timer(
                _ => HandleEscapeLongPress(),
                null,
                AnnotationHotkeyGesture.LongPressMilliseconds,
                Timeout.Infinite);
            return result;
        }
    }

    private void HandleEscapeLongPress()
    {
        AnnotationHotkeyGestureResult result;
        lock (_annotationGestureLock)
        {
            result = _annotationGesture.OnEscapeLongPress(Environment.TickCount64);
        }

        DispatchAnnotationGesture(result);
    }

    private void HandleCtrlTabLongPress()
    {
        AnnotationHotkeyGestureResult result;
        lock (_annotationGestureLock)
        {
            result = _annotationGesture.OnCtrlTabLongPress(Environment.TickCount64);
        }

        DispatchAnnotationGesture(result);
    }

    private void DispatchAnnotationGesture(AnnotationHotkeyGestureResult result)
    {
        if (_annotationModeActive && result.Action != AnnotationHotkeyAction.None)
        {
            AnnotationHotkeyRequested?.Invoke(this, result);
        }
    }

    private static bool MatchesBinding(uint virtualKey, HotkeyBinding binding)
    {
        if (virtualKey != binding.VirtualKey)
        {
            return false;
        }

        var controlPressed = IsPressed(NativeMethods.VkControl);
        var altPressed = IsPressed(NativeMethods.VkMenu);
        var shiftPressed = IsPressed(NativeMethods.VkShift);
        var winPressed = IsPressed(NativeMethods.VkLWin) || IsPressed(NativeMethods.VkRWin);
        return controlPressed == binding.Modifiers.HasFlag(HotkeyModifiers.Control)
            && altPressed == binding.Modifiers.HasFlag(HotkeyModifiers.Alt)
            && shiftPressed == binding.Modifiers.HasFlag(HotkeyModifiers.Shift)
            && winPressed == binding.Modifiers.HasFlag(HotkeyModifiers.Win);
    }

    private static bool IsPressed(int virtualKey) =>
        (NativeMethods.GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private void StopCtrlTabTimer()
    {
        _ctrlTabLongPressTimer?.Dispose();
        _ctrlTabLongPressTimer = null;
    }

    private void StopEscapeTimer()
    {
        _escapeLongPressTimer?.Dispose();
        _escapeLongPressTimer = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        lock (_hookThreadLock)
        {
            _disposed = true;
            if (_hookThreadId != 0)
            {
                HookThreadNative.PostThreadMessage(_hookThreadId, HookThreadNative.WmQuit, 0, 0);
            }
        }

        lock (_annotationGestureLock)
        {
            StopCtrlTabTimer();
            StopEscapeTimer();
        }

        if (_primaryRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, PrimaryCaptureHotkeyId);
            _primaryRegistered = false;
        }

        if (_secondaryRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, SecondaryCaptureHotkeyId);
            _secondaryRegistered = false;
        }

        if (_annotationRegistered)
        {
            NativeMethods.UnregisterHotKey(_hwnd, AnnotationHotkeyId);
            _annotationRegistered = false;
        }

        if (_subclassed)
        {
            NativeMethods.RemoveWindowSubclass(_hwnd, _subclassProc, PrimaryCaptureHotkeyId);
            _subclassed = false;
        }

    }

    // Hook-thread P/Invokes are kept local to keep the message-loop details out
    // of the shared interop surface.
    private static class HookThreadNative
    {
        internal const uint WmQuit = 0x0012;
        internal const uint PmNoRemove = 0x0000;

        [StructLayout(LayoutKind.Sequential)]
        internal struct MSG
        {
            public nint hwnd;
            public uint message;
            public nint wParam;
            public nint lParam;
            public uint time;
            public int ptX;
            public int ptY;
            public uint lPrivate;
        }

        [DllImport("kernel32.dll")]
        internal static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        internal static extern int GetMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PeekMessage(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TranslateMessage(ref MSG lpMsg);

        [DllImport("user32.dll")]
        internal static extern nint DispatchMessage(ref MSG lpMsg);

        [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool PostThreadMessage(uint idThread, uint msg, nuint wParam, nint lParam);
    }
}
