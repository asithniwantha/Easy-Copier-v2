using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

/// <summary>Copies with System.IO so the batch rules can be tested without the Windows Shell.</summary>
internal sealed class FakeShellCopyEngine : IShellCopyEngine
{
    public Func<string, string, CancellationToken, bool>? CopyBehavior { get; set; }

    public Action<string, IProgress<TransferProgress>?, long>? ProgressBehavior { get; set; }

    public bool FailDelete { get; set; }

    public List<string> CopiedNames { get; } = [];

    public bool TryCopy(string sourcePath, string destFolder, string destName, IProgress<TransferProgress>? progress, long totalBytes, CancellationToken cancellationToken)
    {
        CopiedNames.Add(destName);
        string destination = Path.Combine(destFolder, destName);

        if (CopyBehavior is not null)
        {
            return CopyBehavior(sourcePath, destination, cancellationToken);
        }

        CopyAll(sourcePath, destination);
        ProgressBehavior?.Invoke(destName, progress, totalBytes);
        return true;
    }

    public bool TryDelete(string path)
    {
        if (FailDelete)
        {
            return false;
        }

        if (Directory.Exists(path))
        {
            Directory.Delete(path, true);
        }
        else if (File.Exists(path))
        {
            File.Delete(path);
        }

        return true;
    }

    public static void CopyAll(string source, string destination)
    {
        if (File.Exists(source))
        {
            File.Copy(source, destination, true);
            return;
        }

        _ = Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, file));
            _ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }
}

internal sealed class CallbackProgress<T>(Action<T> callback) : IProgress<T>
{
    public void Report(T value) => callback(value);
}

public sealed class TransferBatchProcessorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ec-batch-" + Guid.NewGuid().ToString("N"));
    private readonly FakeShellCopyEngine _engine = new();

    public TransferBatchProcessorTests()
    {
        _ = Directory.CreateDirectory(_root);
        _ = Directory.CreateDirectory(DestRoot);
    }

    private string DestRoot => Path.Combine(_root, "dest");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    private TransferBatchProcessor CreateProcessor(
        CopyVerificationMode mode = CopyVerificationMode.QuickSizeAndCount,
        Action<string, string>? pathMover = null)
    {
        Mock<ISettingsService> settings = new();
        settings.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings { VerificationMode = mode });
        return new TransferBatchProcessor(
            NullLogger<TransferBatchProcessor>.Instance,
            settings.Object,
            new VerificationService(NullLogger<VerificationService>.Instance),
            _engine,
            TransferBatchProcessor.EnumerateSourceTree,
            pathMover);
    }

    private string CreateSource(string name, params (string Relative, string Content)[] files)
    {
        string folder = Path.Combine(_root, "src", name);
        _ = Directory.CreateDirectory(folder);
        foreach ((string relative, string content) in files)
        {
            string path = Path.Combine(folder, relative);
            _ = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        return folder;
    }

    private static TransferItem Item(string name, string folder, CopyAction action = CopyAction.Default, long bytes = 100)
        => new(new GameEntry(name, folder, bytes, null, DateTime.UtcNow, false), action);

    private TransferRequest Request(params TransferItem[] items)
        => new(items, TransferQueueTestFactory.CreateDrive(), DestRoot);

    [Fact]
    public void Replace_SwapsInTheNewCopyAndLeavesNoTemporaryFolder()
    {
        string source = CreateSource("Game", ("new.txt", "new"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");

        TransferOutcome outcome = CreateProcessor().Process(Request(Item("Game", source, CopyAction.Replace)), null, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("Completed", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.True(File.Exists(Path.Combine(dest, "new.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "old.txt")));
        Assert.False(Directory.Exists(dest + ".ec-tmp"));
    }

    [Fact]
    public void Replace_WhenTheCopyFails_KeepsTheOriginalDestination()
    {
        string source = CreateSource("Game", ("new.txt", "new"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");
        _engine.CopyBehavior = (_, target, _) =>
        {
            _ = Directory.CreateDirectory(target);
            return false;
        };

        TransferOutcome outcome = CreateProcessor().Process(Request(Item("Game", source, CopyAction.Replace)), null, CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("Failed", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.True(File.Exists(Path.Combine(dest, "old.txt")));
        Assert.False(Directory.Exists(dest + ".ec-tmp"));
    }

    [Fact]
    public void Replace_WhenCancelled_KeepsTheOriginalAndReportsCancelled()
    {
        string source = CreateSource("Game", ("new.txt", "new"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");
        using CancellationTokenSource cts = new();
        _engine.CopyBehavior = (_, target, _) =>
        {
            _ = Directory.CreateDirectory(target);
            cts.Cancel();
            return false;
        };

        TransferOutcome outcome = CreateProcessor().Process(Request(Item("Game", source, CopyAction.Replace)), null, cts.Token);

        Assert.True(outcome.WasCancelled);
        Assert.False(outcome.Success);
        Assert.Equal("Cancelled", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.True(File.Exists(Path.Combine(dest, "old.txt")));
        Assert.False(Directory.Exists(dest + ".ec-tmp"));
    }

    [Fact]
    public void Replace_WhenMovingOriginalAsideFails_AbortsDeletesTempAndKeepsOriginal()
    {
        string source = CreateSource("Game", ("new.txt", "new"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");

        TransferBatchProcessor processor = CreateProcessor(pathMover: (src, dst) =>
        {
            if (dst.EndsWith(TransferBatchProcessor.OldBackupSuffix, StringComparison.Ordinal))
            {
                throw new IOException("original locked");
            }

            Directory.Move(src, dst);
        });

        TransferOutcome outcome = processor.Process(Request(Item("Game", source, CopyAction.Replace)), null, CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("Failed", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.True(File.Exists(Path.Combine(dest, "old.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "new.txt")));
        Assert.False(Directory.Exists(dest + TransferBatchProcessor.TempSuffix));
        Assert.False(Directory.Exists(dest + TransferBatchProcessor.OldBackupSuffix));
    }

    [Fact]
    public void Replace_WhenPromotingTempFails_RollsBackOriginalAndDeletesTemp()
    {
        string source = CreateSource("Game", ("new.txt", "new"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");

        TransferBatchProcessor processor = CreateProcessor(pathMover: (src, dst) =>
        {
            if (src.EndsWith(TransferBatchProcessor.TempSuffix, StringComparison.Ordinal))
            {
                throw new IOException("promotion failed");
            }

            Directory.Move(src, dst);
        });

        TransferOutcome outcome = processor.Process(Request(Item("Game", source, CopyAction.Replace)), null, CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal("Failed", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.True(File.Exists(Path.Combine(dest, "old.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "new.txt")));
        Assert.False(Directory.Exists(dest + TransferBatchProcessor.TempSuffix));
        Assert.False(Directory.Exists(dest + TransferBatchProcessor.OldBackupSuffix));
    }

    [Fact]
    public void Replace_WhenDeletingOldBackupFails_KeepsVerifiedNewCopyAndLeavesBackupForRecovery()
    {
        string source = CreateSource("Game", ("new.txt", "new"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "old.txt"), "old");
        _engine.FailDelete = true;

        TransferOutcome outcome = CreateProcessor().Process(Request(Item("Game", source, CopyAction.Replace)), null, CancellationToken.None);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("Completed", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.True(File.Exists(Path.Combine(dest, "new.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "old.txt")));
        Assert.True(Directory.Exists(dest + TransferBatchProcessor.OldBackupSuffix));

        SwapRecoveryReport recovery = TransferBatchProcessor.RecoverOrphanedSwapArtifacts(DestRoot);
        Assert.Equal(0, recovery.RestoredBackups);
        Assert.Equal(1, recovery.DeletedOldBackups);
        Assert.False(Directory.Exists(dest + TransferBatchProcessor.OldBackupSuffix));
    }

    [Fact]
    public void Replace_SingleFile_SwapsAtomicallyAndRollsBackOnFailure()
    {
        string srcDir = Path.Combine(_root, "src-files");
        _ = Directory.CreateDirectory(srcDir);
        string sourceFile = Path.Combine(srcDir, "disc.iso");
        File.WriteAllText(sourceFile, "new-iso-content");

        string destFile = Path.Combine(DestRoot, "disc.iso");
        File.WriteAllText(destFile, "old-iso-content");

        TransferBatchProcessor failingProcessor = CreateProcessor(pathMover: (src, dst) =>
        {
            if (src.EndsWith(TransferBatchProcessor.TempSuffix, StringComparison.Ordinal))
            {
                throw new IOException("file promotion failed");
            }

            File.Move(src, dst);
        });

        TransferOutcome failedOutcome = failingProcessor.Process(
            Request(new TransferItem(new GameEntry("disc", sourceFile, 15, null, DateTime.UtcNow, false), CopyAction.Replace)),
            null,
            CancellationToken.None);

        Assert.False(failedOutcome.Success);
        Assert.Equal("old-iso-content", File.ReadAllText(destFile));
        Assert.False(File.Exists(destFile + TransferBatchProcessor.TempSuffix));
        Assert.False(File.Exists(destFile + TransferBatchProcessor.OldBackupSuffix));

        TransferOutcome okOutcome = CreateProcessor().Process(
            Request(new TransferItem(new GameEntry("disc", sourceFile, 15, null, DateTime.UtcNow, false), CopyAction.Replace)),
            null,
            CancellationToken.None);

        Assert.True(okOutcome.Success, okOutcome.Message);
        Assert.Equal("new-iso-content", File.ReadAllText(destFile));
        Assert.False(File.Exists(destFile + TransferBatchProcessor.TempSuffix));
        Assert.False(File.Exists(destFile + TransferBatchProcessor.OldBackupSuffix));
    }

    [Fact]
    public void RecoverOrphanedSwapArtifacts_RestoresBackupWhenOriginalMissingAndDeletesOrphanTempAndOld()
    {
        // Crash after Phase A: original missing, .ec-old and .ec-tmp exist -> restore .ec-old, delete .ec-tmp.
        string restoredTarget = Path.Combine(DestRoot, "CrashAfterPhaseA");
        string restoredBackup = restoredTarget + TransferBatchProcessor.OldBackupSuffix;
        string restoredTemp = restoredTarget + TransferBatchProcessor.TempSuffix;
        _ = Directory.CreateDirectory(restoredBackup);
        File.WriteAllText(Path.Combine(restoredBackup, "original.txt"), "keep-me");
        _ = Directory.CreateDirectory(restoredTemp);
        File.WriteAllText(Path.Combine(restoredTemp, "temp.txt"), "discard");

        // Crash after Phase B: both original and .ec-old exist -> keep original, delete .ec-old.
        string committedTarget = Path.Combine(DestRoot, "CrashAfterPhaseB");
        string committedBackup = committedTarget + TransferBatchProcessor.OldBackupSuffix;
        _ = Directory.CreateDirectory(committedTarget);
        File.WriteAllText(Path.Combine(committedTarget, "new.txt"), "committed");
        _ = Directory.CreateDirectory(committedBackup);
        File.WriteAllText(Path.Combine(committedBackup, "old.txt"), "stale");

        // Crash during initial copy: only .ec-tmp file exists -> delete .ec-tmp.
        string orphanTempFile = Path.Combine(DestRoot, "partial.iso" + TransferBatchProcessor.TempSuffix);
        File.WriteAllText(orphanTempFile, "partial");

        SwapRecoveryReport report = TransferBatchProcessor.RecoverOrphanedSwapArtifacts(DestRoot);

        Assert.Equal(1, report.RestoredBackups);
        Assert.Equal(1, report.DeletedOldBackups);
        Assert.Equal(2, report.DeletedTempCopies);
        Assert.Equal("keep-me", File.ReadAllText(Path.Combine(restoredTarget, "original.txt")));
        Assert.False(Directory.Exists(restoredBackup));
        Assert.False(Directory.Exists(restoredTemp));
        Assert.Equal("committed", File.ReadAllText(Path.Combine(committedTarget, "new.txt")));
        Assert.False(Directory.Exists(committedBackup));
        Assert.False(File.Exists(orphanTempFile));
    }

    [Fact]
    public void Merge_KeepsExistingFilesAndVerifiesOnlyTheFilesItCopied()
    {
        string source = CreateSource("Game", ("a.txt", "source version"), ("b.txt", "only in source"), (Path.Combine("sub", "c.txt"), "nested"));
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "a.txt"), "different pre-existing content");

        TransferOutcome outcome = CreateProcessor(CopyVerificationMode.FastXxHash64)
            .Process(Request(Item("Game", source, CopyAction.Merge)), null, CancellationToken.None);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal("different pre-existing content", File.ReadAllText(Path.Combine(dest, "a.txt")));
        Assert.Equal("only in source", File.ReadAllText(Path.Combine(dest, "b.txt")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(dest, "sub", "c.txt")));
    }

    [Fact]
    public void Merge_WhenCancelled_RollsBackWhatItCopiedAndKeepsPreExistingFiles()
    {
        string source = CreateSource("Game", ("big.bin", string.Empty), ("other.bin", string.Empty));
        File.WriteAllBytes(Path.Combine(source, "big.bin"), new byte[4 * 1024 * 1024]);
        File.WriteAllBytes(Path.Combine(source, "other.bin"), new byte[4 * 1024 * 1024]);
        string dest = Path.Combine(DestRoot, "Game");
        _ = Directory.CreateDirectory(dest);
        File.WriteAllText(Path.Combine(dest, "keep.txt"), "keep");
        using CancellationTokenSource cts = new();
        CallbackProgress<TransferProgress> progress = new(_ => cts.Cancel());

        TransferOutcome outcome = CreateProcessor().Process(Request(Item("Game", source, CopyAction.Merge)), progress, cts.Token);

        Assert.True(outcome.WasCancelled);
        Assert.Equal("Cancelled", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.Equal(["keep.txt"], Directory.GetFiles(dest).Select(f => Path.GetFileName(f)!).ToArray());
    }

    [Fact]
    public void UnexpectedExceptionInOneItem_FailsOnlyThatItemAndKeepsEarlierResults()
    {
        string first = CreateSource("First", ("f.txt", "1"));
        string second = CreateSource("Second", ("s.txt", "2"));
        string third = CreateSource("Third", ("t.txt", "3"));
        _engine.CopyBehavior = (src, target, _) =>
        {
            if (src == second)
            {
                throw new NotSupportedException("boom");
            }

            FakeShellCopyEngine.CopyAll(src, target);
            return true;
        };

        TransferOutcome outcome = CreateProcessor().Process(
            Request(Item("First", first), Item("Second", second), Item("Third", third)),
            null,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.Equal(["Completed", "Failed", "Completed"], outcome.ItemResults!.Select(r => r.StatusText).ToArray());
        Assert.Contains("boom", outcome.ItemResults![1].ErrorLog, StringComparison.Ordinal);
        Assert.Equal(2, outcome.FilesTransferred);
    }

    [Fact]
    public void CancelMidBatch_KeepsCompletedItemsDeletesPartialOutputAndMarksTheRestCancelled()
    {
        string first = CreateSource("First", ("f.txt", "1"));
        string second = CreateSource("Second", ("s.txt", "2"));
        string third = CreateSource("Third", ("t.txt", "3"));
        using CancellationTokenSource cts = new();
        _engine.CopyBehavior = (src, target, ct) =>
        {
            if (src == second)
            {
                _ = Directory.CreateDirectory(target);
                File.WriteAllText(Path.Combine(target, "partial.tmp"), "half");
                cts.Cancel();
                return false;
            }

            FakeShellCopyEngine.CopyAll(src, target);
            return true;
        };

        TransferOutcome outcome = CreateProcessor().Process(
            Request(Item("First", first), Item("Second", second), Item("Third", third)),
            null,
            cts.Token);

        Assert.True(outcome.WasCancelled);
        Assert.False(outcome.Success);
        Assert.Equal(["Completed", "Cancelled", "Cancelled"], outcome.ItemResults!.Select(r => r.StatusText).ToArray());
        Assert.All(outcome.ItemResults!.Skip(1), r => Assert.False(r.IsSuccess));
        Assert.True(Directory.Exists(Path.Combine(DestRoot, "First")));
        Assert.False(Directory.Exists(Path.Combine(DestRoot, "Second")));
        Assert.False(Directory.Exists(Path.Combine(DestRoot, "Third")));
        Assert.Equal(2, _engine.CopiedNames.Count);
    }

    [Fact]
    public void SkipAction_ReportsSkippedWithoutCopying()
    {
        string source = CreateSource("Game", ("a.txt", "a"));

        TransferOutcome outcome = CreateProcessor().Process(Request(Item("Game", source, CopyAction.Skip)), null, CancellationToken.None);

        Assert.True(outcome.Success);
        Assert.Equal("Skipped", Assert.Single(outcome.ItemResults!).StatusText);
        Assert.Empty(_engine.CopiedNames);
    }

    [Fact]
    public void CopyNewAndMerge_EnumerateSourceDirectoryAtMostOnceForStatsVerificationAndSubFiles()
    {
        string source = CreateSource("BigGame", ("root.bin", "12345"), (Path.Combine("sub", "nested.bin"), "abcdef"));
        int sourceEnumCount = 0;

        Mock<ISettingsService> settings = new();
        settings.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings { VerificationMode = CopyVerificationMode.FastXxHash64 });

        TransferBatchProcessor processor = new(
            NullLogger<TransferBatchProcessor>.Instance,
            settings.Object,
            new VerificationService(NullLogger<VerificationService>.Instance),
            _engine,
            path =>
            {
                Interlocked.Increment(ref sourceEnumCount);
                return TransferBatchProcessor.EnumerateSourceTree(path);
            });

        TransferOutcome copyOutcome = processor.Process(
            Request(Item("BigGame", source, CopyAction.Default, bytes: 11)),
            null,
            CancellationToken.None);

        Assert.True(copyOutcome.Success, copyOutcome.Message);
        Assert.Equal(1, sourceEnumCount);
        TransferCompletedItemDescriptor itemResult = Assert.Single(copyOutcome.ItemResults!);
        Assert.Contains("root.bin", itemResult.SubFilesJson, StringComparison.Ordinal);
        Assert.Contains("nested.bin", itemResult.SubFilesJson, StringComparison.Ordinal);

        // Add another file and test Merge -> still exactly 1 source enumeration for Merge + Verification + SubFilesJson.
        File.WriteAllText(Path.Combine(source, "extra.bin"), "xyz");
        TransferOutcome mergeOutcome = processor.Process(
            Request(Item("BigGame", source, CopyAction.Merge, bytes: 14)),
            null,
            CancellationToken.None);

        Assert.True(mergeOutcome.Success, mergeOutcome.Message);
        Assert.Equal(2, sourceEnumCount);
        Assert.Contains("extra.bin", Assert.Single(mergeOutcome.ItemResults!).SubFilesJson, StringComparison.Ordinal);
    }

    [Fact]
    public void MultiItemBatch_ReportsAggregateProgressAcrossItemsAndNeverForces100MidBatch()
    {
        string first = CreateSource("First", ("f.txt", "1"));
        string second = CreateSource("Second", ("s.txt", "2"));

        List<double> reportedPercentages = [];
        _engine.ProgressBehavior = (_, progress, _) =>
        {
            progress?.Report(new TransferProgress(50.0, "10 MB/s", "00:00:05", 10_000_000));
            progress?.Report(new TransferProgress(100.0, "10 MB/s", "00:00:00", 10_000_000));
        };

        CallbackProgress<TransferProgress> outerProgress = new(p => reportedPercentages.Add(p.Percentage));

        // 100 bytes + 300 bytes = 400 bytes total: First finishes at 25% of batch, Second scales 25% -> 100%.
        TransferOutcome outcome = CreateProcessor(CopyVerificationMode.None).Process(
            Request(
                Item("First", first, bytes: 100),
                Item("Second", second, bytes: 300)),
            outerProgress,
            CancellationToken.None);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(4, reportedPercentages.Count);
        Assert.Equal(12.5, reportedPercentages[0], precision: 2);
        Assert.Equal(25.0, reportedPercentages[1], precision: 2);
        Assert.Equal(62.5, reportedPercentages[2], precision: 2);
        Assert.Equal(100.0, reportedPercentages[3], precision: 2);
    }

    [Fact]
    public void ExceedsLegacyMaxPath_DetectsLongRootAndNestedPaths()
    {
        Assert.False(TransferBatchProcessor.ExceedsLegacyMaxPath(
            @"C:\Src\Game",
            @"E:\Games\Game",
            new SourceTreeSnapshot(["sub"], [new SourceFileEntry(@"sub\file.bin", 10)], 10)));

        Assert.True(TransferBatchProcessor.ExceedsLegacyMaxPath(
            @"C:\Src\" + new string('a', 260),
            @"E:\Games\Game"));

        Assert.True(TransferBatchProcessor.ExceedsLegacyMaxPath(
            @"C:\Src\Game",
            @"E:\Games\Game",
            new SourceTreeSnapshot([], [new SourceFileEntry(new string('b', 255) + ".bin", 10)], 10)));
    }

    [Fact]
    public void LongPathTransfer_Over260Chars_BypassesShellCopyEngineAndCopiesViaManagedFallback()
    {
        string source = CreateSource("LongGame", ("payload.txt", "managed-long-path-ok"));
        string longDestParent = Path.Combine(DestRoot, new string('d', 120), new string('e', 120));
        _ = Directory.CreateDirectory(@"\\?\" + longDestParent);

        TransferOutcome outcome = CreateProcessor(CopyVerificationMode.None).Process(
            new TransferRequest(
                [Item("LongGame", source, CopyAction.Default, bytes: 20)],
                TransferQueueTestFactory.CreateDrive(),
                longDestParent),
            null,
            CancellationToken.None);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Empty(_engine.CopiedNames);
        string copiedFile = @"\\?\" + Path.Combine(longDestParent, "LongGame", "payload.txt");
        Assert.True(File.Exists(copiedFile));
        Assert.Equal("managed-long-path-ok", File.ReadAllText(copiedFile));
    }

    [Fact]
    public void ManagedCopyEngine_NormalCopyFailure_PopulatesFailedRelativePathsForTargetedRetry()
    {
        string source = CreateSource(
            "ManagedGame",
            ("good.bin", "healthy-data"),
            (@"sub\broken.bin", "corrupt-source"));

        Mock<ISettingsService> settings = new();
        settings.Setup(s => s.LoadSettingsSync()).Returns(new AppSettings
        {
            VerificationMode = CopyVerificationMode.None,
            UseManagedCopyEngine = true
        });

        ManagedCopyEngine managedEngine = new(
            NullLogger<ManagedCopyEngine>.Instance,
            (srcFile, dstFile, ct) =>
            {
                if (ct.IsCancellationRequested || srcFile.EndsWith("broken.bin", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                _ = System.IO.Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
                File.Copy(srcFile, dstFile, true);
                return true;
            });

        TransferBatchProcessor processor = new(
            NullLogger<TransferBatchProcessor>.Instance,
            settings.Object,
            new VerificationService(NullLogger<VerificationService>.Instance),
            _engine,
            TransferBatchProcessor.EnumerateSourceTree,
            null,
            managedEngine);

        TransferOutcome outcome = processor.Process(
            Request(Item("ManagedGame", source, CopyAction.Default, bytes: 26)),
            null,
            CancellationToken.None);

        Assert.False(outcome.Success);
        Assert.NotNull(outcome.ItemResults);
        TransferCompletedItemDescriptor result = Assert.Single(outcome.ItemResults);
        Assert.NotNull(result.FailedRelativePaths);
        string failedRel = Assert.Single(result.FailedRelativePaths);
        Assert.Equal(@"sub\broken.bin", failedRel);
        Assert.True(File.Exists(Path.Combine(DestRoot, "ManagedGame", "good.bin")));
        Assert.False(File.Exists(Path.Combine(DestRoot, "ManagedGame", "sub", "broken.bin")));
    }
}
