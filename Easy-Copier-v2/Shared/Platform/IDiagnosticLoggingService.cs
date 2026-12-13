namespace EasyCopier.Shared.Platform;

/// <summary>
/// Provides runtime log verbosity control, shared-read log tailing, and diagnostic bundle export.
/// </summary>
public interface IDiagnosticLoggingService
{
    /// <summary>Gets or sets whether verbose debug-level logging is active at runtime.</summary>
    bool IsDebugLoggingEnabled { get; set; }

    /// <summary>Gets the directory path where rolling application logs are written.</summary>
    string LogsDirectoryPath { get; }

    /// <summary>Reads up to the last <paramref name="maxLines"/> from the latest log file.</summary>
    Task<string> ReadLogTailAsync(int maxLines = 120, CancellationToken cancellationToken = default);

    /// <summary>Packages recent logs and configuration snapshots into a ZIP archive at <paramref name="destinationZipPath"/>.</summary>
    Task ExportDiagnosticZipAsync(string destinationZipPath, CancellationToken cancellationToken = default);
}

