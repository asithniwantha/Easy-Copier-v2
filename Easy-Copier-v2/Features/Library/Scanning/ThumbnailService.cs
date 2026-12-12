using System.Collections.Concurrent;
using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security;
using EasyCopier.Shared.Interop;
using Microsoft.Extensions.Logging;
using NReco.VideoConverter;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Service for extracting and caching file thumbnails using the Windows Shell API,
/// WinRT StorageItemThumbnail fallback, and NReco FFMpeg fallback.
/// </summary>
public class ThumbnailService : IThumbnailService, IDisposable
{
    private readonly ILogger<ThumbnailService> _logger;
    private readonly SemaphoreSlim _extractionThrottle = new(4, 4);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _inFlightExtractions = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ThumbnailService"/> class.
    /// </summary>
    public ThumbnailService(ILogger<ThumbnailService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<string?> ExtractThumbnailAsync(
        string sourceFilePath,
        string cacheDirectoryPath,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourceFilePath) || !File.Exists(sourceFilePath))
        {
            return null;
        }

        if (!Directory.Exists(cacheDirectoryPath))
        {
            _ = Directory.CreateDirectory(cacheDirectoryPath);
        }

        string fileNameHash = ThumbnailCacheKey.ComputeForFile(sourceFilePath);
        string cacheFilePath = Path.Combine(cacheDirectoryPath, $"{fileNameHash}.jpg");

        if (File.Exists(cacheFilePath))
        {
            return cacheFilePath;
        }

        Lazy<Task<string?>> lazyTask = _inFlightExtractions.GetOrAdd(
            cacheFilePath,
            _ => new Lazy<Task<string?>>(
                () => ExtractCoreAsync(sourceFilePath, cacheFilePath, cancellationToken),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazyTask.Value.ConfigureAwait(false);
        }
        finally
        {
            _ = _inFlightExtractions.TryRemove(new KeyValuePair<string, Lazy<Task<string?>>>(cacheFilePath, lazyTask));
        }
    }

    private async Task<string?> ExtractCoreAsync(
        string sourceFilePath,
        string cacheFilePath,
        CancellationToken cancellationToken)
    {
        if (File.Exists(cacheFilePath))
        {
            return cacheFilePath;
        }

        await _extractionThrottle.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                IShellItem? shellItem = null;
                try
                {
                    Guid shellItemGuid = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                    FileOperationInterop.SHCreateItemFromParsingName(sourceFilePath, IntPtr.Zero, shellItemGuid, out shellItem);

                    IShellItemImageFactory imageFactory = (IShellItemImageFactory)shellItem;
                    SIZE size = new() { cx = 200, cy = 280 };
                    SIIGBF flags = SIIGBF.SIIGBF_RESIZETOFIT | SIIGBF.SIIGBF_THUMBNAILONLY;

                    int hr = imageFactory.GetImage(size, flags, out IntPtr hbitmap);
                    if (hr >= 0 && hbitmap != IntPtr.Zero)
                    {
                        try
                        {
                            using Image image = Image.FromHbitmap(hbitmap);
                            SaveImageAtomically(image, cacheFilePath);
                            return cacheFilePath;
                        }
                        finally
                        {
                            _ = Gdi32Interop.DeleteObject(hbitmap);
                        }
                    }
                }
                catch (InvalidCastException)
                {
                    _logger.LogInformation("File {FilePath} does not support IShellItemImageFactory. Falling back to StorageFile.GetThumbnailAsync...", sourceFilePath);
                }
                catch (Exception ex) when (ex is ExternalException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    _logger.LogWarning(ex, "Error during Shell extraction for {FilePath}. Falling back...", sourceFilePath);
                }
                finally
                {
                    if (shellItem is not null && Marshal.IsComObject(shellItem))
                    {
                        _ = Marshal.ReleaseComObject(shellItem);
                    }
                }

                try
                {
                    Windows.Storage.StorageFile storageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(sourceFilePath);
                    using Windows.Storage.FileProperties.StorageItemThumbnail thumbnail = await storageFile.GetThumbnailAsync(
                        Windows.Storage.FileProperties.ThumbnailMode.VideosView, 280);

                    if (thumbnail != null && thumbnail.Type == Windows.Storage.FileProperties.ThumbnailType.Image)
                    {
                        using Stream stream = thumbnail.AsStream();
                        using Image image = Image.FromStream(stream);
                        SaveImageAtomically(image, cacheFilePath);
                        return cacheFilePath;
                    }

                    _logger.LogWarning("Fallback failed to extract a valid thumbnail for {FilePath}. Attempting NReco FFMpeg extraction...", sourceFilePath);
                    return ExtractWithFFMpeg(sourceFilePath, cacheFilePath, cancellationToken);
                }
                catch (Exception winrtEx) when (winrtEx is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
                {
                    _logger.LogWarning(winrtEx, "WinRT Fallback error extracting thumbnail for {FilePath}. Attempting NReco FFMpeg extraction...", sourceFilePath);
                    return ExtractWithFFMpeg(sourceFilePath, cacheFilePath, cancellationToken);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or FFMpegException)
        {
            _logger.LogWarning(ex, "General error extracting thumbnail for {FilePath}", sourceFilePath);
            return null;
        }
        finally
        {
            _ = _extractionThrottle.Release();
        }
    }

    internal static void SaveImageAtomically(Image image, string cacheFilePath)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheFilePath);

        string? dir = Path.GetDirectoryName(cacheFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            _ = Directory.CreateDirectory(dir);
        }

        string tempPath = $"{cacheFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            image.Save(tempPath, ImageFormat.Jpeg);
            File.Move(tempPath, cacheFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
                {
                    // Best-effort temp file cleanup.
                }
            }
        }
    }

    private string? ExtractWithFFMpeg(string sourceFilePath, string cacheFilePath, CancellationToken cancellationToken)
    {
        FFMpegConverter? ffMpeg = null;
        try
        {
            ffMpeg = new FFMpegConverter();
            using CancellationTokenRegistration cancellationRegistration = cancellationToken.Register(() => AbortConverterQuietly(ffMpeg));
            using MemoryStream memoryStream = new();

            try
            {
                ffMpeg.GetVideoThumbnail(sourceFilePath, memoryStream, 5f);
            }
            catch (FFMpegException) when (!cancellationToken.IsCancellationRequested)
            {
                memoryStream.SetLength(0);
            }

            if (memoryStream.Length == 0 && !cancellationToken.IsCancellationRequested)
            {
                memoryStream.Position = 0;
                ffMpeg.GetVideoThumbnail(sourceFilePath, memoryStream, 0f);
            }

            if (memoryStream.Length == 0)
            {
                return null;
            }

            memoryStream.Position = 0;
            using Image image = Image.FromStream(memoryStream);
            SaveImageAtomically(image, cacheFilePath);
            return cacheFilePath;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ffmpegEx) when (ffmpegEx is FFMpegException or ExternalException or Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _logger.LogWarning(ffmpegEx, "NReco FFMpeg Fallback error extracting thumbnail for {FilePath}", sourceFilePath);
            return null;
        }
        finally
        {
            if (ffMpeg is not null)
            {
                AbortConverterQuietly(ffMpeg);
                if (ffMpeg is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }

    private static void AbortConverterQuietly(FFMpegConverter converter)
    {
        try
        {
            converter.Abort();
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Process may have already exited before cleanup ran.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _extractionThrottle.Dispose();
            }

            _disposed = true;
        }
    }
}

