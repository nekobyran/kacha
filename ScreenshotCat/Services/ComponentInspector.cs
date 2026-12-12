using Microsoft.UI.Dispatching;
using ScreenshotCat.Interop;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using WinRT.Interop;

namespace ScreenshotCat.Services;

/// <summary>
/// Registers Ctrl+Alt+I on the main window and shows the component inspector.
/// The accessibility snapshot and hit testing live in kacha-web-inspection; this
/// class only resolves the target window and owns the WinUI panel lifetime.
/// </summary>
public sealed partial class ComponentInspector : IDisposable
{
    // Keep away from the capture hotkeys 2101-2103 and the tray/timer ids.
    private const int InspectHotkeyId = 2301;
    private const int InspectSubclassId = 2301;
    private const uint VkI = 0x49;
    private const int InspectionTimeoutMs = 10_000;
    private const uint GwHwndNext = 2;
    private const uint HotkeyModifiers =
        NativeMethods.ModControl | NativeMethods.ModAlt | NativeMethods.ModNoRepeat;

    private static readonly SemaphoreSlim InspectionGate = new(1, 1);

    private readonly nint _hwnd;
    private readonly DispatcherQueue _dispatcherQueue;
    private readonly NativeMethods.SubclassProc _subclassProc;
    private readonly bool _hotkeyRegistered;
    private readonly bool _subclassed;
    private ComponentInspectorWindow? _panel;
    private nint _activeTargetHwnd;
    private int _starting;
    private int _sessionVersion;
    private bool _disposed;

    public bool Registered { get; }

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    public ComponentInspector(Microsoft.UI.Xaml.Window owner)
    {
        ArgumentNullException.ThrowIfNull(owner);

        _hwnd = WindowNative.GetWindowHandle(owner);
        _dispatcherQueue = owner.DispatcherQueue;
        _subclassProc = WndProc;
        _subclassed = NativeMethods.SetWindowSubclass(
            _hwnd,
            _subclassProc,
            InspectSubclassId,
            0);
        _hotkeyRegistered = _subclassed && NativeMethods.RegisterHotKey(
            _hwnd,
            InspectHotkeyId,
            HotkeyModifiers,
            VkI);
        Registered = _subclassed && _hotkeyRegistered;
    }

    /// <summary>
    /// Reads the current target window and opens the inspector. The hotkey and
    /// the main-window button can both use this entry point.
    /// </summary>
    public void Start()
    {
        if (_disposed)
        {
            return;
        }

        if (!_dispatcherQueue.HasThreadAccess)
        {
            _dispatcherQueue.TryEnqueue(Start);
            return;
        }

        if (Interlocked.Exchange(ref _starting, 1) != 0)
        {
            return;
        }

        _ = StartCoreAsync();
    }

    private async Task StartCoreAsync()
    {
        try
        {
            var cursor = GetCursorPosition();
            var target = ResolveTarget(cursor);
            var title = target == 0 ? string.Empty : GetWindowTitle(target);
            var targetBounds = GetWindowBounds(target);
            var version = Interlocked.Increment(ref _sessionVersion);

            var previous = _panel;
            _panel = null;
            _activeTargetHwnd = 0;
            if (previous is not null)
            {
                previous.RefreshRequested -= Panel_RefreshRequested;
                previous.Closed -= Panel_Closed;
                previous.Close();
            }

            var panel = new ComponentInspectorWindow(target, title, targetBounds);
            _panel = panel;
            _activeTargetHwnd = target;
            panel.RefreshRequested += Panel_RefreshRequested;
            panel.Closed += Panel_Closed;
            panel.ShowInspector();

            if (target == 0)
            {
                panel.SetSnapshotError("请先切换到要检查的窗口，再按 Ctrl+Alt+I。");
                return;
            }

            panel.SetLoading("正在读取组件树…");
            var snapshot = await CaptureSnapshotAsync(target);
            if (_disposed
                || version != Volatile.Read(ref _sessionVersion)
                || !ReferenceEquals(_panel, panel))
            {
                return;
            }

            panel.ApplySnapshot(snapshot.NodeCount, snapshot.Truncated);
            await panel.SelectInitialAsync(cursor.X, cursor.Y);
        }
        catch (Exception exception)
        {
            var panel = _panel;
            if (!_disposed && panel is not null)
            {
                panel.SetSnapshotError(exception.Message);
            }
        }
        finally
        {
            Volatile.Write(ref _starting, 0);
        }
    }

    private async void Panel_RefreshRequested(object? sender, EventArgs e)
    {
        if (sender is not ComponentInspectorWindow panel
            || panel.TargetHwnd == 0
            || _disposed)
        {
            return;
        }

        try
        {
            panel.SetLoading("正在重新读取组件树…");
            var target = panel.TargetHwnd;
            panel.UpdateTargetInfo(GetWindowTitle(target), GetWindowBounds(target));
            var snapshot = await CaptureSnapshotAsync(target);
            if (_disposed || !ReferenceEquals(_panel, panel))
            {
                return;
            }

            panel.ApplySnapshot(snapshot.NodeCount, snapshot.Truncated);
            var cursor = GetCursorPosition();
            await panel.SelectInitialAsync(cursor.X, cursor.Y);
        }
        catch (Exception exception)
        {
            if (!_disposed && ReferenceEquals(_panel, panel))
            {
                panel.SetSnapshotError(exception.Message);
            }
        }
    }

    private void Panel_Closed(object? sender, Microsoft.UI.Xaml.WindowEventArgs args)
    {
        if (sender is ComponentInspectorWindow panel && ReferenceEquals(_panel, panel))
        {
            panel.RefreshRequested -= Panel_RefreshRequested;
            _panel = null;
            _activeTargetHwnd = 0;
        }
    }

    private nint WndProc(
        nint hwnd,
        uint msg,
        nuint wParam,
        nint lParam,
        nuint idSubclass,
        nuint refData)
    {
        if (msg == NativeMethods.WhHotkey && (int)wParam == InspectHotkeyId)
        {
            if (!_dispatcherQueue.TryEnqueue(Start))
            {
                Start();
            }
            return 0;
        }

        return NativeMethods.DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    private nint ResolveTarget(NativeMethods.POINT cursor)
    {
        var target = RootOf(NativeMethods.GetForegroundWindow());
        if (IsInspectableWindow(target))
        {
            return target;
        }

        target = RootOf(NativeMethods.WindowFromPoint(cursor));
        if (IsInspectableWindow(target))
        {
            return target;
        }

        target = _activeTargetHwnd;
        if (IsInspectableWindow(target))
        {
            return target;
        }

        // Manual Start from the foreground main window has no external
        // foreground to read; the next window in Z order is the best target.
        var below = GetWindow(_hwnd, GwHwndNext);
        for (var index = 0; index < 64 && below != 0; index++)
        {
            target = RootOf(below);
            if (IsInspectableWindow(target))
            {
                return target;
            }

            below = GetWindow(below, GwHwndNext);
        }

        return 0;
    }

    private static nint RootOf(nint hwnd)
    {
        if (hwnd == 0)
        {
            return 0;
        }

        var root = NativeMethods.GetAncestor(hwnd, NativeMethods.GaRoot);
        return root != 0 ? root : hwnd;
    }

    private static bool IsInspectableWindow(nint hwnd)
    {
        if (hwnd == 0
            || !NativeMethods.IsWindow(hwnd)
            || !NativeMethods.IsWindowVisible(hwnd)
            || NativeMethods.IsIconic(hwnd)
            || !NativeMethods.GetWindowRect(hwnd, out var bounds))
        {
            return false;
        }

        var className = NativeMethods.GetWindowClassName(hwnd);
        if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
        {
            return false;
        }

        _ = NativeMethods.GetWindowThreadProcessId(hwnd, out var processId);
        if (processId == 0 || ProcessIdentityService.IsCurrentApplicationProcess(processId))
        {
            return false;
        }

        return bounds.Right - bounds.Left >= 24 && bounds.Bottom - bounds.Top >= 24;
    }

    private static string GetWindowTitle(nint hwnd)
    {
        if (hwnd == 0)
        {
            return string.Empty;
        }

        var title = new StringBuilder(512);
        var length = NativeMethods.GetWindowText(hwnd, title, title.Capacity);
        return length > 0 ? title.ToString(0, length) : string.Empty;
    }

    private static NativeMethods.RECT GetWindowBounds(nint hwnd)
    {
        return hwnd != 0 && NativeMethods.GetWindowRect(hwnd, out var bounds)
            ? bounds
            : default;
    }

    private static NativeMethods.POINT GetCursorPosition()
    {
        return NativeMethods.GetCursorPos(out var point)
            ? point
            : new NativeMethods.POINT();
    }

    internal static async Task<ComponentSnapshotInfo> CaptureSnapshotAsync(nint hwnd)
    {
        await InspectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Bridge.Capture(hwnd, InspectionTimeoutMs))
                .ConfigureAwait(false);
        }
        finally
        {
            InspectionGate.Release();
        }
    }

    internal static async Task<InspectorNode?> HitTestAsync(int x, int y)
    {
        await InspectionGate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Bridge.Hit(x, y)).ConfigureAwait(false);
        }
        finally
        {
            InspectionGate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Increment(ref _sessionVersion);

        if (_hotkeyRegistered)
        {
            _ = NativeMethods.UnregisterHotKey(_hwnd, InspectHotkeyId);
        }

        var panel = _panel;
        _panel = null;
        _activeTargetHwnd = 0;
        if (panel is not null)
        {
            panel.RefreshRequested -= Panel_RefreshRequested;
            panel.Closed -= Panel_Closed;
            panel.Close();
        }

        if (_subclassed)
        {
            _ = NativeMethods.RemoveWindowSubclass(_hwnd, _subclassProc, InspectSubclassId);
        }
    }

    private static partial class Bridge
    {
        [LibraryImport(
            "kacha_winui",
            EntryPoint = "kacha_inspect",
            StringMarshalling = StringMarshalling.Utf8)]
        private static partial nint Inspect(string request);

        [LibraryImport("kacha_winui", EntryPoint = "kacha_free")]
        private static partial void Free(nint result);

        internal static ComponentSnapshotInfo Capture(nint hwnd, int timeoutMs)
        {
            using var document = JsonDocument.Parse(Send(new
            {
                action = "capture",
                hwnd = (long)hwnd,
                timeoutMs
            }));
            var root = document.RootElement;
            ThrowIfError(root);
            return new ComponentSnapshotInfo(
                root.GetProperty("nodeCount").GetInt32(),
                root.GetProperty("truncated").GetBoolean());
        }

        internal static InspectorNode? Hit(int x, int y)
        {
            using var document = JsonDocument.Parse(Send(new
            {
                action = "hit",
                x,
                y
            }));
            var root = document.RootElement;
            ThrowIfError(root);
            if (!root.TryGetProperty("node", out var node)
                || node.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            return ParseNode(node);
        }

        private static string Send(object request)
        {
            var pointer = Inspect(JsonSerializer.Serialize(request));
            if (pointer == 0)
            {
                throw new InvalidOperationException("组件检查模块没有返回数据");
            }

            try
            {
                return Marshal.PtrToStringUTF8(pointer)
                    ?? throw new InvalidOperationException("组件检查返回内容无法读取");
            }
            finally
            {
                Free(pointer);
            }
        }

        private static void ThrowIfError(JsonElement root)
        {
            if (root.TryGetProperty("ok", out var ok)
                && ok.ValueKind == JsonValueKind.True)
            {
                return;
            }

            throw new InvalidOperationException(
                OptionalString(root, "error") ?? "组件检查失败");
        }

        private static InspectorNode ParseNode(JsonElement node)
        {
            var bounds = node.GetProperty("bounds");
            return new InspectorNode(
                Index: node.GetProperty("index").GetInt32(),
                Depth: node.GetProperty("depth").GetInt32(),
                Parent: OptionalInt(node, "parent"),
                Left: bounds.GetProperty("left").GetInt32(),
                Top: bounds.GetProperty("top").GetInt32(),
                Right: bounds.GetProperty("right").GetInt32(),
                Bottom: bounds.GetProperty("bottom").GetInt32(),
                Name: OptionalString(node, "name"),
                Role: OptionalString(node, "role"),
                LocalizedRole: OptionalString(node, "localizedRole"),
                Value: OptionalString(node, "value"),
                ValueHidden: OptionalBool(node, "valueHidden") ?? false,
                AutomationId: OptionalString(node, "automationId"),
                ClassName: OptionalString(node, "className"),
                FrameworkId: OptionalString(node, "frameworkId"),
                HelpText: OptionalString(node, "helpText"),
                AriaRole: OptionalString(node, "ariaRole"),
                AriaProperties: OptionalString(node, "ariaProperties"),
                AriaPropertiesHidden: OptionalBool(node, "ariaPropertiesHidden") ?? false,
                RuntimeId: OptionalIntArray(node, "runtimeId"),
                IsOffscreen: OptionalBool(node, "isOffscreen"),
                IsEnabled: OptionalBool(node, "isEnabled"));
        }

        private static string? OptionalString(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }

        private static int? OptionalInt(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.Number
                ? value.GetInt32()
                : null;
        }

        private static bool? OptionalBool(JsonElement element, string name)
        {
            return element.TryGetProperty(name, out var value)
                && value.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? value.GetBoolean()
                : null;
        }

        private static int[]? OptionalIntArray(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value)
                || value.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var parts = new List<int>();
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Number)
                {
                    parts.Add(item.GetInt32());
                }
            }

            return parts.Count > 0 ? parts.ToArray() : null;
        }
    }
}

internal readonly record struct ComponentSnapshotInfo(int NodeCount, bool Truncated);

/// <summary>
/// The fields exposed by the accessibility provider for one selected node.
/// Missing fields stay null; values already come sanitized from the Rust side.
/// </summary>
internal sealed record InspectorNode(
    int Index,
    int Depth,
    int? Parent,
    int Left,
    int Top,
    int Right,
    int Bottom,
    string? Name,
    string? Role,
    string? LocalizedRole,
    string? Value,
    bool ValueHidden,
    string? AutomationId,
    string? ClassName,
    string? FrameworkId,
    string? HelpText,
    string? AriaRole,
    string? AriaProperties,
    bool AriaPropertiesHidden,
    int[]? RuntimeId,
    bool? IsOffscreen,
    bool? IsEnabled)
{
    public int Width => Math.Max(0, Right - Left);

    public int Height => Math.Max(0, Bottom - Top);

    public string RoleText
    {
        get
        {
            var role = Clean(Role);
            var localized = Clean(LocalizedRole);
            if (role is null)
            {
                return localized ?? "未公开";
            }

            return localized is null
                || string.Equals(role, localized, StringComparison.OrdinalIgnoreCase)
                ? role
                : $"{role} · {localized}";
        }
    }

    public string DisplayName =>
        Clean(Name) ?? Clean(AutomationId) ?? Clean(Role) ?? "未命名组件";

    public string? RuntimeIdText =>
        RuntimeId is { Length: > 0 }
            ? string.Join(".", RuntimeId)
            : null;

    public string? StateText
    {
        get
        {
            var states = new List<string>(2);
            if (IsEnabled is true)
            {
                states.Add("已启用");
            }
            else if (IsEnabled is false)
            {
                states.Add("已禁用");
            }

            if (IsOffscreen is true)
            {
                states.Add("不在屏幕内");
            }
            else if (IsOffscreen is false)
            {
                states.Add("在屏幕内");
            }

            return states.Count > 0 ? string.Join(" · ", states) : null;
        }
    }

    public string BoundsText => $"{Left}, {Top} · {Width} × {Height} px";

    public static string? Clean(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
