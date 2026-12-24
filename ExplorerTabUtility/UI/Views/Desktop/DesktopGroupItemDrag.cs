using System;
using System.IO;
using System.Windows;
using ExplorerTabUtility.Models.DesktopGroups;

namespace ExplorerTabUtility.UI.Views.Desktop;

internal sealed class DesktopGroupItemDrag
{
    internal const string PrivateFormat = "ExplorerTabUtility.DesktopGroupItem";
    private const string PreferredDropEffect = "Preferred DropEffect";

    public DesktopGroupItemDrag(DesktopGroupModel group, GroupItem item, string path,
        bool hasFile, bool offerMove)
    {
        Group = group;
        Item = item;
        Path = path;
        Data = new DataObject(PrivateFormat, "1");
        CanMoveFile = hasFile && offerMove;
        Effects = hasFile ? DragDropEffects.Copy | DragDropEffects.Link : DragDropEffects.Move;

        if (hasFile)
            Data.SetData(DataFormats.FileDrop, new[] { path }, autoConvert: false);
        if (CanMoveFile)
        {
            Effects |= DragDropEffects.Move;
            // The Shell clipboard format contains a little-endian DWORD.
            Data.SetData(PreferredDropEffect,
                new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Move), writable: false),
                autoConvert: false);
        }
    }

    public DesktopGroupModel Group { get; }
    public GroupItem Item { get; }
    public string Path { get; }
    public DataObject Data { get; }
    public DragDropEffects Effects { get; }
    public bool CanMoveFile { get; }
    public bool HandledInternally { get; set; }
}
