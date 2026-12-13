using System.Globalization;
using System.Text;

namespace EasyCopier.Shared.UI.Helpers;

/// <summary>
/// Formats customer order receipts and catalog price lists for WhatsApp/clipboard sharing.
/// </summary>
public static class CustomerReceiptFormatter
{
    /// <summary>
    /// Formats an itemized customer receipt for selected or queued items.
    /// </summary>
    public static string FormatReceipt(
        IEnumerable<(string Name, long SizeBytes, int Price)> items,
        string? destinationLabel = null,
        DateTimeOffset? timestamp = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var list = items.ToList();
        var sb = new StringBuilder();
        sb.AppendLine("=== Easy Copier Receipt ===");

        if (!string.IsNullOrWhiteSpace(destinationLabel))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Drive: {destinationLabel}");
        }

        if (timestamp.HasValue)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Date: {timestamp.Value.LocalDateTime:yyyy-MM-dd HH:mm}");
        }

        sb.AppendLine();

        long totalBytes = 0;
        long totalPrice = 0;

        for (int i = 0; i < list.Count; i++)
        {
            var (name, sizeBytes, price) = list[i];
            long safeSize = Math.Max(0, sizeBytes);
            int safePrice = Math.Max(0, price);
            totalBytes += safeSize;
            totalPrice += safePrice;

            sb.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {name} ({FormatSize(safeSize)}) - Rs. {safePrice:N0}");
        }

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Items: {list.Count}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Total Size: {FormatSize(totalBytes)}");
        sb.Append(CultureInfo.InvariantCulture, $"Total Price: Rs. {totalPrice:N0}");
        return sb.ToString();
    }

    /// <summary>
    /// Formats a shareable customer catalog price list.
    /// </summary>
    public static string FormatCatalogList(
        IEnumerable<(string Name, long SizeBytes, int Price)> items,
        string? title = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        var list = items.ToList();
        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(title) ? "=== Easy Copier Catalog ===" : $"=== {title} ===");
        sb.AppendLine();

        foreach (var (name, sizeBytes, price) in list)
        {
            long safeSize = Math.Max(0, sizeBytes);
            int safePrice = Math.Max(0, price);
            sb.AppendLine(CultureInfo.InvariantCulture, $"- {name} | {FormatSize(safeSize)} | Rs. {safePrice:N0}");
        }

        sb.AppendLine();
        sb.Append(CultureInfo.InvariantCulture, $"Total Titles: {list.Count}");
        return sb.ToString();
    }

    private static string FormatSize(long bytes)
    {
        const double OneKb = 1024.0;
        const double OneMb = OneKb * 1024.0;
        const double OneGb = OneMb * 1024.0;
        const double OneTb = OneGb * 1024.0;

        if (bytes >= OneTb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / OneTb:0.##} TB");
        }

        if (bytes >= OneGb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / OneGb:0.##} GB");
        }

        if (bytes >= OneMb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / OneMb:0.#} MB");
        }

        if (bytes >= OneKb)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / OneKb:0.#} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
    }
}

