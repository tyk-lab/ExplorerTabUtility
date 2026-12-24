using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.QuickLauncher;
using ExplorerTabUtility.Managers.QuickLauncher;

namespace ExplorerTabUtility.Managers;

// Only the STA workers touch shell objects, icon handles and their caches.
internal sealed class QuickLauncherIndexService : IDisposable
{
    private readonly StaTaskScheduler _indexScheduler = new();
    private readonly StaTaskScheduler _iconScheduler = new();
    private readonly LauncherSources _sources = new();
    private readonly IconCache _icons = new();
    private readonly LauncherHistory _history = new();
    private readonly CancellationTokenSource _shutdown = new();
    private LauncherEntry[] _entries = Array.Empty<LauncherEntry>();
    private LauncherEntry[] _desktop = Array.Empty<LauncherEntry>();
    private LauncherEntry[] _applications = Array.Empty<LauncherEntry>();
    private long _nextApplicationsScan;

    public LauncherEntry[] Search(string query, CancellationToken token) =>
        LauncherSearch.Find(Volatile.Read(ref _entries), query, _history.Snapshot, token);

    public Task RefreshAsync(Func<LauncherGroupItem[]> readGroups, Action snapshotPublished)
    {
        var token = _shutdown.Token;
        return Task.Factory.StartNew(() =>
        {
            _history.Load();
            var desktop = _sources.DesktopAndGroups(readGroups(), token).ToArray();
            if (!_desktop.SequenceEqual(desktop, LauncherEntryComparer.Instance))
            {
                Publish(desktop, token);
                _desktop = desktop;
                snapshotPublished();
            }

            if (Stopwatch.GetTimestamp() < _nextApplicationsScan)
                return;

            _applications = _sources.Applications(token).ToArray();
            _nextApplicationsScan = Stopwatch.GetTimestamp() + 300 * Stopwatch.Frequency;
            Publish(desktop, token);
            snapshotPublished();
        }, token, TaskCreationOptions.DenyChildAttach, _indexScheduler);
    }

    private void Publish(LauncherEntry[] desktop, CancellationToken token)
    {
        // Sources may be cached across scans. Build new representatives before attaching aliases.
        var matches = desktop.Concat(_applications).GroupBy(entry => entry.Target,
            StringComparer.OrdinalIgnoreCase);
        var snapshot = new List<LauncherEntry>();
        foreach (var match in matches)
        {
            token.ThrowIfCancellationRequested();
            var candidates = match.OrderByDescending(entry => entry.Source)
                .ThenByDescending(entry => entry.NamePriority).ToArray();
            var winner = candidates[0];
            snapshot.Add(winner.WithAliases(candidates.Skip(1)));
        }

        Volatile.Write(ref _entries, snapshot.ToArray());
    }

    public Task<BitmapSource?> GetIconAsync(LauncherEntry entry, CancellationToken token) =>
        Task.Factory.StartNew(() =>
        {
            if (entry.Kind == LauncherKind.ShellApp)
                return _icons.GetShellAppIcon(entry.LaunchPath);

            return _icons.GetIcon(entry.LaunchPath,
                entry.Kind == LauncherKind.Folder && entry.LaunchPath == entry.Target,
                exists: true, extraLarge: true);
        }, token, TaskCreationOptions.DenyChildAttach, _iconScheduler);

    public Task RecordAsync(LauncherEntry entry) => Task.Run(() => _history.Record(entry.Target));

    private sealed class LauncherEntryComparer : IEqualityComparer<LauncherEntry>
    {
        internal static readonly LauncherEntryComparer Instance = new();

        public bool Equals(LauncherEntry? left, LauncherEntry? right) =>
            ReferenceEquals(left, right) || (left != null && right != null
                && left.Name == right.Name && left.Target == right.Target && left.LaunchPath == right.LaunchPath
                && left.Subtitle == right.Subtitle && left.Source == right.Source && left.Kind == right.Kind);

        public int GetHashCode(LauncherEntry entry) => entry.Target.GetHashCode();
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        // A network folder or shell extension may still be returning from an OS call.
        _ = Task.Run(() =>
        {
            _indexScheduler.Dispose();
            _iconScheduler.Dispose();
            _shutdown.Dispose();
        });
    }
}
