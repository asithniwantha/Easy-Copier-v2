using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Security;
using EasyCopier.Features.TransferQueue.Models;
using Microsoft.Extensions.Logging;

namespace EasyCopier.Features.TransferQueue;

/// <summary>
/// Runs transfer batches on a dedicated STA background thread (required by the Windows Shell <see cref="IFileOperation"/> COM API)
/// and delegates all copy rules to <see cref="TransferBatchProcessor"/>.
/// </summary>
public sealed partial class WindowsShellTransferService : IFileTransferService
{
    private readonly ILogger<WindowsShellTransferService> _logger;
    private readonly TransferBatchProcessor _processor;

    /// <summary>
    /// Initializes a new instance of the <see cref="WindowsShellTransferService"/> class.
    /// </summary>
    public WindowsShellTransferService(
        ILogger<WindowsShellTransferService> logger,
        TransferBatchProcessor processor)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(processor);

        _logger = logger;
        _processor = processor;
    }

    /// <inheritdoc />
    public Task<(long Size, int Count)> GetFolderStatsAsync(string path)
    {
        return Task.Run(() =>
        {
            if (string.IsNullOrEmpty(path))
            {
                return (0L, 0);
            }

            try
            {
                if (File.Exists(path))
                {
                    return (new FileInfo(path).Length, 1);
                }

                if (Directory.Exists(path))
                {
                    DirectoryInfo dirInfo = new(path);
                    long size = 0;
                    int count = 0;

                    foreach (FileInfo file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                    {
                        size += file.Length;
                        count++;
                    }

                    return (size, count);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or SecurityException)
            {
                _logger.LogWarning(ex, "Failed to calculate stats for {Path}", path);
            }

            return (0L, 0);
        });
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "STA background thread boundary converts any unexpected exception into a failed TransferOutcome so the thread does not crash and the TaskCompletionSource always completes.")]
    public Task<TransferOutcome> TransferGamesAsync(
        TransferRequest request,
        IProgress<TransferProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        TaskCompletionSource<TransferOutcome> tcs = new();

        Thread thread = new(() =>
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            bool comInitialized = false;

            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    throw new PlatformNotSupportedException("Windows Shell file operations require Windows.");
                }

                int hr = NativeMethods.CoInitializeEx(IntPtr.Zero, NativeMethods.COINIT_APARTMENTTHREADED);
                comInitialized = hr >= 0;
                if (!comInitialized)
                {
                    _logger.LogWarning("CoInitializeEx failed with HRESULT 0x{HResult:X8}", hr);
                }

                tcs.SetResult(_processor.Process(request, progress, cancellationToken));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Transfer failed");
                tcs.TrySetResult(new TransferOutcome(
                    false,
                    $"Transfer failed: {ex.Message}",
                    0,
                    0,
                    DateTime.Now,
                    stopwatch.Elapsed,
                    WasCancelled: cancellationToken.IsCancellationRequested));
            }
            finally
            {
                if (comInitialized)
                {
                    NativeMethods.CoUninitialize();
                }
            }
        })
        {
            IsBackground = true
        };

        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.STA);
        }

        thread.Start();
        return tcs.Task;
    }

    private static partial class NativeMethods
    {
        public const uint COINIT_APARTMENTTHREADED = 0x2;

        [LibraryImport("ole32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static partial int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

        [LibraryImport("ole32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        public static partial void CoUninitialize();
    }
}
