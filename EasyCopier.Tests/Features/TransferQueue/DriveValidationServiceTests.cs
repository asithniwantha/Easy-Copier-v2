using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class DriveValidationServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierDriveValTest_{Guid.NewGuid():N}");

    public DriveValidationServiceTests()
    {
        _ = Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ValidateTransferAsync_WhenSelectionEmpty_ReturnsError()
    {
        DriveValidationService validator = new(NullLogger<DriveValidationService>.Instance);
        RemovableDrive drive = new("E:", "USB", "exFAT", 64_000_000_000L, 32_000_000_000L, 50.0);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([], drive, _tempRoot);

        ValidationResult error = Assert.Single(results);
        Assert.False(error.IsValid);
        Assert.Equal(ValidationSeverity.Error, error.Severity);
        Assert.Equal("No games selected", error.Message);
    }

    [Fact]
    public async Task ValidateTransferAsync_WhenSourceMissing_ReturnsError()
    {
        DriveValidationService validator = new(NullLogger<DriveValidationService>.Instance);
        RemovableDrive drive = new("E:", "USB", "exFAT", 64_000_000_000L, 32_000_000_000L, 50.0);
        string missingPath = Path.Combine(_tempRoot, "NonExistentGame");
        GameEntry missingEntry = new("MissingGame", missingPath, 1_000_000L, null, DateTime.UtcNow, false);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([missingEntry], drive, _tempRoot);

        Assert.Contains(results, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("Source not accessible: MissingGame", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateTransferAsync_WhenDestinationItemExists_EmitsWarningButRemainsValid()
    {
        string sourceFolder = Path.Combine(_tempRoot, "Src", "Hades");
        string destRoot = Path.Combine(_tempRoot, "Dest");
        string existingDest = Path.Combine(destRoot, "Hades");
        Directory.CreateDirectory(sourceFolder);
        Directory.CreateDirectory(existingDest);

        DriveValidationService validator = new(NullLogger<DriveValidationService>.Instance);
        RemovableDrive drive = new("F:", "NTFS_USB", "NTFS", 128_000_000_000L, 64_000_000_000L, 50.0);
        GameEntry entry = new("Hades", sourceFolder, 4_000_000_000L, null, DateTime.UtcNow, false);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([entry], drive, destRoot);

        Assert.DoesNotContain(results, r => r.Severity == ValidationSeverity.Error);
        Assert.Contains(results, r => r.Severity == ValidationSeverity.Warning && r.Message.Contains("already exists at destination", StringComparison.Ordinal));
        Assert.Contains(results, r => r.Severity == ValidationSeverity.Info && r.IsValid);
    }

    [Fact]
    public async Task ValidateTransferAsync_OnFat32WithMultipleOversizedEntries_ListsAffectedEntries()
    {
        string g1 = Path.Combine(_tempRoot, "Game1");
        string g2 = Path.Combine(_tempRoot, "Game2");
        Directory.CreateDirectory(g1);
        Directory.CreateDirectory(g2);

        DriveValidationService validator = new(NullLogger<DriveValidationService>.Instance);
        RemovableDrive fat32Drive = new("G:", "FAT_USB", "FAT32", 128_000_000_000L, 100_000_000_000L, 20.0);
        List<GameEntry> entries =
        [
            new("Game1", g1, 5_000_000_000L, null, DateTime.UtcNow, HasLargeFiles: true),
            new("Game2", g2, 6_000_000_000L, null, DateTime.UtcNow, HasLargeFiles: true)
        ];

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync(entries, fat32Drive, Path.Combine(_tempRoot, "Out"));

        ValidationResult fatError = Assert.Single(results, r => r.Severity == ValidationSeverity.Error);
        Assert.Contains("2 game(s) affected", fatError.Message, StringComparison.Ordinal);
        Assert.Contains("Game1", fatError.Message, StringComparison.Ordinal);
        Assert.Contains("Game2", fatError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ValidateTransferAsync_AccountsForClusterSlackWhenCheckingFreeSpace()
    {
        string sourceFolder = Path.Combine(_tempRoot, "ManySmallFiles");
        _ = Directory.CreateDirectory(sourceFolder);
        for (int i = 0; i < 40; i++)
        {
            await File.WriteAllBytesAsync(Path.Combine(sourceFolder, $"file_{i:D2}.dat"), new byte[100]);
        }

        // Raw size = 4,000 bytes, but with 32 KB clusters = 40 * 32,768 = 1,310,720 bytes.
        DriveValidationService validator = new(
            NullLogger<DriveValidationService>.Instance,
            clusterSizeResolver: _ => 32_768);

        RemovableDrive tightDrive = new("E:", "USB", "FAT32", 64_000_000L, 500_000L, 90.0);
        GameEntry entry = new("ManySmallFiles", sourceFolder, 4_000L, null, DateTime.UtcNow, false);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([entry], tightDrive, Path.Combine(_tempRoot, "Out"));

        Assert.Contains(results, r =>
            r.Severity == ValidationSeverity.Error
            && r.Message.Contains("Insufficient space", StringComparison.Ordinal)
            && r.Message.Contains("cluster slack", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ValidateTransferAsync_ComputesSpecificMergeAndReplaceDeltasForExistingDestination()
    {
        string sourceFolder = Path.Combine(_tempRoot, "SrcDelta", "CyberGame");
        string destRoot = Path.Combine(_tempRoot, "DestDelta");
        string destFolder = Path.Combine(destRoot, "CyberGame");
        _ = Directory.CreateDirectory(sourceFolder);
        _ = Directory.CreateDirectory(destFolder);

        await File.WriteAllBytesAsync(Path.Combine(sourceFolder, "shared.bin"), new byte[100_000]);
        await File.WriteAllBytesAsync(Path.Combine(sourceFolder, "extra.bin"), new byte[200_000]);
        await File.WriteAllBytesAsync(Path.Combine(destFolder, "shared.bin"), new byte[100_000]);

        DriveValidationService validator = new(
            NullLogger<DriveValidationService>.Instance,
            clusterSizeResolver: _ => 4_096);

        GameEntry entry = new("CyberGame", sourceFolder, 300_000L, null, DateTime.UtcNow, false);

        // With 240 KB free: Merge (~200 KB aligned = 200,704 B) fits, while Replace (~303 KB peak) does not.
        RemovableDrive mergeOnlyDrive = new("E:", "USB", "exFAT", 1_000_000L, 240_000L, 76.0);
        IReadOnlyList<ValidationResult> mergeFitsResults = await validator.ValidateTransferAsync([entry], mergeOnlyDrive, destRoot);

        Assert.DoesNotContain(mergeFitsResults, r => r.Severity == ValidationSeverity.Error);
        Assert.Contains(mergeFitsResults, r =>
            r.Severity == ValidationSeverity.Warning
            && r.Message.Contains("already exists at destination", StringComparison.Ordinal)
            && r.Message.Contains("1 new", StringComparison.Ordinal)
            && r.Message.Contains("1 skipped", StringComparison.Ordinal));
        Assert.Contains(mergeFitsResults, r =>
            r.Severity == ValidationSeverity.Warning
            && r.Message.Contains("Replace", StringComparison.Ordinal)
            && r.Message.Contains("Merge", StringComparison.Ordinal));

        // With 100 KB free: neither Merge nor Replace fits -> Error.
        RemovableDrive tooSmallDrive = new("E:", "USB", "exFAT", 1_000_000L, 100_000L, 90.0);
        IReadOnlyList<ValidationResult> tooSmallResults = await validator.ValidateTransferAsync([entry], tooSmallDrive, destRoot);

        Assert.Contains(tooSmallResults, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("Insufficient space", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateTransferAsync_DetectsFat32PathLengthInvalidCharactersAndFileCountLimits()
    {
        string sourceFolder = Path.Combine(_tempRoot, "LimitGame");
        _ = Directory.CreateDirectory(sourceFolder);

        List<(string RelativePath, long Length)> syntheticFiles =
        [
            (Path.Combine(new string('a', 120), new string('b', 120), "deep.bin"), 1024),
            ("bad*name.txt", 512),
            ("CON.cfg", 256)
        ];

        // Exceed FAT32 65,534 directory entries in a single folder (25,000 files * 3 entries each = 75,000 entries).
        for (int i = 0; i < 25_000; i++)
        {
            syntheticFiles.Add(($"packed_{i:D5}_longfilename.dat", 128));
        }

        DriveValidationService validator = new(
            NullLogger<DriveValidationService>.Instance,
            clusterSizeResolver: _ => 4_096,
            fileEnumerator: _ => syntheticFiles);

        RemovableDrive fat32Drive = new("G:", "FAT_USB", "FAT32", 128_000_000_000L, 100_000_000_000L, 20.0);
        GameEntry entry = new("LimitGame", sourceFolder, 5_000_000L, null, DateTime.UtcNow, false);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([entry], fat32Drive, @"G:\Games");

        Assert.Contains(results, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("260-character", StringComparison.Ordinal));
        Assert.Contains(results, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("invalid", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(results, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("65,534", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateTransferAsync_CachesClusterSizePerDriveAndFallsBackWhenProbeFails()
    {
        string sourceFolder = Path.Combine(_tempRoot, "ProbeGame");
        _ = Directory.CreateDirectory(sourceFolder);
        await File.WriteAllBytesAsync(Path.Combine(sourceFolder, "tiny.bin"), new byte[100]);

        int probeCalls = 0;
        DriveValidationService validator = new(
            NullLogger<DriveValidationService>.Instance,
            volumeClusterSizeProbe: root =>
            {
                Interlocked.Increment(ref probeCalls);
                return root.StartsWith("E:", StringComparison.OrdinalIgnoreCase) ? 65_536 : null;
            });

        RemovableDrive driveE = new("E:", "USB", "exFAT", 64_000_000_000L, 40_000L, 99.0);
        RemovableDrive driveF = new("F:", "USB2", "FAT32", 16_000_000_000L, 100_000L, 99.0);
        GameEntry entry = new("ProbeGame", sourceFolder, 100L, null, DateTime.UtcNow, false);

        // Two validations on drive E: should probe only once (64 KB cluster > 40 KB free -> Error).
        IReadOnlyList<ValidationResult> firstE = await validator.ValidateTransferAsync([entry], driveE, @"E:\Out");
        IReadOnlyList<ValidationResult> secondE = await validator.ValidateTransferAsync([entry], driveE, @"E:\Out");
        Assert.Equal(1, probeCalls);
        Assert.Contains(firstE, r => r.Severity == ValidationSeverity.Error);
        Assert.Contains(secondE, r => r.Severity == ValidationSeverity.Error);

        // Probe returning null on drive F: falls back to GetDefaultClusterSize (8 KB for 16 GB FAT32 -> fits in 100 KB).
        IReadOnlyList<ValidationResult> resultF = await validator.ValidateTransferAsync([entry], driveF, @"F:\Out");
        Assert.Equal(2, probeCalls);
        Assert.DoesNotContain(resultF, r => r.Severity == ValidationSeverity.Error);
    }
}

