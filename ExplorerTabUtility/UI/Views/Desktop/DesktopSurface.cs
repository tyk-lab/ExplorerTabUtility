using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using ExplorerTabUtility.Models.DesktopGroups;
using ExplorerTabUtility.WinAPI;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed class DesktopSurface
{
    private const int ToolWindow = 0x80;
    private const int NoActivate = 0x08000000;
    private const int AppWindow = 0x40000;
    private const uint NextWindow = 2;
    private const uint PreviousWindow = 3;
    private const uint OwnerWindow = 4;
    private const uint NoOwnerZOrder = 0x0200;

    private DesktopSurface(nint host, nint icons) => (Host, Icons) = (host, icons);

    public nint Host { get; }
    private nint Icons { get; }
    public bool IsAlive => WinApi.IsWindowVisible(Host) && WinApi.IsWindow(Icons);
    public bool? IconsHidden
    {
        get
        {
            var list = WinApi.FindWindowEx(Icons, 0, "SysListView32", null);
            return list == 0 ? null : !WinApi.IsWindowVisible(list);
        }
    }

    public static DesktopSurface? Find(bool prepare)
    {
        var progman = WinApi.FindWindow("Progman", null);
        if (progman == 0)
            return null;

        if (prepare)
            WinApi.SendMessageTimeout(progman, 0x052C, 0, 0, 2, 500, out _);

        if (WinApi.GetWindowThreadProcessId(progman, out var explorerPid) == 0)
            return null;

        for (var root = WinApi.GetTopWindow(0); root != 0; root = WinApi.GetWindow(root, NextWindow))
        {
            if ((root != progman && !WinApi.IsWindowHasClassName(root, "WorkerW"))
                || !WinApi.IsWindowVisible(root)
                || WinApi.GetWindowThreadProcessId(root, out var pid) == 0 || pid != explorerPid)
                continue;

            var icons = WinApi.FindWindowEx(root, 0, "SHELLDLL_DefView", null);
            if (icons != 0)
                return new DesktopSurface(root, icons);
        }

        return null;
    }


    internal bool IsUnderCursor()
    {
        const uint rootWindow = 2;
        return WinApi.GetCursorPos(out var cursor)
            && GetAncestor(WindowFromPoint(cursor), rootWindow) == Host;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(Point point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    public bool RequestIconToggle() => IsAlive
        && WinApi.PostMessage(Icons, WinApi.WM_COMMAND, 0x7402, 0);

    public nint CreateHandle(Func<nint> create)
    {
        // Keep a top-level composition surface. Cross-process child HWNDs under
        // the raised desktop do not reliably paint WPF content.
        var handle = create();
        var extended = WinApi.GetWindowLong(handle, WinApi.GWL_EXSTYLE);
        WinApi.SetWindowLong(handle, WinApi.GWL_EXSTYLE, (extended & ~AppWindow) | ToolWindow | NoActivate);
        SetOwner(handle, Host);
        if (!Owns(handle))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法将分组绑定到桌面。");

        return handle;
    }

    public bool Owns(nint handle) => WinApi.GetWindow(handle, OwnerWindow) == Host;

    internal static void SetActivationAllowed(nint handle, bool allowed)
    {
        if (handle == 0)
            return;

        var style = WinApi.GetWindowLong(handle, WinApi.GWL_EXSTYLE);
        WinApi.SetWindowLong(handle, WinApi.GWL_EXSTYLE, allowed ? style & ~NoActivate : style | NoActivate);
    }

    public bool Position(nint handle, DesktopBounds bounds, bool raise)
    {
        if (!IsAlive)
            return false;

        // HWND insert-after refers to the previous window in top-to-bottom order.
        // Keep the group directly above the desktop layer, below ordinary windows.
        var aboveDesktop = raise ? FindInsertAfter() : 0;
        var flags = WinApi.SWP_NOACTIVATE | NoOwnerZOrder;
        if (!raise || WinApi.GetWindow(handle, PreviousWindow) == aboveDesktop)
            flags |= WinApi.SWP_NOZORDER;

        return WinApi.SetWindowPos(handle, aboveDesktop, bounds.X, bounds.Y,
            bounds.Width, bounds.Height, flags);
    }

    internal bool IsBelowDesktop(nint handle)
    {
        for (var window = WinApi.GetWindow(Host, NextWindow); window != 0;
             window = WinApi.GetWindow(window, NextWindow))
        {
            if (window == handle)
                return true;
        }

        return false;
    }

    private nint FindInsertAfter()
    {
        // Skip this app's adjacent group windows so a raise only changes ordering
        // within the desktop group band. Do not raise or activate the Shell owner.
        var previous = WinApi.GetWindow(Host, PreviousWindow);
        while (previous != 0 && Owns(previous))
            previous = WinApi.GetWindow(previous, PreviousWindow);

        return previous;
    }

    internal void ConstrainZOrder(nint messageData)
    {
        var position = Marshal.PtrToStructure<WindowPosition>(messageData);
        if ((position.Flags & WinApi.SWP_NOZORDER) != 0 || !IsAlive)
            return;

        position.InsertAfter = FindInsertAfter();
        position.Flags |= WinApi.SWP_NOACTIVATE | NoOwnerZOrder;
        Marshal.StructureToPtr(position, messageData, false);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPosition
    {
        public nint Window;
        public nint InsertAfter;
        public int X, Y, Width, Height;
        public uint Flags;
    }


    private static void SetOwner(nint handle, nint owner)
    {
        const int ownerIndex = -8;
        if (IntPtr.Size == 8)
            SetWindowLongPtr(handle, ownerIndex, owner);
        else
            SetWindowLong32(handle, ownerIndex, (int)owner);
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong32(nint window, int index, int value);


    public static uint ShellProcessId
    {
        get
        {
            var window = WinApi.GetShellWindow();
            return window != 0 && WinApi.GetWindowThreadProcessId(window, out var pid) != 0 ? pid : 0;
        }
    }

    internal static string? ReadMonitorDevice(System.Drawing.Point point)
    {
        const uint nearestMonitor = 2;
        var monitor = WinApi.MonitorFromPoint(point, nearestMonitor);
        var info = new WinApi.MonitorInfo { Size = Marshal.SizeOf(typeof(WinApi.MonitorInfo)) };
        return monitor != 0 && WinApi.GetMonitorInfo(monitor, ref info) ? info.Device : null;
    }

    public static List<DesktopMonitor> ReadMonitors()
    {
        var monitors = new List<DesktopMonitor>();
        WinApi.EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new WinApi.MonitorInfo { Size = Marshal.SizeOf(typeof(WinApi.MonitorInfo)) };
            if (WinApi.GetMonitorInfo(monitor, ref info))
            {
                var dpi = WinApi.GetDpiForMonitor(monitor, 0, out var x, out _) == 0 ? (int)x : 96;
                var work = info.WorkArea;
                var state = new DesktopMonitor
                {
                    DeviceId = info.Device,
                    Dpi = dpi,
                    WorkArea = new DesktopBounds(work.Left, work.Top,
                        work.Right - work.Left, work.Bottom - work.Top)
                };
                if ((info.Flags & 1) != 0)
                    monitors.Insert(0, state);
                else
                    monitors.Add(state);
            }

            return true;
        }, 0);
        return monitors;
    }
}
