namespace ExplorerTabUtility.Models.DesktopGroups;

internal enum GroupType
{
    FolderPortal,
    CustomGroup
}

internal enum LayoutMode
{
    Tile,
    Grid
}

/// <summary>查看方式（列表 / 三档图标网格）。</summary>
internal enum ViewMode
{
    List,
    LargeIcons,
    MediumIcons,
    SmallIcons
}

/// <summary>排序方式；Manual 仅用于自定义分组的手动顺序。</summary>
internal enum SortMode
{
    Name,
    Size,
    FileType,
    ModifiedDate,
    Manual
}

internal enum GroupByMode
{
    None,
    Time,
    FileType
}

/// <summary>桌面分组的玻璃外观色调。</summary>
internal enum GlassStyle
{
    Soft,
    Dark,
    Light,
    Ultra
}

/// <summary>桌面分组的玻璃底色浓度（通透 / 适中 / 柔和）。</summary>
internal enum GlassDensity
{
    Translucent,
    Balanced,
    Soft
}
