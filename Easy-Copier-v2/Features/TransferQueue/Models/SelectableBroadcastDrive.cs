using CommunityToolkit.Mvvm.ComponentModel;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.TransferQueue.Models;

/// <summary>
/// Observable selectable wrapper for targeting multiple removable drives in a single broadcast enqueue.
/// </summary>
public sealed partial class SelectableBroadcastDrive : ObservableObject
{
    /// <summary>Gets the underlying removable drive descriptor.</summary>
    public RemovableDrive Drive { get; }

    /// <summary>Gets or sets whether this drive is included in the broadcast copy.</summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>Gets the concise display label for UI selection lists.</summary>
    public string DisplayLabel =>
        $"{Drive.DriveLetter} {Drive.DriveLabel} ({FormattingHelpers.FormatBytes(Drive.FreeBytes)} free)".Trim();

    /// <summary>
    /// Initializes a new instance of the <see cref="SelectableBroadcastDrive"/> class.
    /// </summary>
    public SelectableBroadcastDrive(RemovableDrive drive, bool isSelected = false)
    {
        Drive = drive ?? throw new ArgumentNullException(nameof(drive));
        IsSelected = isSelected;
    }
}

