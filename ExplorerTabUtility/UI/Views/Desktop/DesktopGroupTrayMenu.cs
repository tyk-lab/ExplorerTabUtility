using System;
using System.Windows;
using System.Windows.Controls;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal static class DesktopGroupTrayMenu
{
    public static MenuItem Create(DesktopGroupManager manager)
    {
        var submenu = new MenuItem { Header = "桌面管理" };
        var enable = Add(submenu, "启用桌面分组", manager.ToggleEnabled);
        enable.IsCheckable = true;
        var portal = Add(submenu, "新建文件夹映射组…", () => manager.CreateGroup(GroupType.FolderPortal));
        var custom = Add(submenu, "新建自定义分组…", () => manager.CreateGroup(GroupType.CustomGroup));
        submenu.Items.Add(new Separator());
        Add(submenu, "重置所有分组位置到主屏", manager.ResetLayout);
        submenu.Items.Add(new Separator());
        var registration = Add(submenu, "注册桌面空白处右键菜单", DesktopCommands.ToggleRegistration);
        registration.IsCheckable = true;
        var icons = Add(submenu, "隐藏系统原生桌面图标", manager.ToggleNativeIcons);
        icons.IsCheckable = true;
        icons.ToolTip = "等同于系统桌面右键菜单中的「查看 → 显示桌面图标」";
        var status = new MenuItem { IsEnabled = false };
        submenu.Items.Add(status);
        submenu.SubmenuOpened += (_, _) =>
        {
            enable.IsChecked = manager.Enabled;
            portal.IsEnabled = custom.IsEnabled = manager.Enabled;
            icons.IsChecked = manager.NativeIconsHidden;
            registration.IsChecked = SettingsManager.DesktopContextMenuEnabled;
            status.Header = manager.Status;
            status.Visibility = string.IsNullOrEmpty(manager.Status) ? Visibility.Collapsed : Visibility.Visible;
        };
        return submenu;
    }

    private static MenuItem Add(MenuItem parent, string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                FailureLog.Write(nameof(DesktopGroupTrayMenu), ex);
                MessageBox.Show(ex.Message, "桌面分组", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        parent.Items.Add(item);
        return item;
    }
}
