using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security;
using EasyCopier.Shared.Interop;
using Microsoft.Extensions.Logging;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Streams;

namespace EasyCopier.Features.Library.Scanning;

/// <summary>
/// Service for extracting and caching file thumbnails using the Windows Shell API,
/// WinRT StorageItemThumbnail fallback, and optional PATH ffmpeg fallback.
/// </summary>
public class ThumbnailService : IThumbnailService, IDisposable
{
    private static readonly TimeSpan FfmpegTimeout = TimeSpan.FromSeconds(15);
    private static readonly Lazy<string?> CachedFfmpegPath = new(() => ResolveExecutableOnPath("ffmpeg.exe"));

    private readonly ILogger<ThumbnailService> _logger;
    private readonly SemaphoreSlim _extractionThrottle = new(4, 4);
    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _inFlightExtractions = new(StringComparer.OrdinalIgnoreCase);
    private int _loggedMissingFfmpeg;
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
            byte[]? shellPixels = null;
            uint shellWidth = 0;
            uint shellHeight = 0;

            bool gotShellBitmap = await Task.Run(() =>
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
                            return TryExtractBgraPixelsFromHbitmap(hbitmap, out shellPixels, out shellWidth, out shellHeight);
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

                return false;
            }, cancellationToken).ConfigureAwait(false);

            if (gotShellBitmap && shellPixels is not null)
            {
                await SaveBgraPixelsAsJpegAtomicallyAsync(shellPixels, shellWidth, shellHeight, cacheFilePath, cancellationToken).ConfigureAwait(false);
                return cacheFilePath;
            }

            try
            {
                StorageFile storageFile = await StorageFile.GetFileFromPathAsync(sourceFilePath);
                using StorageItemThumbnail thumbnail = await storageFile.GetThumbnailAsync(ThumbnailMode.VideosView, 280);

                if (thumbnail != null && thumbnail.Type == ThumbnailType.Image)
                {
                    BitmapDecoder decoder = await BitmapDecoder.CreateAsync(thumbnail);
                    using SoftwareBitmap softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore);
                    await SaveSoftwareBitmapAsJpegAtomicallyAsync(softwareBitmap, cacheFilePath, cancellationToken).ConfigureAwait(false);
                    return cacheFilePath;
                }

                _logger.LogDebug("StorageFile.GetThumbnailAsync returned no image for {FilePath}. Checking PATH ffmpeg fallback.", sourceFilePath);
                return await ExtractWithSystemFfmpegAsync(sourceFilePath, cacheFilePath, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception winrtEx) when (winrtEx is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException)
            {
                _logger.LogWarning(winrtEx, "WinRT Fallback error extracting thumbnail for {FilePath}. Checking PATH ffmpeg fallback.", sourceFilePath);
                return await ExtractWithSystemFfmpegAsync(sourceFilePath, cacheFilePath, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is ExternalException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "General error extracting thumbnail for {FilePath}", sourceFilePath);
            return null;
        }
        finally
        {
            _ = _extractionThrottle.Release();
        }
    }

    private static bool TryExtractBgraPixelsFromHbitmap(
        IntPtr hbitmap,
        out byte[]? pixels,
        out uint width,
        out uint height)
    {
        pixels = null;
        width = 0;
        height = 0;

        if (hbitmap == IntPtr.Zero || Gdi32Interop.GetObjectBitmap(hbitmap, Marshal.SizeOf<BITMAP>(), out BITMAP bmp) == 0)
        {
            return false;
        }

        if (bmp.bmWidth <= 0 || bmp.bmHeight <= 0)
        {
            return false;
        }

        int absWidth = bmp.bmWidth;
        int absHeight = bmp.bmHeight;
        int bufferSize = absWidth * absHeight * 4;
        byte[] buffer = new byte[bufferSize];

        BITMAPINFOHEADER bmi = new()
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = absWidth,
            biHeight = -absHeight, // Negative height requests a top-down DIB matching BitmapPixelFormat.Bgra8.
            biPlanes = 1,
            biBitCount = 32,
            biCompression = Gdi32Interop.BI_RGB,
            biSizeImage = (uint)bufferSize
        };

        IntPtr hdc = Gdi32Interop.GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            int scanLines = Gdi32Interop.GetDIBits(hdc, hbitmap, 0, (uint)absHeight, buffer, ref bmi, Gdi32Interop.DIB_RGB_COLORS);
            if (scanLines == 0)
            {
                return false;
            }

            pixels = buffer;
            width = (uint)absWidth;
            height = (uint)absHeight;
            return true;
        }
        finally
        {
            _ = Gdi32Interop.ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    internal static Task SaveBgraPixelsAsJpegAtomicallyAsync(
        byte[] bgraPixels,
        uint width,
        uint height,
        string cacheFilePath,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheFilePath);
        if (width == 0 || height == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Image dimensions must be positive.");
        }

        return SaveEncodedJpegAtomicallyAsync(
            cacheFilePath,
            encoder =>
            {
                encoder.SetPixelData(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Ignore,
                    width,
                    height,
                    96,
                    96,
                    bgraPixels);
            },
            cancellationToken);
    }

    private static Task SaveSoftwareBitmapAsJpegAtomicallyAsync(
        SoftwareBitmap softwareBitmap,
        string cacheFilePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(softwareBitmap);
        return SaveEncodedJpegAtomicallyAsync(
            cacheFilePath,
            encoder => encoder.SetSoftwareBitmap(softwareBitmap),
            cancellationToken);
    }

    private static async Task SaveEncodedJpegAtomicallyAsync(
        string cacheFilePath,
        Action<BitmapEncoder> populateEncoder,
        CancellationToken cancellationToken)
    {
        string? dir = Path.GetDirectoryName(cacheFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            _ = Directory.CreateDirectory(dir);
        }

        string tempPath = $"{cacheFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            using InMemoryRandomAccessStream memoryStream = new();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, memoryStream);
            populateEncoder(encoder);
            await encoder.FlushAsync();

            cancellationToken.ThrowIfCancellationRequested();

            memoryStream.Seek(0);
            await using (FileStream fileStream = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                await memoryStream.AsStreamForRead().CopyToAsync(fileStream, cancellationToken).ConfigureAwait(false);
            }

            File.Move(tempPath, cacheFilePath, overwrite: true);
        }
        finally
        {
            DeleteTempFileQuietly(tempPath);
        }
    }

    internal static string? ResolveExecutableOnPath(string executableName, string? pathEnvOverride = null)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return null;
        }

        string? pathEnv = pathEnvOverride ?? Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return null;
        }

        foreach (string rawSegment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string segment = rawSegment.Trim('"');
                if (string.IsNullOrWhiteSpace(segment))
                {
                    continue;
                }

                string candidate = Path.Combine(segment, executableName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or SecurityException)
            {
                // Ignore malformed or inaccessible PATH segments.
            }
        }

        return null;
    }

    private async Task<string?> ExtractWithSystemFfmpegAsync(
        string sourceFilePath,
        string cacheFilePath,
        CancellationToken cancellationToken)
    {
        string? ffmpegPath = CachedFfmpegPath.Value;
        if (string.IsNullOrEmpty(ffmpegPath))
        {
            if (Interlocked.Exchange(ref _loggedMissingFfmpeg, 1) == 0)
            {
                _logger.LogDebug("Skipping FFmpeg thumbnail fallback because ffmpeg.exe was not found on PATH.");
            }

            return null;
        }

        string tempPath = $"{cacheFilePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            if (await TryRunFfmpegAsync(ffmpegPath, sourceFilePath, tempPath, "00:00:05", cancellationToken).ConfigureAwait(false)
                || (!cancellationToken.IsCancellationRequested
                    && await TryRunFfmpegAsync(ffmpegPath, sourceFilePath, tempPath, "00:00:00", cancellationToken).ConfigureAwait(false)))
            {
                File.Move(tempPath, cacheFilePath, overwrite: true);
                return cacheFilePath;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or ExternalException)
        {
            _logger.LogWarning(ex, "PATH ffmpeg fallback failed extracting thumbnail for {FilePath}", sourceFilePath);
            return null;
        }
        finally
        {
            DeleteTempFileQuietly(tempPath);
        }
    }

    private static async Task<bool> TryRunFfmpegAsync(
        string ffmpegPath,
        string sourceFilePath,
        string tempOutputPath,
        string seekTimestamp,
        CancellationToken cancellationToken)
    {
        DeleteTempFileQuietly(tempOutputPath);

        ProcessStartInfo psi = new()
        {
            FileName = ffmpegPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add("-ss");
        psi.ArgumentList.Add(seekTimestamp);
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(sourceFilePath);
        psi.ArgumentList.Add("-frames:v");
        psi.ArgumentList.Add("1");
        psi.ArgumentList.Add("-vf");
        psi.ArgumentList.Add("scale=200:-2");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("image2");
        psi.ArgumentList.Add("-vcodec");
        psi.ArgumentList.Add("mjpeg");
        psi.ArgumentList.Add(tempOutputPath);

        using Process? process = Process.Start(psi);
        if (process is null)
        {
            return false;
        }

        using CancellationTokenSource timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(FfmpegTimeout);

        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            return process.ExitCode == 0
                && File.Exists(tempOutputPath)
                && new FileInfo(tempOutputPath).Length > 0;
        }
        catch (OperationCanceledException)
        {
            TryKillProcessQuietly(process);
            return false;
        }
    }

    private static void TryKillProcessQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Process already exited.
        }
    }

    private static void DeleteTempFileQuietly(string tempPath)
    {
        if (!File.Exists(tempPath))
        {
            return;
        }

        try
        {
            File.Delete(tempPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // Best-effort temp file cleanup.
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

