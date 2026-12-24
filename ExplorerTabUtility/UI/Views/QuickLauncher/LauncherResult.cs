using System.ComponentModel;
using System.Windows.Media.Imaging;
using ExplorerTabUtility.Models.QuickLauncher;

namespace ExplorerTabUtility.UI.Views.QuickLauncher;

internal sealed class LauncherResult(LauncherEntry entry) : INotifyPropertyChanged
{
    public LauncherEntry Entry { get; } = entry;
    public BitmapSource? Icon { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetIcon(BitmapSource? icon)
    {
        Icon = icon;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
    }
}
