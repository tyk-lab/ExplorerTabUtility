using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;
using Microsoft.Win32;

namespace ExplorerTabUtility.UI.Views.Desktop;

public partial class DesktopGroupWindow
{
    private const string ItemDragFormat = "ExplorerTabUtility.DesktopGroupItem";
    private GroupItemViewModel? _pressedItem;
    private Point _pressPoint;
    private InsertionMarker? _marker;

    private void Tiles_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = TileAt(e.OriginalSource as DependencyObject)?.DataContext as GroupItemViewModel;
        _pressedItem = null;
        if (item == null)
            return;

        if (e.ClickCount == 2)
        {
            OpenPath(item.Path);
            e.Handled = true;
        }
        else if (!_viewModel.IsPortal)
        {
            _pressedItem = item;
            _pressPoint = e.GetPosition(Tiles);
        }
    }

    private void Tiles_MouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            _pressedItem = null;
            if (_dragOver)
                EndDropPreview();
            return;
        }

        if (_pressedItem == null)
            return;

        var delta = e.GetPosition(Tiles) - _pressPoint;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var item = _pressedItem.Item;
        _pressedItem = null;
        var data = new DataObject(ItemDragFormat, "1");
        RunInteraction(() =>
        {
            _manager.ActiveDrag = (Group, item);
            try
            {
                DragDrop.DoDragDrop(Tiles, data, DragDropEffects.Move);
            }
            finally
            {
                _manager.ActiveDrag = null;
                EndDropPreview();
            }
        });
    }

    private void Tiles_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var tile = TileAt(e.OriginalSource as DependencyObject);
        var item = tile?.DataContext as GroupItemViewModel;
        if (item == null)
            return;

        var menu = new ContextMenu();
        if (item != null)
        {
            AddCommand(menu, "打开", () => OpenPath(item.Path));
            AddCommand(menu, "在资源管理器中打开所在位置", () => OpenContainingFolder(item.Path));
            AddCommand(menu, "复制路径", () => Clipboard.SetText(item.Path));
            menu.Items.Add(new Separator());
        }

        AddCommand(menu, "刷新", RefreshItems);
        if (_viewModel.IsPortal)
            AddCommand(menu, "新建文件夹", CreateFolder);
        else if (item != null)
        {
            AddCommand(menu, "重命名显示名…", () =>
            {
                var name = DesktopGroupDialogs.AskName("重命名显示名", item.Name);
                if (name == null)
                    return;

                item.Item.DisplayName = name;
                _manager.ItemsChanged(Group);
            });
            var stowed = item.Item.IsStowedFromDesktop;
            var remove = AddCommand(menu, stowed ? "移回桌面" : "从分组移除",
                () => _manager.RemoveItem(Group, item.Item));
            remove.ToolTip = stowed ? "将项目移回当前用户的桌面。" : "移除此引用，磁盘上的原文件会保留。";
        }

        ShowMenu(menu, tile ?? (FrameworkElement)Tiles, atPointer: true);
        e.Handled = true;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        _dragOver = true;
        var hasReference = _manager.ActiveDrag.HasValue
            && e.Data.GetDataPresent(ItemDragFormat, autoConvert: false);
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false);
        if (!hasReference && !hasFiles)
        {
            ClearInsertionMarker();
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (_viewModel.IsPortal)
        {
            e.Effects = DragDropEffects.None;
            if (Notice.Visibility != Visibility.Visible)
                ShowError("请在资源管理器中向映射目录添加文件。");
        }
        else
        {
            SetCollapsed(false);
            e.Effects = hasReference ? DragDropEffects.Move : DragDropEffects.Copy;
            var tile = TileAt(e.OriginalSource as DependencyObject);
            ShowInsertionMarker(tile, tile != null && e.GetPosition(tile).X >= tile.ActualWidth / 2);
        }

        e.Handled = true;
    }

    private void Window_DragLeave(object sender, DragEventArgs e)
    {
        // DragLeave also bubbles when the pointer moves between the window's children.
        var point = e.GetPosition(this);
        if (point.X >= 0 && point.Y >= 0 && point.X < ActualWidth && point.Y < ActualHeight)
            return;

        EndDropPreview();
    }

    private void Window_Drop(object sender, DragEventArgs e)
    {
        EndDropPreview();
        e.Effects = DragDropEffects.None;
        e.Handled = true;
        if (_viewModel.IsPortal)
            return;

        var tile = TileAt(e.OriginalSource as DependencyObject);
        var target = tile?.DataContext as GroupItemViewModel;
        var after = tile != null && e.GetPosition(tile).X >= tile.ActualWidth / 2;
        RunInteraction(() =>
        {
            if (_manager.ActiveDrag is { } reference && e.Data.GetDataPresent(ItemDragFormat, autoConvert: false))
            {
                _manager.MoveItem(reference.Group, Group, reference.Item, target?.Item, after);
                e.Effects = DragDropEffects.Move;
            }
            else if (e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths)
            {
                _manager.AddPaths(Group, paths, target?.Item, after);
                e.Effects = DragDropEffects.Copy;
            }
        });
    }

    private void EndDropPreview()
    {
        _dragOver = false;
        ClearInsertionMarker();
    }

    private static Border? TileAt(DependencyObject? source)
    {
        while (source is Visual)
        {
            if (source is Border { Name: "Tile", DataContext: GroupItemViewModel } tile)
                return tile;

            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    private void ShowInsertionMarker(Border? tile, bool after)
    {
        if (ReferenceEquals(_marker?.AdornedElement, tile) && _marker?.After == after)
            return;

        ClearInsertionMarker();
        if (tile != null && AdornerLayer.GetAdornerLayer(tile) is { } layer)
        {
            _marker = new InsertionMarker(tile, after);
            layer.Add(_marker);
        }
    }

    private void ClearInsertionMarker()
    {
        if (_marker == null)
            return;

        AdornerLayer.GetAdornerLayer(_marker.AdornedElement)?.Remove(_marker);
        _marker = null;
    }

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        if (_viewModel.IsPortal)
        {
            AddCommand(menu, "新建文件夹", CreateFolder);
            AddCommand(menu, "更改映射目录…", ChangeMapping);
        }
        else
        {
            AddCommand(menu, "添加文件…", () =>
            {
                var dialog = new OpenFileDialog { Multiselect = true, DereferenceLinks = false };
                if (dialog.ShowDialog() == true)
                    _manager.AddPaths(Group, dialog.FileNames, null);
            });
            AddCommand(menu, "添加文件夹…", () =>
            {
                var folder = DesktopGroupDialogs.ChooseFolder();
                if (folder != null)
                    _manager.AddPaths(Group, new[] { folder }, null);
            });
        }

        ShowMenu(menu, (FrameworkElement)sender);
    }

    private void GroupMenu_Click(object sender, RoutedEventArgs e) => ShowGroupMenu((FrameworkElement)sender);

    private void Window_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        ShowGroupMenu(this, atPointer: true);
        e.Handled = true;
    }

    private void ShowGroupMenu(FrameworkElement anchor, bool atPointer = false)
    {
        // 贴近参考图结构：查看/排序方式两个子菜单承载全部视图与排序开关；
        // 全局操作（新建分组/重置位置等）留在桌面空白处右键与托盘菜单。
        var menu = new ContextMenu();
        AddCommand(menu, "搜索组内项", ShowSearch);
        menu.Items.Add(new Separator());
        var view = new MenuItem { Header = "查看" };
        AddViewChoice(view, "大图标", ViewMode.LargeIcons);
        AddViewChoice(view, "中等图标", ViewMode.MediumIcons);
        AddViewChoice(view, "小图标", ViewMode.SmallIcons);
        AddViewChoice(view, "列表", ViewMode.List);
        view.Items.Add(new Separator());
        var blur = new MenuItem
        {
            Header = "毛玻璃特效", IsCheckable = true, IsChecked = Group.Appearance.EnableBlur
        };
        blur.Click += (_, _) => RunInteraction(ToggleBlur);
        view.Items.Add(blur);
        menu.Items.Add(view);

        var sort = new MenuItem { Header = "排序方式" };
        AddSortChoice(sort, "名称", SortMode.Name);
        AddSortChoice(sort, "大小", SortMode.Size);
        AddSortChoice(sort, "文件类型", SortMode.FileType);
        AddSortChoice(sort, "修改日期", SortMode.ModifiedDate);
        sort.Items.Add(new Separator());
        AddGroupByChoice(sort, "按时间分组", GroupByMode.Time);
        AddGroupByChoice(sort, "按文件类型分组", GroupByMode.FileType);
        if (!_viewModel.IsPortal)
        {
            sort.Items.Add(new Separator());
            AddSortChoice(sort, "自由排序", SortMode.Manual);
        }
        menu.Items.Add(sort);

        if (_viewModel.IsPortal)
        {
            AddCommand(menu, "刷新", RefreshItems);
            AddCommand(menu, "打开所在文件夹", () => OpenPath(Group.MappedFolderPath!));
            AddCommand(menu, "新建文件夹", CreateFolder);
            AddCommand(menu, "更改映射目录…", ChangeMapping);
        }
        else
        {
            AddCommand(menu, "添加文件…", () =>
            {
                var dialog = new OpenFileDialog { Multiselect = true, DereferenceLinks = false };
                if (dialog.ShowDialog() == true)
                    _manager.AddPaths(Group, dialog.FileNames, null);
            });
            AddCommand(menu, "添加文件夹…", () =>
            {
                var folder = DesktopGroupDialogs.ChooseFolder();
                if (folder != null)
                    _manager.AddPaths(Group, new[] { folder }, null);
            });
        }

        menu.Items.Add(new Separator());
        AddCommand(menu, "重命名分组", BeginTitleEdit);
        var appearance = new MenuItem { Header = "外观风格" };
        AddGlassStyleChoice(appearance, "柔灰玻璃", GlassStyle.Soft);
        AddGlassStyleChoice(appearance, "深色玻璃", GlassStyle.Dark);
        AddGlassStyleChoice(appearance, "浅色玻璃", GlassStyle.Light);
        appearance.Items.Add(new Separator());
        AddDensityChoice(appearance, "通透", GlassDensity.Translucent);
        AddDensityChoice(appearance, "适中", GlassDensity.Balanced);
        AddDensityChoice(appearance, "柔和", GlassDensity.Soft);
        menu.Items.Add(appearance);
        menu.Items.Add(new Separator());
        AddCommand(menu, "删除此分组…", () =>
        {
            var count = Group.Items.Count(item => item.IsStowedFromDesktop);
            var details = count > 0
                ? $"该分组包含 {count} 个从桌面收纳的项目，删除分组前会自动将它们还原回桌面。"
                : "磁盘上的文件与文件夹会保留。";
            var answer = MessageBox.Show($"删除分组「{Group.Title}」？\n\n{details}",
                "删除桌面分组", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer == MessageBoxResult.Yes)
                _manager.DeleteGroup(Group);
        });
        ShowMenu(menu, anchor, atPointer);
    }

    /// <summary>切换毛玻璃特效：AllowsTransparency 需在建窗前决定，经 Manager 原位重建窗口。</summary>
    private void ToggleBlur()
    {
        Group.Appearance.EnableBlur = !Group.Appearance.EnableBlur;
        SyncBoundsToConfig();
        _manager.SaveNow();
        _manager.RecreateGroup(Group);
    }

    private void AddViewChoice(MenuItem menu, string title, ViewMode mode)
    {
        var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = Group.ViewMode == mode };
        item.Click += (_, _) => RunInteraction(() =>
        {
            Group.ViewMode = mode;
            UpdateViewMode();
            _manager.SaveNow();
        });
        menu.Items.Add(item);
    }

    private void AddGroupByChoice(MenuItem menu, string title, GroupByMode mode)
    {
        var item = new MenuItem
        {
            Header = title, IsCheckable = true, IsChecked = Group.GroupByMode == mode
        };
        item.Click += (_, _) => RunInteraction(() =>
        {
            Group.GroupByMode = Group.GroupByMode == mode ? GroupByMode.None : mode;
            _viewModel.ApplyPresentation();
            _manager.SaveNow();
        });
        menu.Items.Add(item);
    }

    private void AddSortChoice(MenuItem menu, string title, SortMode mode)
    {
        var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = Group.SortMode == mode };
        item.Click += (_, _) => RunInteraction(() =>
        {
            Group.SortMode = mode;
            _viewModel.ApplyPresentation();
            _manager.SaveNow();
        });
        menu.Items.Add(item);
    }

    private void AddGlassStyleChoice(MenuItem menu, string title, GlassStyle style)
    {
        var item = new MenuItem { Header = title, IsCheckable = true, IsChecked = Group.Appearance.GlassStyle == style };
        item.Click += (_, _) => RunInteraction(() =>
        {
            Group.Appearance.GlassStyle = style;
            UpdateTheme();
            _manager.SaveNow();
        });
        menu.Items.Add(item);
    }

    private void AddDensityChoice(MenuItem menu, string title, GlassDensity density)
    {
        var item = new MenuItem
        {
            Header = title, IsCheckable = true, IsChecked = Group.Appearance.GlassDensity == density
        };
        item.Click += (_, _) => RunInteraction(() =>
        {
            Group.Appearance.GlassDensity = density;
            UpdateTheme();
            _manager.SaveNow();
        });
        menu.Items.Add(item);
    }

    private void UpdateViewMode()
    {
        var template = Group.ViewMode switch
        {
            ViewMode.LargeIcons => "DesktopGroupLargeIcons",
            ViewMode.MediumIcons => "DesktopGroupMediumIcons",
            ViewMode.SmallIcons => "DesktopGroupSmallIcons",
            _ => "DesktopGroupList",
        };
        Resources["DesktopGroupItemTemplate"] = FindResource(template);
        SetColumns();
    }

    private MenuItem AddCommand(ContextMenu menu, string title, Action action)
    {
        var command = new MenuItem { Header = title };
        command.Click += (_, _) => RunInteraction(action);
        menu.Items.Add(command);
        return command;
    }

    private void ShowMenu(ContextMenu menu, FrameworkElement anchor, bool atPointer = false)
    {
        _menu = menu;
        menu.PlacementTarget = anchor;
        menu.Placement = atPointer ? PlacementMode.MousePoint : PlacementMode.Bottom;
        menu.Closed += (_, _) =>
        {
            _menu = null;
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ContextIdle,
                new Action(RestoreDesktopZOrder));
        };
        menu.IsOpen = true;
    }

    private void RunInteraction(Action action)
    {
        _interactionCount++;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            FailureLog.Write(nameof(DesktopGroupWindow), ex);
            ShowError(ex.Message);
        }
        finally
        {
            _interactionCount--;
        }
    }

    private void ChangeMapping_Click(object sender, RoutedEventArgs e) => RunInteraction(ChangeMapping);

    private void ChangeMapping()
    {
        var path = DesktopGroupDialogs.ChooseFolder();
        if (path == null)
            return;

        Group.MappedFolderPath = path;
        _manager.SaveNow();
        MappingChanged();
    }

    private void CreateFolder()
    {
        var root = Group.MappedFolderPath;
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException("映射目录不可用，请重新选择目录。");

        var name = DesktopGroupDialogs.AskName("新建文件夹", "新建文件夹");
        if (name == null)
            return;

        if (name is "." or ".." || name.EndsWith(".") || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("请输入有效的文件夹名称。");

        var target = Path.Combine(root, name);
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException("该目录中已有同名文件或文件夹。");

        Directory.CreateDirectory(target);
        RefreshItems();
    }

    private void Overflow_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && Group.MappedFolderPath != null)
            OpenPath(Group.MappedFolderPath);
    }

    private async void OpenPath(string path)
    {
        try
        {
            await _manager.OpenOrSwitch(path);
        }
        catch (Exception ex)
        {
            FailureLog.Write(nameof(OpenPath), ex);
            if (!Dispatcher.HasShutdownStarted)
                _ = Dispatcher.BeginInvoke(new Action(() => ShowError($"无法打开。{ex.Message}")));
        }
    }

    private static void OpenContainingFolder(string path)
    {
        if (!Directory.Exists(path) && !File.Exists(path))
            throw new FileNotFoundException($"路径不可用。{path}");

        var root = Path.GetPathRoot(path);
        var normalized = path.TrimEnd('\\', '/');
        var isRoot = string.Equals(root?.TrimEnd('\\', '/'), normalized, StringComparison.OrdinalIgnoreCase);
        var info = isRoot ? new ProcessStartInfo(path)
            : new ProcessStartInfo("explorer.exe", $"/select,\"{normalized}\"");
        info.UseShellExecute = true;
        using var process = Process.Start(info);
    }

    private sealed class InsertionMarker : Adorner
    {
        public InsertionMarker(UIElement element, bool after) : base(element)
        {
            After = after;
            IsHitTestVisible = false;
        }

        public bool After { get; }

        protected override void OnRender(DrawingContext drawingContext)
        {
            var brush = SystemColors.HighlightBrush;
            var x = After ? AdornedElement.RenderSize.Width : 0;
            drawingContext.DrawLine(new Pen(brush, 2), new Point(x, 1),
                new Point(x, Math.Max(1, AdornedElement.RenderSize.Height - 1)));
        }
    }
}
