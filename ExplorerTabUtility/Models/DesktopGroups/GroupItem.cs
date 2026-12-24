using System;
using System.Text.Json.Serialization;

namespace ExplorerTabUtility.Models.DesktopGroups;

internal sealed class GroupItem
{
    public Guid ItemId { get; set; } = Guid.NewGuid();
    public string TargetPath { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public int SortOrder { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsStowedFromDesktop { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalDesktopPath { get; set; }
}
