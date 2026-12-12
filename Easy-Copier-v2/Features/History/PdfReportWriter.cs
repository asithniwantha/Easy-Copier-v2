using System.Globalization;
using System.Text;
using EasyCopier.Features.History.Models;
using EasyCopier.Shared.UI.Helpers;

namespace EasyCopier.Features.History;

/// <summary>
/// Writes tabular PDF 1.4 transfer history reports using built-in Type1 fonts (<c>Helvetica</c> / <c>Helvetica-Bold</c>)
/// with zero third-party dependencies.
/// </summary>
internal static class PdfReportWriter
{
    private const double PageWidth = 792.0; // US Letter Landscape
    private const double PageHeight = 612.0;
    private const double MarginLeft = 36.0;
    private const double ContentWidth = PageWidth - (MarginLeft * 2);
    private const double RowHeight = 16.0;
    private const int RowsFirstPage = 27;
    private const int RowsSubsequentPage = 31;

    /// <summary>
    /// Writes a formatted PDF 1.4 report for <paramref name="records"/> to <paramref name="filePath"/>.
    /// </summary>
    public static void Write(
        string filePath,
        IReadOnlyList<CopyHistoryRecord> records,
        string? reportTitle,
        bool enablePricing = true,
        string currencySymbol = "Rs.")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(records);

        string title = string.IsNullOrWhiteSpace(reportTitle) ? "Easy-Copier Transfer History Report" : reportTitle.Trim();
        List<List<CopyHistoryRecord>> pages = PaginateRecords(records);

        using FileStream stream = new(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        WritePdfDocument(stream, title, records, pages, enablePricing, currencySymbol);
    }

    private static List<List<CopyHistoryRecord>> PaginateRecords(IReadOnlyList<CopyHistoryRecord> records)
    {
        List<List<CopyHistoryRecord>> pages = [];
        if (records.Count == 0)
        {
            pages.Add([]);
            return pages;
        }

        int index = 0;
        while (index < records.Count)
        {
            int capacity = pages.Count == 0 ? RowsFirstPage : RowsSubsequentPage;
            int count = Math.Min(capacity, records.Count - index);
            List<CopyHistoryRecord> slice = new(count);
            for (int i = 0; i < count; i++)
            {
                slice.Add(records[index + i]);
            }

            pages.Add(slice);
            index += count;
        }

        return pages;
    }

    private static void WritePdfDocument(
        Stream stream,
        string title,
        IReadOnlyList<CopyHistoryRecord> allRecords,
        List<List<CopyHistoryRecord>> pages,
        bool enablePricing,
        string currencySymbol)
    {
        // Object numbering:
        // 1: Catalog
        // 2: Pages
        // 3: Helvetica font
        // 4: Helvetica-Bold font
        // For page i (0..N-1):
        //   5 + i*2: Page object
        //   6 + i*2: Page content stream object
        int totalObjects = 4 + (pages.Count * 2);
        long[] offsets = new long[totalObjects + 1];

        WriteAscii(stream, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

        WriteObject(stream, offsets, 1, "<< /Type /Catalog /Pages 2 0 R >>");

        StringBuilder kids = new();
        for (int i = 0; i < pages.Count; i++)
        {
            _ = kids.Append(CultureInfo.InvariantCulture, $"{5 + (i * 2)} 0 R ");
        }

        WriteObject(stream, offsets, 2, $"<< /Type /Pages /Kids [ {kids}] /Count {pages.Count} >>");
        WriteObject(stream, offsets, 3, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        WriteObject(stream, offsets, 4, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>");

        string generatedText = $"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
        int successCount = allRecords.Count(r => r.IsSuccess);
        long totalBytes = allRecords.Sum(r => r.BytesTransferred);
        long totalAmount = allRecords.Sum(r => (long)r.Amount);
        string baseSummary = string.Create(
            CultureInfo.InvariantCulture,
            $"Transfers: {allRecords.Count}   |   Succeeded: {successCount}   |   Volume: {FormattingHelpers.FormatBytes(totalBytes)}");
        string summaryLine = enablePricing
            ? string.Create(CultureInfo.InvariantCulture, $"{baseSummary}   |   Total: {FormatCurrencyAmount(totalAmount, currencySymbol)}")
            : baseSummary;

        for (int pageIdx = 0; pageIdx < pages.Count; pageIdx++)
        {
            int pageObjId = 5 + (pageIdx * 2);
            int contentObjId = pageObjId + 1;

            string contentStream = BuildPageContentStream(
                title,
                generatedText,
                summaryLine,
                pages[pageIdx],
                pageIdx + 1,
                pages.Count,
                enablePricing,
                currencySymbol);
            byte[] contentBytes = Encoding.Latin1.GetBytes(contentStream);

            WriteObject(
                stream,
                offsets,
                pageObjId,
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PageWidth.ToString(CultureInfo.InvariantCulture)} {PageHeight.ToString(CultureInfo.InvariantCulture)}] " +
                $"/Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> /Contents {contentObjId} 0 R >>");

            WriteStreamObject(stream, offsets, contentObjId, contentBytes);
        }

        long xrefOffset = stream.Position;
        WriteAscii(stream, string.Create(CultureInfo.InvariantCulture, $"xref\n0 {totalObjects + 1}\n0000000000 65535 f \n"));
        for (int id = 1; id <= totalObjects; id++)
        {
            WriteAscii(stream, string.Create(CultureInfo.InvariantCulture, $"{offsets[id]:D10} 00000 n \n"));
        }

        WriteAscii(
            stream,
            string.Create(CultureInfo.InvariantCulture, $"trailer\n<< /Size {totalObjects + 1} /Root 1 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n"));
    }

    private static string BuildPageContentStream(
        string title,
        string generatedText,
        string summaryLine,
        List<CopyHistoryRecord> pageRows,
        int pageNumber,
        int totalPages,
        bool enablePricing,
        string currencySymbol)
    {
        StringBuilder sb = new(4096);
        double y = PageHeight - 40.0;

        if (pageNumber == 1)
        {
            AppendText(sb, "/F2", 16, MarginLeft, y, title);
            AppendText(sb, "/F1", 9, PageWidth - MarginLeft - 140, y + 2, generatedText);
            y -= 22.0;

            _ = sb.AppendLine("0.94 0.96 0.99 rg");
            AppendRect(sb, MarginLeft, y - 6, ContentWidth, 20, fill: true);
            _ = sb.AppendLine("0 0 0 rg");
            AppendText(sb, "/F2", 10, MarginLeft + 8, y, summaryLine);
            y -= 28.0;
        }
        else
        {
            AppendText(sb, "/F2", 12, MarginLeft, y, $"{title} (cont.)");
            y -= 22.0;
        }

        // Table Header Bar
        _ = sb.AppendLine("0.18 0.24 0.34 rg");
        AppendRect(sb, MarginLeft, y - 5, ContentWidth, 18, fill: true);
        _ = sb.AppendLine("1 1 1 rg");

        if (enablePricing)
        {
            double[] colX =
            [
                MarginLeft + 6,        // Timestamp (108)
                MarginLeft + 114,      // Item Name (250)
                MarginLeft + 366,      // Drive (72)
                MarginLeft + 440,      // Size (70)
                MarginLeft + 512,      // Amount (68)
                MarginLeft + 582,      // Duration (62)
                MarginLeft + 646       // Status (74)
            ];

            AppendText(sb, "/F2", 9, colX[0], y, "TIMESTAMP");
            AppendText(sb, "/F2", 9, colX[1], y, "ITEM");
            AppendText(sb, "/F2", 9, colX[2], y, "DRIVE");
            AppendText(sb, "/F2", 9, colX[3], y, "SIZE");
            AppendText(sb, "/F2", 9, colX[4], y, "AMOUNT");
            AppendText(sb, "/F2", 9, colX[5], y, "DURATION");
            AppendText(sb, "/F2", 9, colX[6], y, "STATUS");
            _ = sb.AppendLine("0 0 0 rg");
            y -= 20.0;

            if (pageRows.Count == 0)
            {
                AppendText(sb, "/F1", 10, MarginLeft + 8, y, "No transfer records match the current filter.");
            }
            else
            {
                for (int r = 0; r < pageRows.Count; r++)
                {
                    CopyHistoryRecord record = pageRows[r];
                    if (r % 2 == 1)
                    {
                        _ = sb.AppendLine("0.97 0.97 0.98 rg");
                        AppendRect(sb, MarginLeft, y - 4, ContentWidth, RowHeight, fill: true);
                        _ = sb.AppendLine("0 0 0 rg");
                    }

                    string drive = string.IsNullOrWhiteSpace(record.TargetDriveLabel)
                        ? record.TargetDriveLetter
                        : $"{record.TargetDriveLetter} {record.TargetDriveLabel}";

                    AppendText(sb, "/F1", 8.5, colX[0], y, Truncate(record.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), 18));
                    AppendText(sb, "/F1", 8.5, colX[1], y, Truncate(record.GameName, 44));
                    AppendText(sb, "/F1", 8.5, colX[2], y, Truncate(drive, 12));
                    AppendText(sb, "/F1", 8.5, colX[3], y, Truncate(record.FormattedSize, 12));
                    AppendText(sb, "/F1", 8.5, colX[4], y, Truncate(FormatCurrencyAmount(record.Amount, currencySymbol), 14));
                    AppendText(sb, "/F1", 8.5, colX[5], y, Truncate(record.FormattedDuration, 10));
                    AppendText(sb, "/F1", 8.5, colX[6], y, Truncate(record.DisplayStatusText, 12));

                    y -= RowHeight;
                }
            }
        }
        else
        {
            double[] colX =
            [
                MarginLeft + 6,        // Timestamp (108)
                MarginLeft + 114,      // Item Name (318)
                MarginLeft + 434,      // Drive (72)
                MarginLeft + 508,      // Size (72)
                MarginLeft + 582,      // Duration (62)
                MarginLeft + 646       // Status (74)
            ];

            AppendText(sb, "/F2", 9, colX[0], y, "TIMESTAMP");
            AppendText(sb, "/F2", 9, colX[1], y, "ITEM");
            AppendText(sb, "/F2", 9, colX[2], y, "DRIVE");
            AppendText(sb, "/F2", 9, colX[3], y, "SIZE");
            AppendText(sb, "/F2", 9, colX[4], y, "DURATION");
            AppendText(sb, "/F2", 9, colX[5], y, "STATUS");
            _ = sb.AppendLine("0 0 0 rg");
            y -= 20.0;

            if (pageRows.Count == 0)
            {
                AppendText(sb, "/F1", 10, MarginLeft + 8, y, "No transfer records match the current filter.");
            }
            else
            {
                for (int r = 0; r < pageRows.Count; r++)
                {
                    CopyHistoryRecord record = pageRows[r];
                    if (r % 2 == 1)
                    {
                        _ = sb.AppendLine("0.97 0.97 0.98 rg");
                        AppendRect(sb, MarginLeft, y - 4, ContentWidth, RowHeight, fill: true);
                        _ = sb.AppendLine("0 0 0 rg");
                    }

                    string drive = string.IsNullOrWhiteSpace(record.TargetDriveLabel)
                        ? record.TargetDriveLetter
                        : $"{record.TargetDriveLetter} {record.TargetDriveLabel}";

                    AppendText(sb, "/F1", 8.5, colX[0], y, Truncate(record.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), 18));
                    AppendText(sb, "/F1", 8.5, colX[1], y, Truncate(record.GameName, 56));
                    AppendText(sb, "/F1", 8.5, colX[2], y, Truncate(drive, 12));
                    AppendText(sb, "/F1", 8.5, colX[3], y, Truncate(record.FormattedSize, 12));
                    AppendText(sb, "/F1", 8.5, colX[4], y, Truncate(record.FormattedDuration, 10));
                    AppendText(sb, "/F1", 8.5, colX[5], y, Truncate(record.DisplayStatusText, 12));

                    y -= RowHeight;
                }
            }
        }

        // Footer
        _ = sb.AppendLine("0.5 0.5 0.5 rg");
        AppendText(
            sb,
            "/F1",
            8.5,
            MarginLeft,
            22.0,
            string.Create(CultureInfo.InvariantCulture, $"Page {pageNumber} of {totalPages}"));

        return sb.ToString();
    }

    private static string FormatCurrencyAmount(long amount, string currencySymbol)
    {
        string symbol = string.IsNullOrWhiteSpace(currencySymbol) ? "Rs." : currencySymbol.Trim();
        bool compactSymbol = symbol.Length == 1 && !char.IsLetter(symbol[0]);
        return compactSymbol
            ? string.Create(CultureInfo.InvariantCulture, $"{symbol}{amount:N0}")
            : string.Create(CultureInfo.InvariantCulture, $"{symbol} {amount:N0}");
    }

    private static void AppendRect(StringBuilder sb, double x, double y, double width, double height, bool fill)
    {
        _ = sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "{0:0.##} {1:0.##} {2:0.##} {3:0.##} re {4}\n",
            x,
            y,
            width,
            height,
            fill ? "f" : "S");
    }

    private static void AppendText(StringBuilder sb, string fontAlias, double fontSize, double x, double y, string text)
    {
        _ = sb.AppendFormat(
            CultureInfo.InvariantCulture,
            "BT {0} {1:0.#} Tf {2:0.##} {3:0.##} Td ({4}) Tj ET\n",
            fontAlias,
            fontSize,
            x,
            y,
            EscapePdfLiteral(text));
    }

    private static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value.Length <= maxChars ? value : string.Concat(value.AsSpan(0, Math.Max(0, maxChars - 3)), "...");
    }

    private static string EscapePdfLiteral(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        StringBuilder sb = new(text.Length);
        foreach (char c in text)
        {
            if (c < 32 || c > 126)
            {
                _ = c is >= '\u00A0' and <= '\u00FF' ? sb.Append(c) : sb.Append('?');
                continue;
            }

            if (c is '(' or ')' or '\\')
            {
                _ = sb.Append('\\');
            }

            _ = sb.Append(c);
        }

        return sb.ToString();
    }

    private static void WriteObject(Stream stream, long[] offsets, int objectId, string body)
    {
        offsets[objectId] = stream.Position;
        WriteAscii(stream, string.Create(CultureInfo.InvariantCulture, $"{objectId} 0 obj\n{body}\nendobj\n"));
    }

    private static void WriteStreamObject(Stream stream, long[] offsets, int objectId, byte[] content)
    {
        offsets[objectId] = stream.Position;
        WriteAscii(stream, string.Create(CultureInfo.InvariantCulture, $"{objectId} 0 obj\n<< /Length {content.Length} >>\nstream\n"));
        stream.Write(content, 0, content.Length);
        WriteAscii(stream, "\nendstream\nendobj\n");
    }

    private static void WriteAscii(Stream stream, string text)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(text);
        stream.Write(bytes, 0, bytes.Length);
    }
}

