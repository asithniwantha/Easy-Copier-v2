using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Messaging;
using EasyCopier.Features.TransferQueue;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace EasyCopier.Tests.Features.TransferQueue;

public sealed class FormatDriveGuardTests
{
    private static TransferQueueViewModel CreateViewModel(
        ObservableCollection<TransferQueueItem> queue,
        Mock<IProcessService> process,
        Mock<IDialogService> dialog)
    {
        Mock<ITransferQueueService> queueService = new();
        queueService.Setup(q => q.QueueItems).Returns(queue);

        return new TransferQueueViewModel(
            Mock.Of<IDriveCoordinatorService>(),
            queueService.Object,
            Mock.Of<IFileTransferService>(),
            Mock.Of<IFolderPickerService>(),
            Mock.Of<IFileSystemService>(),
            Mock.Of<IConflictPromptService>(),
            process.Object,
            dialog.Object,
            TransferQueueTestFactory.CreateSyncDispatcher(),
            new StrongReferenceMessenger(),
            NullLogger<TransferQueueViewModel>.Instance);
    }

    [Fact]
    public async Task FormatDrive_IsBlockedWhileTheDriveHasActiveTransfers()
    {
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");
        using TransferQueueItem activeItem = new(TransferQueueTestFactory.CreateItems(), drive, @"E:\Games", 100);
        ObservableCollection<TransferQueueItem> queue = [activeItem];
        Mock<IProcessService> process = new();
        Mock<IDialogService> dialog = new();
        using TransferQueueViewModel vm = CreateViewModel(queue, process, dialog);
        vm.SelectedDrive = drive;

        await vm.FormatDriveCommand.ExecuteAsync(null);

        process.Verify(p => p.OpenFormatDialog(It.IsAny<string>()), Times.Never);
        dialog.Verify(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task FormatDrive_OpensDialogOnlyAfterConfirmation()
    {
        RemovableDrive drive = TransferQueueTestFactory.CreateDrive("E:");
        Mock<IProcessService> process = new();
        Mock<IDialogService> dialog = new();
        dialog.Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(false);
        using TransferQueueViewModel vm = CreateViewModel([], process, dialog);
        vm.SelectedDrive = drive;

        await vm.FormatDriveCommand.ExecuteAsync(null);
        process.Verify(p => p.OpenFormatDialog(It.IsAny<string>()), Times.Never);

        dialog.Setup(d => d.ShowConfirmationDialogAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(true);
        await vm.FormatDriveCommand.ExecuteAsync(null);
        process.Verify(p => p.OpenFormatDialog("E:"), Times.Once);
    }
}
