using System.ComponentModel;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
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

        await _extractionThrottle.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            return await Task.Run(async () =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    Guid shellItemGuid = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
                    FileOperationInterop.SHCreateItemFromParsingName(sourceFilePath, IntPtr.Zero, shellItemGuid, out IShellItem shellItem);

                    IShellItemImageFactory imageFactory = (IShellItemImageFactory)shellItem;
                    SIZE size = new() { cx = 200, cy = 280 };
                    SIIGBF flags = SIIGBF.SIIGBF_RESIZETOFIT;

                    int hr = imageFactory.GetImage(size, flags, out IntPtr hbitmap);
                    if (hr >= 0 && hbitmap != IntPtr.Zero)
                    {
                        try
                        {
                            using Image image = Image.FromHbitmap(hbitmap);
                            image.Save(cacheFilePath, ImageFormat.Jpeg);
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

                try
                {
                    Windows.Storage.StorageFile storageFile = await Windows.Storage.StorageFile.GetFileFromPathAsync(sourceFilePath);
                    using Windows.Storage.FileProperties.StorageItemThumbnail thumbnail = await storageFile.GetThumbnailAsync(
                        Windows.Storage.FileProperties.ThumbnailMode.VideosView, 280);

                    if (thumbnail != null && thumbnail.Type == Windows.Storage.FileProperties.ThumbnailType.Image)
                    {
                        using Stream stream = thumbnail.AsStream();
                        using Image image = Image.FromStream(stream);
                        image.Save(cacheFilePath, ImageFormat.Jpeg);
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

    private string? ExtractWithFFMpeg(string sourceFilePath, string cacheFilePath, CancellationToken cancellationToken)
    {
        FFMpegConverter? ffMpeg = null;
        try
        {
            ffMpeg = new FFMpegConverter();
            using CancellationTokenRegistration cancellationRegistration = cancellationToken.Register(() => AbortConverterQuietly(ffMpeg));
            using MemoryStream memoryStream = new();
            ffMpeg.GetVideoThumbnail(sourceFilePath, memoryStream, 5f);
            using Image image = Image.FromStream(memoryStream);
            image.Save(cacheFilePath, ImageFormat.Jpeg);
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

