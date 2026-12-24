using System;

namespace ExplorerTabUtility.UI.Views.Desktop;

/// <summary>分组内容的一行：若干平铺项（列数由窗口按宽度自适应）。</summary>
internal sealed class GroupItemsRow
{
    public GroupItemsRow(GroupItemViewModel[] items) => Items = items;

    public GroupItemViewModel[] Items { get; }
}

/// <summary>横向分组头。</summary>
internal sealed class GroupHeaderRow
{
    public GroupHeaderRow(string title) => Title = title;

    public string Title { get; }
}
