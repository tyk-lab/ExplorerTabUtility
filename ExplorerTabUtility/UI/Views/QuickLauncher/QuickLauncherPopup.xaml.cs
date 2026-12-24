using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Managers;
using ExplorerTabUtility.Models.QuickLauncher;
using ExplorerTabUtility.WinAPI;

namespace ExplorerTabUtility.UI.Views.QuickLauncher;

public partial class QuickLauncherPopup : Window
{
    private const string SearchHint = "输入名称搜索应用、桌面图标或分组文件夹…\nEnter 启动 · Ctrl+Enter 打开位置 · Esc 关闭";
    private readonly QuickLauncherIndexService _index;
    private readonly Func<LauncherEntry, bool, Task> _launch;
    private CancellationTokenSource? _query;
    private long _nextIconLog;

    internal QuickLauncherPopup(QuickLauncherIndexService index, Func<LauncherEntry, bool, Task> launch)
    {
        _index = index;
        _launch = launch;
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
                CancelQuery();
        };
    }

    internal void ShowSearch()
    {
        Results.ItemsSource = null;
        Results.Visibility = Visibility.Collapsed;
        Hint.Text = SearchHint;
        Hint.Visibility = Visibility.Visible;
        SearchBox.Clear();
        Place();
        Show();
        Place();
        if (!Activate())
        {
            Helper.BypassWinForegroundRestrictions();
            Activate();
        }

        SearchBox.Focus();
        Keyboard.Focus(SearchBox);
        RefreshResults();
    }

    private void Place()
    {
        WinApi.GetCursorPos(out var cursor);
        const uint nearestMonitor = 2;
        var monitor = WinApi.MonitorFromPoint(cursor, nearestMonitor);
        var info = new WinApi.MonitorInfo { Size = Marshal.SizeOf(typeof(WinApi.MonitorInfo)) };
        if (!WinApi.GetMonitorInfo(monitor, ref info))
            return;

        var scale = WinApi.GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96d : 1;
        var area = info.WorkArea;
        var width = area.Right - area.Left;
        var height = area.Bottom - area.Top;
        Width = Math.Min(620, Math.Max(1, width / scale - 32));
        Results.MaxHeight = Math.Max(50, Math.Min(414, height / scale * 0.8 - 125));
        var x = area.Left + (width - (int)Math.Round(Width * scale)) / 2;
        var y = area.Top + (int)(height * 0.20);
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        WinApi.SetWindowPos(hwnd, 0, x, y, 0, 0,
            WinApi.SWP_NOSIZE | WinApi.SWP_NOZORDER | WinApi.SWP_NOACTIVATE);
    }

    private void QueryChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsVisible)
            return;

        Results.ItemsSource = null;
        RefreshResults();
    }

    internal async void RefreshResults()
    {
        if (!IsVisible)
            return;

        CancelQuery();
        _query = new CancellationTokenSource();
        var token = _query.Token;
        var query = SearchBox.Text;
        try
        {
            var entries = await Task.Run(() => _index.Search(query, token), token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();

            var selected = (Results.SelectedItem as LauncherResult)?.Entry.Target;
            var rows = entries.Select(entry => new LauncherResult(entry)).ToArray();
            ShowResults(rows, query, selected);
            await LoadIcons(rows, token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer query or a hidden popup superseded this one.
        }
        catch (Exception ex)
        {
            FailureLog.Write("Quick launcher search", ex);
            if (!token.IsCancellationRequested)
            {
                Hint.Text = "搜索遇到错误，请重试。";
                Hint.Visibility = Visibility.Visible;
            }
        }
    }

    private void ShowResults(LauncherResult[] rows, string query, string? selected)
    {
        Results.ItemsSource = rows;
        Results.Visibility = rows.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Hint.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Hint.Text = string.IsNullOrWhiteSpace(query) ? SearchHint : "未找到匹配项";
        if (rows.Length == 0)
            return;

        var current = Array.FindIndex(rows, row =>
            string.Equals(row.Entry.Target, selected, StringComparison.OrdinalIgnoreCase));
        Results.SelectedIndex = Math.Max(0, current);
        Results.ScrollIntoView(Results.SelectedItem);
    }

    private async Task LoadIcons(LauncherResult[] rows, CancellationToken token)
    {
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var icon = await _index.GetIconAsync(row.Entry, token).ConfigureAwait(true);
                if (!token.IsCancellationRequested)
                    row.SetIcon(icon);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                FailureLog.WriteLimited("Quick launcher icon", ex, ref _nextIconLog);
            }
        }
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Hide();
                break;
            case Key.Down:
                MoveSelection(1);
                break;
            case Key.Up:
                MoveSelection(-1);
                break;
            case Key.Enter when Results.SelectedItem is LauncherResult row:
                Launch(row, (Keyboard.Modifiers & ModifierKeys.Control) != 0);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void MoveSelection(int direction)
    {
        var count = Results.Items.Count;
        if (count == 0)
            return;

        Results.SelectedIndex = (Results.SelectedIndex + direction + count) % count;
        Results.ScrollIntoView(Results.SelectedItem);
    }

    private void LaunchClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { Content: LauncherResult row })
        {
            e.Handled = true;
            Launch(row, showLocation: false);
        }
    }

    private async void Launch(LauncherResult row, bool showLocation)
    {
        Hide();
        await _launch(row.Entry, showLocation).ConfigureAwait(true);
    }

    private void HideOnDeactivate(object sender, EventArgs e) => Hide();

    private void CancelQuery()
    {
        _query?.Cancel();
        _query?.Dispose();
        _query = null;
    }
}
