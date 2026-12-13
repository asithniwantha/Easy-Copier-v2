using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class DriveValidationAndVerificationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), $"EasyCopierTqTest_{Guid.NewGuid():N}");

    public DriveValidationAndVerificationTests()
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
    public async Task DriveValidationService_RejectsInsufficientSpaceAndFat32OversizedFiles()
    {
        string srcFolder = Path.Combine(_tempRoot, "BigGame");
        string destRoot = Path.Combine(_tempRoot, "Dest");
        Directory.CreateDirectory(srcFolder);
        Directory.CreateDirectory(destRoot);

        DriveValidationService validator = new(NullLogger<DriveValidationService>.Instance);

        GameEntry oversizedGame = new("BigGame", srcFolder, 5_000_000_000L, null, DateTime.UtcNow, HasLargeFiles: true);
        RemovableDrive smallFat32 = new("E:", "USB", "FAT32", 32_000_000_000L, 4_000_000_000L, 50.0);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([oversizedGame], smallFat32, destRoot);

        Assert.Contains(results, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("Insufficient space", StringComparison.Ordinal));
        Assert.Contains(results, r => r.Severity == ValidationSeverity.Error && r.Message.Contains("FAT32", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DriveValidationService_AcceptsAccessibleIsoFileOnExFatDrive()
    {
        string isoFile = Path.Combine(_tempRoot, "ubuntu.iso");
        await File.WriteAllBytesAsync(isoFile, new byte[2048]);
        string destRoot = Path.Combine(_tempRoot, "Dest");
        Directory.CreateDirectory(destRoot);

        DriveValidationService validator = new(NullLogger<DriveValidationService>.Instance);
        GameEntry isoEntry = new("ubuntu", isoFile, 2048, null, DateTime.UtcNow, HasLargeFiles: true, Category: LibraryCategory.OsImage);
        RemovableDrive exFatDrive = new("F:", "EXFAT", "exFAT", 64_000_000_000L, 32_000_000_000L, 50.0);

        IReadOnlyList<ValidationResult> results = await validator.ValidateTransferAsync([isoEntry], exFatDrive, destRoot);

        Assert.DoesNotContain(results, r => r.Severity == ValidationSeverity.Error);
        Assert.Contains(results, r => r.Severity == ValidationSeverity.Info && r.IsValid);
    }

    [Fact]
    public async Task VerificationService_ValidatesQuickXxHash64AndSha256AndDetectsCorruption()
    {
        string srcDir = Path.Combine(_tempRoot, "SrcDir");
        string dstDir = Path.Combine(_tempRoot, "DstDir");
        Directory.CreateDirectory(Path.Combine(srcDir, "Sub"));
        Directory.CreateDirectory(Path.Combine(dstDir, "Sub"));

        byte[] payload = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
        string srcFile = Path.Combine(srcDir, "Sub", "data.bin");
        string dstFile = Path.Combine(dstDir, "Sub", "data.bin");
        await File.WriteAllBytesAsync(srcFile, payload);
        await File.WriteAllBytesAsync(dstFile, payload);

        VerificationService service = new(NullLogger<VerificationService>.Instance);

        VerificationResult quickOk = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.QuickSizeAndCount);
        Assert.True(quickOk.IsSuccess);

        VerificationResult xxOk = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.FastXxHash64);
        Assert.True(xxOk.IsSuccess);

        VerificationResult shaOk = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.FullSha256);
        Assert.True(shaOk.IsSuccess);

        // Flip 1 byte while keeping exact file size to verify hash checks catch silent corruption
        byte[] corrupted = [.. payload];
        corrupted[100] ^= 0xFF;
        await File.WriteAllBytesAsync(dstFile, corrupted);

        VerificationResult xxFail = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.FastXxHash64);
        Assert.False(xxFail.IsSuccess);
        Assert.Contains("data.bin", xxFail.MismatchedFiles![0], StringComparison.Ordinal);

        VerificationResult shaFail = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.FullSha256);
        Assert.False(shaFail.IsSuccess);
        Assert.Contains("data.bin", shaFail.MismatchedFiles![0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerificationService_QuickSizeAndCount_DetectsMissingAndExtraFiles()
    {
        string srcDir = Path.Combine(_tempRoot, "QuickSrc");
        string dstDir = Path.Combine(_tempRoot, "QuickDst");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(dstDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "one.txt"), "1111");
        await File.WriteAllTextAsync(Path.Combine(dstDir, "one.txt"), "1111");

        VerificationService service = new(NullLogger<VerificationService>.Instance);

        // Extra file at destination must fail full directory QuickSizeAndCount check.
        string extraPath = Path.Combine(dstDir, "extra.txt");
        await File.WriteAllTextAsync(extraPath, "unexpected");
        VerificationResult extraFail = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.QuickSizeAndCount);
        Assert.False(extraFail.IsSuccess);
        Assert.Contains(extraFail.MismatchedFiles!, m => m.Contains("extra.txt", StringComparison.Ordinal));

        // Same extra file is tolerated when verifying only specific merged files.
        VerificationResult mergeOk = await service.VerifyFilesAsync(
            srcDir,
            dstDir,
            [new EasyCopier.Features.TransferQueue.Models.SourceFileEntry("one.txt", 4)],
            CopyVerificationMode.QuickSizeAndCount,
            checkExtraDestinationFiles: false);
        Assert.True(mergeOk.IsSuccess);

        // Empty source directory must still detect extra destination files.
        string emptySrc = Path.Combine(_tempRoot, "EmptySrc");
        Directory.CreateDirectory(emptySrc);
        VerificationResult emptySrcFail = await service.VerifyFilesAsync(
            emptySrc,
            dstDir,
            Array.Empty<EasyCopier.Features.TransferQueue.Models.SourceFileEntry>(),
            CopyVerificationMode.QuickSizeAndCount,
            checkExtraDestinationFiles: true);
        Assert.False(emptySrcFail.IsSuccess);

        // Missing expected file at destination must fail.
        File.Delete(extraPath);
        File.Delete(Path.Combine(dstDir, "one.txt"));
        VerificationResult missingFail = await service.VerifyCopyAsync(srcDir, dstDir, CopyVerificationMode.QuickSizeAndCount);
        Assert.False(missingFail.IsSuccess);
        Assert.Contains(missingFail.MismatchedFiles!, m => m.Contains("one.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerificationService_DirectParallelChunkComparison_DetectsEarlyAndTailCorruption()
    {
        string srcFile = Path.Combine(_tempRoot, "large-src.bin");
        string dstFile = Path.Combine(_tempRoot, "large-dst.bin");

        // > 2 MiB so direct chunk comparison spans multiple 1 MiB chunks.
        byte[] data = new byte[(2 * 1024 * 1024) + 513];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)((i * 31) % 251);
        }

        await File.WriteAllBytesAsync(srcFile, data);
        await File.WriteAllBytesAsync(dstFile, data);

        VerificationService service = new(NullLogger<VerificationService>.Instance);
        Assert.True((await service.VerifyCopyAsync(srcFile, dstFile, CopyVerificationMode.FastXxHash64)).IsSuccess);
        Assert.True((await service.VerifyCopyAsync(srcFile, dstFile, CopyVerificationMode.FullSha256)).IsSuccess);

        // Flip byte in chunk 0 (early exit path).
        byte[] headCorrupt = [.. data];
        headCorrupt[0] ^= 0x5A;
        await File.WriteAllBytesAsync(dstFile, headCorrupt);
        VerificationResult headFail = await service.VerifyCopyAsync(srcFile, dstFile, CopyVerificationMode.FullSha256);
        Assert.False(headFail.IsSuccess);
        Assert.Contains("large-dst.bin", headFail.MismatchedFiles![0], StringComparison.Ordinal);

        // Flip very last byte (final partial chunk).
        byte[] tailCorrupt = [.. data];
        tailCorrupt[^1] ^= 0x5A;
        await File.WriteAllBytesAsync(dstFile, tailCorrupt);
        VerificationResult tailFail = await service.VerifyCopyAsync(srcFile, dstFile, CopyVerificationMode.FastXxHash64);
        Assert.False(tailFail.IsSuccess);
        Assert.Contains("large-dst.bin", tailFail.MismatchedFiles![0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerificationService_VerifyDirectory_ReportsIntermediateSubFileProgressForMultiChunkFile()
    {
        string srcDir = Path.Combine(_tempRoot, "ProgressSrc");
        string dstDir = Path.Combine(_tempRoot, "ProgressDst");
        _ = Directory.CreateDirectory(Path.Combine(srcDir, "Sub"));
        _ = Directory.CreateDirectory(Path.Combine(dstDir, "Sub"));

        // > 3 MiB spans 4 sequential 1 MiB chunk reads so sub-file progress callbacks fire repeatedly.
        byte[] data = new byte[(3 * 1024 * 1024) + 512];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i % 241);
        }

        await File.WriteAllBytesAsync(Path.Combine(srcDir, "Sub", "large.bin"), data);
        await File.WriteAllBytesAsync(Path.Combine(dstDir, "Sub", "large.bin"), data);

        VerificationService service = new(NullLogger<VerificationService>.Instance, TimeSpan.Zero);
        List<double> reported = [];
        IProgress<double> progress = new SynchronousProgressRecorder(reported.Add);

        VerificationResult result = await service.VerifyCopyAsync(
            srcDir,
            dstDir,
            CopyVerificationMode.FastXxHash64,
            progress);

        Assert.True(result.IsSuccess);
        Assert.True(reported.Count(p => p > 0.0 && p < 100.0) >= 2, $"Expected >=2 intermediate progress values, got [{string.Join(", ", reported)}].");
        Assert.Equal(100.0, reported[^1]);
        for (int i = 1; i < reported.Count; i++)
        {
            Assert.True(reported[i] >= reported[i - 1], $"Progress decreased at index {i}: {reported[i - 1]} -> {reported[i]}");
        }
    }

    private sealed class SynchronousProgressRecorder(Action<double> onReport) : IProgress<double>
    {
        public void Report(double value) => onReport(value);
    }

    [Fact]
    public async Task SourceChecksumCache_And_VerificationService_SkipSourceReadsOnUnchangedFilesAndInvalidateOnEdit()
    {
        string dbPath = Path.Combine(_tempRoot, "checksums.db");
        string srcFile = Path.Combine(_tempRoot, "source.bin");
        string dstFile1 = Path.Combine(_tempRoot, "dest1.bin");
        string dstFile2 = Path.Combine(_tempRoot, "dest2.bin");

        byte[] payload = Enumerable.Range(0, 8192).Select(i => (byte)(i % 251)).ToArray();
        await File.WriteAllBytesAsync(srcFile, payload);
        await File.WriteAllBytesAsync(dstFile1, payload);
        await File.WriteAllBytesAsync(dstFile2, payload);

        EasyCopier.Shared.Persistence.SqliteConnectionFactory factory = new($"Data Source={dbPath};Pooling=False", dbPath);
        using SourceChecksumCacheService cache = new(factory, NullLogger<SourceChecksumCacheService>.Instance);
        VerificationService service = new(NullLogger<VerificationService>.Instance, cache);

        // First verification: cache miss -> reads source once and caches its digest.
        VerificationResult first = await service.VerifyCopyAsync(srcFile, dstFile1, CopyVerificationMode.FastXxHash64);
        Assert.True(first.IsSuccess);
        Assert.Equal(1, service.SourceFileReadsPerformed);

        // Second verification to another drive: cache hit -> reads destination ONLY (0 additional source reads).
        VerificationResult second = await service.VerifyCopyAsync(srcFile, dstFile2, CopyVerificationMode.FastXxHash64);
        Assert.True(second.IsSuccess);
        Assert.Equal(1, service.SourceFileReadsPerformed);

        // Corrupt destination -> still caught using cached source digest without reading source.
        byte[] corruptDst = [.. payload];
        corruptDst[128] ^= 0xFF;
        await File.WriteAllBytesAsync(dstFile2, corruptDst);
        VerificationResult corruptFail = await service.VerifyCopyAsync(srcFile, dstFile2, CopyVerificationMode.FastXxHash64);
        Assert.False(corruptFail.IsSuccess);
        Assert.Equal(1, service.SourceFileReadsPerformed);

        // Modify source timestamp/length -> invalidates cache and forces fresh source read.
        byte[] updatedPayload = Enumerable.Range(0, 9000).Select(i => (byte)(i % 241)).ToArray();
        await File.WriteAllBytesAsync(srcFile, updatedPayload);
        await File.WriteAllBytesAsync(dstFile1, updatedPayload);
        VerificationResult updatedPass = await service.VerifyCopyAsync(srcFile, dstFile1, CopyVerificationMode.FastXxHash64);
        Assert.True(updatedPass.IsSuccess);
        Assert.Equal(2, service.SourceFileReadsPerformed);
    }
}

