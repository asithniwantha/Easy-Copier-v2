using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using EasyCopier.Features.History.Models;

namespace EasyCopier.Features.History;

/// <summary>
/// Writes OpenXML (.xlsx) spreadsheet packages using pure BCL <see cref="ZipArchive"/> and <see cref="XmlWriter"/>.
/// </summary>
internal static class XlsxReportWriter
{
    private const string SpreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string PackageRelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string OfficeDocumentRelNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private static readonly string[] BaseHeaders =
    [
        "Id",
        "Timestamp",
        "GameName",
        "TargetDriveLetter",
        "TargetDriveLabel",
        "BytesTransferred",
        "IsSuccess",
        "Amount",
        "SourcePath",
        "DestinationPath",
        "ErrorLog",
        "DurationMs",
        "StatusText"
    ];

    private static readonly string[] FullHeaders =
    [
        "Id",
        "Timestamp",
        "GameName",
        "TargetDriveLetter",
        "TargetDriveLabel",
        "BytesTransferred",
        "IsSuccess",
        "Amount",
        "SourcePath",
        "DestinationPath",
        "ErrorLog",
        "SubFilesJson",
        "DurationMs",
        "StatusText"
    ];

    /// <summary>
    /// Writes the supplied <paramref name="records"/> to an XLSX file at <paramref name="filePath"/>.
    /// </summary>
    public static void Write(string filePath, IReadOnlyList<CopyHistoryRecord> records, bool includeSubFiles)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(records);

        using FileStream stream = new(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);

        WriteXmlEntry(archive, "[Content_Types].xml", WriteContentTypes);
        WriteXmlEntry(archive, "_rels/.rels", WriteRootRelationships);
        WriteXmlEntry(archive, "xl/workbook.xml", WriteWorkbook);
        WriteXmlEntry(archive, "xl/_rels/workbook.xml.rels", WriteWorkbookRelationships);
        WriteXmlEntry(archive, "xl/styles.xml", WriteStyles);
        WriteXmlEntry(archive, "xl/worksheets/sheet1.xml", writer => WriteWorksheet(writer, records, includeSubFiles));
    }

    private static void WriteXmlEntry(ZipArchive archive, string entryPath, Action<XmlWriter> writeAction)
    {
        ZipArchiveEntry entry = archive.CreateEntry(entryPath, CompressionLevel.Optimal);
        using Stream entryStream = entry.Open();
        XmlWriterSettings settings = new()
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = false
        };
        using XmlWriter writer = XmlWriter.Create(entryStream, settings);
        writeAction(writer);
        writer.Flush();
    }

    private static void WriteContentTypes(XmlWriter writer)
    {
        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("Types", "http://schemas.openxmlformats.org/package/2006/content-types");
        WriteDefaultType(writer, "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteDefaultType(writer, "xml", "application/xml");
        WriteOverrideType(writer, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        WriteOverrideType(writer, "/xl/worksheets/sheet1.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
        WriteOverrideType(writer, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteDefaultType(XmlWriter writer, string extension, string contentType)
    {
        writer.WriteStartElement("Default");
        writer.WriteAttributeString("Extension", extension);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteOverrideType(XmlWriter writer, string partName, string contentType)
    {
        writer.WriteStartElement("Override");
        writer.WriteAttributeString("PartName", partName);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteRootRelationships(XmlWriter writer)
    {
        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("Relationships", PackageRelationshipsNamespace);
        writer.WriteStartElement("Relationship");
        writer.WriteAttributeString("Id", "rId1");
        writer.WriteAttributeString("Type", $"{OfficeDocumentRelNamespace}/officeDocument");
        writer.WriteAttributeString("Target", "xl/workbook.xml");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbook(XmlWriter writer)
    {
        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("workbook", SpreadsheetNamespace);
        writer.WriteAttributeString("xmlns", "r", null, OfficeDocumentRelNamespace);
        writer.WriteStartElement("sheets");
        writer.WriteStartElement("sheet");
        writer.WriteAttributeString("name", "Transfer History");
        writer.WriteAttributeString("sheetId", "1");
        writer.WriteAttributeString("r", "id", OfficeDocumentRelNamespace, "rId1");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbookRelationships(XmlWriter writer)
    {
        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("Relationships", PackageRelationshipsNamespace);

        writer.WriteStartElement("Relationship");
        writer.WriteAttributeString("Id", "rId1");
        writer.WriteAttributeString("Type", $"{OfficeDocumentRelNamespace}/worksheet");
        writer.WriteAttributeString("Target", "worksheets/sheet1.xml");
        writer.WriteEndElement();

        writer.WriteStartElement("Relationship");
        writer.WriteAttributeString("Id", "rId2");
        writer.WriteAttributeString("Type", $"{OfficeDocumentRelNamespace}/styles");
        writer.WriteAttributeString("Target", "styles.xml");
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteStyles(XmlWriter writer)
    {
        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("styleSheet", SpreadsheetNamespace);

        writer.WriteStartElement("fonts");
        writer.WriteAttributeString("count", "2");
        writer.WriteStartElement("font");
        writer.WriteStartElement("sz");
        writer.WriteAttributeString("val", "11");
        writer.WriteEndElement();
        writer.WriteStartElement("name");
        writer.WriteAttributeString("val", "Calibri");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("font");
        writer.WriteStartElement("b");
        writer.WriteEndElement();
        writer.WriteStartElement("sz");
        writer.WriteAttributeString("val", "11");
        writer.WriteEndElement();
        writer.WriteStartElement("name");
        writer.WriteAttributeString("val", "Calibri");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("fills");
        writer.WriteAttributeString("count", "2");
        writer.WriteStartElement("fill");
        writer.WriteStartElement("patternFill");
        writer.WriteAttributeString("patternType", "none");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteStartElement("fill");
        writer.WriteStartElement("patternFill");
        writer.WriteAttributeString("patternType", "gray125");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("borders");
        writer.WriteAttributeString("count", "1");
        writer.WriteStartElement("border");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("cellXfs");
        writer.WriteAttributeString("count", "2");
        writer.WriteStartElement("xf");
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", "0");
        writer.WriteAttributeString("fillId", "0");
        writer.WriteAttributeString("borderId", "0");
        writer.WriteEndElement();

        writer.WriteStartElement("xf");
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", "1");
        writer.WriteAttributeString("fillId", "0");
        writer.WriteAttributeString("borderId", "0");
        writer.WriteAttributeString("applyFont", "1");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorksheet(XmlWriter writer, IReadOnlyList<CopyHistoryRecord> records, bool includeSubFiles)
    {
        writer.WriteStartDocument(standalone: true);
        writer.WriteStartElement("worksheet", SpreadsheetNamespace);
        writer.WriteStartElement("sheetData");

        string[] headers = includeSubFiles ? FullHeaders : BaseHeaders;
        int rowIndex = 1;
        writer.WriteStartElement("row");
        writer.WriteAttributeString("r", rowIndex.ToString(CultureInfo.InvariantCulture));
        for (int c = 0; c < headers.Length; c++)
        {
            WriteStringCell(writer, c + 1, rowIndex, headers[c], styleIndex: 1, guardFormula: false);
        }

        writer.WriteEndElement();

        long totalBytes = 0;
        long totalAmount = 0;

        foreach (CopyHistoryRecord record in records)
        {
            rowIndex++;
            totalBytes += record.BytesTransferred;
            totalAmount += record.Amount;

            writer.WriteStartElement("row");
            writer.WriteAttributeString("r", rowIndex.ToString(CultureInfo.InvariantCulture));

            int col = 1;
            WriteNumericCell(writer, col++, rowIndex, record.Id);
            WriteStringCell(writer, col++, rowIndex, record.Timestamp.ToString("O", CultureInfo.InvariantCulture), styleIndex: 0, guardFormula: false);
            WriteStringCell(writer, col++, rowIndex, record.GameName, styleIndex: 0, guardFormula: true);
            WriteStringCell(writer, col++, rowIndex, record.TargetDriveLetter, styleIndex: 0, guardFormula: true);
            WriteStringCell(writer, col++, rowIndex, record.TargetDriveLabel, styleIndex: 0, guardFormula: true);
            WriteNumericCell(writer, col++, rowIndex, record.BytesTransferred);
            WriteStringCell(writer, col++, rowIndex, record.IsSuccess.ToString(), styleIndex: 0, guardFormula: false);
            WriteNumericCell(writer, col++, rowIndex, record.Amount);
            WriteStringCell(writer, col++, rowIndex, record.SourcePath, styleIndex: 0, guardFormula: true);
            WriteStringCell(writer, col++, rowIndex, record.DestinationPath, styleIndex: 0, guardFormula: true);
            WriteStringCell(writer, col++, rowIndex, record.ErrorLog, styleIndex: 0, guardFormula: true);

            if (includeSubFiles)
            {
                WriteStringCell(writer, col++, rowIndex, record.SubFilesJson, styleIndex: 0, guardFormula: true);
            }

            WriteNumericCell(writer, col++, rowIndex, record.DurationMs);
            WriteStringCell(writer, col, rowIndex, record.DisplayStatusText, styleIndex: 0, guardFormula: true);

            writer.WriteEndElement();
        }

        rowIndex++;
        writer.WriteStartElement("row");
        writer.WriteAttributeString("r", rowIndex.ToString(CultureInfo.InvariantCulture));
        WriteStringCell(writer, 2, rowIndex, $"Total ({records.Count} item(s))", styleIndex: 1, guardFormula: false);
        WriteNumericCell(writer, 6, rowIndex, totalBytes, styleIndex: 1);
        WriteNumericCell(writer, 8, rowIndex, totalAmount, styleIndex: 1);
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteNumericCell(XmlWriter writer, int columnIndex, int rowIndex, long value, int styleIndex = 0)
    {
        writer.WriteStartElement("c");
        writer.WriteAttributeString("r", $"{GetColumnName(columnIndex)}{rowIndex}");
        writer.WriteAttributeString("t", "n");
        if (styleIndex != 0)
        {
            writer.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
        }

        writer.WriteElementString("v", value.ToString(CultureInfo.InvariantCulture));
        writer.WriteEndElement();
    }

    private static void WriteStringCell(
        XmlWriter writer,
        int columnIndex,
        int rowIndex,
        string? rawValue,
        int styleIndex,
        bool guardFormula)
    {
        string sanitized = SanitizeXmlText(rawValue);
        if (guardFormula && sanitized.Length > 0 && sanitized[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            sanitized = "'" + sanitized;
        }

        writer.WriteStartElement("c");
        writer.WriteAttributeString("r", $"{GetColumnName(columnIndex)}{rowIndex}");
        writer.WriteAttributeString("t", "inlineStr");
        if (styleIndex != 0)
        {
            writer.WriteAttributeString("s", styleIndex.ToString(CultureInfo.InvariantCulture));
        }

        writer.WriteStartElement("is");
        writer.WriteStartElement("t");
        if (sanitized.Length > 0 && (char.IsWhiteSpace(sanitized[0]) || char.IsWhiteSpace(sanitized[^1])))
        {
            writer.WriteAttributeString("xml", "space", "http://www.w3.org/XML/1998/namespace", "preserve");
        }

        writer.WriteString(sanitized);
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static string SanitizeXmlText(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        StringBuilder? sb = null;
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            if (XmlConvert.IsXmlChar(c))
            {
                _ = sb?.Append(c);
            }
            else if (sb is null)
            {
                sb = new StringBuilder(value.Length);
                _ = sb.Append(value, 0, i);
            }
        }

        return sb is null ? value : sb.ToString();
    }

    private static string GetColumnName(int oneBasedColumn)
    {
        int col = oneBasedColumn;
        StringBuilder name = new(3);
        while (col > 0)
        {
            int modulo = (col - 1) % 26;
            _ = name.Insert(0, (char)('A' + modulo));
            col = (col - modulo) / 26;
        }

        return name.ToString();
    }
}
