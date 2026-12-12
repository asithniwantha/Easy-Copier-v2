using System.Globalization;
using System.Security;
using System.Text;
using EasyCopier.Features.History.Models;
using EasyCopier.Shared.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.History;

/// <summary>
/// Provides reporting and CSV export services for operation records.
/// </summary>
public class ReportService(ILogger<ReportService> logger, ISettingsService? settingsService = null) : IReportService
{
    private readonly ILogger<ReportService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    private readonly ISettingsService? _settingsService = settingsService;

    /// <inheritdoc />
    public async Task<bool> ExportHistoryToCsvAsync(
        string filePath,
        IEnumerable<CopyHistoryRecord> records,
        bool includeSubFiles = false)
    {
        ArgumentNullException.ThrowIfNull(records);
        try
        {
            await using StreamWriter writer = new(filePath, false, Encoding.UTF8);
            string header = includeSubFiles
                ? "Id,Timestamp,GameName,TargetDriveLetter,TargetDriveLabel,BytesTransferred,IsSuccess,Amount,SourcePath,DestinationPath,ErrorLog,SubFilesJson,DurationMs,StatusText"
                : "Id,Timestamp,GameName,TargetDriveLetter,TargetDriveLabel,BytesTransferred,IsSuccess,Amount,SourcePath,DestinationPath,ErrorLog,DurationMs,StatusText";
            await writer.WriteLineAsync(header).ConfigureAwait(false);

            foreach (CopyHistoryRecord record in records)
            {
                string id = record.Id.ToString(CultureInfo.InvariantCulture);
                string timestamp = record.Timestamp.ToString("O", CultureInfo.InvariantCulture);
                string gameName = EscapeCsv(record.GameName);
                string targetDriveLetter = EscapeCsv(record.TargetDriveLetter);
                string targetDriveLabel = EscapeCsv(record.TargetDriveLabel);
                string bytesTransferred = record.BytesTransferred.ToString(CultureInfo.InvariantCulture);
                string isSuccess = record.IsSuccess.ToString();
                string amount = record.Amount.ToString(CultureInfo.InvariantCulture);
                string sourcePath = EscapeCsv(record.SourcePath);
                string destinationPath = EscapeCsv(record.DestinationPath);
                string errorLog = EscapeCsv(record.ErrorLog);
                string durationMs = record.DurationMs.ToString(CultureInfo.InvariantCulture);
                string statusText = EscapeCsv(record.DisplayStatusText);

                string line = includeSubFiles
                    ? $"{id},{timestamp},{gameName},{targetDriveLetter},{targetDriveLabel},{bytesTransferred},{isSuccess},{amount},{sourcePath},{destinationPath},{errorLog},{EscapeCsv(record.SubFilesJson)},{durationMs},{statusText}"
                    : $"{id},{timestamp},{gameName},{targetDriveLetter},{targetDriveLabel},{bytesTransferred},{isSuccess},{amount},{sourcePath},{destinationPath},{errorLog},{durationMs},{statusText}";

                await writer.WriteLineAsync(line).ConfigureAwait(false);
            }

            _logger.LogInformation("Successfully exported history to {FilePath}", filePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Failed to export history to CSV at {FilePath}", filePath);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExportHistoryToXlsxAsync(
        string filePath,
        IEnumerable<CopyHistoryRecord> records,
        bool includeSubFiles = false)
    {
        ArgumentNullException.ThrowIfNull(records);
        try
        {
            List<CopyHistoryRecord> snapshot = [.. records];
            await Task.Run(() => XlsxReportWriter.Write(filePath, snapshot, includeSubFiles)).ConfigureAwait(false);
            _logger.LogInformation("Successfully exported history to XLSX at {FilePath}", filePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException or InvalidOperationException)
        {
            _logger.LogError(ex, "Failed to export history to XLSX at {FilePath}", filePath);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExportHistoryToPdfAsync(
        string filePath,
        IEnumerable<CopyHistoryRecord> records,
        string? reportTitle = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        try
        {
            List<CopyHistoryRecord> snapshot = [.. records];
            AppSettings settings = _settingsService?.LoadSettingsSync() ?? new AppSettings();
            await Task.Run(() => PdfReportWriter.Write(
                filePath,
                snapshot,
                reportTitle,
                settings.EnablePricing,
                settings.CurrencySymbol)).ConfigureAwait(false);
            _logger.LogInformation("Successfully exported history to PDF at {FilePath}", filePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
        {
            _logger.LogError(ex, "Failed to export history to PDF at {FilePath}", filePath);
            return false;
        }
    }

    private static string EscapeCsv(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        // Guard spreadsheet apps against CSV formula injection (OWASP: leading =, +, -, @, tab, CR).
        string safe = value[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            ? "'" + value
            : value;

        return safe.Contains(',', StringComparison.Ordinal)
            || safe.Contains('"', StringComparison.Ordinal)
            || safe.Contains('\r', StringComparison.Ordinal)
            || safe.Contains('\n', StringComparison.Ordinal)
            ? $"\"{safe.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : safe;
    }
}
