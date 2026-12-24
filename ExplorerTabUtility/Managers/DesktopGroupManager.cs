using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Hooks;
using ExplorerTabUtility.Models.DesktopGroups;
using ExplorerTabUtility.Models.QuickLauncher;
using ExplorerTabUtility.UI.Views.Desktop;
using Microsoft.Win32;

namespace ExplorerTabUtility.Managers;

internal sealed class DesktopGroupManager : IDisposable
{
    private static readonly TimeSpan StartupRetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ShellWatchInterval = TimeSpan.FromSeconds(2);
    private readonly ExplorerWatcher _explorerWatcher;
    private readonly Dispatcher _dispatcher;
    private readonly DesktopGroupStore _store = new();
    private readonly DesktopStowage _stowage = new();
    private readonly IconCache _icons = new();
    private readonly Dictionary<Guid, DesktopGroupWindow> _windows = new();
    private readonly DispatcherTimer _writeTimer;
    private readonly DispatcherTimer _shellTimer;
    private DesktopGroupConfig? _config;
    private DesktopSurface? _surface;
    private uint _readyShell;
    private uint _startupShell;
    private bool _dirty;
    private bool _disposed;
    private bool _togglingIcons;
    private string? _configStatus;
    private string? _desktopStatus;
    private long _nextShellLogAt;
    private long _startupRetryUntil;

    public DesktopGroupManager(ExplorerWatcher explorerWatcher, Dispatcher dispatcher)
    {
        _explorerWatcher = explorerWatcher;
        _dispatcher = dispatcher;
        _writeTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _writeTimer.Tick += (_, _) => Flush();
        _shellTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = ShellWatchInterval
        };
        _shellTimer.Tick += (_, _) => ReconcileWindows();
        _explorerWatcher.OnShellInitialized += OnShellInitialized;
        _startupShell = DesktopSurface.ShellProcessId;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        _startupRetryUntil = Stopwatch.GetTimestamp() + 20 * Stopwatch.Frequency;
        var configured = EnsureConfiguration();
        if (configured && _config!.Groups.Count != 0 && !Enabled)
            SettingsManager.DesktopGroupsEnabled = true;

        SettingsManager.StaticPropertyChanged += OnSettingChanged;
        if (configured && Enabled)
            ReconcileWindows();
    }

    public string? Status => _configStatus ?? _desktopStatus;
    public (DesktopGroupModel Group, GroupItem Item)? ActiveDrag { get; set; }
    public bool Enabled => SettingsManager.DesktopGroupsEnabled;
    public bool NativeIconsHidden => (GetDesktopSurface(prepare: false)?.IconsHidden)
        ?? SettingsManager.HideNativeDesktopIcons;

    public void ToggleEnabled() => SettingsManager.DesktopGroupsEnabled = !Enabled;

    public void Execute(DesktopCommand command)
    {
        if (_disposed)
            return;

        try
        {
            switch (command)
            {
                case DesktopCommand.NewPortal:
                case DesktopCommand.NewGroup:
                    if (!Enabled)
                        SettingsManager.DesktopGroupsEnabled = true;
                    CreateGroup(command == DesktopCommand.NewPortal ? GroupType.FolderPortal : GroupType.CustomGroup);
                    break;
                case DesktopCommand.ToggleGroups:
                    ToggleEnabled();
                    break;
                case DesktopCommand.ToggleNativeIcons:
                    ToggleNativeIcons();
                    break;
                case DesktopCommand.ResetLayout:
                    ResetLayout();
                    break;
            }
        }
        catch (Exception ex)
        {
            FailureLog.Write(nameof(Execute), ex);
            ShowMessage(ex.Message);
        }
    }

    public void ResetLayout()
    {
        if (!EnsureConfiguration())
            return;

        var monitors = DesktopSurface.ReadMonitors();
        if (monitors.Count == 0)
            return;

        DesktopGroupPlacement.ResetToPrimary(_config!.Groups, monitors[0]);
        RefreshPlacement();
        SaveNow();
    }

    private void OnSettingChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SettingsManager.DesktopGroupsEnabled))
            return;

        Post(() =>
        {
            if (Enabled)
                Enable();
            else
            {
                _startupRetryUntil = 0;
                _shellTimer.Stop();
                CloseWindows();
                _icons.Clear();
                Flush();
            }
        });
    }

    private void Enable()
    {
        if (EnsureConfiguration())
            ReconcileWindows();
    }

    private bool EnsureConfiguration()
    {
        if (_config != null)
            return true;

        try
        {
            _config = _store.Load(out var backup);
            foreach (var group in _config.Groups)
                group.Items = group.Items.OrderBy(item => item.SortOrder).ToList();
            MigrateV1(_config);

            _configStatus = backup == null ? null : $"桌面分组配置已重建。原文件已保存至 {backup}";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordError("读取桌面分组配置失败", ex);
            return false;
        }
    }

    private void OnShellInitialized() => Post(() =>
    {
        _readyShell = DesktopSurface.ShellProcessId;
        _startupShell = 0;
        _surface = null;
        ReconcileWindows();
    });

    /// <summary>v1 → v2：二档 LayoutMode 映射到四档 ViewMode，其余新设置取默认值。</summary>
    private void MigrateV1(DesktopGroupConfig config)
    {
        if (config.Version >= 2)
            return;

        foreach (var group in config.Groups)
        {
            group.ViewMode = group.LayoutMode == LayoutMode.Tile ? ViewMode.List : ViewMode.MediumIcons;
            group.SortMode = SortMode.Name;
        }

        config.Version = 2;
        SaveNow();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e) => Post(RefreshPlacement);

    private void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e) => Post(() =>
    {
        foreach (var window in _windows.Values)
            window.UpdateTheme();

        if (e.Category is UserPreferenceCategory.Desktop or UserPreferenceCategory.General)
            RefreshPlacement();
    });

    private void RefreshPlacement()
    {
        foreach (var window in _windows.Values)
            window.RestorePlacement();
    }

    private void Post(Action action)
    {
        if (_dispatcher.HasShutdownStarted)
            return;

        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed)
                action();
        }));
    }

    private DesktopSurface? GetDesktopSurface(bool prepare)
    {
        if (_surface?.IsAlive == true)
            return _surface;

        var surface = DesktopSurface.Find(prepare);
        if (prepare)
            _surface = surface;

        return surface;
    }

    private void ReconcileWindows()
    {
        if (_disposed || !Enabled || _config == null)
            return;

        if (_config.Groups.Count == 0)
        {
            _desktopStatus = null;
            _startupRetryUntil = 0;
            _shellTimer.Stop();
            return;
        }

        var surface = GetDesktopSurface(prepare: true);
        _desktopStatus = surface == null ? "正在等待 Windows 桌面可用。" : null;
        foreach (var group in _config.Groups.OrderBy(group => group.SortOrder))
        {
            if (_windows.TryGetValue(group.GroupId, out var existing))
            {
                if (existing.IsVisibleOnDesktop && surface?.Host == existing.DesktopHost)
                {
                    existing.RestoreDesktopZOrder();
                    continue;
                }

                _windows.Remove(group.GroupId);
                existing.CloseIfOpen();
            }

            if (surface == null)
                continue;

            DesktopGroupWindow? window = null;
            DesktopGroupViewModel? viewModel = null;
            try
            {
                viewModel = new DesktopGroupViewModel(group, _icons, _dispatcher);
                window = new DesktopGroupWindow(this, viewModel);
                window.Attach(surface);
                if (window.IsVisibleOnDesktop)
                    _windows.Add(group.GroupId, window);
                else
                    window.CloseIfOpen();
            }
            catch (Exception ex)
            {
                window?.CloseIfOpen();
                viewModel?.Dispose();
                FailureLog.WriteLimited(nameof(ReconcileWindows), ex, ref _nextShellLogAt);
                _desktopStatus = $"无法显示桌面分组。{ex.Message}";
            }
        }

        UpdateWatchInterval();
    }

    private void UpdateWatchInterval()
    {
        if (_windows.Count == _config!.Groups.Count || Stopwatch.GetTimestamp() >= _startupRetryUntil)
            _startupRetryUntil = 0;

        var interval = _startupRetryUntil == 0 ? ShellWatchInterval : StartupRetryInterval;
        if (_shellTimer.Interval != interval)
            _shellTimer.Interval = interval;
        _shellTimer.Start();
    }

    public void CreateGroup(GroupType type, DesktopGroupWindow? origin = null)
    {
        if (!Enabled || !EnsureConfiguration())
        {
            ShowMessage(Status ?? "请先启用桌面分组。", origin);
            return;
        }

        var hasCursor = WinAPI.WinApi.GetCursorPos(out var cursor);
        var cursorDevice = hasCursor ? DesktopSurface.ReadMonitorDevice(cursor) : null;
        var group = new DesktopGroupModel { GroupType = type, IsPinned = false };
        if (type == GroupType.FolderPortal)
        {
            var path = DesktopGroupDialogs.ChooseFolder();
            if (path == null)
                return;

            group.MappedFolderPath = path;
            group.Title = GroupItemViewModel.GetName(path, true);
        }
        else
        {
            var title = DesktopGroupDialogs.AskName("新建自定义分组", "新分组");
            if (title == null)
                return;

            group.Title = title;
        }

        var config = _config!;
        group.SortOrder = config.Groups.Count == 0 ? 0 : config.Groups.Max(item => item.SortOrder) + 1;
        var monitors = DesktopSurface.ReadMonitors();
        if (monitors.Count > 0)
        {
            var fallback = origin?.VisibleBounds ?? group.Bounds;
            var monitor = DesktopGroupPlacement.ChooseMonitor(monitors, fallback, cursorDevice ?? string.Empty);
            var anchor = hasCursor ? cursor : new System.Drawing.Point(
                origin?.VisibleBounds.X ?? monitor.WorkArea!.X, origin?.VisibleBounds.Y ?? monitor.WorkArea!.Y);
            group.Bounds = DesktopGroupPlacement.PlaceNew(group.Bounds, monitor, anchor,
                config.Groups.Select(existing => existing.Bounds));
            group.ExpandedHeight = group.Bounds.Height;
            group.Monitor = monitor;
        }

        config.Groups.Add(group);
        SaveNow();
        ReconcileWindows();
    }

    public void DeleteGroup(DesktopGroupModel group)
    {
        var groups = _config?.Groups;
        var index = groups?.IndexOf(group) ?? -1;
        if (groups == null || index < 0)
            return;

        try
        {
            if (group.GroupType == GroupType.CustomGroup)
                _stowage.RestoreAll(group, () => PersistItems(group));
        }
        finally
        {
            UpdateOrder(group);
        }

        groups.RemoveAt(index);
        try { PersistConfiguration(); }
        catch { groups.Insert(index, group); throw; }

        if (_windows.TryGetValue(group.GroupId, out var window))
        {
            _windows.Remove(group.GroupId);
            window.CloseIfOpen();
        }
    }

    /// <summary>
    /// 原位重建某分组的窗口（毛玻璃特效切换用：AllowsTransparency 必须在建窗前决定）。
    /// 先建新窗再关旧窗，避免桌面出现空档闪烁。
    /// </summary>
    public void RecreateGroup(DesktopGroupModel group)
    {
        if (_disposed || !EnsureConfiguration())
            return;

        var surface = GetDesktopSurface(prepare: true);
        if (surface == null || !_windows.TryGetValue(group.GroupId, out var old))
        {
            ReconcileWindows();
            return;
        }

        _windows.Remove(group.GroupId);
        DesktopGroupWindow? window = null;
        var viewModel = new DesktopGroupViewModel(group, _icons, _dispatcher);
        try
        {
            window = new DesktopGroupWindow(this, viewModel);
            window.Attach(surface);
            _windows.Add(group.GroupId, window);
        }
        catch (Exception ex)
        {
            window?.CloseIfOpen();
            viewModel.Dispose();
            FailureLog.Write(nameof(RecreateGroup), ex);
            ShowMessage($"无法应用外观设置。{ex.Message}");
        }

        old.CloseIfOpen();
    }

    public void AddPaths(DesktopGroupModel group, IEnumerable<string> paths, GroupItem? anchor, bool after = false)
    {
        var sources = paths.Where(path => !string.IsNullOrWhiteSpace(path)).Select(DesktopStowage.Normalize)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var index = InsertionIndex(group.Items, anchor, after);
        try
        {
            foreach (var path in sources)
            {
                var existing = group.Items.FirstOrDefault(item => DesktopStowage.SamePath(item.TargetPath, path));
                var item = existing ?? new GroupItem { TargetPath = path };
                if (group.GroupType == GroupType.CustomGroup && _stowage.IsDesktopItem(path))
                {
                    _stowage.Stow(group, item, index, () => PersistItems(group));
                }
                else if (existing == null)
                {
                    group.Items.Insert(index, item);
                    try { PersistItems(group); }
                    catch { group.Items.Remove(item); throw; }
                }

                if (existing == null)
                    index++;
            }
        }
        finally
        {
            UpdateOrder(group);
        }
    }

    public void RemoveItem(DesktopGroupModel group, GroupItem item)
    {
        try { _stowage.Remove(group, item, () => PersistItems(group)); }
        finally { UpdateOrder(group); }
    }

    public void MoveItem(DesktopGroupModel source, DesktopGroupModel target,
        GroupItem item, GroupItem? anchor, bool after)
    {
        if (ReferenceEquals(item, anchor) || !source.Items.Contains(item))
            return;

        if (!ReferenceEquals(source, target) && target.Items.Any(other =>
                string.Equals(other.TargetPath, item.TargetPath, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("目标分组已有同一路径的引用。");

        var index = source.Items.IndexOf(item);
        source.Items.RemoveAt(index);
        target.Items.Insert(InsertionIndex(target.Items, anchor, after), item);
        try
        {
            SetSortOrder(source);
            SetSortOrder(target);
            PersistConfiguration();
        }
        catch
        {
            target.Items.Remove(item);
            source.Items.Insert(index, item);
            throw;
        }
        finally
        {
            UpdateOrder(source);
            if (!ReferenceEquals(source, target))
                UpdateOrder(target);
        }
    }

    private static int InsertionIndex(List<GroupItem> items, GroupItem? anchor, bool after)
    {
        var index = anchor == null ? -1 : items.IndexOf(anchor);
        return index < 0 ? items.Count : index + (after ? 1 : 0);
    }

    public void ItemsChanged(DesktopGroupModel group)
    {
        UpdateOrder(group);
        SaveNow();
    }

    private void UpdateOrder(DesktopGroupModel group)
    {
        SetSortOrder(group);
        if (_windows.TryGetValue(group.GroupId, out var window))
            window.RefreshItems();
    }

    private static void SetSortOrder(DesktopGroupModel group)
    {
        for (var index = 0; index < group.Items.Count; index++)
            group.Items[index].SortOrder = index;
    }

    private void PersistItems(DesktopGroupModel group)
    {
        SetSortOrder(group);
        PersistConfiguration();
    }

    public IEnumerable<DesktopBounds> OtherBounds(DesktopGroupWindow origin) =>
        _windows.Values.Where(window => window != origin && window.IsAttached).Select(window => window.VisibleBounds);

    internal LauncherGroupItem[]? GetLauncherGroups() =>
        _config == null ? null : CopyLauncherGroups(_config);

    internal static LauncherGroupItem[] CopyLauncherGroups(DesktopGroupConfig config)
    {
        var items = new List<LauncherGroupItem>();
        foreach (var group in config.Groups)
        {
            if (group.GroupType == GroupType.FolderPortal)
            {
                if (!string.IsNullOrWhiteSpace(group.MappedFolderPath))
                    items.Add(new LauncherGroupItem(group.Title, group.MappedFolderPath!, null, mapped: true));
            }
            else
            {
                foreach (var item in group.Items)
                {
                    var name = item.DisplayName;
                    if (string.IsNullOrWhiteSpace(name) && item.OriginalDesktopPath is { } original)
                        name = GroupItemViewModel.GetName(original, Directory.Exists(item.TargetPath));

                    items.Add(new LauncherGroupItem(group.Title, item.TargetPath, name, mapped: false));
                }
            }
        }

        return items.ToArray();
    }

    public async Task OpenOrSwitch(string path)
    {
        var target = _icons.GetLinkTarget(path) ?? path;
        var shell = DesktopSurface.ShellProcessId;
        if (Directory.Exists(target) && shell != 0
            && (shell == _readyShell || (shell == _startupShell && _explorerWatcher.IsInitialized)))
        {
            await _explorerWatcher.SwitchTo(target, asTab: true);
            return;
        }

        if (Directory.Exists(target))
            path = target;

        if (!Directory.Exists(path) && !File.Exists(path))
            throw new FileNotFoundException($"路径不可用。{path}");

        using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    public async void ToggleNativeIcons()
    {
        if (_togglingIcons)
            return;

        var surface = GetDesktopSurface(prepare: false);
        var initial = surface?.IconsHidden;
        if (surface == null || !initial.HasValue || !surface.RequestIconToggle())
        {
            ShowMessage("暂时无法切换桌面图标，请等资源管理器启动后重试。");
            return;
        }

        _togglingIcons = true;
        try
        {
            for (var attempt = 0; attempt < 10; attempt++)
            {
                await Task.Delay(100);
                if (_disposed)
                    return;

                var hidden = surface.IconsHidden;
                if (hidden.HasValue && hidden.Value != initial.Value)
                {
                    Post(() =>
                    {
                        SettingsManager.HideNativeDesktopIcons = hidden.Value;
                        if (EnsureConfiguration())
                        {
                            _config!.HideNativeDesktopIcons = hidden.Value;
                            SaveNow();
                        }
                    });
                    return;
                }
            }

            Post(() => ShowMessage("资源管理器未确认桌面图标状态变化。"));
        }
        finally
        {
            Post(() => _togglingIcons = false);
        }
    }

    public void QueueSave()
    {
        if (_disposed)
            return;

        _dirty = true;
        _writeTimer.Stop();
        _writeTimer.Start();
    }

    public void SaveNow()
    {
        _dirty = true;
        Flush();
    }

    private void Flush()
    {
        _writeTimer.Stop();
        if (!_dirty || _config == null)
            return;

        try
        {
            PersistConfiguration();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            RecordError("保存桌面分组失败", ex);
            foreach (var window in _windows.Values)
                window.ShowError(Status!);
        }
    }

    private void PersistConfiguration()
    {
        _dirty = true;
        _store.Save(_config!);
        _dirty = false;
        _writeTimer.Stop();
    }

    private void RecordError(string title, Exception error)
    {
        FailureLog.Write(nameof(DesktopGroupManager), error);
        _configStatus = $"{title}。{error.Message}";
    }

    private static void ShowMessage(string message, DesktopGroupWindow? origin = null)
    {
        if (origin != null && origin.IsAttached)
            origin.ShowError(message);
        else
            MessageBox.Show(message, "桌面分组", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void CloseWindows()
    {
        foreach (var window in _windows.Values)
            window.CloseIfOpen();

        _windows.Clear();
        _surface = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        SettingsManager.StaticPropertyChanged -= OnSettingChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _explorerWatcher.OnShellInitialized -= OnShellInitialized;
        _shellTimer.Stop();
        CloseWindows();
        Flush();
        _icons.Clear();
    }
}
