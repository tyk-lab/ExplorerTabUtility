using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using ExplorerTabUtility.Models;
using H.Hooks;

namespace ExplorerTabUtility.Managers.QuickLauncher;

internal static class LauncherHotKeyDefaults
{
    public static string Merge(string original, List<HotKeyProfile> profiles)
    {
        if (profiles.Any(profile => profile.Action == HotKeyAction.QuickLauncher))
            return original;

        var launcher = new HotKeyProfile("快速搜索", [Key.Alt, Key.Space], HotKeyAction.QuickLauncher)
        {
            IsEnabled = !profiles.Any(profile => !profile.IsMouse && profile.IsEnabled
                && profile.HotKeys is { Length: 2 } keys && keys.Contains(Key.Space)
                && keys.Any(key => key is Key.Alt or Key.LAlt or Key.RAlt))
        };
        profiles.Add(launcher);

        // Keep the saved representations of existing profiles, including legacy and unknown fields.
        using var document = JsonDocument.Parse(original);
        var entries = document.RootElement.EnumerateArray().Select(entry => entry.GetRawText());
        return "[" + string.Join(",", entries.Concat(new[] { JsonSerializer.Serialize(launcher) })) + "]";
    }
}
