using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.UI;

namespace EasyCopier.Shared.Platform;

/// <summary>
/// Implements process launching and Windows identity checking functionality.
/// </summary>
public partial class ProcessService : IProcessService
{
    private const uint SHFMT_ID_DEFAULT = 0xFFFF;
    private const uint SHFMT_ERROR = 0xFFFFFFFF;
    private const uint SHFMT_CANCEL = 0xFFFFFFFE;
    private const uint SHFMT_NOFORMAT = 0xFFFFFFFD;

    private readonly ILogger<ProcessService>? _logger;
    private readonly IAppWindowContext? _appWindowContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="ProcessService"/> class.
    /// </summary>
    /// <param name="logger">Optional logger instance for recording process execution diagnostics.</param>
    /// <param name="appWindowContext">Optional window context used to parent native dialogs to the active window.</param>
    public ProcessService(ILogger<ProcessService>? logger = null, IAppWindowContext? appWindowContext = null)
    {
        _logger = logger;
        _appWindowContext = appWindowContext;
    }

    [LibraryImport("shell32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint SHFormatDrive(IntPtr hwnd, uint drive, uint fmtID, uint options);

    /// <inheritdoc />
    public void OpenInExplorer(string path)
    {
        try
        {
            // Shell-executing the path itself avoids hand-quoting arguments for explorer.exe
            // and still opens folders in Explorer and URLs in the default browser.
            _ = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or ObjectDisposedException or PlatformNotSupportedException or IOException)
        {
            _logger?.LogWarning(ex, "Failed to launch Windows Explorer for path: {Path}", path);
            Trace.TraceWarning("Failed to launch Windows Explorer for path '{0}': {1}", path, ex);
        }
    }

    /// <inheritdoc />
    public bool IsRunningAsAdministrator()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            WindowsPrincipal principal = new(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
            _logger?.LogWarning(ex, "Failed to determine administrator execution role.");
            return false;
        }
    }

    /// <inheritdoc />
    public void OpenFormatDialog(string driveLetter)
    {
        if (string.IsNullOrWhiteSpace(driveLetter))
        {
            return;
        }

        char letter = driveLetter[0];
        if (!char.IsAsciiLetter(letter))
        {
            return;
        }

        uint driveIndex = (uint)(char.ToUpperInvariant(letter) - 'A');
        _logger?.LogInformation("Launching Windows native format dialog for drive {DriveLetter} (index {Index})", driveLetter, driveIndex);

        uint result;
        try
        {
            result = SHFormatDrive(GetOwnerWindowHandle(), driveIndex, SHFMT_ID_DEFAULT, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or SEHException or COMException)
        {
            _logger?.LogError(ex, "Failed to open the format dialog for drive {DriveLetter}", driveLetter);
            return;
        }

        switch (result)
        {
            case SHFMT_CANCEL:
                _logger?.LogInformation("Format dialog cancelled by user for drive {DriveLetter}", driveLetter);
                break;
            case SHFMT_ERROR:
                _logger?.LogWarning("Format dialog encountered an error for drive {DriveLetter}", driveLetter);
                break;
            case SHFMT_NOFORMAT:
                _logger?.LogWarning("Drive {DriveLetter} is not formattable", driveLetter);
                break;
            default:
                _logger?.LogInformation("Format dialog completed successfully for drive {DriveLetter} (result: 0x{Result:X8})", driveLetter, result);
                break;
        }
    }

    private IntPtr GetOwnerWindowHandle()
    {
        if (_appWindowContext is null)
        {
            return IntPtr.Zero;
        }

        WindowId windowId = _appWindowContext.ActiveWindowId;
        return windowId.Value == 0 ? IntPtr.Zero : Win32Interop.GetWindowFromWindowId(windowId);
    }

    /// <inheritdoc />
    public void LaunchExecutable(string fileName, string arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

        _ = Process.Start(new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            UseShellExecute = true
        });
    }
}

