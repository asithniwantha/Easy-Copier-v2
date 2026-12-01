using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Interop;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Receives progress updates from Windows Shell <see cref="IFileOperation"/> and delegates calculations to <see cref="TransferOperationProgressState"/>.
/// </summary>
public sealed class FileOperationProgressSink : IFileOperationProgressSink
{
    private readonly TransferOperationProgressState _state;

    /// <summary>
    /// Initializes a new instance of the <see cref="FileOperationProgressSink"/> class.
    /// </summary>
    public FileOperationProgressSink(
        IProgress<TransferProgress>? progress,
        long totalBytes,
        CancellationToken cancellationToken = default)
    {
        _state = new TransferOperationProgressState(progress, totalBytes, cancellationToken);
    }

    /// <inheritdoc />
    public uint StartOperations() => _state.StartOperations();

    /// <inheritdoc />
    public uint FinishOperations(uint hrResult) => _state.FinishOperations();

    /// <inheritdoc />
    public uint PreRenameItem(uint dwFlags, IShellItem psiItem, string pszNewName) => 0;

    /// <inheritdoc />
    public uint PostRenameItem(uint dwFlags, IShellItem psiItem, string pszNewName, uint hrRename, IShellItem psiNewlyCreated) => 0;

    /// <inheritdoc />
    public uint PreMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName) => 0;

    /// <inheritdoc />
    public uint PostMoveItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName, uint hrMove, IShellItem psiNewlyCreated) => 0;

    /// <inheritdoc />
    public uint PreCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName) =>
        _state.CheckCancellation();

    /// <inheritdoc />
    public uint PostCopyItem(uint dwFlags, IShellItem psiItem, IShellItem psiDestinationFolder, string pszNewName, uint hrCopy, IShellItem psiNewlyCreated) => 0;

    /// <inheritdoc />
    public uint PreDeleteItem(uint dwFlags, IShellItem psiItem) => 0;

    /// <inheritdoc />
    public uint PostDeleteItem(uint dwFlags, IShellItem psiItem, uint hrDelete, IShellItem psiNewlyCreated) => 0;

    /// <inheritdoc />
    public uint PreNewItem(uint dwFlags, IShellItem psiDestinationFolder, string pszNewName) => 0;

    /// <inheritdoc />
    public uint PostNewItem(uint dwFlags, IShellItem psiDestinationFolder, string pszNewName, string pszTemplateName, uint hrNew, IShellItem psiNewlyCreated) => 0;

    /// <inheritdoc />
    public uint UpdateProgress(uint iWorkTotal, uint iWorkSoFar) =>
        _state.UpdateProgress(iWorkTotal, iWorkSoFar);

    /// <inheritdoc />
    public uint ResetTimer() => 0;

    /// <inheritdoc />
    public uint PauseTimer() => 0;

    /// <inheritdoc />
    public uint ResumeTimer() => 0;
}

