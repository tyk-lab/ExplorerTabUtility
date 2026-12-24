using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace ExplorerTabUtility.Models.DesktopGroups;

internal sealed class DesktopGroupConfig
{
    public int Version { get; set; } = 2;
    public bool HideNativeDesktopIcons { get; set; }
    public List<DesktopGroupModel> Groups { get; set; } = new();
}

internal sealed class DesktopGroupModel
{
    private GroupByMode? _groupByMode;

    public Guid GroupId { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public GroupType GroupType { get; set; }
    public string? MappedFolderPath { get; set; }
    public List<GroupItem> Items { get; set; } = new();
    // 旧版二档视图（列表/图标），仅用于 v1 配置迁移读取；运行时以 ViewMode 为准。
    public LayoutMode LayoutMode { get; set; } = LayoutMode.Tile;
    // 新建分组默认列表视图（参考图风格）；可经「查看」菜单切换。
    public ViewMode ViewMode { get; set; } = ViewMode.List;
    public SortMode SortMode { get; set; } = SortMode.Name;
    public GroupByMode GroupByMode
    {
        get => _groupByMode ?? GroupByMode.None;
        set => _groupByMode = value;
    }

    // 仅反序列化旧配置，显式指定的新模式优先，与 JSON 字段顺序无关。
    [JsonPropertyName("GroupByTime")]
    public bool LegacyGroupByTime
    {
        set
        {
            if (value)
                _groupByMode ??= GroupByMode.Time;
        }
    }
    public DesktopBounds Bounds { get; set; } = new(96, 96, 360, 280);
    public DesktopMonitor Monitor { get; set; } = new();
    public bool IsPinned { get; set; } = true;
    public bool IsCollapsed { get; set; }
    public int ExpandedHeight { get; set; } = 280;
    public int SortOrder { get; set; }
    public GroupAppearance Appearance { get; set; } = new();
}

internal sealed class DesktopBounds
{
    public DesktopBounds(int x, int y, int width, int height)
    {
        X = x;
        Y = y;
        Width = width;
        Height = height;
    }

    public int X { get; }
    public int Y { get; }
    public int Width { get; }
    public int Height { get; }
}

internal sealed class DesktopMonitor
{
    public string DeviceId { get; set; } = string.Empty;
    public int Dpi { get; set; } = 96;
    public DesktopBounds? WorkArea { get; set; }
}

internal sealed class GroupAppearance
{
    public const double DefaultBackgroundOpacity = 0.30;
    public double BackgroundOpacity { get; set; } = DefaultBackgroundOpacity;
    public GlassStyle GlassStyle { get; set; } = GlassStyle.Soft;
    public GlassDensity GlassDensity { get; set; } = GlassDensity.Balanced;
    // 毛玻璃特效：默认关闭（纯半透明玻璃片）；开启后经 DWM 亚克力模糊并重建窗口。
    public bool EnableBlur { get; set; }
    public string? AccentColor { get; set; }
    public bool ShowFileExtension { get; set; }
    public GroupFilter Filter { get; set; } = new();
}

internal sealed class GroupFilter
{
    public bool HideHidden { get; set; } = true;
    public bool HideSystem { get; set; } = true;
    public string? Pattern { get; set; }
}
