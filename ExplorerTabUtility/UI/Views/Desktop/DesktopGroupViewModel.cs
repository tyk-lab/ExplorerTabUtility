using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed partial class DesktopGroupViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _debounce;
    private readonly DispatcherTimer _recovery;
    private readonly DesktopGroupShell _shell;
    private readonly ObservableCollection<object> _rows = new();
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

    public DesktopGroupViewModel(DesktopGroupModel group, DesktopGroupShell shell, Dispatcher dispatcher)
    {
        Group = group;
        _shell = shell;
        Rows = new ReadOnlyObservableCollection<object>(_rows);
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
    public ReadOnlyObservableCollection<object> Rows { get; }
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
            GroupByMode.FileType => FileTypeGroups.Bucket(ordered),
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

        GroupRows.ApplyChanges(_rows, rows);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasNoSearchMatches)));
    }

    internal void SetSearch(string query)
    {
        var terms = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (_searchTerms.SequenceEqual(terms, StringComparer.OrdinalIgnoreCase))
            return;

        _searchTerms = terms;
        ApplyPresentation();
    }

    internal GroupItemViewModel? FirstVisibleItem =>
        Rows.OfType<GroupItemsRow>().FirstOrDefault()?.Items[0];

    private bool MatchesSearch(GroupItemViewModel item)
    {
        var fileName = item.FileName;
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
            if (result.Entries.Any(entry => entry.Extension == ".lnk"))
                await _shell.ReadLinkKinds(result, token);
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

    private void ApplyItems(IEnumerable<Entry> entries, int count, string? message)
    {
        var previous = _items.ToLookup(item => item.PathKey, StringComparer.OrdinalIgnoreCase);
        var reused = new HashSet<GroupItemViewModel>();
        var limit = count > PortalLimit && IsPortal ? PortalLimit : count;
        var next = new List<GroupItemViewModel>(limit);
        var nextEntries = new List<Entry>(limit);
        var nextKeys = new List<string>(limit);
        foreach (var entry in entries)
        {
            var key = PathKey(entry.Path);
            // Older configurations can contain more than one reference to the same path.
            var candidates = previous[key];
            var item = candidates.FirstOrDefault(item =>
                item.Item.ItemId == entry.Item.ItemId && !reused.Contains(item));
            item ??= candidates.FirstOrDefault(item => !reused.Contains(item));
            item ??= new GroupItemViewModel(_shell, _dispatcher, key);
            reused.Add(item);
            next.Add(item);
            nextEntries.Add(entry);
            nextKeys.Add(key);
        }

        foreach (var item in _items)
        {
            if (!reused.Contains(item))
                item.Dispose();
        }

        // 对账刷新（拖出复查、目录监视等）多数内容不变：条目等价时跳过整表行重建，
        // 避免无效布局与分层窗口整窗重绘。对比必须发生在 Update 原地改写复用实例之前，
        // 且同位置复用实例也要逐字段与新条目比对（重命名、修改时间/大小、lnk 类型等
        // 会改变排序、分组与搜索结果，漏比会导致展示过期）。
        var unchanged = PresentationUnchanged(next, nextEntries, nextKeys);
        for (var index = 0; index < next.Count; index++)
            next[index].Update(nextEntries[index], Group.Appearance.ShowFileExtension);

        _items = next;
        var countChanged = Count != count;
        var messageChanged = _mappingStatus != message;
        Count = count;
        _mappingStatus = message;
        if (!unchanged)
            ApplyPresentation();
        if (countChanged)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OverflowCount)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OverflowText)));
        }

        if (messageChanged)
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MappingStatus)));
    }

    /// <summary>逐位置比对当前展示与新扫描条目的全部展示相关字段；调用时 _items 尚未被替换。</summary>
    private bool PresentationUnchanged(List<GroupItemViewModel> next, List<Entry> nextEntries, List<string> nextKeys)
    {
        var current = _items;
        if (current.Count != next.Count)
            return false;

        for (var index = 0; index < next.Count; index++)
        {
            var old = current[index];
            var entry = nextEntries[index];
            if (!string.Equals(old.PathKey, nextKeys[index], StringComparison.OrdinalIgnoreCase)
                || old.Exists != entry.Exists || old.IsDirectory != entry.IsDirectory
                || old.IsDirectoryLink != entry.IsDirectoryLink || old.Size != entry.Size)
                return false;

            var stamp = entry.Stamp;
            if (old.Modified != (stamp == DateTime.MinValue ? stamp : stamp.ToLocalTime()))
                return false;

            var name = string.IsNullOrWhiteSpace(entry.Item.DisplayName)
                ? GroupItemViewModel.GetName(entry.Item.OriginalDesktopPath ?? entry.Path,
                    Group.Appearance.ShowFileExtension || entry.IsDirectory)
                : entry.Item.DisplayName!;
            if (!string.Equals(old.Name, name, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static string PathKey(string path)
    {
        try { return DesktopStowage.Normalize(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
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
        foreach (var item in _items)
            item.Dispose();
    }
}
