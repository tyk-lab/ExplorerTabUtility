using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using ExplorerTabUtility.Helpers;
using Microsoft.Win32;

namespace ExplorerTabUtility.Managers;

internal enum DesktopCommand : byte
{
    NewPortal = 1, NewGroup = 2, ToggleGroups = 5, ToggleNativeIcons = 6, ResetLayout = 7
}

internal static class DesktopCommands
{
    internal const string RegistryPath = @"Software\Classes\DesktopBackground\Shell\ExplorerTabUtility.DesktopManager";
    private const string Prefix = "--desktop-cmd=";
    private static readonly (DesktopCommand Command, string Argument, string Label)[] Entries =
    {
        (DesktopCommand.NewPortal, "new-portal", "新建文件夹映射组"),
        (DesktopCommand.NewGroup, "new-group", "新建自定义分组"),
        (DesktopCommand.ToggleGroups, "toggle-groups", "显示/隐藏全部分组"),
        (DesktopCommand.ToggleNativeIcons, "toggle-native-icons", "隐藏/显示系统原生桌面图标"),
        (DesktopCommand.ResetLayout, "reset-layout", "重置分组到主屏")
    };

    public static bool IsValid(DesktopCommand command) => Entries.Any(entry => entry.Command == command);

    public static bool TryParse(IEnumerable<string> args, out DesktopCommand command)
    {
        var argument = args.FirstOrDefault(arg => arg.StartsWith(Prefix, StringComparison.Ordinal));
        command = Entries.FirstOrDefault(entry => argument == Prefix + entry.Argument).Command;
        return argument != null;
    }

    public static void ApplyRegistration(bool enabled)
    {
        using var process = Process.GetCurrentProcess();
        ApplyRegistration(Registry.CurrentUser, RegistryPath, enabled, process.MainModule!.FileName);
    }

    internal static void ApplyRegistration(RegistryKey root, string path, bool enabled, string executable)
    {
        if (!enabled)
        {
            root.DeleteSubKeyTree(path, throwOnMissingSubKey: false);
            return;
        }

        using var menu = root.CreateSubKey(path);
        menu.SetValue("Icon", $"\"{executable}\",0");
        using var children = menu.CreateSubKey("shell");
        var activeKeys = Entries.Select(entry => VerbKey(entry.Command, entry.Argument));
        foreach (var obsolete in children.GetSubKeyNames().Except(activeKeys, StringComparer.OrdinalIgnoreCase))
            children.DeleteSubKeyTree(obsolete, throwOnMissingSubKey: false);
        foreach (var entry in Entries)
        {
            using var verb = children.CreateSubKey(VerbKey(entry.Command, entry.Argument));
            verb.SetValue("MUIVerb", entry.Label);
            using var command = verb.CreateSubKey("command");
            command.SetValue("", $"\"{executable}\" {Prefix}{entry.Argument}");
        }

        menu.SetValue("SubCommands", "");
        menu.SetValue("MUIVerb", "桌面管理");
    }

    private static string VerbKey(DesktopCommand command, string argument) => $"{(byte)command:D2}-{argument}";

    public static void SyncAtStartup()
    {
        try
        {
            ApplyRegistration(SettingsManager.DesktopContextMenuEnabled);
        }
        catch (Exception ex)
        {
            FailureLog.Write(nameof(ApplyRegistration), ex);
        }
    }

    public static void ToggleRegistration()
    {
        var enabled = !SettingsManager.DesktopContextMenuEnabled;
        ApplyRegistration(enabled);
        SettingsManager.DesktopContextMenuEnabled = enabled;
    }
}
