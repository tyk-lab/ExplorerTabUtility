using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.QuickLauncher;
using Microsoft.Win32;
using Shell32;

namespace ExplorerTabUtility.Managers.QuickLauncher;

internal sealed class LauncherSources
{
    internal const string AppsFolderPrefix = @"shell:AppsFolder\";
    private const string AppPathsKey = @"Software\Microsoft\Windows\CurrentVersion\App Paths";
    private readonly IconCache _links = new();
    private long _nextLog;

    public IEnumerable<LauncherEntry> DesktopAndGroups(LauncherGroupItem[] groups,
        CancellationToken cancellation)
    {
        foreach (var group in groups)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!group.Mapped)
            {
                var entry = FromPath(group.Path, LauncherSource.Group, group.Group, group.Name);
                if (entry != null)
                    yield return entry;

                continue;
            }

            foreach (var entry in ReadFolder(group.Path, LauncherSource.Group, group.Group, cancellation))
                yield return entry;
        }

        foreach (var location in new[] { Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.CommonDesktopDirectory })
        {
            foreach (var entry in ReadFolder(Environment.GetFolderPath(location), LauncherSource.Desktop,
                null, cancellation, hideStowage: location == Environment.SpecialFolder.DesktopDirectory))
                yield return entry;
        }
    }

    public IEnumerable<LauncherEntry> Applications(CancellationToken cancellation)
    {
        foreach (var location in new[] { Environment.SpecialFolder.Programs,
            Environment.SpecialFolder.CommonPrograms })
        {
            foreach (var path in Walk(Environment.GetFolderPath(location), recursive: true, cancellation))
            {
                if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    || IsUninstaller(Path.GetFileNameWithoutExtension(path)))
                    continue;

                var entry = FromPath(path, LauncherSource.Application);
                if (entry != null)
                    yield return entry;
            }
        }

        foreach (var entry in ReadAppPaths(cancellation))
            yield return entry;

        foreach (var entry in ReadAppsFolder(cancellation))
            yield return entry;
    }

    private IEnumerable<LauncherEntry> ReadFolder(string folder, LauncherSource source,
        string? group, CancellationToken cancellation, bool hideStowage = false)
    {
        foreach (var path in Walk(folder, recursive: false, cancellation))
        {
            var name = Path.GetFileName(path);
            if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)
                || (hideStowage && name.Equals(DesktopStowage.HiddenFolder, StringComparison.OrdinalIgnoreCase)))
                continue;

            var entry = FromPath(path, source, group);
            if (entry != null)
                yield return entry;
        }
    }

    private IEnumerable<string> Walk(string root, bool recursive, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(root))
            yield break;

        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count != 0)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var path in ReadDirectory(pending.Pop()))
            {
                cancellation.ThrowIfCancellationRequested();
                if (!recursive || path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                    yield return path;

                if (recursive && IsTraversableDirectory(path))
                    pending.Push(path);
            }
        }
    }

    private string[] ReadDirectory(string path)
    {
        try { return Directory.GetFileSystemEntries(path); }
        catch (DirectoryNotFoundException) { return Array.Empty<string>(); }
        catch (Exception ex) when (IsSourceError(ex))
        {
            Report(ex);
            return Array.Empty<string>();
        }
    }

    private bool IsTraversableDirectory(string path)
    {
        try
        {
            return (File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                == FileAttributes.Directory;
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            Report(ex);
            return false;
        }
    }

    private LauncherEntry? FromPath(string path, LauncherSource source, string? group = null,
        string? name = null, int namePriority = 2)
    {
        try
        {
            path = Normalize(path);
            var linkTarget = _links.GetLinkTarget(path);
            var target = string.IsNullOrWhiteSpace(linkTarget) || !Path.IsPathRooted(linkTarget)
                ? path : Normalize(linkTarget!);
            var directory = Directory.Exists(target);
            if (!directory && !File.Exists(path))
                return null;

            var label = string.IsNullOrWhiteSpace(name)
                ? (directory && linkTarget == null ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path))
                : name!;
            return new LauncherEntry(label.Length == 0 ? path : label, target, path,
                directory ? LauncherKind.Folder : LauncherKind.File, source, group, namePriority);
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            Report(ex);
            return null;
        }
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return full.Length == root?.Length ? full : full.TrimEnd('\\', '/');
    }

    private IEnumerable<LauncherEntry> ReadAppPaths(CancellationToken cancellation)
    {
        var views = Environment.Is64BitOperatingSystem
            ? new[] { RegistryView.Registry64, RegistryView.Registry32 } : new[] { RegistryView.Default };
        foreach (var hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (var view in views)
            {
                cancellation.ThrowIfCancellationRequested();
                foreach (var entry in ReadAppPathsView(hive, view, cancellation))
                    yield return entry;
            }
        }
    }

    private List<LauncherEntry> ReadAppPathsView(RegistryHive hive, RegistryView view,
        CancellationToken cancellation)
    {
        var entries = new List<LauncherEntry>();
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var keys = root.OpenSubKey(AppPathsKey);
            if (keys == null)
                return entries;

            foreach (var key in keys.GetSubKeyNames())
            {
                cancellation.ThrowIfCancellationRequested();
                using var app = keys.OpenSubKey(key);
                if (app?.GetValue(null) is not string raw)
                    continue;

                var path = Environment.ExpandEnvironmentVariables(raw.Trim().Trim('"'));
                if (Path.IsPathRooted(path) && File.Exists(path))
                {
                    var entry = FromPath(path, LauncherSource.Application,
                        name: GetAppPathName(path, key), namePriority: 1);
                    if (entry != null)
                        entries.Add(entry);
                }
            }
        }
        catch (Exception ex) when (IsSourceError(ex))
        {
            Report(ex);
        }

        return entries;
    }

    private static string GetAppPathName(string path, string key)
    {
        try
        {
            var description = FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(description))
                return description!;
        }
        catch (FileNotFoundException)
        {
            // The registered executable may have disappeared during an update.
        }

        return Path.GetFileNameWithoutExtension(key);
    }

    private List<LauncherEntry> ReadAppsFolder(CancellationToken cancellation)
    {
        var entries = new List<LauncherEntry>();
        object? shell = null;
        Folder? folder = null;
        FolderItems? items = null;
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
            shell = Activator.CreateInstance(type);
            folder = ((IShellDispatch)shell!).NameSpace("shell:AppsFolder");
            items = folder?.Items();
            var count = items?.Count ?? 0;
            for (var i = 0; i < count; i++)
            {
                cancellation.ThrowIfCancellationRequested();
                var entry = ReadShellItem(items!, i);
                if (entry != null)
                    entries.Add(entry);
            }
        }
        catch (COMException ex)
        {
            Report(ex);
        }
        finally
        {
            Release(items);
            Release(folder);
            Release(shell);
        }

        return entries;
    }

    private LauncherEntry? ReadShellItem(FolderItems items, int index)
    {
        FolderItem? item = null;
        try
        {
            item = items.Item(index);
            if (item == null || string.IsNullOrEmpty(item.Name) || IsUninstaller(item.Name))
                return null;

            if (item is FolderItem2 extended
                && extended.ExtendedProperty("System.Link.TargetParsingPath") is string target
                && target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                && File.Exists(target) && target.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) < 0)
                return FromPath(target, LauncherSource.Application, name: item.Name, namePriority: 1);

            var id = item.Path;
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(new[] { '"', '\r', '\n' }) >= 0)
                return null;

            if (Path.IsPathRooted(id) && File.Exists(id))
                return FromPath(id, LauncherSource.Application, name: item.Name, namePriority: 1);

            var parsingPath = AppsFolderPrefix + id;
            return new LauncherEntry(item.Name, parsingPath, parsingPath, LauncherKind.ShellApp,
                LauncherSource.Application);
        }
        catch (COMException ex)
        {
            Report(ex);
            return null;
        }
        finally
        {
            Release(item);
        }
    }

    private static void Release(object? value)
    {
        if (value != null)
            Marshal.ReleaseComObject(value);
    }

    private static bool IsUninstaller(string name) =>
        name.IndexOf("uninstall", StringComparison.OrdinalIgnoreCase) >= 0
        || name.IndexOf("卸载", StringComparison.Ordinal) >= 0;

    private static bool IsSourceError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or ArgumentException or SecurityException or COMException;

    private void Report(Exception ex) => FailureLog.WriteLimited("Quick launcher source", ex, ref _nextLog);
}
