using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.Shell.Contracts;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Configuration;
using EasyCopier.Shared.Messages;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class BatchNotificationServiceTests
{
    private static TransferQueueItem CreateSettledItem(string driveLetter, TransferQueueItemStatus status)
    {
        GameEntry entry = new("GameA", @"D:\Games\GameA", 2048, null, DateTime.UtcNow, false);
        RemovableDrive drive = new(driveLetter, "USB", "exFAT", 16_000_000_000L, 8_000_000_000L, 50.0);
        TransferQueueItem item = new([new TransferItem(entry)], drive, $"{driveLetter}\\", 100);
        Assert.True(item.TryBeginRun(item.RunGeneration));
        item.FinishRun(status, status.ToString());
        return item;
    }

    [Fact]
    public void EvaluateAndNotifyBatchCompletion_RespectsActiveCancelledAudioAndSettingsInvalidation()
    {
        AppSettings settings = new()
        {
            PlayNotificationSounds = true,
            ShowDesktopNotifications = false
        };

        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(() => settings);

        Mock<IAudioPlaybackService> audioMock = new();
        StrongReferenceMessenger messenger = new();

        using BatchNotificationService service = new(
            settingsMock.Object,
            audioMock.Object,
            Mock.Of<IProcessService>(),
            NullLogger<BatchNotificationService>.Instance,
            messenger);

        // Blank drive or active items on same drive -> no audio played.
        service.EvaluateAndNotifyBatchCompletion("   ", []);

        GameEntry activeGame = new("Active", @"D:\Games\Active", 1024, null, DateTime.UtcNow, false);
        RemovableDrive driveE = new("E:", "USB", "exFAT", 16_000_000_000L, 8_000_000_000L, 50.0);
        using TransferQueueItem activeItem = new([new TransferItem(activeGame)], driveE, @"E:\", 50);
        using TransferQueueItem doneItem = CreateSettledItem("E:", TransferQueueItemStatus.Completed);

        service.EvaluateAndNotifyBatchCompletion("E:", [activeItem, doneItem]);
        audioMock.Verify(a => a.PlaySuccessSound(), Times.Never);
        audioMock.Verify(a => a.PlayFailureSound(), Times.Never);

        // All cancelled -> no audio played.
        using TransferQueueItem cancelledItem = CreateSettledItem("E:", TransferQueueItemStatus.Cancelled);
        service.EvaluateAndNotifyBatchCompletion("E:", [cancelledItem]);
        audioMock.Verify(a => a.PlaySuccessSound(), Times.Never);
        audioMock.Verify(a => a.PlayFailureSound(), Times.Never);

        // All settled with completion -> success sound.
        service.EvaluateAndNotifyBatchCompletion("E:", [doneItem]);
        audioMock.Verify(a => a.PlaySuccessSound(), Times.Once);

        // Mix with failure -> failure sound.
        using TransferQueueItem failedItem = CreateSettledItem("E:", TransferQueueItemStatus.Failed);
        service.EvaluateAndNotifyBatchCompletion("E:", [doneItem, failedItem]);
        audioMock.Verify(a => a.PlayFailureSound(), Times.Once);

        // Disable sounds and invalidate settings via messenger -> no additional audio.
        settings = new AppSettings
        {
            PlayNotificationSounds = false,
            ShowDesktopNotifications = false
        };
        _ = messenger.Send(new SettingsChangedMessage(SourcePathsUpdated: false, PriceTiersUpdated: false));

        service.EvaluateAndNotifyBatchCompletion("E:", [doneItem]);
        audioMock.Verify(a => a.PlaySuccessSound(), Times.Once);
        audioMock.Verify(a => a.PlayFailureSound(), Times.Once);
    }

    [Fact]
    public void Dispose_UnregistersSettingsChangedRecipient()
    {
        int loadCalls = 0;
        Mock<ISettingsService> settingsMock = new();
        settingsMock.Setup(s => s.LoadSettingsSync()).Returns(() =>
        {
            _ = Interlocked.Increment(ref loadCalls);
            return new AppSettings { PlayNotificationSounds = true, ShowDesktopNotifications = false };
        });

        StrongReferenceMessenger messenger = new();
        BatchNotificationService service = new(
            settingsMock.Object,
            Mock.Of<IAudioPlaybackService>(),
            Mock.Of<IProcessService>(),
            NullLogger<BatchNotificationService>.Instance,
            messenger);

        using TransferQueueItem doneItem = CreateSettledItem("E:", TransferQueueItemStatus.Completed);
        service.EvaluateAndNotifyBatchCompletion("E:", [doneItem]);
        Assert.Equal(1, loadCalls);

        service.Dispose();
        _ = messenger.Send(new SettingsChangedMessage(false, false));

        // Cached settings remain intact because Dispose unregistered the messenger subscription.
        service.EvaluateAndNotifyBatchCompletion("E:", [doneItem]);
        Assert.Equal(1, loadCalls);
    }
}

