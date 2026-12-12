using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Models;
using EasyCopier.Shared.UI.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Validates transfer requirements including cluster slack, Merge/Replace space deltas,
/// FAT32 4GB/path-length/file-count limits, invalid filename characters, source availability,
/// and existing destination paths.
/// </summary>
public sealed partial class DriveValidationService : IDriveValidationService
{
    private const int DefaultNtfsClusterSize = 4096;
    private const int Fat32MaxPathLength = 260;
    private const int MaxSegmentLength = 255;
    private const int MaxFat32DirectoryEntries = 65_534;

    private static readonly char[] ForbiddenFileNameChars = ['"', '*', '/', ':', '<', '>', '?', '\\', '|'];
    private static readonly HashSet<string> ReservedDosDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private readonly ILogger<DriveValidationService> _logger;
    private readonly Func<RemovableDrive, int> _clusterSizeResolver;
    private readonly Func<string, IReadOnlyList<(string RelativePath, long Length)>>? _fileEnumerator;
    private readonly Func<string, int?> _volumeClusterSizeProbe;
    private readonly ConcurrentDictionary<string, int> _clusterSizeCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Initializes a new instance of the <see cref="DriveValidationService"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public DriveValidationService(ILogger<DriveValidationService> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _volumeClusterSizeProbe = QueryNativeClusterSize;
        _clusterSizeResolver = ResolveClusterSize;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DriveValidationService"/> class with injectable resolvers (for tests).
    /// </summary>
    public DriveValidationService(
        ILogger<DriveValidationService> logger,
        Func<RemovableDrive, int>? clusterSizeResolver = null,
        Func<string, IReadOnlyList<(string RelativePath, long Length)>>? fileEnumerator = null,
        Func<string, int?>? volumeClusterSizeProbe = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _volumeClusterSizeProbe = volumeClusterSizeProbe ?? QueryNativeClusterSize;
        _clusterSizeResolver = clusterSizeResolver ?? ResolveClusterSize;
        _fileEnumerator = fileEnumerator;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<ValidationResult>> ValidateTransferAsync(
        IEnumerable<GameEntry> games,
        RemovableDrive targetDrive,
        string destinationBasePath)
    {
        ArgumentNullException.ThrowIfNull(games);
        ArgumentNullException.ThrowIfNull(targetDrive);

        return Task.Run<IReadOnlyList<ValidationResult>>(() => ValidateInternal(games, targetDrive, destinationBasePath));
    }

    private List<ValidationResult> ValidateInternal(
        IEnumerable<GameEntry> games,
        RemovableDrive targetDrive,
        string destinationBasePath)
    {
        List<ValidationResult> results = [];
        List<GameEntry> gamesList = [.. games];

        if (gamesList.Count == 0)
        {
            results.Add(new ValidationResult(false, ValidationSeverity.Error, "No games selected"));
            return results;
        }

        int clusterSize = Math.Max(512, _clusterSizeResolver(targetDrive));
        string effectiveDestBase = string.IsNullOrWhiteSpace(destinationBasePath)
            ? $"{targetDrive.DriveLetter}\\"
            : destinationBasePath;

        long totalRawBytes = 0;
        long totalReplacePeakAllocated = 0;
        long totalMergeAllocated = 0;
        List<string> fat32OversizedNames = [];

        foreach (GameEntry game in gamesList)
        {
            bool isSingleFile = File.Exists(game.FolderPath);
            bool isDirectory = Directory.Exists(game.FolderPath);

            if (!isSingleFile && !isDirectory)
            {
                _logger.LogWarning("Source path not accessible during transfer validation: {Path}", game.FolderPath);
                results.Add(new ValidationResult(
                    false,
                    ValidationSeverity.Error,
                    $"Source not accessible: {game.Name}"));
                continue;
            }

            IReadOnlyList<(string RelativePath, long Length)> sourceFiles = EnumerateSourceFiles(game.FolderPath, isSingleFile);
            (long rawBytes, long allocatedBytes, bool hasActualOversized) = ComputeSourceSizeMetrics(sourceFiles, game.TotalBytes, clusterSize);
            totalRawBytes += rawBytes;

            if (targetDrive.IsFat32 && (game.HasLargeFiles || hasActualOversized))
            {
                fat32OversizedNames.Add(game.Name);
            }

            string itemDestName = isSingleFile ? Path.GetFileName(game.FolderPath) : game.Name;
            string destPath = Path.Combine(effectiveDestBase, itemDestName);

            ValidatePathNamesAndLimits(game.Name, itemDestName, destPath, isSingleFile, sourceFiles, targetDrive, results);

            bool destExists = !string.IsNullOrWhiteSpace(destinationBasePath)
                && (Directory.Exists(destPath) || File.Exists(destPath));

            if (destExists)
            {
                (long mergeNeededAllocated, ValidationResult warning) = AnalyzeExistingDestination(
                    game.Name,
                    isSingleFile,
                    sourceFiles,
                    allocatedBytes,
                    destPath,
                    clusterSize);

                totalReplacePeakAllocated += allocatedBytes;
                totalMergeAllocated += mergeNeededAllocated;
                results.Add(warning);
            }
            else
            {
                totalReplacePeakAllocated += allocatedBytes;
                totalMergeAllocated += allocatedBytes;
            }
        }

        if (totalMergeAllocated > targetDrive.FreeBytes)
        {
            results.Add(new ValidationResult(
                false,
                ValidationSeverity.Error,
                $"Insufficient space: Need {FormattingHelpers.FormatBytes(totalMergeAllocated)} (including cluster slack on {targetDrive.FileSystem}), available {FormattingHelpers.FormatBytes(targetDrive.FreeBytes)}"));
        }
        else if (totalReplacePeakAllocated > targetDrive.FreeBytes)
        {
            results.Add(new ValidationResult(
                true,
                ValidationSeverity.Warning,
                $"Space is insufficient for Replace (needs {FormattingHelpers.FormatBytes(totalReplacePeakAllocated)} including cluster slack and temporary swap space; available {FormattingHelpers.FormatBytes(targetDrive.FreeBytes)}), but Merge fits (~{FormattingHelpers.FormatBytes(totalMergeAllocated)} needed)"));
        }

        if (targetDrive.IsFat32 && fat32OversizedNames.Count > 0)
        {
            results.Add(new ValidationResult(
                false,
                ValidationSeverity.Error,
                $"FAT32 drive cannot store files >4GB. {fat32OversizedNames.Count} game(s) affected: {string.Join(", ", fat32OversizedNames)}"));
        }

        if (results.All(r => r.Severity != ValidationSeverity.Error))
        {
            results.Insert(0, new ValidationResult(
                true,
                ValidationSeverity.Info,
                $"Ready to copy {gamesList.Count} game(s) ({FormattingHelpers.FormatBytes(totalRawBytes)}, ~{FormattingHelpers.FormatBytes(totalReplacePeakAllocated)} on disk with {clusterSize / 1024} KB clusters)"));
        }

        return results;
    }

    private IReadOnlyList<(string RelativePath, long Length)> EnumerateSourceFiles(string sourcePath, bool isSingleFile)
    {
        if (_fileEnumerator is not null)
        {
            return _fileEnumerator(sourcePath);
        }

        if (isSingleFile)
        {
            return ((string RelativePath, long Length)[])[(Path.GetFileName(sourcePath), new FileInfo(sourcePath).Length)];
        }

        List<(string RelativePath, long Length)> files = [];
        try
        {
            DirectoryInfo dir = new(sourcePath);
            foreach (FileInfo file in dir.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourcePath, file.FullName);
                files.Add((relative, file.Length));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            _logger.LogWarning(ex, "Error enumerating files for validation in {Path}", sourcePath);
        }

        return files;
    }

    private static (long RawBytes, long AllocatedBytes, bool HasActualOversized) ComputeSourceSizeMetrics(
        IReadOnlyList<(string RelativePath, long Length)> files,
        long fallbackTotalBytes,
        int clusterSize)
    {
        if (files.Count == 0 && fallbackTotalBytes > 0)
        {
            return (fallbackTotalBytes, AlignToCluster(fallbackTotalBytes, clusterSize), false);
        }

        long raw = 0;
        long allocated = 0;
        bool hasOversized = false;

        foreach ((_, long length) in files)
        {
            long safeLen = Math.Max(0, length);
            raw += safeLen;
            allocated += AlignToCluster(safeLen, clusterSize);
            if (safeLen >= RemovableDrive.Fat32MaxFileSize)
            {
                hasOversized = true;
            }
        }

        return (raw, allocated, hasOversized);
    }

    private (long MergeNeededAllocated, ValidationResult Warning) AnalyzeExistingDestination(
        string gameName,
        bool isSingleFile,
        IReadOnlyList<(string RelativePath, long Length)> sourceFiles,
        long sourceAllocatedBytes,
        string destPath,
        int clusterSize)
    {
        if (isSingleFile || File.Exists(destPath))
        {
            long existingAllocated = File.Exists(destPath)
                ? AlignToCluster(new FileInfo(destPath).Length, clusterSize)
                : 0;
            long netDelta = sourceAllocatedBytes - existingAllocated;
            string message = $"'{gameName}' already exists at destination ({FormattingHelpers.FormatBytes(existingAllocated)}): Merge/Skip adds 0 B; Replace needs {FormattingHelpers.FormatBytes(sourceAllocatedBytes)} temporary space (net {FormatSignedBytes(netDelta)})";
            return (0, new ValidationResult(true, ValidationSeverity.Warning, message));
        }

        Dictionary<string, long> existingDestFiles = new(StringComparer.OrdinalIgnoreCase);
        long existingAllocatedTotal = 0;

        try
        {
            DirectoryInfo destDir = new(destPath);
            foreach (FileInfo existing in destDir.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(destPath, existing.FullName);
                long alloc = AlignToCluster(existing.Length, clusterSize);
                existingDestFiles[rel] = alloc;
                existingAllocatedTotal += alloc;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            _logger.LogWarning(ex, "Error inspecting existing destination directory {Path}", destPath);
        }

        long mergeAdditionalAllocated = 0;
        int mergeNewCount = 0;
        int skippedExistingCount = 0;

        foreach ((string relPath, long length) in sourceFiles)
        {
            if (existingDestFiles.ContainsKey(relPath))
            {
                skippedExistingCount++;
            }
            else
            {
                mergeNewCount++;
                mergeAdditionalAllocated += AlignToCluster(length, clusterSize);
            }
        }

        if (sourceFiles.Count == 0 && existingDestFiles.Count == 0)
        {
            mergeAdditionalAllocated = sourceAllocatedBytes;
        }

        long netReplaceDelta = sourceAllocatedBytes - existingAllocatedTotal;
        string dirMessage =
            $"'{gameName}' already exists at destination ({existingDestFiles.Count} file(s), {FormattingHelpers.FormatBytes(existingAllocatedTotal)}): " +
            $"Merge adds ~{FormattingHelpers.FormatBytes(mergeAdditionalAllocated)} ({mergeNewCount} new, {skippedExistingCount} skipped); " +
            $"Replace needs {FormattingHelpers.FormatBytes(sourceAllocatedBytes)} temporary space (net {FormatSignedBytes(netReplaceDelta)})";

        return (mergeAdditionalAllocated, new ValidationResult(true, ValidationSeverity.Warning, dirMessage));
    }

    private static void ValidatePathNamesAndLimits(
        string displayName,
        string itemDestName,
        string destPath,
        bool isSingleFile,
        IReadOnlyList<(string RelativePath, long Length)> sourceFiles,
        RemovableDrive targetDrive,
        List<ValidationResult> results)
    {
        List<string> invalidExamples = [];
        int longPathCount = 0;
        string? firstLongPath = null;

        CheckSegments(itemDestName, invalidExamples);

        if (isSingleFile || sourceFiles.Count == 0)
        {
            if (destPath.Length >= Fat32MaxPathLength)
            {
                longPathCount++;
                firstLongPath = destPath;
            }
        }
        else
        {
            Dictionary<string, int> fat32DirEntries = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> trackedSubdirs = new(StringComparer.OrdinalIgnoreCase);

            foreach ((string relPath, _) in sourceFiles)
            {
                CheckSegments(relPath, invalidExamples);

                string fullDestPath = Path.Combine(destPath, relPath);
                if (fullDestPath.Length >= Fat32MaxPathLength)
                {
                    longPathCount++;
                    firstLongPath ??= fullDestPath;
                }

                if (targetDrive.IsFat32)
                {
                    AccumulateFat32DirectoryEntries(relPath, fat32DirEntries, trackedSubdirs);
                }
            }

            if (targetDrive.IsFat32)
            {
                foreach ((string dirKey, int entries) in fat32DirEntries)
                {
                    if (entries > MaxFat32DirectoryEntries)
                    {
                        string folderLabel = string.IsNullOrEmpty(dirKey) ? displayName : Path.Combine(displayName, dirKey);
                        results.Add(new ValidationResult(
                            false,
                            ValidationSeverity.Error,
                            $"FAT32 directory entry limit (65,534) exceeded in '{folderLabel}' ({entries:N0} entries required)"));
                        break;
                    }
                }
            }
        }

        if (invalidExamples.Count > 0)
        {
            results.Add(new ValidationResult(
                false,
                ValidationSeverity.Error,
                $"'{displayName}' contains invalid filename characters or reserved names ({string.Join(", ", invalidExamples.Take(3))})"));
        }

        if (longPathCount > 0)
        {
            if (targetDrive.IsFat32)
            {
                results.Add(new ValidationResult(
                    false,
                    ValidationSeverity.Error,
                    $"'{displayName}' has {longPathCount} path(s) meeting or exceeding the 260-character limit on FAT32 (e.g., '{firstLongPath}')"));
            }
            else
            {
                results.Add(new ValidationResult(
                    true,
                    ValidationSeverity.Warning,
                    $"'{displayName}' has {longPathCount} path(s) >= 260 characters, which may fail in Windows Shell operations"));
            }
        }
    }

    private static void AccumulateFat32DirectoryEntries(
        string relativePath,
        Dictionary<string, int> dirEntries,
        HashSet<string> trackedSubdirs)
    {
        string normalized = relativePath.Replace('/', '\\');
        string? parentDir = Path.GetDirectoryName(normalized);
        string parentKey = parentDir ?? string.Empty;
        string fileName = Path.GetFileName(normalized);

        int fileSlots = EstimateFat32EntrySlots(fileName);
        _ = dirEntries.TryGetValue(parentKey, out int currentCount);
        dirEntries[parentKey] = currentCount + fileSlots;

        string? walk = parentDir;
        while (!string.IsNullOrEmpty(walk))
        {
            if (!trackedSubdirs.Add(walk))
            {
                break;
            }

            string dirName = Path.GetFileName(walk);
            string grandParent = Path.GetDirectoryName(walk) ?? string.Empty;
            _ = dirEntries.TryGetValue(grandParent, out int grandCount);
            dirEntries[grandParent] = grandCount + EstimateFat32EntrySlots(dirName);
            walk = grandParent;
        }
    }

    private static int EstimateFat32EntrySlots(string entryName)
    {
        if (string.IsNullOrEmpty(entryName))
        {
            return 1;
        }

        // 1 SFN 8.3 entry + 1 LFN entry per 13 UTF-16 code units.
        return 1 + ((entryName.Length + 12) / 13);
    }

    private static void CheckSegments(string relativeOrName, List<string> invalidExamples)
    {
        string[] segments = relativeOrName.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in segments)
        {
            if (IsInvalidSegment(segment) && !invalidExamples.Contains(segment, StringComparer.OrdinalIgnoreCase))
            {
                invalidExamples.Add(segment);
                if (invalidExamples.Count >= 3)
                {
                    return;
                }
            }
        }
    }

    private static bool IsInvalidSegment(string segment)
    {
        if (segment.Length > MaxSegmentLength)
        {
            return true;
        }

        if (segment.Length > 0 && segment[^1] is '.' or ' ')
        {
            return true;
        }

        foreach (char c in segment)
        {
            if (c < 32 || Array.IndexOf(ForbiddenFileNameChars, c) >= 0)
            {
                return true;
            }
        }

        int dotIndex = segment.IndexOf('.', StringComparison.Ordinal);
        string baseName = dotIndex >= 0 ? segment[..dotIndex] : segment;
        return ReservedDosDeviceNames.Contains(baseName);
    }

    private int ResolveClusterSize(RemovableDrive drive)
    {
        string cacheKey = $"{drive.DriveLetter}|{drive.FileSystem}|{drive.TotalBytes}";
        return _clusterSizeCache.GetOrAdd(cacheKey, _ =>
        {
            if (!string.IsNullOrWhiteSpace(drive.DriveLetter))
            {
                string rootPath = drive.DriveLetter.EndsWith('\\', StringComparison.Ordinal)
                    ? drive.DriveLetter
                    : $"{drive.DriveLetter}\\";

                try
                {
                    if (_volumeClusterSizeProbe(rootPath) is int blockSize && blockSize >= 512)
                    {
                        return blockSize;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or OverflowException or Win32Exception)
                {
                    _logger.LogDebug(ex, "Could not query cluster size for {Drive}; using default cluster size.", drive.DriveLetter);
                }
            }

            return GetDefaultClusterSize(drive.FileSystem, drive.TotalBytes);
        });
    }

    private static int? QueryNativeClusterSize(string rootPath)
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(rootPath))
        {
            return null;
        }

        if (GetDiskFreeSpaceW(rootPath, out uint sectorsPerCluster, out uint bytesPerSector, out _, out _)
            && sectorsPerCluster > 0
            && bytesPerSector >= 512)
        {
            long clusterSize = (long)sectorsPerCluster * bytesPerSector;
            if (clusterSize is >= 512 and <= int.MaxValue)
            {
                return (int)clusterSize;
            }
        }

        return null;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceW(
        string lpRootPathName,
        out uint lpSectorsPerCluster,
        out uint lpBytesPerSector,
        out uint lpNumberOfFreeClusters,
        out uint lpTotalNumberOfClusters);

    private static int GetDefaultClusterSize(string fileSystem, long totalBytes)
    {
        if (string.Equals(fileSystem, "FAT32", StringComparison.OrdinalIgnoreCase))
        {
            return totalBytes switch
            {
                > 32L * 1024 * 1024 * 1024 => 32_768,
                > 16L * 1024 * 1024 * 1024 => 16_384,
                > 8L * 1024 * 1024 * 1024 => 8_192,
                _ => 4_096
            };
        }

        if (string.Equals(fileSystem, "exFAT", StringComparison.OrdinalIgnoreCase))
        {
            return totalBytes switch
            {
                > 32L * 1024 * 1024 * 1024 => 131_072,
                > 256L * 1024 * 1024 => 32_768,
                _ => 4_096
            };
        }

        return DefaultNtfsClusterSize;
    }

    private static long AlignToCluster(long byteCount, int clusterSize)
    {
        if (byteCount <= 0)
        {
            return 0;
        }

        long remainder = byteCount % clusterSize;
        return remainder == 0 ? byteCount : byteCount + (clusterSize - remainder);
    }

    private static string FormatSignedBytes(long deltaBytes)
    {
        if (deltaBytes == 0)
        {
            return "0 B";
        }

        string sign = deltaBytes > 0 ? "+" : "-";
        return sign + FormattingHelpers.FormatBytes(Math.Abs(deltaBytes));
    }
}
