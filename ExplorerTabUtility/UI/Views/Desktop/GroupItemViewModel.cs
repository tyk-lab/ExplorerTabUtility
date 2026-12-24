using System;
using System.Windows.Media.Imaging;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed class GroupItemViewModel
{
    private readonly IconCache _icons;
    private readonly bool _isDirectory;

    public GroupItemViewModel(IconCache icons, GroupItem item, bool showExtension,
        bool isDirectory, bool exists)
    {
        _icons = icons;
        _isDirectory = isDirectory;
        Item = item;
        Exists = exists;
        Name = string.IsNullOrWhiteSpace(item.DisplayName)
            ? GetName(item.OriginalDesktopPath ?? item.TargetPath, showExtension || isDirectory)
            : item.DisplayName!;
    }

    public GroupItem Item { get; }
    public string Path => Item.TargetPath;
    public string Name { get; }
    public bool Exists { get; }
    public string Description => Exists ? Path : $"路径不可用\n{Path}";
    public BitmapSource? Icon => _icons.GetIcon(Path, _isDirectory, Exists);
    public BitmapSource? LargeIcon => _icons.GetIcon(Path, _isDirectory, Exists, extraLarge: true);

    // 排序与分组所需元数据（由扫描阶段填充；缺失时按默认值参与排序）。
    internal bool IsDirectory => _isDirectory;
    internal long Size { get; set; }
    internal DateTime Modified { get; set; }
    internal string Extension { get; set; } = string.Empty;

    internal static string GetName(string path, bool showExtension)
    {
        var trimmed = path.TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
        var nameStart = Math.Max(trimmed.LastIndexOf('\\'), trimmed.LastIndexOf('/')) + 1;
        var name = trimmed.Substring(nameStart);
        if (string.IsNullOrEmpty(name) || name.EndsWith(":"))
            return path;

        var extensionStart = name.LastIndexOf('.');
        return showExtension || extensionStart <= 0 ? name : name.Substring(0, extensionStart);
    }
}
