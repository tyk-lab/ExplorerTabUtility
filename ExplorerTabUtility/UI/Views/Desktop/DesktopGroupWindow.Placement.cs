using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ExplorerTabUtility.Models.DesktopGroups;
using ExplorerTabUtility.WinAPI;
using PhysicalPoint = System.Drawing.Point;

namespace ExplorerTabUtility.UI.Views.Desktop;

public partial class DesktopGroupWindow
{
    private DesktopSurface? _surface;
    private nint _handle;
    private DesktopMonitor _monitor = new();
    private DesktopMonitor _gestureMonitor = new();
    private IReadOnlyList<DesktopMonitor>? _gestureMonitors;
    private bool _resizing;
    private DesktopBounds _currentBounds = new(0, 0, 360, 280);
    private DesktopBounds _gestureBounds = new(0, 0, 360, 280);
    private PhysicalPoint _gestureOrigin;
    private bool _moved;
    private bool _placementPending;
    private bool _glassBackdrop;
    private bool _trackingMouse;
    private Point? _lockedTitlePress;

    internal DesktopBounds VisibleBounds => new(_currentBounds.X, _currentBounds.Y,
        _currentBounds.Width, _visibleHeight);

    internal void Attach(DesktopSurface surface)
    {
        _surface = surface;
        _handle = surface.CreateHandle(() => new WindowInteropHelper(this).EnsureHandle());
        HwndSource.FromHwnd(_handle)?.AddHook(DesktopWindowMessage);
        ApplyGlassBackdrop();
        UpdateTheme();
        RestorePlacement();
        Contents.Visibility = Group.IsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        Show();
        if (!Position(_visibleHeight, raise: true))
            throw new Win32Exception("无法设置桌面分组的位置。");

        RefreshItems();
    }

    private nint DesktopWindowMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int windowPositionChanging = 0x0046;
        const int mouseMove = 0x0200;
        const int mouseLeave = 0x02A3;
        switch (message)
        {
            case windowPositionChanging:
                _surface?.ConstrainZOrder(lParam);
                break;
            case mouseMove:
                // WPF 的 IsMouseOver 在桌面带窗口上不可靠，直接用原生消息驱动按钮淡入。
                TrackMouseLeave();
                if (!IsWindowHovered)
                    SetCurrentValue(IsWindowHoveredProperty, true);
                break;
            case mouseLeave:
                _trackingMouse = false;
                if (IsWindowHovered)
                    SetCurrentValue(IsWindowHoveredProperty, false);
                break;
        }

        return 0;
    }

    private void TrackMouseLeave()
    {
        if (_trackingMouse)
            return;

        var track = new WinApi.MouseTrackEvent
        {
            Size = Marshal.SizeOf(typeof(WinApi.MouseTrackEvent)),
            Flags = WinApi.TME_LEAVE,
            Handle = _handle
        };
        if (WinApi.TryTrackMouseEvent(ref track))
            _trackingMouse = true;
    }

    /// <summary>
    /// 启用 DWM 原生透明玻璃/毛玻璃背景（仅当「毛玻璃特效」开启）。优先 Win11 的
    /// SYSTEMBACKDROP（亚克力），失败时降级 SetWindowCompositionAttribute 模糊，
    /// 两者都不可用则仅保留轻透明背景。默认纯半透明分层窗口不走此路径。
    /// </summary>
    private void ApplyGlassBackdrop()
    {
        if (!Group.Appearance.EnableBlur)
        {
            _glassBackdrop = false;
            return;
        }

        // GlassFrameThickness=-1 已由 WindowChrome 扩展玻璃帧，这里显式再确保一次。
        var margins = new WinApi.DwmMargins { Left = -1, Top = -1, Right = -1, Bottom = -1 };
        WinApi.DwmExtendFrameIntoClientArea(_handle, ref margins);

        // DWMWCP_ROUND：让 DWM 自己裁圆角，避免无分层窗口后的方角。
        var corner = 2;
        WinApi.DwmSetWindowAttribute(_handle, WinApi.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));

        // DWMSBT_TRANSIENTWINDOW：与系统浮层一致的亚克力材质。
        var backdrop = 3;
        if (WinApi.DwmSetWindowAttribute(_handle, WinApi.DWMWA_SYSTEMBACKDROP_TYPE, ref backdrop, sizeof(int)) >= 0
            || TryApplyAccentBackdrop(4) || TryApplyAccentBackdrop(3))
        {
            _glassBackdrop = true;
        }
    }

    private bool TryApplyAccentBackdrop(int accentState)
    {
        var policy = new WinApi.AccentPolicy
        {
            AccentState = accentState,
            // 半透明深色玻璃底，随后的 WPF 叠加层再做主题化微调。
            GradientColor = 0x801C1C24
        };
        var size = Marshal.SizeOf(typeof(WinApi.AccentPolicy));
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(policy, buffer, false);
            var data = new WinApi.WindowCompositionAttributeData
            {
                Attribute = WinApi.WindowCompositionAttribute.AccentPolicy,
                Data = buffer,
                DataSize = size
            };
            return WinApi.SetWindowCompositionAttribute(_handle, ref data) == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal void DisplaySettingsChanged()
    {
        _gestureMonitors = null;
        RestorePlacement();
    }

    internal void RestorePlacement()
    {
        if (_geometryBusy)
        {
            _placementPending = true;
            return;
        }

        if (!IsAttached)
            return;

        var monitors = DesktopSurface.ReadMonitors();
        if (monitors.Count == 0)
            return;

        _rollTimer.Stop();
        Contents.Visibility = Group.IsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        _monitor = DesktopGroupPlacement.ChooseMonitor(monitors, Group.Bounds, Group.Monitor.DeviceId);
        _currentBounds = DesktopGroupPlacement.Restore(Group, _monitor);
        Position(Group.IsCollapsed ? CollapsedHeight : _currentBounds.Height);
        ApplyDpiScale();
    }

    private void ApplyDpiScale()
    {
        var nativeDpi = WinApi.GetDpiForWindow(_handle);
        if (nativeDpi == 0)
            return;

        // A monitor change can be observed before WPF applies the new HWND DPI.
        var scale = _monitor.Dpi / (double)nativeDpi;
        if (Frame.LayoutTransform is ScaleTransform current && Math.Abs(current.ScaleX - scale) < 0.001)
            return;

        Frame.LayoutTransform = new ScaleTransform(scale, scale);
        SetColumns();
    }

    internal void RestoreDesktopZOrder()
    {
        // Closing Shell/WPF popups can move an owned HWND behind its desktop owner.
        if (IsAttached && _surface!.IsBelowDesktop(_handle))
            Position(_visibleHeight, raise: true);
    }

    private bool Position(int height, bool raise = false)
    {
        _visibleHeight = height;
        return _surface?.Position(_handle, VisibleBounds, raise) == true;
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => SetColumns();

    private void SetColumns()
    {
        if (_viewModel == null || _resizing)
            return;

        // 列表固定单列；三档图标网格按各自单元格宽度自适应列数。
        var mode = Group.ViewMode;
        if (mode == ViewMode.List)
        {
            _viewModel.SetColumns(1);
            return;
        }

        var cell = mode switch
        {
            ViewMode.LargeIcons => 104,
            ViewMode.MediumIcons => 92,
            _ => 72,
        };
        var scale = Frame.LayoutTransform is ScaleTransform transform ? transform.ScaleX : 1;
        var availableWidth = Math.Max(0, ActualWidth / scale - 27);
        _viewModel.SetColumns(Math.Max(1, (int)(availableWidth / cell)));
    }

    /// <summary>把内存中的当前几何写回配置，供重建窗口（毛玻璃切换）时原位恢复。</summary>
    internal void SyncBoundsToConfig()
    {
        Group.Bounds = _currentBounds;
        Group.ExpandedHeight = _currentBounds.Height;
        Group.Monitor = _monitor;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_editingTitle)
        {
            // 原地重命名期间不启动拖动/缩回手势，让点击自然转移焦点结束编辑。
            e.Handled = true;
            return;
        }

        _titleClickTimer.Stop();
        _lockedTitlePress = null;
        if (e.ClickCount == 2)
        {
            SetCollapsed(!Group.IsCollapsed);
            e.Handled = true;
            return;
        }

        if (Group.IsPinned)
            _lockedTitlePress = e.GetPosition(Header);
        else if (WinApi.GetCursorPos(out var origin) && Header.CaptureMouse())
            BeginGesture(origin);

        e.Handled = true;
    }

    private void Header_MouseMove(object sender, MouseEventArgs e)
    {
        if (Group.IsPinned || !_geometryBusy || !Header.IsMouseCaptured || e.LeftButton != MouseButtonState.Pressed
            || !WinApi.GetCursorPos(out var point))
            return;

        var dx = point.X - _gestureOrigin.X;
        var dy = point.Y - _gestureOrigin.Y;
        if (!_moved && Math.Abs(dx) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(dy) < SystemParameters.MinimumVerticalDragDistance)
            return;

        if (_gestureMonitors is not { Count: > 0 } monitors)
            return;

        _moved = true;
        var monitor = DesktopGroupPlacement.MonitorAt(monitors, point, _currentBounds);
        var monitorChanged = !string.Equals(monitor.DeviceId, _monitor.DeviceId, StringComparison.Ordinal);
        _monitor = monitor;
        var width = DesktopGroupPlacement.Scale(_gestureBounds.Width, _gestureMonitor.Dpi, _monitor.Dpi);
        var height = DesktopGroupPlacement.Scale(_gestureBounds.Height, _gestureMonitor.Dpi, _monitor.Dpi);
        var offsetX = DesktopGroupPlacement.Scale(_gestureOrigin.X - _gestureBounds.X,
            _gestureMonitor.Dpi, _monitor.Dpi);
        var offsetY = DesktopGroupPlacement.Scale(_gestureOrigin.Y - _gestureBounds.Y,
            _gestureMonitor.Dpi, _monitor.Dpi);
        _currentBounds = DesktopGroupPlacement.Fit(
            new DesktopBounds(point.X - offsetX, point.Y - offsetY, width, height), _monitor);
        Position(Group.IsCollapsed ? CollapsedHeight : _currentBounds.Height, raise: false);
        if (monitorChanged)
            ApplyDpiScale();
    }

    private void Header_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (Group.IsPinned && _lockedTitlePress is { } press)
        {
            var delta = e.GetPosition(Header) - press;
            if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
                _titleClickTimer.Start();
        }

        _lockedTitlePress = null;
        if (_geometryBusy && Header.IsMouseCaptured)
        {
            var moved = _moved;
            EndGesture(snap: moved);
            Header.ReleaseMouseCapture();
            // Delay the single-click action until the double-click interval ends.
            if (!moved)
                _titleClickTimer.Start();
        }

        e.Handled = true;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    private void Header_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_geometryBusy)
            EndGesture(snap: _moved);
    }

    private void ResizeGrip_DragStarted(object sender, DragStartedEventArgs e)
    {
        if (!Group.IsPinned && WinApi.GetCursorPos(out var origin))
        {
            _resizing = true;
            BeginGesture(origin);
        }
    }

    private void ResizeGrip_DragDelta(object sender, DragDeltaEventArgs e)
    {
        if (Group.IsPinned || !_geometryBusy || _gestureMonitors == null || !WinApi.GetCursorPos(out var point))
            return;

        _moved = true;
        var width = _gestureBounds.Width;
        var height = _gestureBounds.Height;
        if (!ReferenceEquals(sender, ResizeBottom))
            width += point.X - _gestureOrigin.X;
        if (!ReferenceEquals(sender, ResizeRight))
            height += point.Y - _gestureOrigin.Y;
        _currentBounds = DesktopGroupPlacement.Resize(
            new DesktopBounds(_gestureBounds.X, _gestureBounds.Y, width, height), _monitor);
        Position(_currentBounds.Height);
    }

    private void ResizeGrip_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (_geometryBusy)
            EndGesture(snap: false);
    }

    private void BeginGesture(PhysicalPoint origin)
    {
        _geometryBusy = true;
        _gestureMonitors = DesktopSurface.ReadMonitors();
        _moved = false;
        _gestureOrigin = origin;
        _gestureBounds = _currentBounds;
        _gestureMonitor = _monitor;
        _rollTimer.Stop();
        Contents.Visibility = Group.IsCollapsed ? Visibility.Collapsed : Visibility.Visible;
        Position(Group.IsCollapsed ? CollapsedHeight : _currentBounds.Height, raise: true);
    }

    private void EndGesture(bool snap)
    {
        if (snap)
            _currentBounds = DesktopGroupPlacement.Snap(_currentBounds, _monitor, _manager.OtherBounds(this));

        Position(Group.IsCollapsed ? CollapsedHeight : _currentBounds.Height);
        if (_moved)
        {
            Group.Bounds = _currentBounds;
            Group.ExpandedHeight = _currentBounds.Height;
            Group.Monitor = _monitor;
            _manager.QueueSave();
        }

        _geometryBusy = false;
        _gestureMonitors = null;
        var resized = _resizing;
        _resizing = false;
        if (_placementPending)
        {
            _placementPending = false;
            RestorePlacement();
        }

        if (resized)
            SetColumns();
    }
}
