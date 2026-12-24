using System.Collections.Generic;
using System.Linq;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal static class FileTypeGroups
{
    public static List<(string Title, List<GroupItemViewModel> Items)> Bucket(
        List<GroupItemViewModel> ordered)
    {
        return ordered.GroupBy(Classify)
            .OrderBy(group => group.Key.Order)
            .Select(group => (group.Key.Title, group.ToList()))
            .ToList();
    }

    private static (int Order, string Title) Classify(GroupItemViewModel item)
    {
        if (item.IsDirectory || item.IsDirectoryLink)
            return (0, "文件夹");

        return item.Extension switch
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
