using Microsoft.UI.Xaml.Controls;

namespace EasyCopier.Features.Shell.Contracts;

/// <summary>
/// Provides extension methods for WinUI <see cref="GridView"/> controls used in library tab views.
/// </summary>
public static class LibraryViewExtensions
{
    /// <summary>
    /// Gets the selected <see cref="GameEntry"/> items from the <see cref="ListViewBase"/>.
    /// </summary>
    public static IEnumerable<GameEntry> GetSelectedEntries(this ListViewBase? listView)
        => listView?.SelectedItems?.OfType<GameEntry>() ?? [];

    /// <summary>
    /// Clears all selected items on a multi-select <see cref="ListViewBase"/>.
    /// </summary>
    public static void ClearMultiSelection(this ListViewBase? listView)
    {
        if (listView?.SelectedItems?.Count > 0)
        {
            listView.SelectedItems.Clear();
        }
    }

    /// <summary>
    /// Clears the single selected item on a single-select <see cref="ListViewBase"/>.
    /// </summary>
    public static void ClearSingleSelection(this ListViewBase? listView)
    {
        listView?.SelectedItem = null;
    }

    /// <summary>
    /// Selects all items on a multi-select <see cref="ListViewBase"/>.
    /// </summary>
    public static void SelectAllItems(this ListViewBase? listView)
    {
        if (listView is { SelectionMode: ListViewSelectionMode.Multiple or ListViewSelectionMode.Extended })
        {
            listView.SelectAll();
        }
    }

    /// <summary>
    /// Copies active item selection from <paramref name="source"/> to <paramref name="target"/>
    /// when toggling between grid and list views.
    /// </summary>
    public static void SyncSelectionTo(this ListViewBase? source, ListViewBase? target, bool isMultiSelect)
    {
        if (source is null || target is null)
        {
            return;
        }

        if (isMultiSelect)
        {
            target.ClearMultiSelection();
            foreach (GameEntry entry in source.GetSelectedEntries())
            {
                target.SelectedItems.Add(entry);
            }
        }
        else
        {
            target.SelectedItem = source.SelectedItem;
        }
    }

    /// <summary>
    /// Switches a <see cref="GridView"/> item template between standard and compact library card densities.
    /// </summary>
    public static void ApplyCompactCardTemplate(this GridView? gridView, bool isCompact)
    {
        if (gridView is null || Microsoft.UI.Xaml.Application.Current?.Resources is null)
        {
            return;
        }

        string templateKey = isCompact ? "LibraryCompactItemTemplate" : "LibraryItemTemplate";
        if (Microsoft.UI.Xaml.Application.Current.Resources.TryGetValue(templateKey, out object? resource) &&
            resource is Microsoft.UI.Xaml.DataTemplate template)
        {
            gridView.ItemTemplate = template;
        }
    }
}

