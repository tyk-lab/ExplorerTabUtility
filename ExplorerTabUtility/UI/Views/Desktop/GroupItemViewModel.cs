using System;
using System.ComponentModel;
using System.Threading;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed class GroupItemViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly DesktopGroupShell _shell;
    private readonly Dispatcher _dispatcher;
    private DesktopGroupViewModel.Entry _entry = null!;
    private CancellationTokenSource? _iconWork;
    private ImageSource? _icon;
    private ImageSource? _largeIcon;
    private bool _iconRequested;
    private bool _largeIconRequested;
    private bool _disposed;
    private long _nextIconLogAt;

    public GroupItemViewModel(DesktopGroupShell shell, Dispatcher dispatcher, string pathKey) =>
        (_shell, _dispatcher, PathKey) = (shell, dispatcher, pathKey);

    public GroupItem Item => _entry.Item;
    public string Path => _entry.Path;
    public string Name { get; private set; } = string.Empty;
    public bool Exists => _entry.Exists;
    public string Description => Exists ? Path : $"路径不可用\n{Path}";
    public ImageSource Icon => GetIcon(large: false);
    public ImageSource LargeIcon => GetIcon(large: true);
    public event PropertyChangedEventHandler? PropertyChanged;

    internal string PathKey { get; }
    internal string FileName { get; private set; } = string.Empty;
    internal bool IsDirectory => _entry.IsDirectory;
    internal bool IsDirectoryLink => _entry.IsDirectoryLink;
    internal long Size => _entry.Size;
    internal DateTime Modified => _entry.Stamp == DateTime.MinValue
        ? DateTime.MinValue : _entry.Stamp.ToLocalTime();
    internal string Extension => _entry.Extension;

    internal void Update(DesktopGroupViewModel.Entry entry, bool showExtension)
    {
        var previous = _entry;
        _entry = entry;
        var item = entry.Item;
        var name = string.IsNullOrWhiteSpace(item.DisplayName)
            ? GetName(item.OriginalDesktopPath ?? entry.Path, showExtension || IsDirectory)
            : item.DisplayName!;
        if (previous == null || previous.Path != entry.Path)
            FileName = GetName(entry.Path, showExtension: true);

        var nameChanged = Name != name;
        Name = name;
        if (previous == null || previous.Path != entry.Path || previous.Stamp != entry.Stamp
            || previous.IsDirectory != entry.IsDirectory || previous.Exists != entry.Exists)
        {
            CancelIconWork();
            _icon = _largeIcon = null;
            _iconRequested = _largeIconRequested = false;
            if (previous != null)
            {
                Notify(nameof(Icon));
                Notify(nameof(LargeIcon));
            }
        }

        if (nameChanged)
            Notify(nameof(Name));
        if (previous == null || previous.Exists != entry.Exists)
            Notify(nameof(Exists));
        if (previous == null || previous.Path != entry.Path || previous.Exists != entry.Exists)
            Notify(nameof(Description));
    }

    private ImageSource GetIcon(bool large)
    {
        ref var requested = ref (large ? ref _largeIconRequested : ref _iconRequested);
        if (!_disposed && Exists && !requested)
        {
            requested = true;
            _iconWork ??= new CancellationTokenSource();
            LoadIcon(Path, IsDirectory, _entry.Stamp, large, _iconWork.Token);
        }

        return (large ? _largeIcon : _icon) ?? DesktopGroupShell.GetPlaceholder(IsDirectory, Extension);
    }

    private async void LoadIcon(string path, bool directory, DateTime stamp, bool large, CancellationToken token)
    {
        ImageSource? image;
        try
        {
            image = await _shell.ReadIcon(path, directory, stamp, large, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            FailureLog.WriteLimited(nameof(LoadIcon), ex, ref _nextIconLogAt);
            return;
        }

        if (image == null || token.IsCancellationRequested || _dispatcher.HasShutdownStarted)
            return;

        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (token.IsCancellationRequested)
                return;

            if (large)
                _largeIcon = image;
            else
                _icon = image;

            Notify(large ? nameof(LargeIcon) : nameof(Icon));
        }));
    }

    private void Notify(string property) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));

    private void CancelIconWork()
    {
        _iconWork?.Cancel();
        _iconWork?.Dispose();
        _iconWork = null;
    }

    public void Dispose()
    {
        _disposed = true;
        CancelIconWork();
    }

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
