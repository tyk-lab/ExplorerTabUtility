using System;
using System.Diagnostics;
using System.Threading.Tasks;
using ExplorerTabUtility.Models.QuickLauncher;

namespace ExplorerTabUtility.Managers.QuickLauncher;

internal sealed class LauncherActivation(DesktopGroupManager groups)
{
    public Task LaunchAsync(LauncherEntry entry, bool showLocation)
    {
        if (!showLocation && entry.Kind == LauncherKind.Folder)
            return groups.OpenOrSwitch(entry.Target);

        return Task.Run(() =>
        {
            using var process = Process.Start(StartInfo(entry, showLocation));
        });
    }

    internal static ProcessStartInfo StartInfo(LauncherEntry entry, bool showLocation)
    {
        if (entry.Kind == LauncherKind.ShellApp)
            return Explorer(showLocation ? "shell:AppsFolder" : Quote(entry.LaunchPath));

        if (showLocation)
        {
            var path = entry.Kind == LauncherKind.Folder || System.IO.File.Exists(entry.Target)
                ? entry.Target : entry.LaunchPath;
            return System.IO.Path.GetPathRoot(path) == path
                ? new ProcessStartInfo(path) { UseShellExecute = true }
                : Explorer("/select," + Quote(path));
        }

        return new ProcessStartInfo(entry.LaunchPath) { UseShellExecute = true };
    }

    private static ProcessStartInfo Explorer(string arguments) =>
        new("explorer.exe", arguments) { UseShellExecute = false };

    private static string Quote(string value) => "\"" + value + "\"";
}
