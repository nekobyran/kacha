using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using ScreenshotCat.Interop;
using ScreenshotCat.Services;
using System.Runtime.InteropServices;
using System.Text;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT;
using WinRT.Interop;

namespace ScreenshotCat;

public sealed partial class ComponentInspectorWindow : Window
{
    private const int PanelWidthDip = 392;
    private const int PanelHeightDip = 620;
    private const int ClipboardBusyHResult = unchecked((int)0x800401D0);
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;

    private readonly nint _targetHwnd;
    private readonly NativeMethods.LowLevelMouseProc _mouseProc;
    private readonly DispatcherTimer _hoverTimer = new();
    private readonly List<ComponentInspectorNote> _annotations = [];
    private NativeMethods.RECT _targetBounds;
    private string _targetTitle;
    private ComponentInspectorHighlightWindow? _highlight;
    private InspectorNode? _selected;
    private nint _hwnd;
    private nint _mouseHook;
    private AppWindow? _appWindow;
    private DesktopAcrylicController? _acrylicController;
    private SystemBackdropConfiguration? _backdropConfiguration;
    private NativeMethods.POINT _dragStartCursor;
    private NativeMethods.RECT _dragStartWindow;
    private bool _dragging;
    private bool _snapshotReady;
    private bool _picking;
    private bool _swallowLeftUp;
    private bool _closed;
    private int _hoverInFlight;
    private int _pickInFlight;
    private int _nodeCount;

    public event EventHandler? RefreshRequested;

    internal nint TargetHwnd => _targetHwnd;

    internal ComponentInspectorWindow(
        nint targetHwnd,
        string targetTitle,
        NativeMethods.RECT targetBounds)
    {
        _targetHwnd = targetHwnd;
        _targetTitle = targetTitle;
        _targetBounds = targetBounds;
        _mouseProc = MouseProc;

        InitializeComponent();
        ConfigureWindow();
        UpdateTargetMeta();
        Closed += Window_Closed;
        Activated += Window_Activated;

        _hoverTimer.Interval = TimeSpan.FromMilliseconds(70);
        _hoverTimer.Tick += HoverTimer_Tick;
        AddEmptyDetails("等待读取组件树…");
    }

    private void ConfigureWindow()
    {
        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.IsShownInSwitchers = false;
        _appWindow.Hide();

        NativeMethods.ConfigureBorderlessOverlayWindow(_hwnd);
        NativeMethods.DisableDwmBorder(_hwnd);
        ConfigureAcrylic();
        PlacePanel();
    }

    private void ConfigureAcrylic()
    {
        if (!DesktopAcrylicController.IsSupported())
        {
            return;
        }

        _backdropConfiguration = new SystemBackdropConfiguration
        {
            IsInputActive = true,
            Theme = SystemBackdropTheme.Default
        };
        _acrylicController = new DesktopAcrylicController
        {
            Kind = DesktopAcrylicKind.Thin
        };
        _acrylicController.SetSystemBackdropConfiguration(_backdropConfiguration);
        _ = _acrylicController.AddSystemBackdropTarget(
            this.As<ICompositionSupportsSystemBackdrop>());
    }

    private void PlacePanel()
    {
        if (_appWindow is null || _hwnd == 0)
        {
            return;
        }

        var target = _targetBounds;
        var hasTarget = _targetHwnd != 0
            && NativeMethods.GetWindowRect(_targetHwnd, out target);
        if (!hasTarget)
        {
            target = _targetBounds;
        }

        var anchor = hasTarget
            ? new NativeMethods.POINT { X = target.Left, Y = target.Top }
            : CursorPosition();
        var monitor = NativeMethods.MonitorFromPoint(
            anchor,
            NativeMethods.MonitorDefaultToNearest);
        var monitorInfo = new NativeMethods.MONITORINFO
        {
            cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>()
        };
        if (!NativeMethods.GetMonitorInfo(monitor, ref monitorInfo))
        {
            monitorInfo.rcWork = new NativeMethods.RECT
            {
                Left = 0,
                Top = 0,
                Right = 1920,
                Bottom = 1080
            };
        }

        var work = monitorInfo.rcWork;
        var workWidth = Math.Max(1, work.Right - work.Left);
        var workHeight = Math.Max(1, work.Bottom - work.Top);
        var scaleWindow = _targetHwnd != 0 ? _targetHwnd : _hwnd;
        var width = Math.Min(
            NativeMethods.DipToPhysicalPixels(scaleWindow, PanelWidthDip),
            Math.Max(280, workWidth - 32));
        var height = Math.Min(
            NativeMethods.DipToPhysicalPixels(scaleWindow, PanelHeightDip),
            Math.Max(240, workHeight - 32));

        int x;
        int y;
        if (hasTarget)
        {
            x = target.Right + 12;
            if (x + width > work.Right)
            {
                x = target.Left - width - 12;
            }

            if (x < work.Left + 16)
            {
                x = Math.Max(work.Left + 16, work.Right - width - 16);
            }

            y = Math.Clamp(
                target.Top,
                work.Top + 16,
                Math.Max(work.Top + 16, work.Bottom - height - 16));
        }
        else
        {
            x = Math.Max(work.Left + 16, work.Right - width - 24);
            y = work.Top + Math.Max(16, (workHeight - height) / 2);
        }

        _appWindow.MoveAndResize(new RectInt32(x, y, width, height));
    }

    internal void ShowInspector()
    {
        if (_closed)
        {
            return;
        }

        PlacePanel();
        _appWindow?.Show(activateWindow: true);
        Activate();
    }

    internal void UpdateTargetInfo(string title, NativeMethods.RECT bounds)
    {
        _targetTitle = title;
        _targetBounds = bounds;
        UpdateTargetMeta();
    }

    private void UpdateTargetMeta()
    {
        if (_targetHwnd == 0)
        {
            TargetTitleText.Text = "未选择目标窗口";
            TargetMetaText.Text = "没有可检查的前台窗口";
            return;
        }

        TargetTitleText.Text = string.IsNullOrWhiteSpace(_targetTitle)
            ? "无标题窗口"
            : _targetTitle;
        TargetMetaText.Text = _nodeCount > 0
            ? $"{_nodeCount:N0} 个节点"
            : "等待读取组件树";
    }

    internal void SetLoading(string message)
    {
        _snapshotReady = false;
        _selected = null;
        StopPicking(updateStatus: false);
        PickButton.IsEnabled = false;
        CopyButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        AddAnnotationButton.IsEnabled = false;
        NoteBox.IsEnabled = false;
        TruncatedBadge.Visibility = Visibility.Collapsed;
        SetHover(null);
        ClearDetails();
        AddEmptyDetails("正在读取组件树…");
        SetStatus(message, isError: false);
    }

    internal void ApplySnapshot(int nodeCount, bool truncated)
    {
        _snapshotReady = true;
        _nodeCount = nodeCount;
        _selected = null;
        TargetMetaText.Text = $"{nodeCount:N0} 个节点";
        TruncatedBadge.Visibility = truncated ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = true;
        PickButton.IsEnabled = true;
        PickButton.Content = "拾取控件";
        CopyButton.IsEnabled = _annotations.Count > 0;
        AddAnnotationButton.IsEnabled = false;
        NoteBox.IsEnabled = false;
        ClearDetails();
        AddEmptyDetails("点击目标控件查看属性。");
        SetStatus("组件树已读取，点击目标控件选择。", isError: false);
    }

    internal void SetSnapshotError(string message)
    {
        _snapshotReady = false;
        _selected = null;
        _nodeCount = 0;
        StopPicking(updateStatus: false);
        RefreshButton.IsEnabled = _targetHwnd != 0;
        PickButton.IsEnabled = false;
        CopyButton.IsEnabled = _annotations.Count > 0;
        AddAnnotationButton.IsEnabled = false;
        NoteBox.IsEnabled = false;
        TruncatedBadge.Visibility = Visibility.Collapsed;
        SetHover(null);
        ClearDetails();
        AddEmptyDetails("没有可显示的组件。");
        if (_targetHwnd != 0)
        {
            TargetMetaText.Text = "读取失败";
        }
        SetStatus(message, isError: true);
    }

    internal async Task SelectInitialAsync(int x, int y)
    {
        if (!_snapshotReady || _closed)
        {
            return;
        }

        try
        {
            if (IsPointInTarget(x, y))
            {
                var node = await ComponentInspector.HitTestAsync(x, y);
                if (_closed)
                {
                    return;
                }

                if (node is not null)
                {
                    ApplySelection(node);
                    return;
                }
            }
        }
        catch (Exception exception)
        {
            SetStatus($"读取组件失败：{exception.Message}", isError: true);
        }

        BeginPicking();
    }

    private void BeginPicking()
    {
        if (!_snapshotReady || _closed)
        {
            return;
        }

        _picking = true;
        _swallowLeftUp = false;
        PickButton.Content = "正在拾取…";
        SetStatus("点击目标控件以查看属性，Esc 或右键取消。", isError: false);
        SetHover(null);

        if (_mouseHook == 0)
        {
            _mouseHook = NativeMethods.SetWindowsMouseHookEx(
                NativeMethods.WhMouseLl,
                _mouseProc,
                0,
                0);
            if (_mouseHook == 0)
            {
                _picking = false;
                PickButton.Content = "拾取控件";
                SetStatus(
                    "无法启动鼠标拾取，请将鼠标放到控件上后按 Ctrl+Alt+I。",
                    isError: true);
                return;
            }
        }

        try
        {
            _highlight ??= new ComponentInspectorHighlightWindow();
            _hoverTimer.Start();
        }
        catch (Exception exception)
        {
            StopPicking(updateStatus: false);
            SetStatus(
                $"无法启动组件高亮：{exception.Message}",
                isError: true);
        }
    }

    private void StopPicking(bool updateStatus)
    {
        if (_mouseHook != 0)
        {
            _ = NativeMethods.UnhookWindowsHookEx(_mouseHook);
            _mouseHook = 0;
        }

        _hoverTimer.Stop();
        _picking = false;
        _swallowLeftUp = false;
        PickButton.Content = "拾取控件";
        _highlight?.Hide();
        if (updateStatus && !_closed)
        {
            SetStatus("已退出拾取。", isError: false);
        }
    }

    private nint MouseProc(int nCode, nuint wParam, nint lParam)
    {
        if (nCode >= 0 && _picking && !_closed)
        {
            var data = Marshal.PtrToStructure<NativeMethods.MSLLHOOKSTRUCT>(lParam);
            if (wParam == WmLButtonDown)
            {
                if (IsPointInsidePanel(data.pt.X, data.pt.Y))
                {
                    return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
                }

                _swallowLeftUp = true;
                var x = data.pt.X;
                var y = data.pt.Y;
                DispatcherQueue.TryEnqueue(() => _ = HandlePickClickAsync(x, y));
                return 1;
            }

            if (wParam == WmLButtonUp && _swallowLeftUp)
            {
                _swallowLeftUp = false;
                return 1;
            }

            if (wParam == (nuint)NativeMethods.WmRButtonDown)
            {
                DispatcherQueue.TryEnqueue(() => StopPicking(updateStatus: true));
                return 1;
            }
        }

        return NativeMethods.CallNextHookEx(_mouseHook, nCode, wParam, lParam);
    }

    private async Task HandlePickClickAsync(int x, int y)
    {
        if (_closed || !_picking || Interlocked.Exchange(ref _pickInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            if (!IsPointInTarget(x, y))
            {
                SetStatus("请选择目标窗口内的控件。", isError: true);
                return;
            }

            var node = await ComponentInspector.HitTestAsync(x, y);
            if (_closed || !_picking)
            {
                return;
            }

            if (node is null)
            {
                SetStatus("该位置没有可访问控件，请换一个位置。", isError: true);
                return;
            }

            ApplySelection(node);
            StopPicking(updateStatus: false);
            NoteBox.Focus(FocusState.Programmatic);
        }
        catch (Exception exception)
        {
            if (!_closed)
            {
                SetStatus($"读取组件失败：{exception.Message}", isError: true);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pickInFlight, 0);
        }
    }

    private void HoverTimer_Tick(object? sender, object e)
    {
        _ = UpdateHoverAsync();
    }

    private async Task UpdateHoverAsync()
    {
        if (!_picking || _closed || Interlocked.Exchange(ref _hoverInFlight, 1) != 0)
        {
            return;
        }

        try
        {
            var cursor = CursorPosition();
            if (IsPointInsidePanel(cursor.X, cursor.Y))
            {
                _highlight?.Hide();
                SetHover(null);
                return;
            }

            if (!IsPointInTarget(cursor.X, cursor.Y))
            {
                _highlight?.Hide();
                SetHover("鼠标不在目标窗口内");
                return;
            }

            var node = await ComponentInspector.HitTestAsync(cursor.X, cursor.Y);
            if (!_picking || _closed)
            {
                return;
            }

            if (node is null)
            {
                _highlight?.Hide();
                SetHover("此处没有可访问控件");
                return;
            }

            _highlight ??= new ComponentInspectorHighlightWindow();
            _highlight.SetBounds(new NativeMethods.RECT
            {
                Left = node.Left,
                Top = node.Top,
                Right = node.Right,
                Bottom = node.Bottom
            });
            SetHover($"{node.DisplayName} · {node.RoleText}");
        }
        catch (Exception exception)
        {
            _highlight?.Hide();
            SetHover($"读取悬停控件失败：{exception.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _hoverInFlight, 0);
        }
    }

    private bool IsPointInsidePanel(int x, int y)
    {
        return _hwnd != 0
            && NativeMethods.GetWindowRect(_hwnd, out var panel)
            && x >= panel.Left
            && x < panel.Right
            && y >= panel.Top
            && y < panel.Bottom;
    }

    private bool IsPointInTarget(int x, int y)
    {
        if (_targetHwnd == 0
            || !NativeMethods.IsWindow(_targetHwnd)
            || !NativeMethods.GetWindowRect(_targetHwnd, out var bounds))
        {
            return false;
        }

        if (x < bounds.Left || x >= bounds.Right || y < bounds.Top || y >= bounds.Bottom)
        {
            return false;
        }

        var hit = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = x, Y = y });
        if (hit == 0)
        {
            return false;
        }

        var root = NativeMethods.GetAncestor(hit, NativeMethods.GaRoot);
        root = root != 0 ? root : hit;
        return root == _targetHwnd
            || (_highlight is not null && root == _highlight.Hwnd);
    }

    private void ApplySelection(InspectorNode node)
    {
        if (_selected?.Index != node.Index)
        {
            NoteBox.Text = string.Empty;
        }

        _selected = node;
        RenderDetails(node);
        PickButton.Content = "拾取控件";
        CopyButton.IsEnabled = true;
        AddAnnotationButton.IsEnabled = true;
        NoteBox.IsEnabled = true;
        SetHover(null);
        SetStatus($"已选中 {node.DisplayName}", isError: false);
    }

    private void RenderDetails(InspectorNode node)
    {
        ClearDetails();
        AddDetailRow("名称", node.Name);
        AddDetailRow("角色", node.RoleText);
        AddDetailRow(
            "值",
            node.ValueHidden ? "已隐藏（密码字段）" : node.Value);
        AddDetailRow("ARIA 角色", node.AriaRole);
        AddDetailRow(
            "ARIA 属性",
            node.AriaPropertiesHidden ? "已隐藏（敏感字段）" : node.AriaProperties);
        AddDetailRow("自动化 ID", node.AutomationId);
        AddDetailRow("类名", node.ClassName);
        AddDetailRow("框架", node.FrameworkId);
        AddDetailRow("运行时 ID", node.RuntimeIdText);
        AddDetailRow("帮助", node.HelpText);
        AddDetailRow("状态", node.StateText);
        AddDetailRow("位置", node.BoundsText);
    }

    private void ClearDetails() => DetailsPanel.Children.Clear();

    private void AddEmptyDetails(string message)
    {
        DetailsPanel.Children.Add(new TextBlock
        {
            Text = message,
            Margin = new Thickness(0, 16, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = Brush(0x8FA3BD)
        });
    }

    private void AddDetailRow(string label, string? value)
    {
        var available = !string.IsNullOrWhiteSpace(value);
        var row = new Grid
        {
            ColumnSpacing = 10
        };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var labelText = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Foreground = Brush(0x6F8199),
            VerticalAlignment = VerticalAlignment.Top
        };
        var valueText = new TextBlock
        {
            Text = available ? value!.Trim() : "未公开",
            FontSize = 12,
            Foreground = available ? Brush(0xEEF4FF) : Brush(0x8FA3BD),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 3,
            VerticalAlignment = VerticalAlignment.Top
        };
        Grid.SetColumn(labelText, 0);
        Grid.SetColumn(valueText, 1);
        row.Children.Add(labelText);
        row.Children.Add(valueText);
        DetailsPanel.Children.Add(row);
    }

    private void SetStatus(string message, bool isError)
    {
        StatusText.Text = message;
        StatusText.Foreground = isError ? Brush(0xFFB86B) : Brush(0xB7C9D6);
    }

    private void SetHover(string? text)
    {
        var visible = !string.IsNullOrWhiteSpace(text);
        HoverText.Text = visible ? text! : string.Empty;
        HoverText.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private static SolidColorBrush Brush(uint argb)
    {
        return new SolidColorBrush(Color.FromArgb(
            (byte)(argb >> 24),
            (byte)(argb >> 16),
            (byte)(argb >> 8),
            (byte)argb));
    }

    private static NativeMethods.POINT CursorPosition()
    {
        return NativeMethods.GetCursorPos(out var point)
            ? point
            : new NativeMethods.POINT();
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshRequested?.Invoke(this, EventArgs.Empty);
    }

    private void PickButton_Click(object sender, RoutedEventArgs e)
    {
        if (_picking)
        {
            StopPicking(updateStatus: true);
            return;
        }

        BeginPicking();
    }

    private async void CopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selected is null && _annotations.Count == 0)
        {
            return;
        }

        var failure = await TryCopyTextAsync(BuildCopyText());
        SetStatus(
            failure is null ? "已复制组件信息和批注。" : $"复制失败：{failure}",
            isError: failure is not null);
    }

    private void AddAnnotationButton_Click(object sender, RoutedEventArgs e)
    {
        AddAnnotation();
    }

    private void NoteBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter
            && (NativeMethods.GetAsyncKeyState(NativeMethods.VkControl) & 0x8000) != 0)
        {
            e.Handled = true;
            AddAnnotation();
        }
    }

    private void AddAnnotation()
    {
        if (_selected is null)
        {
            SetStatus("请先选择一个控件。", isError: true);
            return;
        }

        var text = NoteBox.Text.Trim();
        if (text.Length == 0)
        {
            SetStatus("批注内容不能为空。", isError: true);
            return;
        }

        _annotations.Add(new ComponentInspectorNote(_selected.DisplayName, text));
        NoteBox.Text = string.Empty;
        RebuildAnnotationList();
        SetStatus($"已添加第 {_annotations.Count} 条批注。", isError: false);
    }

    private void RebuildAnnotationList()
    {
        AnnotationList.Children.Clear();
        AnnotationCountText.Text = $"{_annotations.Count} 条";
        CopyButton.IsEnabled = _selected is not null || _annotations.Count > 0;
        if (_annotations.Count == 0)
        {
            AnnotationList.Children.Add(new TextBlock
            {
                Text = "还没有批注",
                FontSize = 11,
                Foreground = Brush(0x6F8199)
            });
            return;
        }

        for (var index = 0; index < _annotations.Count; index++)
        {
            var note = _annotations[index];
            var item = new Border
            {
                Padding = new Thickness(9, 7, 9, 7),
                CornerRadius = new CornerRadius(7),
                Background = Brush(0x14FFFFFF),
                BorderBrush = Brush(0x20FFFFFF),
                BorderThickness = new Thickness(1)
            };
            var row = new Grid
            {
                ColumnSpacing = 8
            };
            row.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1, GridUnitType.Star)
            });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock
            {
                Text = $"{index + 1}. {note.Control}",
                FontSize = 10,
                Foreground = Brush(0x76AAFA)
            });
            text.Children.Add(new TextBlock
            {
                Text = note.Text,
                FontSize = 12,
                Foreground = Brush(0xEEF4FF),
                TextWrapping = TextWrapping.Wrap
            });

            var remove = new Button
            {
                Content = "×",
                Width = 26,
                Height = 26,
                Padding = new Thickness(0),
                Background = null,
                BorderThickness = new Thickness(0),
                Foreground = Brush(0x8FA3BD),
                VerticalAlignment = VerticalAlignment.Top
            };
            ToolTipService.SetToolTip(remove, "删除这条批注");
            remove.Click += (_, _) =>
            {
                _annotations.Remove(note);
                RebuildAnnotationList();
            };

            Grid.SetColumn(text, 0);
            Grid.SetColumn(remove, 1);
            row.Children.Add(text);
            row.Children.Add(remove);
            item.Child = row;
            AnnotationList.Children.Add(item);
        }
    }

    private string BuildCopyText()
    {
        var builder = new StringBuilder();
        builder.AppendLine("组件检查");
        builder.AppendLine($"目标窗口：{(_targetHwnd == 0 ? "未选择" : string.IsNullOrWhiteSpace(_targetTitle) ? "无标题窗口" : _targetTitle)}");

        if (_selected is null)
        {
            builder.AppendLine("控件：未选择");
        }
        else
        {
            builder.AppendLine($"控件：{_selected.DisplayName}");
            Append("名称", _selected.Name);
            Append("角色", _selected.RoleText);
            Append(
                "值",
                _selected.ValueHidden ? "已隐藏（密码字段）" : _selected.Value);
            Append("ARIA 角色", _selected.AriaRole);
            Append(
                "ARIA 属性",
                _selected.AriaPropertiesHidden
                    ? "已隐藏（敏感字段）"
                    : _selected.AriaProperties);
            Append("自动化 ID", _selected.AutomationId);
            Append("类名", _selected.ClassName);
            Append("框架", _selected.FrameworkId);
            Append("运行时 ID", _selected.RuntimeIdText);
            Append("帮助", _selected.HelpText);
            Append("状态", _selected.StateText);
            Append("位置", _selected.BoundsText);
        }

        if (_annotations.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine($"批注（{_annotations.Count}）：");
            for (var index = 0; index < _annotations.Count; index++)
            {
                var note = _annotations[index];
                builder.AppendLine($"{index + 1}. [{note.Control}] {note.Text}");
            }
        }

        return builder.ToString().TrimEnd();

        void Append(string label, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                builder.AppendLine($"{label}：{value.Trim()}");
            }
        }
    }

    private static async Task<string?> TryCopyTextAsync(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Clipboard.SetContent(package);
                Clipboard.Flush();
                return null;
            }
            catch (COMException exception)
                when (exception.HResult == ClipboardBusyHResult && attempt < 5)
            {
                await Task.Delay(attempt * 40);
            }
            catch (Exception exception)
            {
                return exception.Message;
            }
        }
    }

    private void DragRegion_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(DragRegion);
        if (!point.Properties.IsLeftButtonPressed
            || !NativeMethods.GetCursorPos(out _dragStartCursor)
            || !NativeMethods.GetWindowRect(_hwnd, out _dragStartWindow))
        {
            return;
        }

        if (_picking)
        {
            StopPicking(updateStatus: false);
        }

        _dragging = true;
        DragRegion.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void DragRegion_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging
            || !e.GetCurrentPoint(DragRegion).Properties.IsLeftButtonPressed
            || !NativeMethods.GetCursorPos(out var cursor))
        {
            return;
        }

        var width = _dragStartWindow.Right - _dragStartWindow.Left;
        var height = _dragStartWindow.Bottom - _dragStartWindow.Top;
        var x = _dragStartWindow.Left + cursor.X - _dragStartCursor.X;
        var y = _dragStartWindow.Top + cursor.Y - _dragStartCursor.Y;
        _appWindow?.MoveAndResize(new RectInt32(x, y, width, height));
        e.Handled = true;
    }

    private void DragRegion_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        DragRegion.ReleasePointerCaptures();
        e.Handled = true;
    }

    private void Root_EscapeInvoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (_picking)
        {
            StopPicking(updateStatus: true);
            return;
        }

        Close();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_Activated(object sender, WindowActivatedEventArgs args)
    {
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.IsInputActive =
                args.WindowActivationState != WindowActivationState.Deactivated;
        }

        if (args.WindowActivationState == WindowActivationState.Deactivated && _picking)
        {
            StopPicking(updateStatus: false);
            SetStatus("拾取已暂停，点击“拾取控件”继续。", isError: false);
        }
    }

    private void Window_Closed(object sender, WindowEventArgs args)
    {
        _closed = true;
        StopPicking(updateStatus: false);
        _highlight?.Close();
        _highlight = null;
        _acrylicController?.Dispose();
        _acrylicController = null;
        _backdropConfiguration = null;
    }
}

internal sealed class ComponentInspectorNote
{
    public ComponentInspectorNote(string control, string text)
    {
        Control = control;
        Text = text;
    }

    public string Control { get; }

    public string Text { get; }
}

internal sealed class ComponentInspectorHighlightWindow : Window
{
    private const int RgnDiff = 4;
    private const int BorderThickness = 2;

    private readonly AppWindow _appWindow;
    private readonly nint _hwnd;
    private bool _shown;

    internal nint Hwnd => _hwnd;

    public ComponentInspectorHighlightWindow()
    {
        Content = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x76, 0xAA, 0xFA)),
            IsHitTestVisible = false
        };

        _hwnd = WindowNative.GetWindowHandle(this);
        var windowId = Win32Interop.GetWindowIdFromWindow(_hwnd);
        _appWindow = AppWindow.GetFromWindowId(windowId);
        _appWindow.IsShownInSwitchers = false;
        _appWindow.Hide();
        NativeMethods.ConfigureBorderlessToolWindow(_hwnd);
        NativeMethods.DisableDwmBorder(_hwnd);
        NativeMethods.SetMouseClickThrough(_hwnd, true);
    }

    public void SetBounds(NativeMethods.RECT bounds)
    {
        var width = Math.Max(2, bounds.Right - bounds.Left);
        var height = Math.Max(2, bounds.Bottom - bounds.Top);
        _appWindow.MoveAndResize(new RectInt32(bounds.Left, bounds.Top, width, height));
        ApplyHollowRegion(width, height);
        if (!_shown)
        {
            _appWindow.Show(activateWindow: false);
            _shown = true;
        }
    }

    public void Hide()
    {
        if (!_shown)
        {
            return;
        }

        _appWindow.Hide();
        _shown = false;
    }

    private void ApplyHollowRegion(int width, int height)
    {
        var outer = NativeMethods.CreateRectRgn(0, 0, width, height);
        if (outer == 0)
        {
            return;
        }

        if (width <= BorderThickness * 2 || height <= BorderThickness * 2)
        {
            if (NativeMethods.SetWindowRgn(_hwnd, outer, true) == 0)
            {
                _ = NativeMethods.DeleteObject(outer);
            }
            return;
        }

        var inner = NativeMethods.CreateRectRgn(
            BorderThickness,
            BorderThickness,
            width - BorderThickness,
            height - BorderThickness);
        if (inner == 0
            || NativeMethods.CombineRgn(outer, outer, inner, RgnDiff) == 0)
        {
            if (inner != 0)
            {
                _ = NativeMethods.DeleteObject(inner);
            }
            if (NativeMethods.SetWindowRgn(_hwnd, outer, true) == 0)
            {
                _ = NativeMethods.DeleteObject(outer);
            }
            return;
        }

        _ = NativeMethods.DeleteObject(inner);
        if (NativeMethods.SetWindowRgn(_hwnd, outer, true) == 0)
        {
            _ = NativeMethods.DeleteObject(outer);
        }
    }
}
