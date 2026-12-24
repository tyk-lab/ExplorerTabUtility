using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed partial class DesktopGroupViewModel
{
    private const int PortalLimit = 500;

    private static ScanResult ScanPortal(string? path, bool hideHidden, bool hideSystem, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new ScanResult(Array.Empty<Entry>(), 0, "请选择要映射的文件夹。");

        var entries = new SortedSet<Entry>(Comparer<Entry>.Create(ComparePortalEntries));
        var count = 0;
        string? message = null;
        try
        {
            foreach (var info in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                var attributes = info.Attributes;
                if ((hideHidden && (attributes & FileAttributes.Hidden) != 0)
                    || (hideSystem && (attributes & FileAttributes.System) != 0))
                    continue;

                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                var item = new GroupItem { TargetPath = info.FullName };
                count++;
                entries.Add(new Entry(item, isDirectory, true)
                {
                    Size = isDirectory ? 0 : ((FileInfo)info).Length,
                    Stamp = info.LastWriteTimeUtc,
                    Extension = isDirectory ? string.Empty : info.Extension.ToLowerInvariant(),
                });
                if (entries.Count > PortalLimit)
                    entries.Remove(entries.Max!);
            }
        }
        catch (DirectoryNotFoundException)
        {
            message = "映射目录不存在或已断开。";
        }
        catch (UnauthorizedAccessException)
        {
            message = "没有权限读取映射目录。";
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            message = $"无法读取映射目录。{ex.Message}";
        }

        return new ScanResult(entries, count, message);
    }

    private static int ComparePortalEntries(Entry left, Entry right)
    {
        var directoryOrder = right.IsDirectory.CompareTo(left.IsDirectory);
        if (directoryOrder != 0)
            return directoryOrder;

        var leftPath = left.Path;
        var rightPath = right.Path;
        var nameOrder = StringComparer.CurrentCultureIgnoreCase.Compare(leftPath, rightPath);
        return nameOrder == 0 ? StringComparer.Ordinal.Compare(leftPath, rightPath) : nameOrder;
    }

    private static ScanResult ScanCustom(GroupItem[] items, CancellationToken token)
    {
        var entries = new List<Entry>(items.Length);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var path = item.TargetPath;
            var directory = Directory.Exists(path);
            var exists = directory || File.Exists(path);
            var entry = new Entry(item, directory, exists, path);
            if (directory)
                entry.Stamp = new DirectoryInfo(path).LastWriteTimeUtc;
            else if (exists)
            {
                var info = new FileInfo(path);
                entry.Size = info.Length;
                entry.Stamp = info.LastWriteTimeUtc;
            }

            entry.Extension = directory ? string.Empty : System.IO.Path.GetExtension(path).ToLowerInvariant();
            entries.Add(entry);
        }

        return new ScanResult(entries, items.Length, null);
    }

    internal sealed class Entry
    {
        public Entry(GroupItem item, bool isDirectory, bool exists, string? path = null) =>
            (Item, IsDirectory, Exists, Path) = (item, isDirectory, exists, path ?? item.TargetPath);

        public GroupItem Item { get; }
        public string Path { get; }
        public bool IsDirectoryLink { get; set; }
        public bool IsDirectory { get; }
        public bool Exists { get; }
        public long Size { get; set; }
        public DateTime Stamp { get; set; }
        public string Extension { get; set; } = string.Empty;
    }

    internal sealed class ScanResult
    {
        public ScanResult(IEnumerable<Entry> entries, int count, string? message) =>
            (Entries, Count, Message) = (entries, count, message);

        public IEnumerable<Entry> Entries { get; }
        public int Count { get; }
        public string? Message { get; }
    }
}
