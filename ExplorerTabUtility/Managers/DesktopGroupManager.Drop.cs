using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Threading;
using ExplorerTabUtility.Helpers;
using ExplorerTabUtility.Models.DesktopGroups;
using ExplorerTabUtility.UI.Views.Desktop;

namespace ExplorerTabUtility.Managers;

internal sealed partial class DesktopGroupManager
{
    private readonly List<DesktopGroupItemDrag> _pendingItemDrags = new();
    private DispatcherTimer? _dragRecheckTimer;

    internal DesktopGroupItemDrag? ActiveDrag { get; set; }

    internal DesktopGroupItemDrag? CreateItemDrag(DesktopGroupModel group, GroupItem item, string path)
    {
        var isCustom = group.GroupType == GroupType.CustomGroup;
        if (isCustom && (!group.Items.Contains(item) || !DesktopStowage.SamePath(item.TargetPath, path)))
            return null;

        var hasFile = File.Exists(path) || Directory.Exists(path);
        if (!hasFile && !isCustom)
            return null;

        var offerMove = hasFile && isCustom && item.IsStowedFromDesktop && _stowage.IsManagedItem(path);
        return new DesktopGroupItemDrag(group, item, path, hasFile, offerMove);
    }

    internal bool DesktopNameIsOccupied(string path)
    {
        try { return _stowage.DesktopNameIsOccupied(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write(nameof(DesktopNameIsOccupied), ex);
            return true;
        }
    }

    internal void ReconcileItemDrag(DesktopGroupItemDrag drag)
    {
        if (_disposed || drag.HandledInternally || !drag.CanMoveFile || TryFinishItemDrag(drag))
            return;

        _pendingItemDrags.Add(drag);
        if (_dragRecheckTimer == null)
        {
            _dragRecheckTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _dragRecheckTimer.Tick += (_, _) => FinishPendingItemDrags();
        }

        _dragRecheckTimer.Stop();
        _dragRecheckTimer.Start();
    }

    private void FinishPendingItemDrags()
    {
        _dragRecheckTimer?.Stop();
        foreach (var drag in _pendingItemDrags)
            TryFinishItemDrag(drag);

        _pendingItemDrags.Clear();
    }

    private bool TryFinishItemDrag(DesktopGroupItemDrag drag)
    {
        try
        {
            return _stowage.ForgetMovedItem(drag.Group, drag.Item, drag.Path, () =>
            {
                QueueSave();
                UpdateOrder(drag.Group);
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FailureLog.Write(nameof(TryFinishItemDrag), ex);
            return true;
        }
    }
}
