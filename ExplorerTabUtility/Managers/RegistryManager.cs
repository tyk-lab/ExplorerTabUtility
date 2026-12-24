using System;
using System.ComponentModel;
using Microsoft.Win32;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.Managers;

public static class RegistryManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupApprovedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ExplorerAdvancedKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    private static readonly string? ExecutablePath = Helper.GetExecutablePath();
    public static event EventHandler<PropertyChangedEventArgs>? StaticPropertyChanged;
    public static bool IsStartupEnabled => IsInStartup() && IsStartupApprovedEnabled();

    public static void ToggleStartup() => SetStartup(!IsStartupEnabled);

    public static void SetStartup(bool enable)
    {
        if (enable)
            AddToStartup();
        else
            RemoveFromStartup();

        SettingsManager.SyncStartupSetting(IsStartupEnabled);
        StaticPropertyChanged?.Invoke(null, new PropertyChangedEventArgs(nameof(IsStartupEnabled)));
    }

    private static bool IsInStartup()
    {
        if (string.IsNullOrWhiteSpace(ExecutablePath)) return false;

        // Check if the application exists in the Run registry key and has the correct executable location.
        // Tolerate quoted values (written by the installer or Task Manager) so the state does not desync.
        using var key = OpenCurrentUserKey(RunKeyPath, false);
        var value = key?.GetValue(Constants.AppName) as string;
        return string.Equals(NormalizeRunValue(value), ExecutablePath, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeRunValue(string? value)
    {
        value = value?.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool IsStartupApprovedEnabled()
    {
        using var key = OpenCurrentUserKey(StartupApprovedKeyPath, false);
        var value = key?.GetValue(Constants.AppName) as byte[];
        // Check first byte parity (even = enabled, odd = disabled), null and empty also mean enabled.
        return value == null || value.Length == 0 || value[0] % 2 == 0;
    }

    private static void AddToStartup()
    {
        if (string.IsNullOrWhiteSpace(ExecutablePath)) return;

        // Add to Run registry key. The path must be quoted: an unquoted value whose path contains
        // spaces (e.g. "C:\Program Files\..." or a user profile with spaces) fails to launch at logon.
        using var runKey = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        runKey.SetValue(Constants.AppName, $"\"{ExecutablePath}\"");

        // Create enabled entry in StartupApproved. CreateSubKey because the key may not exist yet;
        // OpenSubKey would return null and silently skip the write.
        var enabledData = new byte[12];
        enabledData[0] = 0x02; // Even value for enabled

        using var approvedKey = Registry.CurrentUser.CreateSubKey(StartupApprovedKeyPath);
        approvedKey.SetValue(Constants.AppName, enabledData, RegistryValueKind.Binary);
    }

    private static void RemoveFromStartup()
    {
        // Remove from Run registry key
        using var runKey = OpenCurrentUserKey(RunKeyPath, true);
        runKey?.DeleteValue(Constants.AppName, false);

        // Remove from StartupApproved
        using var approvedKey = OpenCurrentUserKey(StartupApprovedKeyPath, true);
        approvedKey?.DeleteValue(Constants.AppName, false);
    }

    public static int GetDefaultExplorerLaunchId()
    {
        using var key = OpenCurrentUserKey(ExplorerAdvancedKeyPath, false);
        if (key == null) return 1;
        return key.GetValue("LaunchTo") as int? ?? 1;
    }

    private static RegistryKey? OpenCurrentUserKey(string name, bool writable) => Registry.CurrentUser.OpenSubKey(name, writable);
}
