using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using ExplorerTabUtility.WinAPI;
using Microsoft.Win32;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal static class DesktopGroupDialogs
{
    public static string? ChooseFolder()
    {
#if NET
        var dialog = new OpenFolderDialog { Title = "选择文件夹" };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
#else
        var displayName = Marshal.AllocCoTaskMem(260 * sizeof(char));
        nint folder = 0;
        try
        {
            var info = new BrowseInfo
            {
                DisplayName = displayName,
                Title = "选择文件夹",
                Flags = 0x0001 | 0x0040
            };
            folder = SHBrowseForFolder(ref info);
            if (folder == 0)
                return null;

            const uint fileSystemPath = 0x80058000;
            Marshal.ThrowExceptionForHR(WinApi.SHGetNameFromIDList(folder, fileSystemPath, out var path));
            return path;
        }
        finally
        {
            Marshal.FreeCoTaskMem(folder);
            Marshal.FreeCoTaskMem(displayName);
        }
#endif
    }

    public static string? AskName(string title, string current)
    {
        var content = new StackPanel { Margin = new Thickness(16) };
        var input = new TextBox
        {
            Text = current,
            MinWidth = 300,
            Margin = new Thickness(0, 0, 0, 12)
        };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var accept = new Button { Content = "确定", IsDefault = true, MinWidth = 62 };
        var cancel = new Button
        {
            Content = "取消", IsCancel = true, MinWidth = 62, Margin = new Thickness(8, 0, 0, 0)
        };
        buttons.Children.Add(accept);
        buttons.Children.Add(cancel);
        content.Children.Add(input);
        content.Children.Add(buttons);

        var dialog = new Window
        {
            Title = title,
            Content = content,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false
        };
        var active = WinApi.GetForegroundWindow();
        if (active != 0)
        {
            WinApi.GetWindowThreadProcessId(active, out var processId);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            if (processId == (uint)process.Id)
                new WindowInteropHelper(dialog).Owner = active;
        }

        accept.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => accept.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        accept.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }

#if !NET
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BrowseInfo
    {
        public nint Owner;
        public nint Root;
        public nint DisplayName;
        public string Title;
        public uint Flags;
        public nint Callback;
        public nint Parameter;
        public int Image;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHBrowseForFolder(ref BrowseInfo info);
#endif
}
