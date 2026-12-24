using System.Collections.Generic;
using System.IO;
using System.Linq;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal static class FileTypeGroups
{
    public static List<(string Title, List<GroupItemViewModel> Items)> Bucket(
        List<GroupItemViewModel> ordered, IconCache icons)
    {
        return ordered.GroupBy(item => Classify(item, icons))
            .OrderBy(group => group.Key.Order)
            .Select(group => (group.Key.Title, group.ToList()))
            .ToList();
    }

    private static (int Order, string Title) Classify(GroupItemViewModel item, IconCache icons)
    {
        if (item.IsDirectory)
            return (0, "文件夹");

        var extension = item.Extension;
        if (!item.Exists)
        {
            var name = GroupItemViewModel.GetName(item.Path, showExtension: true);
            var dot = name.LastIndexOf('.');
            if (dot >= 0)
                extension = name.Substring(dot).ToLowerInvariant();
        }

        // Bucket runs on the UI dispatcher, which owns the Shell link cache and its COM calls.
        if (extension == ".lnk" && Directory.Exists(icons.GetLinkTarget(item.Path)))
            return (0, "文件夹");

        return extension switch
        {
            ".exe" or ".msi" or ".bat" or ".cmd" or ".ps1" or ".com" or ".appx" or ".msix"
                => (1, "应用程序"),
            ".lnk" or ".url" => (2, "快捷方式"),
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt"
                or ".md" or ".rtf" or ".csv" or ".wps" or ".odt" => (3, "文档"),
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".svg" or ".ico"
                or ".tif" or ".tiff" or ".heic" or ".psd" => (4, "图片"),
            ".mp4" or ".mkv" or ".avi" or ".mov" or ".wmv" or ".flv" or ".webm" or ".mp3"
                or ".wav" or ".flac" or ".aac" or ".ogg" or ".m4a" => (5, "音视频"),
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" or ".bz2" or ".xz" or ".iso"
                => (6, "压缩包"),
            ".cs" or ".c" or ".h" or ".cpp" or ".hpp" or ".py" or ".js" or ".ts" or ".tsx"
                or ".jsx" or ".java" or ".go" or ".rs" or ".dart" or ".html" or ".css"
                or ".json" or ".xml" or ".yaml" or ".yml" or ".ini" or ".toml" or ".cfg"
                or ".sql" or ".sh" => (7, "代码与配置"),
            _ => (8, "其他文件")
        };
    }
}
