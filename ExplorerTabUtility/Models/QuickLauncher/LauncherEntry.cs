using System;
using System.Collections.Generic;
using System.Linq;

namespace ExplorerTabUtility.Models.QuickLauncher;

internal enum LauncherSource { Desktop, Application, Group }
internal enum LauncherKind { File, Folder, ShellApp }

internal sealed class LauncherEntry(
    string name, string target, string launchPath, LauncherKind kind, LauncherSource source,
    string? group = null, int namePriority = 0)
{
    public string Name { get; } = name;
    public string Target { get; } = target;
    public string LaunchPath { get; } = launchPath;
    public LauncherKind Kind { get; } = kind;
    public LauncherSource Source { get; } = source;
    public int NamePriority { get; } = namePriority;
    public string Subtitle => Group == null ? Target : $"{Group} · {Target}";
    private string? Group { get; } = group;
    public string SourceLabel => Source switch
    {
        LauncherSource.Group => $"分组·{Group}",
        LauncherSource.Application => "应用",
        _ => "桌面"
    };

    internal string Initials { get; } = GetInitials(name);
    internal List<LauncherEntry> Aliases { get; } = new();

    internal LauncherEntry WithAliases(IEnumerable<LauncherEntry> aliases)
    {
        var entry = new LauncherEntry(Name, Target, LaunchPath, Kind, Source, Group, NamePriority);
        entry.Aliases.AddRange(aliases);
        return entry;
    }

    private static string GetInitials(string value) => new(value.Where((c, i) =>
        char.IsLetterOrDigit(c) && (i == 0 || !char.IsLetterOrDigit(value[i - 1])
            || (char.IsLower(value[i - 1]) && char.IsUpper(c)))).ToArray());
}

// Value copies of the live desktop model. A mapped directory is expanded only on the index STA.
internal readonly struct LauncherGroupItem(string group, string path, string? name, bool mapped)
{
    public string Group { get; } = group;
    public string Path { get; } = path;
    public string? Name { get; } = name;
    public bool Mapped { get; } = mapped;
}
