using System.IO.Compression;
using System.Security;
using System.Text;
using Serilog.Core;
using Serilog.Events;

namespace EasyCopier.Shared.Platform;

/// <summary>
/// Manages Serilog runtime log levels, non-blocking log tail reading, and diagnostic ZIP bundle export.
/// </summary>
public sealed class DiagnosticLoggingService : IDiagnosticLoggingService
{
    private readonly LoggingLevelSwitch _levelSwitch;
    private readonly string _settingsFilePath;

    /// <inheritdoc />
    public string LogsDirectoryPath { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DiagnosticLoggingService"/> class.
    /// </summary>
    public DiagnosticLoggingService(
        LoggingLevelSwitch levelSwitch,
        string? logsDirectoryPath = null,
        string? settingsFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(levelSwitch);
        _levelSwitch = levelSwitch;

        string appDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "EasyCopier");
        LogsDirectoryPath = string.IsNullOrWhiteSpace(logsDirectoryPath)
            ? Path.Combine(appDataFolder, "Logs")
            : logsDirectoryPath;
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? Path.Combine(appDataFolder, "settings.json")
            : settingsFilePath;
    }

    /// <inheritdoc />
    public bool IsDebugLoggingEnabled
    {
        get => _levelSwitch.MinimumLevel <= LogEventLevel.Debug;
        set => _levelSwitch.MinimumLevel = value ? LogEventLevel.Debug : LogEventLevel.Information;
    }

    /// <inheritdoc />
    public async Task<string> ReadLogTailAsync(int maxLines = 120, CancellationToken cancellationToken = default)
    {
        if (maxLines <= 0 || !Directory.Exists(LogsDirectoryPath))
        {
            return string.Empty;
        }

        string? latestLog = Directory.EnumerateFiles(LogsDirectoryPath, "*.txt", SearchOption.TopDirectoryOnly)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (string.IsNullOrEmpty(latestLog))
        {
            return string.Empty;
        }

        Queue<string> tail = new(maxLines + 1);
        await using FileStream stream = new(
            latestLog,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            useAsync: true);
        using StreamReader reader = new(stream, Encoding.UTF8);

        while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            if (tail.Count == maxLines)
            {
                _ = tail.Dequeue();
            }

            tail.Enqueue(line);
        }

        return string.Join(Environment.NewLine, tail);
    }

    /// <inheritdoc />
    public async Task ExportDiagnosticZipAsync(string destinationZipPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationZipPath);

        string? parent = Path.GetDirectoryName(destinationZipPath);
        if (!string.IsNullOrEmpty(parent))
        {
            _ = Directory.CreateDirectory(parent);
        }

        string tempZip = $"{destinationZipPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (FileStream zipStream = new(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (ZipArchive archive = new(zipStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                if (Directory.Exists(LogsDirectoryPath))
                {
                    IEnumerable<string> recentLogs = Directory
                        .EnumerateFiles(LogsDirectoryPath, "*.txt", SearchOption.TopDirectoryOnly)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .Take(5);

                    foreach (string logPath in recentLogs)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ZipArchiveEntry entry = archive.CreateEntry($"Logs/{Path.GetFileName(logPath)}", CompressionLevel.Optimal);
                        await using Stream entryStream = await entry.OpenAsync(cancellationToken).ConfigureAwait(false);
                        await using FileStream source = new(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
                        await source.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
                    }
                }

                if (File.Exists(_settingsFilePath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    ZipArchiveEntry settingsEntry = archive.CreateEntry("settings.json", CompressionLevel.Optimal);
                    await using Stream entryStream = await settingsEntry.OpenAsync(cancellationToken).ConfigureAwait(false);
                    await using FileStream settingsSource = new(_settingsFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
                    await settingsSource.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
                }
            }

            File.Move(tempZip, destinationZipPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempZip))
            {
                try
                {
                    File.Delete(tempZip);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // Best-effort cleanup of temp export file.
                }
            }
        }
    }
}

