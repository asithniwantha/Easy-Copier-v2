using System.Runtime.InteropServices;
using EasyCopier.Features.TransferQueue.Models;
using EasyCopier.Shared.Interop;
using EasyCopier.Shared.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// <see cref="IShellCopyEngine"/> implementation built on the Windows Shell <see cref="IFileOperation"/> COM API.
/// </summary>
public sealed class ShellCopyEngine : IShellCopyEngine
{
    private const uint CopyEngineUserCancelled = 0x80270000;
    private readonly ILogger<ShellCopyEngine> _logger;
    private readonly IAppWindowContext? _appWindowContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="ShellCopyEngine"/> class.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public ShellCopyEngine(ILogger<ShellCopyEngine> logger, IAppWindowContext? appWindowContext = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _logger = logger;
        _appWindowContext = appWindowContext;
    }

    /// <inheritdoc />
    public bool TryDelete(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (!Directory.Exists(path) && !File.Exists(path))
        {
            return true;
        }

        object? fileOpObj = null;
        IShellItem? targetItem = null;

        try
        {
            fileOpObj = CreateFileOperation();
            IFileOperation fileOp = (IFileOperation)fileOpObj;

            FILEOP_FLAGS flags = FILEOP_FLAGS.FOF_NOCONFIRMATION | FILEOP_FLAGS.FOF_NOERRORUI | FILEOP_FLAGS.FOFX_SHOWELEVATIONPROMPT;
            _ = fileOp.SetOperationFlags(flags);
            ApplyOwnerWindow(fileOp);

            FileOperationInterop.SHCreateItemFromParsingName(path, IntPtr.Zero, typeof(IShellItem).GUID, out targetItem);
            _ = fileOp.DeleteItem(targetItem, null);
            _ = fileOp.PerformOperations();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogWarning(ex, "Failed to delete {Path}", path);
        }
        finally
        {
            ReleaseCom(targetItem);
            ReleaseCom(fileOpObj);
        }

        return !Directory.Exists(path) && !File.Exists(path);
    }

    /// <inheritdoc />
    public bool TryCopy(
        string sourcePath,
        string destFolder,
        string destName,
        IProgress<TransferProgress>? progress,
        long totalBytes,
        CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        object? fileOpObj = null;
        IFileOperation? fileOp = null;
        IShellItem? sourceItem = null;
        IShellItem? destFolderItem = null;
        uint cookie = 0;

        try
        {
            fileOpObj = CreateFileOperation();
            fileOp = (IFileOperation)fileOpObj;

            FILEOP_FLAGS flags = FILEOP_FLAGS.FOF_NOCONFIRMMKDIR
                               | FILEOP_FLAGS.FOF_NOCONFIRMATION
                               | FILEOP_FLAGS.FOF_NOERRORUI
                               | FILEOP_FLAGS.FOFX_SHOWELEVATIONPROMPT;
            _ = fileOp.SetOperationFlags(flags);
            ApplyOwnerWindow(fileOp);

            IFileOperationProgressSink sink = new FileOperationProgressSink(progress, totalBytes, cancellationToken);
            _ = fileOp.Advise(sink, out cookie);

            FileOperationInterop.SHCreateItemFromParsingName(sourcePath, IntPtr.Zero, typeof(IShellItem).GUID, out sourceItem);
            FileOperationInterop.SHCreateItemFromParsingName(destFolder, IntPtr.Zero, typeof(IShellItem).GUID, out destFolderItem);

            _ = fileOp.CopyItem(sourceItem, destFolderItem, destName, null);

            uint hr = fileOp.PerformOperations();
            _ = fileOp.GetAnyOperationsAborted(out bool aborted);

            bool isFailed = hr is >= 0x80000000 and not CopyEngineUserCancelled;
            return !(aborted || hr == CopyEngineUserCancelled || isFailed);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidCastException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            _logger.LogError(ex, "COM copy operation failed for {Source}", sourcePath);
            return false;
        }
        finally
        {
            if (fileOp is not null && cookie != 0)
            {
                _ = fileOp.Unadvise(cookie);
            }

            ReleaseCom(sourceItem);
            ReleaseCom(destFolderItem);
            ReleaseCom(fileOpObj);
        }
    }

    private void ApplyOwnerWindow(IFileOperation fileOp)
    {
        if (_appWindowContext is null)
        {
            return;
        }

        WindowId windowId = _appWindowContext.ActiveWindowId;
        if (windowId.Value == 0)
        {
            windowId = _appWindowContext.MainWindowId;
        }

        if (windowId.Value != 0)
        {
            nint hwnd = Win32Interop.GetWindowFromWindowId(windowId);
            if (hwnd != IntPtr.Zero)
            {
                _ = fileOp.SetOwnerWindow(hwnd);
            }
        }
    }

    private static object CreateFileOperation()
    {
        Type type = Type.GetTypeFromCLSID(new Guid(FileOperationInterop.CLSID_FileOperation))
            ?? throw new InvalidOperationException("Could not get type from CLSID");
        return Activator.CreateInstance(type) ?? throw new InvalidOperationException("Could not create IFileOperation instance");
    }

    private static void ReleaseCom(object? comObject)
    {
        if (comObject is not null && Marshal.IsComObject(comObject))
        {
            _ = Marshal.ReleaseComObject(comObject);
        }
    }
}
