using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

public partial class DesktopGroupWindow
{
    private GroupItemViewModel? _pressedItem;
    private Point _pressPoint;
    private InsertionMarker? _marker;
    // DragEnter 一次求值缓存：DragOver 高频回调期间不再做跨进程 GetDataPresent/QueryGetData。
    private bool _dragAccepted;
    private bool _dragHasReference;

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
        else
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

        var item = _pressedItem;
        _pressedItem = null;
        _titleClickTimer.Stop();
        RunInteraction(() => DragItem(item));
    }

    private void DragItem(GroupItemViewModel item)
    {
        var drag = _manager.CreateItemDrag(Group, item.Item, item.Path);
        if (drag == null)
            return;

        var released = false;
        var collision = false;
        void QueryDrop(object sender, QueryContinueDragEventArgs e)
        {
            if (e.EscapePressed || (e.KeyStates & DragDropKeyStates.LeftMouseButton) != 0)
                return;

            // The desktop Shell target owns icon placement. Stop a known name conflict
            // before handing the file to that target, including directory merge cases.
            collision = drag.Data.ContainsFileDropList() && _surface?.IsUnderCursor() == true
                && _manager.DesktopNameIsOccupied(drag.Path);
            if (collision)
            {
                e.Action = DragAction.Cancel;
                e.Handled = true;
            }

            released = !collision;
        }

        _manager.ActiveDrag = drag;
        DragDrop.AddPreviewQueryContinueDragHandler(Tiles, QueryDrop);
        try
        {
            var result = DragDrop.DoDragDrop(Tiles, drag.Data, drag.Effects);
            // Explorer may complete an optimized move itself without reporting Move.
            if (released || result != DragDropEffects.None)
                _manager.ReconcileItemDrag(drag);
            if (collision)
                ShowError("桌面已有同名项目，原项目已保留。");
        }
        finally
        {
            DragDrop.RemovePreviewQueryContinueDragHandler(Tiles, QueryDrop);
            _manager.ActiveDrag = null;
            EndDropPreview();
        }
    }

    private void Window_DragEnter(object sender, DragEventArgs e)
    {
        // 跨进程 GetDataPresent 只在进入窗口时做一次，DragOver 期间只读缓存。
        var drag = InternalDrag(e);
        _dragHasReference = drag?.Group.GroupType == GroupType.CustomGroup;
        _dragAccepted = _dragHasReference || (drag == null
            && e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false));
        e.Handled = true;
        if (!_dragAccepted)
        {
            e.Effects = DragDropEffects.None;
            return;
        }

        if (!_viewModel.IsPortal)
            SetCollapsed(false);

        ApplyDragFeedback(e);
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        _dragOver = true;
        e.Handled = true;
        if (!_dragAccepted)
        {
            ClearInsertionMarker();
            e.Effects = DragDropEffects.None;
            return;
        }

        ApplyDragFeedback(e);
    }

    private void ApplyDragFeedback(DragEventArgs e)
    {
        if (_viewModel.IsPortal)
        {
            e.Effects = DragDropEffects.None;
            if (Notice.Visibility != Visibility.Visible)
                ShowError("请在资源管理器中向映射目录添加文件。");
            return;
        }

        e.Effects = _dragHasReference ? InternalEffect(e.AllowedEffects) : DragDropEffects.Copy;
        var tile = TileAt(e.OriginalSource as DependencyObject);
        ShowInsertionMarker(tile, tile != null && e.GetPosition(tile).X >= tile.ActualWidth / 2);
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
        if (InternalDrag(e) is { } drag)
        {
            if (drag.Group.GroupType != GroupType.CustomGroup)
                return;

            drag.HandledInternally = true;
            _manager.MoveItem(drag.Group, Group, drag.Item, target?.Item, after);
            e.Effects = InternalEffect(e.AllowedEffects);
            return;
        }

        // 外部拖入：必须在回调返回前拷出路径（OLE 数据对象随回调结束失效）。
        // 收纳移动延后到后台优先级执行，让 explorer.exe 的拖放循环立即结束、光标即刻释放。
        if (e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] paths || paths.Length == 0)
            return;

        e.Effects = DragDropEffects.Copy;
        var group = Group;
        // 返回 Copy 表示源文件由本程序处理（异步 Stow 移动），explorer 不会删除源；
        // 窗口在延后执行前关闭则放弃本次收纳，文件原样留在桌面，不丢数据。
        // Normal 高于 Render/Input：Drop 回调一返回就执行收纳，让桌面图标尽快消失。
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
        {
            if (_closed)
                return;

            RunInteraction(() => _manager.AddPaths(group, paths, target?.Item, after));
        }));
    }

    private DesktopGroupItemDrag? InternalDrag(DragEventArgs e) =>
        e.Data.GetDataPresent(DesktopGroupItemDrag.PrivateFormat, autoConvert: false)
            ? _manager.ActiveDrag : null;

    private static DragDropEffects InternalEffect(DragDropEffects allowed) =>
        (allowed & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.Copy;

    private void EndDropPreview()
    {
        _dragOver = false;
        _dragAccepted = false;
        _dragHasReference = false;
        ClearInsertionMarker();
    }

    private void ShowInsertionMarker(Border? tile, bool after)
    {
        Rect? line = null;
        if (tile != null && Tiles.IsAncestorOf(tile))
        {
            // 插入线坐标换算到宿主（Tiles）坐标系，Adorner 只挂在 Tiles 上一次，
            // 后续变更仅更新线位并 InvalidateVisual，不再 remove+add 触发布局失效。
            var bounds = tile.TransformToAncestor(Tiles).TransformBounds(new Rect(tile.RenderSize));
            line = new Rect(bounds.X + (after ? bounds.Width : 0), bounds.Y, 0, bounds.Height);
        }

        if (_marker == null)
        {
            if (line == null)
                return;

            var layer = AdornerLayer.GetAdornerLayer(Tiles);
            if (layer == null)
                return;

            _marker = new InsertionMarker(Tiles);
            layer.Add(_marker);
        }

        if (_marker.SetLine(line))
            _marker.InvalidateVisual();
    }

    private void ClearInsertionMarker()
    {
        if (_marker == null)
            return;

        AdornerLayer.GetAdornerLayer(_marker.AdornedElement)?.Remove(_marker);
        _marker = null;
    }

    private sealed class InsertionMarker : Adorner
    {
        private Rect _line = Rect.Empty;

        public InsertionMarker(UIElement element) : base(element)
        {
            IsHitTestVisible = false;
        }

        /// <summary>更新插入线位置；返回是否有变化，调用方据此决定是否重绘。</summary>
        public bool SetLine(Rect? line)
        {
            var next = line ?? Rect.Empty;
            if (next == _line)
                return false;

            _line = next;
            return true;
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            if (_line.IsEmpty || _line.Height <= 0)
                return;

            var top = _line.Y + 1;
            var bottom = Math.Max(top, _line.Y + _line.Height - 1);
            drawingContext.DrawLine(new Pen(SystemColors.HighlightBrush, 2),
                new Point(_line.X, top), new Point(_line.X, bottom));
        }
    }
}
