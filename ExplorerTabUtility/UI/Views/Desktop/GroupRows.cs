using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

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

internal static class GroupRows
{
    internal static void ApplyChanges(ObservableCollection<object> current, List<object> next)
    {
        var common = System.Math.Min(current.Count, next.Count);
        var start = 0;
        while (start < common && Matches(current[start], next[start]))
            start++;

        var suffix = 0;
        while (suffix < common - start
            && Matches(current[current.Count - suffix - 1], next[next.Count - suffix - 1]))
            suffix++;

        var oldEnd = current.Count - suffix;
        var newEnd = next.Count - suffix;
        for (var index = start; index < System.Math.Min(oldEnd, newEnd); index++)
        {
            if (!Matches(current[index], next[index]))
                current[index] = next[index];
        }

        for (var index = oldEnd; index < newEnd; index++)
            current.Insert(index, next[index]);
        for (var index = oldEnd - 1; index >= newEnd; index--)
            current.RemoveAt(index);
    }

    private static bool Matches(object left, object right) => (left, right) switch
    {
        (GroupItemsRow a, GroupItemsRow b) => a.Items.SequenceEqual(b.Items),
        (GroupHeaderRow a, GroupHeaderRow b) => a.Title == b.Title,
        _ => false
    };
}
