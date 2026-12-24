using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

public partial class DesktopGroupWindow
{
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

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        _dragOver = true;
        var drag = InternalDrag(e);
        var hasReference = drag?.Group.GroupType == GroupType.CustomGroup;
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop, autoConvert: false);
        if (!hasReference && (drag != null || !hasFiles))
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
            e.Effects = hasReference ? InternalEffect(e.AllowedEffects) : DragDropEffects.Copy;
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
            if (InternalDrag(e) is { } drag)
            {
                if (drag.Group.GroupType != GroupType.CustomGroup)
                    return;

                drag.HandledInternally = true;
                _manager.MoveItem(drag.Group, Group, drag.Item, target?.Item, after);
                e.Effects = InternalEffect(e.AllowedEffects);
            }
            else if (e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is string[] paths)
            {
                _manager.AddPaths(Group, paths, target?.Item, after);
                e.Effects = DragDropEffects.Copy;
            }
        });
    }

    private DesktopGroupItemDrag? InternalDrag(DragEventArgs e) =>
        e.Data.GetDataPresent(DesktopGroupItemDrag.PrivateFormat, autoConvert: false)
            ? _manager.ActiveDrag : null;

    private static DragDropEffects InternalEffect(DragDropEffects allowed) =>
        (allowed & DragDropEffects.Move) != 0 ? DragDropEffects.Move : DragDropEffects.Copy;

    private void EndDropPreview()
    {
        _dragOver = false;
        ClearInsertionMarker();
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
