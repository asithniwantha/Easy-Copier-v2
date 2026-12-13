namespace EasyCopier.Features.Library.Models;

/// <summary>
/// Filters library items by how recently their folder was added or modified.
/// </summary>
public enum RecentlyAddedFilter
{
    All = 0,
    Last7Days = 7,
    Last30Days = 30
}

