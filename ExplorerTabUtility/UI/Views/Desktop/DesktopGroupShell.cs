using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ExplorerTabUtility.Helpers;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed class DesktopGroupShell : IDisposable
{
    private static readonly ImageSource FolderPlaceholder =
        Placeholder("M1,4 H7 L9,6 H15 V14 H1 Z", Brushes.Goldenrod);
    private static readonly ImageSource FilePlaceholder =
        Placeholder("M3,1 H10 L14,5 V15 H3 Z M10,1 V5 H14", Brushes.SlateGray);
    private static readonly ImageSource LinkPlaceholder =
        Placeholder("M3,1 H10 L14,5 V15 H3 Z M10,1 V5 H14", Brushes.SteelBlue);
    private static readonly ImageSource ImagePlaceholder =
        Placeholder("M1,2 H15 V14 H1 Z M2,12 L6,6 L9,10 L11,8 L14,12 Z", Brushes.MediumSeaGreen);

    private readonly StaTaskScheduler _scheduler = new();
    private readonly IconCache _cache = new();

    internal Task<BitmapSource?> ReadIcon(string path, bool directory, DateTime stamp, bool large,
        CancellationToken token) => Task.Factory.StartNew(
        () => _cache.GetScannedIcon(path, directory, stamp, large), token,
        TaskCreationOptions.None, _scheduler);

    internal Task ReadLinkKinds(DesktopGroupViewModel.ScanResult result, CancellationToken token) =>
        Task.Factory.StartNew(() =>
        {
            foreach (var entry in result.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entry.Extension == ".lnk" && entry.Exists)
                    entry.IsDirectoryLink = Directory.Exists(_cache.GetScannedLinkTarget(
                        entry.Path, entry.Stamp));
            }
        }, token, TaskCreationOptions.None, _scheduler);

    internal static ImageSource GetPlaceholder(bool directory, string extension) => directory
        ? FolderPlaceholder
        : extension switch
        {
            ".lnk" or ".url" => LinkPlaceholder,
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" => ImagePlaceholder,
            _ => FilePlaceholder
        };

    private static ImageSource Placeholder(string path, Brush color)
    {
        var image = new DrawingImage(new GeometryDrawing(color, new Pen(Brushes.Gainsboro, 0.7),
            Geometry.Parse(path)));
        image.Freeze();
        return image;
    }

    public void Dispose()
    {
        // Group windows cancel queued icon and scan work first. An active Shell call may still be slow.
        _ = Task.Run(_scheduler.Dispose);
    }
}
