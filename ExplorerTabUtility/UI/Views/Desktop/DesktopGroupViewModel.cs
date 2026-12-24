using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed class DesktopGroupViewModel : INotifyPropertyChanged, IDisposable
{
    private const int PortalLimit = 500;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _recovery;
    private readonly IconCache _icons;
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _scan;
    private List<GroupItemViewModel> _items = new();
    private string[] _searchTerms = Array.Empty<string>();
    private int _queuedNotification;
    private int _watcherFailed;
    private int _columns = 1;
    private bool _disposed;
    private long _nextWatcherLogAt;
    private string? _mappingStatus;

    public DesktopGroupViewModel(DesktopGroupModel group, IconCache icons, Dispatcher dispatcher)
    {
        Group = group;
        _icons = icons;
        _dispatcher = dispatcher;
        _debounce = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _debounce.Tick += Debounce_Tick;
        _recovery = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _recovery.Tick += Recovery_Tick;
    }

    public DesktopGroupModel Group { get; }
    public bool IsPortal => Group.GroupType == GroupType.FolderPortal;
    public int Columns => _columns;
    public int Count { get; private set; }
    public int OverflowCount => IsPortal ? Math.Max(0, Count - PortalLimit) : 0;
    public string OverflowText => $"还有 {OverflowCount} 项，双击打开完整目录";
    public string? MappingStatus => _mappingStatus;
    public IReadOnlyList<object> Rows { get; private set; } = Array.Empty<object>();
    public bool HasNoSearchMatches => _searchTerms.Length > 0 && Rows.Count == 0;
    public event PropertyChangedEventHandler? PropertyChanged;

    public void SetColumns(int columns)
    {
        if (columns == _columns)
            return;

        _columns = columns;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Columns)));
        ApplyPresentation();
    }

    /// <summary>按当前排序和分组方式重建展示行。</summary>
    internal void ApplyPresentation()
    {
        var ordered = SortItems(_searchTerms.Length == 0 ? _items : _items.Where(MatchesSearch));
        var rows = new List<object>();
        var groups = Group.GroupByMode switch
        {
            GroupByMode.Time => BucketByTime(ordered),
            GroupByMode.FileType => FileTypeGroups.Bucket(ordered, _icons),
            _ => null
        };

        if (groups == null)
        {
            ChunkRows(rows, ordered);
        }
        else
        {
            foreach (var (title, items) in groups)
            {
                if (items.Count == 0)
                    continue;

                rows.Add(new GroupHeaderRow(title));
                ChunkRows(rows, items);
            }
        }

        Rows = rows;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Rows)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasNoSearchMatches)));
    }

    internal void SetSearch(string query)
    {
        _searchTerms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        ApplyPresentation();
    }

    internal GroupItemViewModel? FirstVisibleItem =>
        Rows.OfType<GroupItemsRow>().FirstOrDefault()?.Items[0];

    private bool MatchesSearch(GroupItemViewModel item)
    {
        var fileName = GroupItemViewModel.GetName(item.Path, showExtension: true);
        return _searchTerms.All(term =>
            item.Name.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0
            || fileName.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0);
    }

    private void ChunkRows(List<object> rows, List<GroupItemViewModel> items)
    {
        for (var offset = 0; offset < items.Count; offset += _columns)
            rows.Add(new GroupItemsRow(items.GetRange(offset, Math.Min(_columns, items.Count - offset)).ToArray()));
    }

    private List<GroupItemViewModel> SortItems(IEnumerable<GroupItemViewModel> items)
    {
        var mode = Group.SortMode;
        if (mode == SortMode.Manual && !IsPortal)
            return items.ToList(); // 自由排序：保留手动拖拽出的顺序。

        return mode switch
        {
            SortMode.Size => items.OrderBy(item => !item.IsDirectory)
                .ThenByDescending(item => item.Size)
                .ThenBy(item => item.Name, NaturalComparer).ToList(),
            SortMode.FileType => items.OrderBy(item => !item.IsDirectory)
                .ThenBy(item => item.Extension, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Name, NaturalComparer).ToList(),
            SortMode.ModifiedDate => items.OrderByDescending(item => item.Modified)
                .ThenBy(item => item.Name, NaturalComparer).ToList(),
            _ => items.OrderBy(item => !item.IsDirectory)
                .ThenBy(item => item.Name, NaturalComparer).ToList(),
        };
    }

    private static List<(string Title, List<GroupItemViewModel> Items)> BucketByTime(
        List<GroupItemViewModel> ordered)
    {
        var titles = new[] { "今天", "昨天", "本周", "一周前", "更早" };
        var buckets = titles.Select(_ => new List<GroupItemViewModel>()).ToArray();
        var today = DateTime.Today;
        foreach (var item in ordered)
        {
            var days = item.Modified == DateTime.MinValue
                ? int.MaxValue
                : (today - item.Modified.Date).Days;
            var index = days <= 0 ? 0 : days == 1 ? 1 : days <= 6 ? 2 : days <= 29 ? 3 : 4;
            buckets[index].Add(item);
        }

        return titles.Select((title, index) => (title, buckets[index])).ToList();
    }

    private sealed class NaturalNameComparer : IComparer<string>
    {
        public int Compare(string? x, string? y) =>
            ExplorerTabUtility.WinAPI.WinApi.StrCmpLogicalW(x ?? string.Empty, y ?? string.Empty);
    }

    private static readonly NaturalNameComparer NaturalComparer = new();

    public void MappingChanged()
    {
        StopWatcher();
        _mappingStatus = null;
        ApplyItems(Array.Empty<Entry>(), 0, null);
        Refresh();
    }

    public async void Refresh()
    {
        if (_disposed)
            return;

        _debounce.Stop();
        if (IsPortal && Interlocked.Exchange(ref _watcherFailed, 0) != 0)
            StopWatcher();

        if (IsPortal && _watcher == null && !string.IsNullOrWhiteSpace(Group.MappedFolderPath))
            StartWatcher(Group.MappedFolderPath!);

        _scan?.Cancel();
        var scan = new CancellationTokenSource();
        _scan = scan;
        var path = Group.MappedFolderPath;
        var hideHidden = Group.Appearance.Filter.HideHidden;
        var hideSystem = Group.Appearance.Filter.HideSystem;
        var items = IsPortal ? null : Group.Items.OrderBy(item => item.SortOrder).ToArray();
        var token = scan.Token;
        ScanResult? result = null;
        Exception? failure = null;
        try
        {
            result = await Task.Run(() => items == null
                ? ScanPortal(path, hideHidden, hideSystem, token)
                : ScanCustom(items, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer scan or window disposal owns the next update.
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        // Publish on the UI thread without awaiting a DispatcherOperation through the weaver.
        _ = _dispatcher.BeginInvoke(new Action(() => CompleteScan(scan, result, failure)));
    }

    private void CompleteScan(CancellationTokenSource scan, ScanResult? result, Exception? failure)
    {
        var cancelled = scan.IsCancellationRequested;
        scan.Dispose();
        if (!ReferenceEquals(_scan, scan))
            return;

        _scan = null;
        if (_disposed || cancelled)
            return;

        if (failure != null)
        {
            FailureLog.WriteLimited(nameof(DesktopGroupViewModel), failure, ref _nextWatcherLogAt);
            _mappingStatus = $"刷新失败。{failure.Message}";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
        else if (result != null)
        {
            var message = result.Message;
            if (IsPortal && _watcher == null && message == null)
                message = "目录监视暂不可用，将定时重扫。";

            ApplyItems(result.Entries, result.Count, message);
        }

        if (IsPortal && !string.IsNullOrWhiteSpace(Group.MappedFolderPath))
            _recovery.Start();
        else
            _recovery.Stop();
    }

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
                    Modified = info.LastWriteTime,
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

        var leftPath = left.Item.TargetPath;
        var rightPath = right.Item.TargetPath;
        var nameOrder = StringComparer.CurrentCultureIgnoreCase.Compare(leftPath, rightPath);
        return nameOrder == 0 ? StringComparer.Ordinal.Compare(leftPath, rightPath) : nameOrder;
    }

    private static ScanResult ScanCustom(GroupItem[] items, CancellationToken token)
    {
        var entries = new List<Entry>(items.Length);
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            var directory = Directory.Exists(item.TargetPath);
            var exists = directory || File.Exists(item.TargetPath);
            var entry = new Entry(item, directory, exists);
            if (directory)
                entry.Modified = new DirectoryInfo(item.TargetPath).LastWriteTime;
            else if (exists)
            {
                var info = new FileInfo(item.TargetPath);
                entry.Size = info.Length;
                entry.Modified = info.LastWriteTime;
                entry.Extension = info.Extension.ToLowerInvariant();
            }

            entries.Add(entry);
        }

        return new ScanResult(entries, items.Length, null);
    }

    private void ApplyItems(IEnumerable<Entry> entries, int count, string? message)
    {
        _items = entries.Select(entry =>
        {
            var model = new GroupItemViewModel(_icons, entry.Item,
                Group.Appearance.ShowFileExtension, entry.IsDirectory, entry.Exists);
            model.Size = entry.Size;
            model.Modified = entry.Modified;
            model.Extension = entry.Extension;
            return model;
        }).ToList();
        Count = count;
        _mappingStatus = message;
        ApplyPresentation();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private void StartWatcher(string path)
    {
        FileSystemWatcher? watcher = null;
        try
        {
            watcher = new FileSystemWatcher(path)
            {
                InternalBufferSize = 64 * 1024,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
                    NotifyFilters.LastWrite | NotifyFilters.Attributes
            };
            watcher.Changed += Watcher_Changed;
            watcher.Created += Watcher_Changed;
            watcher.Deleted += Watcher_Changed;
            watcher.Renamed += Watcher_Changed;
            watcher.Error += Watcher_Error;
            _watcher = watcher;
            watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException
            or UnauthorizedAccessException or System.Security.SecurityException or Win32Exception)
        {
            _watcher = null;
            watcher?.Dispose();
            FailureLog.WriteLimited(nameof(StartWatcher), ex, ref _nextWatcherLogAt);
        }
    }

    private void Watcher_Changed(object sender, FileSystemEventArgs e)
    {
        if (ReferenceEquals(sender, Volatile.Read(ref _watcher)))
            QueueNotification();
    }

    private void Watcher_Error(object sender, ErrorEventArgs e)
    {
        if (!ReferenceEquals(sender, Volatile.Read(ref _watcher)))
            return;

        FailureLog.WriteLimited(nameof(Watcher_Error), e.GetException(), ref _nextWatcherLogAt);
        Interlocked.Exchange(ref _watcherFailed, 1);
        QueueNotification();
    }

    private void QueueNotification()
    {
        if (Interlocked.Exchange(ref _queuedNotification, 1) != 0 || _dispatcher.HasShutdownStarted)
            return;

        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            Interlocked.Exchange(ref _queuedNotification, 0);
            if (_disposed)
                return;

            _debounce.Stop();
            _debounce.Start();
        }));
    }

    private void Debounce_Tick(object? sender, EventArgs e) => Refresh();

    private async void Recovery_Tick(object? sender, EventArgs e)
    {
        if (_disposed || _scan != null)
            return;

        var path = Group.MappedFolderPath;
        if (_watcher == null || _mappingStatus != null)
        {
            Refresh();
            return;
        }

        // Some file systems do not notify the watcher when the watched root itself disappears.
        if (await Task.Run(() => Directory.Exists(path)))
            return;

        if (_dispatcher.HasShutdownStarted)
            return;

        _ = _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed && _scan == null && Group.MappedFolderPath == path)
            {
                StopWatcher();
                Refresh();
            }
        }));
    }

    private void StopWatcher() => Interlocked.Exchange(ref _watcher, null)?.Dispose();

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _scan?.Cancel();
        _debounce.Stop();
        _recovery.Stop();
        StopWatcher();
    }

    private sealed class Entry
    {
        public Entry(GroupItem item, bool isDirectory, bool exists) =>
            (Item, IsDirectory, Exists) = (item, isDirectory, exists);

        public GroupItem Item { get; }
        public bool IsDirectory { get; }
        public bool Exists { get; }
        public long Size { get; set; }
        public DateTime Modified { get; set; }
        public string Extension { get; set; } = string.Empty;
    }

    private sealed class ScanResult
    {
        public ScanResult(IEnumerable<Entry> entries, int count, string? message) =>
            (Entries, Count, Message) = (entries, count, message);

        public IEnumerable<Entry> Entries { get; }
        public int Count { get; }
        public string? Message { get; }
    }
}
