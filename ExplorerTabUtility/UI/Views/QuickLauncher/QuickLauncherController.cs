using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Managers.QuickLauncher;
using ExplorerTabUtility.Models.QuickLauncher;

namespace ExplorerTabUtility.UI.Views.QuickLauncher;

internal sealed class QuickLauncherController : IDisposable
{
    private readonly DesktopGroupManager _groups;
    private readonly LauncherActivation _activation;
    private readonly Dispatcher _dispatcher;
    private readonly QuickLauncherIndexService _index = new();
    private QuickLauncherPopup? _popup;
    private long _nextScan;
    private long _nextError;
    private bool _scanning;
    private bool _disposed;

    public QuickLauncherController(DesktopGroupManager groups, Dispatcher dispatcher)
    {
        _groups = groups;
        _dispatcher = dispatcher;
        _activation = new LauncherActivation(groups);
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshIndex));
    }

    public void Toggle()
    {
        if (_disposed)
            return;

        if (_popup?.IsVisible == true)
        {
            _popup.Hide();
            return;
        }

        _popup ??= new QuickLauncherPopup(_index, LaunchAsync);
        _popup.ShowSearch();
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshIndex));
    }

    private async void RefreshIndex()
    {
        if (_disposed || _scanning || Stopwatch.GetTimestamp() < _nextScan)
            return;

        _scanning = true;
        try
        {
            var liveGroups = _groups.GetLauncherGroups();
            await _index.RefreshAsync(() => liveGroups ?? ReadSavedGroups(), () =>
                _dispatcher.BeginInvoke(DispatcherPriority.Background,
                    new Action(() => _popup?.RefreshResults()))).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_disposed)
        {
            // The application is closing.
        }
        catch (Exception ex)
        {
            FailureLog.WriteLimited("Quick launcher refresh", ex, ref _nextError);
        }
        finally
        {
            _nextScan = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
            _scanning = false;
        }
    }

    private LauncherGroupItem[] ReadSavedGroups()
    {
        try
        {
            return DesktopGroupManager.CopyLauncherGroups(new DesktopGroupStore().ReadForLauncher());
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            FailureLog.WriteLimited("Quick launcher group snapshot", ex, ref _nextError);
            return Array.Empty<LauncherGroupItem>();
        }
    }

    private async Task LaunchAsync(LauncherEntry entry, bool showLocation)
    {
        try
        {
            await _activation.LaunchAsync(entry, showLocation);
            if (!showLocation)
                await _index.RecordAsync(entry);
        }
        catch (Exception ex)
        {
            FailureLog.WriteLimited("Quick launcher activate", ex, ref _nextError);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _popup?.Close();
        _popup = null;
        _index.Dispose();
    }
}
